# F011 — Heartbeat et remontée du résultat

- **Statut** : Terminée
- **Lot** : 1 — MVP
- **Dépend de** : F010
- **ADR liées** : [0005](../adr/0005-modele-pull-avec-bail.md), [0007](../adr/0007-semantique-at-least-once.md)

## Objectif

Permettre au worker de garder ses baux et de rendre compte de l'issue d'une tentative.

## Comportement attendu

- `Heartbeat(worker_id, leases[])` : prolonge chaque bail valide de `lease_duration`, met à jour `workers.last_heartbeat_at`, renvoie dans `lost` les `lease_id` inconnus ou expirés. `cancel_requested` est toujours vide au MVP (F019).
- `CompleteJob(lease_id, result)` : job → `Succeeded`, tentative → `Succeeded`, résultat ≤ 1 Mio.
- `FailJob(lease_id, kind, code, message)` : `RETRYABLE` ⇒ remise en file si tentatives restantes sinon `Failed` ; `FATAL` ⇒ `Failed`.
- Fencing et idempotence conformes à [worker-protocol.md](../architecture/worker-protocol.md#3-codes-derreur).

## Critères d'acceptation

- [x] Un bail prolongé par heartbeat reste valide au-delà de sa durée initiale. *`HeartbeatTests.A_lease_extended_by_heartbeats_stays_valid_beyond_its_initial_duration` (horloge manuelle) : deux heartbeats à +20 s et +40 s prolongent le bail jusqu'à +70 s (`extended_until`, `lease_expires_at` et `last_heartbeat_at` en base) ; à +45 s, `CompleteJob` réussit sous ce bail et échoue (`FAILED_PRECONDITION`) sous un bail du même worker absent des heartbeats.*
- [x] `CompleteJob` avec un `lease_id` obsolète ⇒ `FAILED_PRECONDITION`, job inchangé. *`CompleteJobTests.Completing_under_an_obsolete_lease_is_a_failed_precondition_and_leaves_the_job_unchanged` : bail de la 1ʳᵉ tentative après remise en file et nouveau bail ; `row_version`, statut, bail courant et tentatives inchangés. Aussi bail expiré et inconnu.*
- [x] `CompleteJob` rejoué deux fois avec le même `lease_id` ⇒ deux succès, une seule transition. *`CompleteJobTests.Completing_twice_with_the_same_lease_succeeds_twice_with_a_single_transition` : `row_version` incrémenté une seule fois, `finished_at` et résultat de la première fin conservés (le rejeu porte un autre résultat, 40 s plus tard). Même chose pour `FailJob` (`FailJobTests.Failing_twice_…`).*
- [x] `FailJob RETRYABLE` sur la dernière tentative ⇒ `Failed` avec l'erreur conservée. *`FailJobTests.A_retryable_failure_of_the_last_attempt_fails_the_job_and_keeps_the_error` : `max_attempts` 2, deux échecs réessayables ; job `Failed`, dernière erreur et erreur de chaque tentative conservées.*

## Hors périmètre

Progression (F021), annulation (F019), backoff (F017).

## Notes techniques

- Code : cas d'usage `Heartbeat`, `CompleteJob` et `FailJob` (`Forge.Application/Jobs`), servis par `WorkerGrpcService` (`Forge.Api/Workers`) ; `Worker.RecordHeartbeat` et `LeaseId.TryParse` dans le domaine. Les transitions (`Job.ExtendLease`, `Complete`, `Fail`, fencing et idempotence compris) existaient depuis F004. Pas de migration. Comportement détaillé : [worker-protocol.md §2.3 et §2.4](../architecture/worker-protocol.md#23-heartbeat-f011), [control-plane.md §3.2](../architecture/control-plane.md#32-service-grpc-workers).
- Le job d'un bail est retrouvé par sa tentative (`job_attempts.lease_id`, clé primaire), courante ou non, pour reconnaître un rejeu.
- Concurrence : un heartbeat et la fin d'un de ses jobs peuvent modifier le même job en même temps ; le conflit de `row_version` est repris depuis une nouvelle lecture (`OptimisticConcurrency`, 5 essais au plus, après `ChangeTracker.Clear()` : `IForgeDbContext` expose désormais `ChangeTracker`). Test : `HeartbeatTests.Heartbeats_concurrent_with_the_completion_of_their_jobs_all_succeed`.
- La taille du résultat se mesure en JSON UTF-8 compact (le JSON produit depuis le `Struct` gRPC est espacé). Le `Struct` reçu est converti par `JsonFormatter` de Protobuf : NaN et infinis deviennent des chaînes, une valeur sans type est refusée (`INVALID_ARGUMENT`).
- Les tests du protocole remplacent `IClock` par une horloge manuelle (`WorkerProtocolHarness`) pour faire expirer ou prolonger des baux sans attendre.
- Autres tests : liste `lost` (mal formé, inconnu, expiré, terminé, d'un autre worker, doublons, casse) ; heartbeat sans bail ; `NOT_FOUND` (inconnu, `Offline`) sans prolongation ; résultat absent, de 1 Mio exactement et au-delà ; remise en file immédiate puis nouveau bail (tentative 2) ; `FATAL` ; `CANCELLED` sans demande ; validation (`lease_id`, `kind` absent ou inconnu, `error_code` de 0 et 129 caractères) ; troncature du message sans couper une paire de substitution.

## Questions / décisions

- *`CompleteJob` avec un résultat de plus de 1 Mio (2026-12-10)* ?
  - **Réponse (décision utilisateur)** : c'est au worker de passer par un artefact, conformément à [ADR-0009](../adr/0009-donnees-volumineuses-par-reference.md) : le SDK (F012) dépose un résultat trop gros en artefact et envoie sa référence `artifact://…`. Le Control Plane refuse un résultat de plus de 1 Mio (JSON UTF-8) en `INVALID_ARGUMENT`, job inchangé.
- *`Heartbeat` d'un worker inconnu ou `Offline` (2026-12-10)* ?
  - **Réponse (décision utilisateur)** : `NOT_FOUND` dans les deux cas, comme `LeaseJobs` (F010) : aucun bail prolongé, `last_heartbeat_at` inchangé, le worker doit se réenregistrer.
- *`Heartbeat` : `lease_id` mal formé ou détenu par un autre worker, valeur de `extended_until` (2026-12-10)* ?
  - **Réponse (décision utilisateur)** : un `lease_id` mal formé, inconnu, expiré, d'une tentative terminée ou détenu par un autre worker va dans `lost` et n'est jamais prolongé (doublons fusionnés). `extended_until` = instant du heartbeat + `lease_duration`, absent si aucun bail n'est prolongé.
- *Validation de `CompleteJob` / `FailJob` (2026-12-10)* ?
  - **Réponse (décision utilisateur)** : `lease_id` mal formé, `kind` `FAILURE_KIND_UNSPECIFIED`, `error_code` vide ou de plus de 128 caractères ⇒ `INVALID_ARGUMENT` ; `result` absent ⇒ objet vide `{}` ; `error_message` tronqué à 4 096 caractères ; `FAILURE_KIND_CANCELLED` sans demande d'annulation (toujours le cas avant F019) ⇒ `FAILED_PRECONDITION`, job inchangé.
