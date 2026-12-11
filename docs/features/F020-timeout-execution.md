# F020 — Timeout d'exécution par type et par job

- **Statut** : Terminée
- **Lot** : 2 — Fiabilité
- **Dépend de** : F016, F017
- **ADR liées** : [0005](../adr/0005-modele-pull-avec-bail.md), [0007](../adr/0007-semantique-at-least-once.md)

## Objectif

Borner la durée d'une tentative. Un handler bloqué (appel réseau sans délai, boucle infinie) prolonge son bail par heartbeat et occupe son slot indéfiniment ; le timeout l'arrête et redonne sa chance au job. Le timeout est déjà fixé (catalogue `defaultTimeout`, soumission `timeoutSeconds`, F006/F014) et transmis au worker (`LeasedJob.deadline`, F010) ; il n'est appliqué par personne.

## Comportement attendu

### Échéance d'une tentative

- Le timeout s'applique **à chaque tentative** : échéance = début de la tentative + `timeout` du job, c'est-à-dire le `deadline` déjà envoyé dans `LeasedJob`. Un job sans timeout n'a pas d'échéance et rien ne change pour lui.
- L'échéance est stricte (voir Q1) : un bail n'est jamais accordé ni prolongé au-delà. `Job.Lease` et `Job.ExtendLease` plafonnent `lease_expires_at` à l'échéance ; après elle, le bail est échu pour tous les appels du worker :
  - `Heartbeat` ⇒ `lease_id` dans `lost` ;
  - `CompleteJob` / `FailJob` ⇒ `FAILED_PRECONDITION`, résultat abandonné.
- `extended_until` du heartbeat reste l'échéance commune `now + lease_duration` ; un bail plafonné expire plus tôt, ce que le worker sait par `deadline`.

### Conclusion par le Control Plane

- Le reaper (F016) conclut la tentative au premier passage qui suit son échéance, dans la même transition `Job.ExpireLease(now)` : l'issue est `Timeout` si l'échéance de la tentative est atteinte, `LeaseExpired` sinon.
- Tentative `Timeout`, erreur `Timeout` (message : « The attempt exceeded its timeout of N s. »), qui devient la dernière erreur du job. Puis, comme un échec réessayable (voir Q2) :
  - `Cancelled` si une annulation a été demandée (F019) ;
  - sinon `Queued` après backoff (F017) s'il reste des tentatives ;
  - sinon `Failed`.
