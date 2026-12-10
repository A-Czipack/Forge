# F005 — Persistance PostgreSQL et migrations

- **Statut** : Terminée
- **Lot** : 1 — MVP
- **Dépend de** : F003, F004
- **ADR liées** : [0006](../adr/0006-postgresql-stockage-et-file.md), [0014](../adr/0014-ef-core-mappe-le-domaine-sans-repository.md)

## Objectif

Persister jobs, tentatives et workers selon [data-model.md](../architecture/data-model.md).

## Comportement attendu

- `ForgeDbContext` (EF Core + Npgsql), migrations versionnées dans `Forge.Infrastructure`.
- Tables `jobs`, `job_attempts`, `workers` (`artifacts` arrive en F008) et index du modèle de données.
- ~~`IJobRepository`~~ → `IForgeDbContext` (voir décision du 2026-12-10, [ADR-0014](../adr/0014-ef-core-mappe-le-domaine-sans-repository.md)) : ajout, lecture par id, recherche par clé d'idempotence, sauvegarde avec concurrence optimiste (`row_version`).
- Application des migrations au démarrage en développement uniquement ; commande dédiée pour les autres environnements.
- Chaîne de connexion par configuration (`ConnectionStrings__Forge`).

## Critères d'acceptation

- [x] Tests d'intégration (Testcontainers PostgreSQL) : aller-retour complet d'un `Job` avec ses tentatives. *`JobPersistenceTests` : soumission, bail, prolongation, échec `Retryable`, second bail par un autre worker, succès ; relu après chaque sauvegarde et comparé champ par champ. Également : job `Running` avec bail et demande d'annulation, recherche par clé d'idempotence.*
- [x] Deux sauvegardes concurrentes du même job ⇒ la seconde échoue en conflit de concurrence. *`The_second_of_two_concurrent_saves_of_a_job_fails_with_a_concurrency_conflict` : `DbUpdateConcurrencyException`, l'état en base reste celui de la première.*
- [x] Les index partiels décrits dans le modèle existent après migration. *`SchemaTests` compare la définition PostgreSQL (`pg_indexes`) des cinq index de `jobs` ; un autre test vérifie que le modèle EF n'a pas de changement sans migration.*

## Hors périmètre

Requête de prise de bail (F010).

## Notes techniques

- Code : `control-plane/src/Forge.Infrastructure/Persistence/` (`ForgeDbContext`, convertisseurs, `PersistenceExtensions`, `Migrations/`) ; `IForgeDbContext` dans `Forge.Application` ; tests : `control-plane/tests/Forge.Infrastructure.Tests/Persistence/` (un conteneur `postgres:17` par assembly de tests, `PostgresDatabase`).
- `ForgeDbContext` mappe `Job` et `Attempt` en fluent API : convertisseurs pour `JobId`, `LeaseId`, `JobType` et les énumérations (texte), `JsonElement` natif en `jsonb`, `ExecutionError` en type complexe optionnel, bail courant sur deux champs privés, colonnes non portées par le domaine en propriétés fantômes, `workers` en entité sans classe. Les jobs sont toujours chargés avec leurs tentatives (`AutoInclude`).
- Adaptations du domaine pour EF (ADR-0014) : `Attempt` devient une entité modifiée sur place ; `AttemptCount` est stocké ; les tentatives sont ordonnées par numéro par l'agrégat ; le bail courant est dérivé de champs privés et de la tentative courante.
- `row_version` est posé à 1 puis incrémenté par `ForgeDbContext.SaveChanges` pour chaque job modifié (ou dont une tentative l'est).
- Un second job avec la même `(client_id, idempotency_key)` est refusé par l'index unique (`DbUpdateException`) ; sa traduction en réponse HTTP relève de F006.
- Outil `dotnet-ef` déclaré dans `dotnet-tools.json` (racine) ; la fabrique de conception (`ForgeDesignTimeDbContextFactory`) permet de générer les migrations sans démarrer l'API ni la base. Commande : [AGENTS.md](../../AGENTS.md) §5.
- `Forge.Api` exige `ConnectionStrings__Forge` au démarrage ; `appsettings.Development.json` pointe sur le PostgreSQL de docker-compose. Les tests de `Forge.Api.Tests` tournent dans l'environnement `Testing` (`ForgeApiFactory`), sans base.
- Le workflow CI `interop` démarre maintenant un service PostgreSQL : `Forge.Api` y tourne en `Development` et applique ses migrations.
- Vérifié le 2026-12-10 : `docker compose --profile apps up` exécute `forge-migrate` (migration appliquée, code 0, relance sans effet) puis `forge-api` est sain ; `dotnet run` en `Development` crée et migre une base vide.

## Questions / décisions

- *CI et tests Testcontainers sous Windows (relevée par F001, 2026-12-09)* : les runners Windows de GitHub Actions n'exécutent pas de conteneurs Linux.
  - **Réponse (décision utilisateur, 2026-12-10)** : `windows-latest` est retiré de toutes les CI (workflows `control-plane` et `execution-plane`) ; elles tournent sur `ubuntu-latest` uniquement. Le poste de développement Windows (Docker Desktop) exécute tous les tests.
- *Colonnes du modèle de données absentes de l'agrégat `Job` (2026-12-10)* : `client_id`, `idempotency_key`, `available_at`, `priority`, `timeout`, `labels`, `trace_context`.
  - **Réponse (décision utilisateur)** : la migration crée toute la table `jobs` du modèle. Le domaine ne gagne que ce dont F005 a besoin : `ClientId`, `IdempotencyKey` (recherche par clé d'idempotence) et `AvailableAt` (instant de soumission, puis de remise en file). `priority` (0), `timeout`, `labels` et `trace_context` restent en base à leur valeur par défaut ; F006, F024 et F028 les ajouteront au domaine.
- *Commande d'application des migrations hors développement (2026-12-10)*.
  - **Réponse (décision utilisateur)** : `Forge.Api` lancé avec l'argument `migrate` applique les migrations puis s'arrête (utilisable dans l'image Docker, sans SDK). docker-compose l'exécute dans un service ponctuel `forge-migrate` avant `forge-api`.
- *Mapping du domaine et repository (2026-12-10, après une première implémentation avec classes de persistance, mapper et `IJobRepository`)*.
  - **Réponse (décision utilisateur)** : EF Core travaille directement avec le domaine, sans classes de persistance ; pas de repository, EF Core en est déjà un. Les cas d'usage accèdent au `DbContext` par une interface `IForgeDbContext` déclarée dans `Forge.Application`, qui référence le package `Microsoft.EntityFrameworkCore` (sans le fournisseur). Consigné dans [ADR-0014](../adr/0014-ef-core-mappe-le-domaine-sans-repository.md).
