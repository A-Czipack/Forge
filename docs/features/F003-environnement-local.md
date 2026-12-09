# F003 — Environnement local (docker-compose)

- **Statut** : Validée
- **Lot** : 0 — Fondations
- **Dépend de** : F001
- **ADR liées** : [0006](../adr/0006-postgresql-stockage-et-file.md)

## Objectif

Lancer en une commande les dépendances nécessaires au développement et aux tests.

## Comportement attendu

- `deploy/docker-compose.yml` avec PostgreSQL 17 (volume nommé, healthcheck).
- Variables par défaut dans `deploy/.env.example` ; `.env` ignoré par Git.
- Profil optionnel `apps` qui construit et démarre `Forge.Api` et `forge-worker-csv` (Dockerfiles multi-étapes).
- Section « Démarrage local » ajoutée au `README.md` racine.

## Critères d'acceptation

- [ ] `docker compose -f deploy/docker-compose.yml up -d` rend PostgreSQL disponible et sain en moins de 30 s.
- [ ] `docker compose --profile apps up` démarre le Control Plane (`/health` = 200) et un worker CSV.
- [ ] Aucun secret réel dans le dépôt.

## Hors périmètre

Collecteur OpenTelemetry et visualisation (F024), stockage S3 (F030).
