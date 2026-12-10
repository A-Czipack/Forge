# ADR-0014 — EF Core mappe le domaine directement, sans repository

- **Statut** : Accepté (décision utilisateur)
- **Date** : 2026-12-10

## Contexte

F005 persiste l'agrégat `Job` et ses tentatives dans PostgreSQL avec EF Core ([ADR-0006](0006-postgresql-stockage-et-file.md)). La première implémentation de F005 suivait le découpage de [control-plane.md](../architecture/control-plane.md) : des classes de persistance propres à `Forge.Infrastructure` (`JobRecord`, `JobAttemptRecord`), un mapper vers le domaine, et un port `IJobRepository` déclaré dans `Forge.Application`. EF Core fournit pourtant déjà le suivi des modifications, l'unité de travail (`SaveChanges`) et l'accès aux agrégats (`DbSet<T>`), et sait mapper des types sans setters publics (champs privés, liaison par constructeur, convertisseurs, types complexes). La couche supplémentaire double chaque champ, chaque mapping et chaque test. Les cas d'usage de `Forge.Application` (F006 et suivantes) ne peuvent pas référencer `Forge.Infrastructure`.

## Options envisagées

1. **Classes de persistance + mapper + `IJobRepository`** — ➕ domaine totalement ignorant de la persistance, schéma libre de toute contrainte du domaine. ➖ code de mapping et de suivi des versions à maintenir à la main, un repository qui ré-expose ce qu'EF fait déjà.
2. **EF Core mappe le domaine, accès par une interface `IForgeDbContext` dans `Forge.Application`** — ➕ une seule représentation de l'agrégat, pas de mapper ni de repository, requêtes LINQ directes dans les cas d'usage. ➖ `Forge.Application` dépend du package `Microsoft.EntityFrameworkCore` ; le domaine doit rester compatible avec EF (voir conséquences).
3. **EF Core mappe le domaine, cas d'usage dans `Forge.Api`** — ➕ aucune abstraction. ➖ la couche application disparaît, les cas d'usage se mêlent aux endpoints REST et gRPC.

## Décision

Option 2. `ForgeDbContext` (`Forge.Infrastructure`) mappe `Job` et `Attempt` en fluent API et implémente `IForgeDbContext` (`DbSet<Job> Jobs`, `SaveChangesAsync`), déclaré dans `Forge.Application`. Il n'y a pas de repository : EF Core en tient lieu.

## Conséquences

- `Forge.Domain` ne référence toujours aucun package ni EF : tout le mapping vit dans `ForgeDbContext`. `Forge.Application` référence uniquement `Microsoft.EntityFrameworkCore` (pas le fournisseur Npgsql), vérifié par un test d'architecture.
- Contraintes acceptées dans le domaine pour qu'EF le matérialise et suive ses changements :
  - `Attempt` est une entité (classe identifiée par son `LeaseId`) modifiée sur place, et non un record remplacé par `with` ;
  - les tentatives chargées arrivent sans ordre garanti : l'agrégat les ordonne par numéro ;
  - `AttemptCount` est stocké (colonne `attempt_count`) ;
  - le bail courant est porté par deux champs privés (`current_lease_id`, `lease_expires_at`) ; son worker est celui de la tentative courante ;
  - EF reconstruit l'agrégat sans repasser par ses règles (pas de contrôle de cohérence à la lecture) : seules les transitions du domaine et les contraintes SQL garantissent l'état.
- Les colonnes du modèle de données pas encore portées par le domaine sont des propriétés fantômes (shadow) d'EF ; la table `workers` est une entité sans classe (property bag) jusqu'à F009. `row_version` est une propriété fantôme, jeton de concurrence optimiste, posée et incrémentée par `ForgeDbContext.SaveChanges` ; un conflit lève `DbUpdateConcurrencyException`, que les cas d'usage traitent directement.
- Les jobs sont toujours chargés avec leurs tentatives (`AutoInclude`) ; une requête de liste qui n'en a pas besoin projette ou utilise `IgnoreAutoIncludes()`.
- La requête de prise de bail reste en SQL explicite derrière `IJobQueue` ([ADR-0006](0006-postgresql-stockage-et-file.md)) : ce port n'est pas concerné.
- Révision : si le mapping imposait au domaine des contorsions qui nuisent à ses règles, ou si un second moyen de stockage des jobs devenait nécessaire, réintroduire une couche de persistance par un nouvel ADR.
