# F016 — Reaper : expiration des baux et reprise des jobs

- **Statut** : Terminée
- **Lot** : 2 — Fiabilité
- **Dépend de** : F011
- **ADR liées** : [0005](../adr/0005-modele-pull-avec-bail.md), [0006](../adr/0006-postgresql-stockage-et-file.md), [0007](../adr/0007-semantique-at-least-once.md)

## Objectif

Reprendre automatiquement les jobs dont le worker a disparu (crash, coupure réseau, arrêt sans drain). Aujourd'hui, un bail expiré rend le résultat du worker irrecevable (fencing), mais le job reste `Running` indéfiniment : aucun autre worker ne peut le reprendre. Le reaper conclut ces tentatives et remet les jobs en file.

## Comportement attendu

### Expiration des baux

- Tâche de fond `LeaseReaper` (`BackgroundService` de `Forge.Api`) qui appelle le cas d'usage `ReapExpiredLeases` (`Forge.Application`) toutes les `LeaseReaper:Interval` (défaut `00:00:05`).
- Un passage traite les jobs `Running` dont le bail est échu à l'instant du passage (horloge injectée, même règle que le fencing : `now >= lease_expires_at`), du plus anciennement échu au plus récent, par lots de `LeaseReaper:BatchSize` (défaut 100) jobs par transaction. Il enchaîne les lots tant qu'un lot est plein.
- Pour chaque job, la transition passe par le domaine (`Job.ExpireLease(now)`, existante depuis F004) :
  - la tentative courante prend l'issue `LeaseExpired`, avec l'erreur `LeaseExpired`, qui devient la dernière erreur du job ;
  - le job passe `Cancelled` si une annulation a été demandée, sinon `Queued` s'il reste des tentatives (`available_at` = instant du passage ; backoff en F017), sinon `Failed`.
