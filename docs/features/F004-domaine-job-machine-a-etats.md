# F004 — Modèle de domaine Job et machine à états

- **Statut** : Terminée
- **Lot** : 1 — MVP
- **Dépend de** : F001
- **ADR liées** : [0005](../adr/0005-modele-pull-avec-bail.md), [0007](../adr/0007-semantique-at-least-once.md)

## Objectif

Encoder dans `Forge.Domain`, sans dépendance technique, les règles du cycle de vie décrites dans [job-lifecycle.md](../architecture/job-lifecycle.md).

## Comportement attendu

- Agrégat `Job` : identité (UUIDv7), `JobType`, payload, statut, tentatives, bail courant, `cancel_requested`, résultat / dernière erreur, horodatages.
- Value objects : `JobId`, `JobType` (format `domaine.action[.vN]`, minuscules), `LeaseId`, `Attempt`.
- Méthodes de transition : `Lease(workerId, now, duration)`, `ExtendLease(leaseId, now, duration)`, `Complete(leaseId, result, now)`, `Fail(leaseId, kind, error, now)`, `ExpireLease(now)`, `RequestCancel(now)`.
- Chaque transition invalide renvoie une erreur de domaine typée (pas d'exception pour les cas métier attendus).
- Fencing : `Complete`/`Fail`/`ExtendLease` avec un `LeaseId` différent du bail courant ou expiré ⇒ `LeaseMismatch`.
- `IClock` injecté (port déclaré dans `Forge.Application`) : les méthodes du domaine reçoivent `now`, fourni par l'appelant.
- Avec `cancel_requested` posé : `Complete` ⇒ `Succeeded`, `Fail(Fatal)` ⇒ `Failed`, `Fail(Retryable)` ⇒ `Cancelled` (pas de retry). `Fail(Cancelled)` sans demande d'annulation ⇒ `CancellationNotRequested`, job inchangé.

Au MVP, `Fail` avec `Retryable` remet le job en `Queued` immédiatement si des tentatives restent (le backoff arrive en F017).

## Critères d'acceptation

- [x] Tests unitaires couvrant **chaque** transition valide du diagramme et au moins un cas invalide par état.
- [x] Un `Complete` après `ExpireLease` est rejeté.
- [x] `Complete` rejoué avec le même `LeaseId` sur un job déjà `Succeeded` par ce bail est accepté sans effet (idempotence).
- [x] Un état terminal n'accepte plus aucune transition.
- [x] `Forge.Domain` n'a aucune référence de package.

## Hors périmètre

Persistance (F005), backoff (F017), timeout (F020).

## Notes techniques

- Code : `control-plane/src/Forge.Domain/` (`Jobs/Job.cs` pour l'agrégat) ; tests : `control-plane/tests/Forge.Domain.Tests/Jobs/`.
- Résultat d'une transition : `TransitionResult` — appliquée, rejouée sans effet (`IsReplay`) ou rejetée avec une `DomainError` (`InvalidTransition`, `LeaseMismatch`, `LeaseNotExpired`, `CancellationNotRequested`). Les arguments invalides (non-UTC, durée ≤ 0, JSON qui n'est pas un objet…) sont des erreurs de programmation : `ArgumentException`.
- Les tentatives (`Attempt` : numéro, `LeaseId`, worker, issue, erreur, horodatages) sont portées par l'agrégat ; l'idempotence de `Complete` et `Fail` s'appuie sur l'issue enregistrée pour le `LeaseId`, ce qui couvre aussi les rejeux après remise en file.
- Toute opération worker (`ExtendLease`, `Complete`, `Fail`) sur un job qui n'est pas `Running` sous ce bail renvoie `LeaseMismatch` (→ `FAILED_PRECONDITION` en F011) ; les autres opérations hors statut renvoient `InvalidTransition`.

## Questions / décisions

- *Durée de prolongation du bail (2026-12-10)* : la spec donnait `ExtendLease(leaseId, now)` sans durée, et le modèle de données ne stocke pas la durée du bail.
  - **Réponse (décision utilisateur)** : la durée est un paramètre, `ExtendLease(leaseId, now, duration)`, comme pour `Lease`. Elle reste une configuration du Control Plane ; aucun changement du modèle de données. Une prolongation ne raccourcit jamais un bail.
- *Issue remontée par le worker quand `cancel_requested` est posé (2026-12-10)*.
  - **Réponse (décision utilisateur)** : `Complete` ⇒ `Succeeded` ; `Fail(Fatal)` ⇒ `Failed` ; `Fail(Retryable)` ⇒ `Cancelled` sans retry (comme l'expiration du bail après demande d'annulation) ; `Fail(Cancelled)` sans demande ⇒ refusé. Reporté dans [job-lifecycle.md](../architecture/job-lifecycle.md#5-annulation).
- *Choix d'implémentation (2026-12-10, sans impact fonctionnel)* :
  - `JobType` : deux segments `[a-z][a-z0-9_]*` séparés par un point, suffixe facultatif `.vN` (N ≥ 1), 64 caractères au plus.
  - Payload et résultat : objets JSON (`System.Text.Json.JsonElement`, bibliothèque de base) ; les plafonds de taille (1 Mio) sont vérifiés à la soumission (F006) et à la remontée du résultat (F011).
  - `IClock` est déclaré dans `Forge.Application`, avec les autres ports ([control-plane.md](../architecture/control-plane.md)) ; décision utilisateur du 2026-12-10. `Forge.Domain` n'en dépend pas : ses méthodes reçoivent `now`, lu par les cas d'usage sur `IClock`. L'implémentation système arrive avec le premier cas d'usage qui l'injecte.
  - `LeaseId` est un UUIDv7 généré par le domaine dans `Lease(…)`.
