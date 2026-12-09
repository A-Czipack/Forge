# F011 — Heartbeat et remontée du résultat

- **Statut** : Validée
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

- [ ] Un bail prolongé par heartbeat reste valide au-delà de sa durée initiale.
- [ ] `CompleteJob` avec un `lease_id` obsolète ⇒ `FAILED_PRECONDITION`, job inchangé.
- [ ] `CompleteJob` rejoué deux fois avec le même `lease_id` ⇒ deux succès, une seule transition.
- [ ] `FailJob RETRYABLE` sur la dernière tentative ⇒ `Failed` avec l'erreur conservée.

## Hors périmètre

Progression (F021), annulation (F019), backoff (F017).
