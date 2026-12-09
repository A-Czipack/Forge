# F004 — Modèle de domaine Job et machine à états

- **Statut** : Validée
- **Lot** : 1 — MVP
- **Dépend de** : F001
- **ADR liées** : [0005](../adr/0005-modele-pull-avec-bail.md), [0007](../adr/0007-semantique-at-least-once.md)

## Objectif

Encoder dans `Forge.Domain`, sans dépendance technique, les règles du cycle de vie décrites dans [job-lifecycle.md](../architecture/job-lifecycle.md).

## Comportement attendu

- Agrégat `Job` : identité (UUIDv7), `JobType`, payload, statut, tentatives, bail courant, `cancel_requested`, résultat / dernière erreur, horodatages.
- Value objects : `JobId`, `JobType` (format `domaine.action[.vN]`, minuscules), `LeaseId`, `Attempt`.
- Méthodes de transition : `Lease(workerId, now, duration)`, `ExtendLease(leaseId, now)`, `Complete(leaseId, result, now)`, `Fail(leaseId, kind, error, now)`, `ExpireLease(now)`, `RequestCancel(now)`.
- Chaque transition invalide renvoie une erreur de domaine typée (pas d'exception pour les cas métier attendus).
- Fencing : `Complete`/`Fail`/`ExtendLease` avec un `LeaseId` différent du bail courant ou expiré ⇒ `LeaseMismatch`.
- `IClock` injecté.

Au MVP, `Fail` avec `Retryable` remet le job en `Queued` immédiatement si des tentatives restent (le backoff arrive en F017).

## Critères d'acceptation

- [ ] Tests unitaires couvrant **chaque** transition valide du diagramme et au moins un cas invalide par état.
- [ ] Un `Complete` après `ExpireLease` est rejeté.
- [ ] `Complete` rejoué avec le même `LeaseId` sur un job déjà `Succeeded` par ce bail est accepté sans effet (idempotence).
- [ ] Un état terminal n'accepte plus aucune transition.
- [ ] `Forge.Domain` n'a aucune référence de package.

## Hors périmètre

Persistance (F005), backoff (F017), timeout (F020).