- Pas de tâche `TimeoutEnforcer` séparée : le reaper suffit (l'échéance est toujours ≥ `lease_expires_at`), ce qui simplifie [control-plane.md §6](../architecture/control-plane.md#6-tâches-de-fond).

### SDK worker

- `JobContext::deadline()` expose l'échéance (absente sans timeout), pour qu'un handler borne ses propres appels.
- Le SDK compte l'échéance dans l'expiration locale du bail ([execution-plane.md §4](../architecture/execution-plane.md#4-boucle-dexécution-du-sdk)) : à l'échéance, il annule le jeton du handler, abandonne sa tâche et son résultat, et libère le slot, sans rien envoyer (le Control Plane conclut). L'échéance est convertie en durée restante sur l'horloge monotone à la réception du bail ; un décalage d'horloge entre worker et Control Plane ne change rien à la conclusion, que le Control Plane décide.

## Critères d'acceptation

- [x] Étant donné un job de timeout 60 s et un bail de 30 s, quand des heartbeats arrivent à +20 s, +40 s et +55 s, alors `lease_expires_at` vaut +50 s, puis +60 s, puis reste +60 s (jamais au-delà de l'échéance).
- [x] Étant donné un job de timeout 10 s et un bail de 30 s, quand il est attribué, alors `lease_expires_at` = début + 10 s = `deadline`.
- [x] Étant donné une tentative dont l'échéance est passée, quand le worker envoie `CompleteJob`, alors `FAILED_PRECONDITION` et job inchangé ; un heartbeat renvoie son bail dans `lost`.
- [x] Étant donné une tentative dont l'échéance est passée et des tentatives restantes, quand le reaper passe, alors la tentative est `Timeout`, la dernière erreur `Timeout` et le job `Queued` avec `available_at` après backoff.
- [x] Étant donné la même situation sur la dernière tentative, alors le job est `Failed` avec la dernière erreur `Timeout` ; avec `cancel_requested`, il est `Cancelled`.
- [x] Étant donné un bail expiré avant l'échéance (worker muet), quand le reaper passe, alors l'issue reste `LeaseExpired`.
- [x] Étant donné un job sans timeout, alors ses baux sont prolongés sans limite comme avant F020.
- [x] Étant donné un worker SDK dont le handler dépasse l'échéance, alors son jeton est annulé et son slot libéré au plus tard à l'échéance (tolérance : un intervalle de heartbeat), sans `CompleteJob` ni `FailJob` envoyé.
- [x] Bout en bout : un `csv.transform` soumis avec `timeoutSeconds: 1` sur un gros fichier finit `Failed` après ses tentatives, chacune `Timeout`.

## Hors périmètre

- Timeout global de bout en bout d'un job (toutes tentatives confondues, backoff compris) : non prévu ; à proposer si un besoin apparaît.
- Plafond de timeout propre à chaque type (aujourd'hui 1 s à 24 h pour tous) : inchangé.
- Métrique des timeouts : F025.

## Notes techniques

- Domaine : `AttemptOutcome.Timeout` (déjà permis par la contrainte `ck_job_attempts_outcome` depuis F005), `ExecutionError.Timeout(timeout)`. L'échéance se calcule à partir du début de la tentative courante et de `Timeout` : **pas de migration**. `HoldsValidLease` n'a pas à changer, le plafonnement du bail suffit.
- La requête du reaper (`lease_expires_at <= now`) couvre les échéances sans nouvel index, puisque le bail est plafonné.
- Pas de changement du `.proto` : `deadline` existe dans `LeasedJob`.
- Docs à mettre à jour : [job-lifecycle.md §6](../architecture/job-lifecycle.md#6-timeout-dexécution) (le timeout n'est plus « une annulation interne puis un échec » mais une fin de tentative à l'échéance), [control-plane.md §6](../architecture/control-plane.md#6-tâches-de-fond) (suppression de `TimeoutEnforcer`), [worker-protocol.md §2.2–2.3](../architecture/worker-protocol.md#22-prise-de-bail-f010) (plafonnement du bail), [execution-plane.md §3–4](../architecture/execution-plane.md#3-contrat-dun-handler) (`deadline()`, expiration locale).

## Questions / décisions

- *Q1 — Échéance stricte (2026-12-11)* : [job-lifecycle.md §6](../architecture/job-lifecycle.md#6-timeout-dexécution) prévoyait une « annulation interne » (demande au worker via le heartbeat, puis échec `Timeout`). Cela laisse au worker jusqu'à un heartbeat de plus et oblige à distinguer, à la confirmation, une annulation du client d'un timeout.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, échéance stricte par plafonnement du bail. Un résultat arrivé après l'échéance est refusé même si le reaper n'est pas encore passé : comportement déterministe et testable, sans nouveau signal dans le protocole.
- *Q2 — Un timeout consomme-t-il une tentative réessayable (2026-12-11)* ?
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, oui, comme le prévoit l'architecture : `Timeout` est réessayable avec backoff, jusqu'à `maxAttempts`. Un client qui veut un seul essai soumet `maxAttempts: 1`.
- *Q3 — Issue d'un bail expiré avant l'échéance mais conclu après elle (2026-12-11, implémentation)* : « `Timeout` si l'échéance de la tentative est atteinte » peut se lire à l'instant du passage du reaper (un worker muet dont le bail expire à +30 s pour une échéance à +60 s serait `Timeout` si le reaper passe à +62 s, `LeaseExpired` s'il passe à +35 s) ou au regard du bail.
  - **Réponse (appliquée, à confirmer)** : au regard du bail. L'issue est `Timeout` quand le bail échu avait atteint l'échéance (le bail étant plafonné, c'est exactement le cas d'une tentative restée vivante jusqu'à son échéance), `LeaseExpired` sinon, quel que soit l'instant du passage : l'issue décrit la vraie cause et ne dépend pas de la cadence du reaper, ce qui suit l'esprit de Q1 (comportement déterministe) et le critère « bail expiré avant l'échéance ⇒ `LeaseExpired` ».

## Notes d'implémentation

- Domaine : `Job.Deadline` (échéance de la tentative `Running`, null sans timeout) ; `Lease`, `ExtendLease` plafonnent le bail par `CapAtDeadline` ; `ExpireLease` choisit `Timeout` quand `lease.ExpiresAt >= Deadline` (Q3). `ExecutionError.Timeout(timeout)` formate la durée en secondes, culture invariante. `AttemptOutcome.Timeout` est ajouté à l'énumération : le contrat OpenAPI (énumération `AttemptOutcome`) est régénéré. Pas de migration.
- Reaper : `ExpiredLease` porte l'issue (`Outcome`) ; `LeaseReaper` journalise un timeout par un message dédié (`Warning`). `WorkerGrpcService` remplit `LeasedJob.deadline` depuis `Job.Deadline`.
- SDK : le registre des baux garde, par bail, l'échéance sur l'horloge monotone (`received_at` + temps restant jusqu'à `deadline` lu sur l'horloge système à la réception, zéro si passé) et plafonne l'expiration locale à celle-ci ; à l'expiration, la raison d'arrêt est `Deadline` (« deadline reached ») si l'échéance est atteinte, `Expired` sinon. `JobContext::deadline()` rend un `Option<tokio::time::Instant>`.
- Tests : domaine (`JobTimeoutTests`), protocole et reaper contre PostgreSQL (`ExecutionTimeoutTests`), SDK avec le faux Control Plane, qui plafonne ses baux comme le vrai (`tests/timeout.rs`), bout en bout (`csv.transform` sur le CSV d'environ 570 Mo, `timeoutSeconds: 1`, `maxAttempts: 2` : deux tentatives `Timeout`, job `Failed`).
