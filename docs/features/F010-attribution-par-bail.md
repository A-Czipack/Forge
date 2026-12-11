# F010 — Attribution des jobs par bail

- **Statut** : Terminée
- **Lot** : 1 — MVP
- **Dépend de** : F009
- **ADR liées** : [0005](../adr/0005-modele-pull-avec-bail.md), [0006](../adr/0006-postgresql-stockage-et-file.md)

## Objectif

Distribuer les jobs `Queued` aux workers compatibles, chacun à un seul worker à la fois.

## Comportement attendu

- `LeaseJobs(worker_id, max_jobs, wait_timeout)` :
  - prend au plus `max_jobs` jobs dont le type figure dans les capacités enregistrées du worker, selon la requête de [data-model.md](../architecture/data-model.md#3-requête-de-prise-de-bail-f010) ;
  - crée la tentative (`job_attempts`, issue `Running`) dans la même transaction ;
  - si aucun job : attend jusqu'à `wait_timeout` (plafonné à 20 s), réveillé par `LISTEN forge_jobs` ou par un re-scan toutes les secondes ; renvoie une liste vide à l'échéance.
- Worker inconnu ⇒ `NOT_FOUND`.
- Un `IJobQueue` isole cette logique de l'API gRPC.

## Critères d'acceptation

- [x] 10 workers simulés en parallèle sur 1 000 jobs : chaque job est attribué exactement une fois. *`LeaseJobsTests.Ten_workers_in_parallel_lease_each_of_1000_jobs_exactly_once_and_only_of_their_types` : 10 workers gRPC en parallèle (`max_jobs` 7, sans attente) sur 1 000 jobs d'un type commun et 200 d'un second type ; chaque job reçu une seule fois, et relu en base `Running` avec une seule tentative, du worker et du `lease_id` reçus.*
- [x] Un worker ne reçoit jamais un job d'un type qu'il n'a pas déclaré. *Même test : 5 workers ne déclarent que le type commun et n'en reçoivent pas d'autre ; 100 jobs d'un type que personne ne déclare restent `Queued` sans tentative.*
- [x] Un job soumis pendant un long poll est remis au worker en attente en moins de 500 ms. *`LeaseJobsTests.A_job_submitted_during_a_long_poll_is_leased_to_the_waiting_worker_in_less_than_500_ms` : trois fois de suite, soumission par `POST /api/v1/jobs` pendant l'attente, délai mesuré de l'envoi de la soumission à la réponse de `LeaseJobs` (le re-scan d'une seconde ne suffirait pas à chaque fois).*
- [x] L'annulation de l'appel par le client (deadline gRPC) met fin à l'attente aussitôt ; aucune connexion PostgreSQL n'est retenue par un appel en attente (une seule connexion d'écoute par instance). *Reformulé le 2026-12-10, voir Questions / décisions. `LeaseJobsTests.Cancelling_waiting_calls_ends_their_wait_at_once_and_one_connection_listens_for_all` (Kestrel en HTTP/2, le serveur de test en mémoire transformant le reset de flux à l'échéance en erreur) : 5 appels en attente, une seule session d'écoute de plus dans `pg_stat_activity` ; `DEADLINE_EXCEEDED` à l'échéance de 2 s, et plus aucun abonnement côté serveur. `JobNotificationListenerTests` : réveil par les seuls types surveillés, signal conservé, annulation, reconnexion après `pg_terminate_backend`, démarrage sans base.*

## Hors périmètre

Expiration des baux (F016), priorités et différés (F028).

## Notes techniques

- Code : `IJobQueue`, `IJobQueueWatch` et le cas d'usage `LeaseJobs` (`Forge.Application/Jobs`) ; `PostgresJobQueue` et `JobNotificationListener` (`Forge.Infrastructure/Persistence`, enregistrés par `AddForgePersistence`) ; `WorkerGrpcService.LeaseJobs` (`Forge.Api/Workers`). Pas de migration : l'index `ix_jobs_queued` existe depuis F005. Comportement détaillé : [worker-protocol.md §2.2](../architecture/worker-protocol.md#22-prise-de-bail-f010), [control-plane.md §5](../architecture/control-plane.md#5-attribution-des-jobs) et [data-model.md §3](../architecture/data-model.md#3-requête-de-prise-de-bail-f010).
- Autres tests : bail, tentative, `deadline` et `payload` du job remis ; absence de `deadline` sans timeout ; ordre d'ancienneté et plafond à `max_concurrency` ; job pas encore disponible ignoré ; réponse immédiate sans `wait_timeout` ; liste vide à l'échéance ; `NOT_FOUND` (inconnu, désenregistré puis réenregistré) ; `INVALID_ARGUMENT` (toutes les règles ensemble, durée mal formée) ; plafond de 20 s (`LeaseJobsWaitTests`).
- La durée d'attente se mesure en temps réel écoulé (`Stopwatch`), pas avec `IClock` : seul l'instant de la prise de bail, persisté, vient de l'horloge injectée.
- *Constaté le 2026-12-10 (test de notifications, CI de F008)* : une connexion Npgsql qui a fait `LISTEN` puis retourne au pool garde son `LISTEN` côté serveur et met en tampon les notifications reçues entretemps ; le prochain utilisateur de la connexion les reçoit. L'écoute de `forge_jobs` doit donc passer par une connexion dédiée, hors pool (`Pooling=false`), ouverte pour toute la durée de l'écoute.

## Questions / décisions

- *Connexion d'écoute de `forge_jobs` : une par appel `LeaseJobs` en attente ou une par instance (2026-12-10)* ? Une par appel coûte une connexion PostgreSQL par worker en attente (100 workers = la limite par défaut de PostgreSQL).
  - **Réponse (décision utilisateur)** : une connexion d'écoute dédiée (hors pool) **par instance** du Control Plane, qui réveille en mémoire les appels en attente sur le type notifié, et se reconnecte si elle tombe. Le 4ᵉ critère d'acceptation est reformulé en conséquence : l'annulation met fin à l'attente aussitôt et aucune connexion PostgreSQL n'est retenue pendant l'attente.
- *`LeaseJobs` d'un worker `Offline` (désenregistré) (2026-12-10)*.
  - **Réponse (décision utilisateur)** : `NOT_FOUND`, comme un worker non enregistré : il doit se réenregistrer. Le cas `Draining` sera traité par F022.
- *Bornes de `max_jobs` (2026-12-10)*.
  - **Réponse (décision utilisateur)** : `max_jobs = 0` ⇒ `INVALID_ARGUMENT` ; au-delà du `max_concurrency` du worker, plafonné sans erreur à `max_concurrency`.
- *Écriture de la prise de bail (2026-12-10)* : UPDATE SQL pur (data-model.md §3) ou passage par le domaine ?
  - **Réponse (décision utilisateur)** : dans une transaction, `SELECT id … FOR UPDATE SKIP LOCKED` en SQL explicite (avec `available_at <=` l'instant de l'horloge injectée), puis chargement EF de ces jobs et `Job.Lease()` du domaine (lease_id UUIDv7, tentative `Running`), `SaveChanges`, commit. data-model.md §3 mis à jour.