- Un job remis en file est repris par un worker au plus tard au re-scan suivant de `LeaseJobs` (1 s, [control-plane.md §5](../architecture/control-plane.md#5-attribution-des-jobs)) : pas de `NOTIFY` supplémentaire.
- Le worker d'origine qui revient après l'expiration ne peut rien rendre : `CompleteJob` / `FailJob` sous l'ancien bail ⇒ `FAILED_PRECONDITION`, `Heartbeat` ⇒ bail dans `lost` (déjà le cas depuis F011).

### Concurrence et robustesse

- Plusieurs instances du Control Plane peuvent faire tourner le reaper en même temps : la sélection verrouille les lignes (`FOR UPDATE SKIP LOCKED`, servie par l'index `ix_jobs_running_lease_expires_at`) et un job n'est expiré qu'une fois.
- Un heartbeat, un `CompleteJob` ou un `FailJob` concurrent du reaper sur le même job : le domaine départage selon l'instant (bail échu ou non) ; un conflit de `row_version` fait abandonner le job pour ce passage, il est repris au suivant s'il est toujours échu.
- Une erreur pendant un passage (PostgreSQL indisponible…) est journalisée ; le passage suivant a lieu normalement. Le reaper n'arrête jamais l'hôte.
- Chaque expiration est journalisée (`Warning`) avec `job_id`, `lease_id`, `worker_id`, `attempt` et le statut obtenu.

### Vivacité des workers

- Tâche de fond `WorkerLivenessTracker` (déjà décrite dans [control-plane.md §6](../architecture/control-plane.md#6-tâches-de-fond)) : toutes les 15 s, passe `Offline` les workers `Online` ou `Draining` dont `last_heartbeat_at` date de plus de `Workers:OfflineAfter` (défaut `00:00:30`, soit 3 heartbeats). Informationnel : les baux font foi, aucun job n'est touché.
- Conséquence visible : `GET /workers` et le compteur `onlineWorkers` de `GET /job-types` (F014) ne comptent plus un worker arrêté sans s'être désenregistré.
- Un worker passé `Offline` ainsi qui envoie encore un heartbeat ou un `LeaseJobs` reçoit `NOT_FOUND` et se réenregistre (comportement du SDK depuis F012).

### Configuration

- `LeaseReaper:Interval` et `Workers:OfflineAfter` au format `hh:mm:ss`, strictement positifs ; `LeaseReaper:BatchSize` entier ≥ 1. Le démarrage échoue en listant chaque valeur invalide ; `Workers:OfflineAfter` doit être plus long que `Workers:HeartbeatInterval`.

## Critères d'acceptation

- [x] Étant donné un job `Running` dont le bail est échu et à qui il reste des tentatives, quand le reaper passe, alors la tentative est `LeaseExpired` (erreur `LeaseExpired`), le job est `Queued` avec `available_at` = instant du passage, et un autre worker l'obtient par `LeaseJobs` (tentative 2). *`LeaseReaperTests.An_expired_lease_ends_its_attempt_and_queues_the_job_again_for_another_worker` (bail échu exactement à l'instant du passage ; le premier worker reçoit ensuite `FAILED_PRECONDITION` et son bail dans `lost`).*
- [x] Étant donné un job dont la dernière tentative autorisée a un bail échu, quand le reaper passe, alors le job est `Failed` avec la dernière erreur `LeaseExpired`. *`LeaseReaperTests.An_expired_lease_on_the_last_allowed_attempt_fails_the_job`.*
- [x] Étant donné un job `Running` avec `cancel_requested` et un bail échu, quand le reaper passe, alors le job est `Cancelled` sans nouvelle tentative. *`LeaseReaperTests.An_expired_lease_of_a_job_whose_cancellation_was_requested_cancels_it_without_new_attempt` (`cancel_requested` posé par le domaine, l'API d'annulation venant en F019).*
- [x] Étant donné un bail prolongé par heartbeat, ou pas encore échu, quand le reaper passe, alors le job est inchangé (`row_version` compris). *`LeaseReaperTests.A_lease_extended_by_heartbeat_or_not_expired_yet_is_left_untouched` (une microseconde avant l'échéance : statut, bail, tentatives et `row_version` inchangés ; à l'échéance, les deux baux sont expirés). Ordre et enchaînement des lots : `A_pass_expires_the_longest_expired_leases_first_batch_after_batch`.*
- [x] Étant donné 250 jobs aux baux échus et deux reapers lancés en parallèle, quand ils ont fini, alors chaque job a exactement une tentative `LeaseExpired` et `attempt_count` inchangé. *`LeaseReaperTests.Two_reapers_in_parallel_expire_each_of_250_leases_exactly_once`.*
- [x] Étant donné un worker qui a pris un job puis s'est arrêté sans rien rendre, quand le bail expire, alors un second worker termine le job (`Succeeded`, 2 tentatives) et le `CompleteJob` tardif du premier est refusé en `FAILED_PRECONDITION`. *Test d'interopérabilité avec le vrai `Forge.Api`. Test `a_job_abandoned_by_a_stopped_worker_is_completed_by_another_once_its_lease_expires` de `forge-worker-sdk/tests/interop.rs`, lancé par le workflow `interop` ; exécuté en local (2026-12-11) contre `Forge.Api` en Development : réussi en ~34 s.*
- [x] Étant donné PostgreSQL indisponible pendant un passage, quand il redevient disponible, alors le passage suivant expire les baux échus et l'hôte n'a pas redémarré. *`LeaseReaperHostTests.Failed_passes_while_PostgreSQL_is_unavailable_are_logged_and_the_next_pass_expires_the_leases` : `BackgroundService` réel (intervalle 100 ms), base rendue indisponible (`ALLOW_CONNECTIONS false`, connexions terminées) ; passages en échec journalisés en `Error`, puis l'expiration journalisée en `Warning` avec ses champs, tâche toujours active et hôte non arrêté.*
- [x] Étant donné un worker sans heartbeat depuis plus de `Workers:OfflineAfter`, quand le tracker passe, alors le worker est `Offline` et n'est plus compté dans `onlineWorkers` ; son heartbeat suivant reçoit `NOT_FOUND`. *`WorkerLivenessTests.A_worker_silent_for_longer_than_OfflineAfter_goes_offline_and_must_register_again` (exactement 30 s de silence : encore `Online` ; `LeaseJobs` reçoit aussi `NOT_FOUND` ; le job du worker garde son bail).*

## Hors périmètre

- Backoff de la remise en file (F017) : la remise en file est immédiate jusque-là.
- Dépassement du timeout d'exécution (F020) : une tentative dont le bail court encore n'est pas touchée ici.
- Métriques du reaper (baux expirés, durée d'un passage) : F025.
- Libération volontaire des baux à l'arrêt d'un worker : F022.

## Notes techniques

- La sélection reprend le schéma de la prise de bail (F010) : `SELECT id FROM jobs WHERE status = 'Running' AND lease_expires_at <= @now ORDER BY lease_expires_at, id LIMIT @batch FOR UPDATE SKIP LOCKED`, puis chargement EF Core avec les tentatives, transition du domaine, `SaveChanges` et commit. Pas d'`UPDATE` SQL qui dupliquerait la transition (décision du 2026-12-10, F010).
- Pas de migration : `lease_expires_at` et l'index partiel existent depuis F005.
- Tests du cas d'usage avec l'horloge manuelle de `WorkerProtocolHarness` (expirer un bail sans attendre) ; le `BackgroundService` lui-même est testé avec un intervalle court.
- Docs à mettre à jour : [control-plane.md §5 et §6](../architecture/control-plane.md#6-tâches-de-fond) (le reaper existe), [worker-protocol.md §2.1](../architecture/worker-protocol.md#21-enregistrement-f009) (passage `Offline` par le tracker), [job-lifecycle.md §4](../architecture/job-lifecycle.md#4-panne-dun-worker).

### Réalisation (2026-12-11)

- **Domaine** : `Worker.GoOfflineIfSilent(now, silence)` (`Online`/`Draining` → `Offline` quand `now - last_heartbeat_at > silence`) ; `Job.ExpireLease` inchangé (F004).
- **Application** : `ReapExpiredLeases` renvoie un `IAsyncEnumerable<ExpiredLease>` (`JobId`, `LeaseId`, `WorkerId`, `Attempt`, `Status`) : chaque lot est rendu dès son commit, pour que les expirations déjà faites soient journalisées même si un lot suivant échoue. L'instant est pris une fois par passage, ce qui borne le passage. La sélection verrouillée et la transition sont dans `IJobQueue.ExpireLeasesAsync` (`PostgresJobQueue`, même schéma que `LeaseAsync`, change tracker vidé après chaque lot). `MarkSilentWorkersOffline` pour le tracker. `LeaseReaperSettings` (section `LeaseReaper`) ; `WorkerSettings.OfflineAfter`, et `WorkerSettings.Problems()` liste toutes les incohérences.
- **Hôte** : `Forge.Api/BackgroundTasks` : `PeriodicBackgroundTask` (`PeriodicTimer`, premier passage une période après le démarrage, scope DI par passage, échec journalisé en `Error` et jamais propagé), `LeaseReaper` (journalise chaque expiration en `Warning`) et `WorkerLivenessTracker` (période fixe de 15 s, `Information` par worker passé `Offline`). `TimingSettings` lit les sections `Workers` et `LeaseReaper` et fait échouer le démarrage en listant chaque valeur mal formée ou incohérente ; valeurs ajoutées à `appsettings.json`.
- **Conflit de `row_version`** : les jobs d'un lot étant verrouillés (`FOR UPDATE`) avant leur lecture, le conflit ne peut survenir que du côté de l'opération concurrente (heartbeat, `CompleteJob`, `FailJob`), qui relit le job et constate la perte du bail. Si un lot échoue malgré tout (conflit, transition refusée, base indisponible), il est annulé en entier et le passage s'arrête : ses jobs sont repris au passage suivant.
- **Journaux** : champs structurés nommés comme dans le reste du Control Plane (`JobId`, `LeaseId`, `WorkerId`, `Attempt`, `Status`).
- **Tests** : le reaper et le tracker agissent sur tous les jobs et workers d'une base ; les hôtes de test sur la base partagée les retirent donc (`TestBackgroundTasks.Remove`, qui vérifie au passage que `Program.cs` enregistre bien les deux tâches), et leurs tests tournent chacun sur une base PostgreSQL propre, créée puis supprimée sur le même conteneur (`IsolatedDatabase`, `WorkerProtocolHarness.StartIsolatedAsync`). Démarrage : `TimingSettingsStartupTests`. Interopérabilité : nouveau type `interop.recover` dans le catalogue de Development, réservé au test de reprise pour qu'aucun autre worker de test ne prenne son job.

## Questions / décisions

- *Q1 — Inclure le `WorkerLivenessTracker` dans F016 (2026-12-11)* ? Il est décrit dans l'architecture mais rattaché à aucune feature ; sans lui, un worker arrêté brutalement reste `Online` pour toujours.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, oui, dans F016 (même mécanique de tâche de fond, même thème de reprise après panne), avec `Workers:OfflineAfter` = 30 s par défaut.
- *Q2 — Valeurs par défaut (2026-12-11)* : intervalle de 5 s et lots de 100 jobs.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, conserver ces valeurs (celles de [control-plane.md §6](../architecture/control-plane.md#6-tâches-de-fond)) ; un job est alors repris au plus `lease_duration` + 5 s + 1 s après le dernier heartbeat de son worker.
