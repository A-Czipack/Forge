# F005 — Persistance PostgreSQL et migrations

- **Statut** : Validée
- **Lot** : 1 — MVP
- **Dépend de** : F003, F004
- **ADR liées** : [0006](../adr/0006-postgresql-stockage-et-file.md)

## Objectif

Persister jobs, tentatives et workers selon [data-model.md](../architecture/data-model.md).

## Comportement attendu

- `ForgeDbContext` (EF Core + Npgsql), migrations versionnées dans `Forge.Infrastructure`.
- Tables `jobs`, `job_attempts`, `workers` (`artifacts` arrive en F008) et index du modèle de données.
- `IJobRepository` : ajout, lecture par id, recherche par clé d'idempotence, sauvegarde avec concurrence optimiste (`row_version`).
- Application des migrations au démarrage en développement uniquement ; commande dédiée pour les autres environnements.
- Chaîne de connexion par configuration (`ConnectionStrings__Forge`).

## Critères d'acceptation

- [ ] Tests d'intégration (Testcontainers PostgreSQL) : aller-retour complet d'un `Job` avec ses tentatives.
- [ ] Deux sauvegardes concurrentes du même job ⇒ la seconde échoue en conflit de concurrence.
- [ ] Les index partiels décrits dans le modèle existent après migration.

## Hors périmètre

Requête de prise de bail (F010).

## Questions / décisions

- *Ouverte (relevée par F001, 2026-12-09)* : la CI .NET tourne sur `ubuntu-latest` et `windows-latest`, mais les runners Windows de GitHub Actions n'exécutent pas de conteneurs Linux. Les tests Testcontainers PostgreSQL devront être limités à Linux en CI (catégorie de test ou condition sur l'OS), ou la matrice revue.
