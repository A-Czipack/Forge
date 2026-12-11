# Backlog des features

> **Statut du backlog : lots 0 et 1 validés par l'utilisateur le 2026-12-09 ; lot 2 validé le 2026-12-11.** Les lots suivants restent à valider au moment de leur planification (voir `AGENTS.md` §3).

## Règles

- Une fiche par feature : `FXXX-titre-court.md`, à partir de [template.md](template.md).
- Statuts : `Proposée` → `Validée` → `En cours` → `Terminée` (ou `Abandonnée`).
- **Une seule feature `En cours` à la fois**, dans l'ordre ci-dessous sauf décision explicite.
- Les fiches des lots 3 et suivants sont rédigées au moment où leur lot est planifié ; seule une ligne de description existe d'ici là.

## Périmètre du MVP

Décision utilisateur : **le MVP ne livre que le worker CSV** (`csv.transform`). Les workers SQL et HTTP viennent après le MVP. Le MVP s'arrête quand le test bout en bout F015 passe : soumission REST → exécution par le worker CSV → résultat consultable et fichier téléchargeable.

## Lot 0 — Fondations

| ID | Feature | Statut | Dépend de |
|---|---|---|---|
| [F001](F001-squelette-monorepo-ci.md) | Squelette du monorepo et CI | Terminée | — |
| [F002](F002-contrats-protobuf-v1.md) | Contrats Protobuf v1 et génération de code | Terminée | F001 |
| [F003](F003-environnement-local.md) | Environnement local (docker-compose) | Terminée | F001 |

## Lot 1 — MVP : un job CSV de bout en bout

| ID | Feature | Statut | Dépend de |
|---|---|---|---|
| [F004](F004-domaine-job-machine-a-etats.md) | Modèle de domaine Job et machine à états | Terminée | F001 |
| [F005](F005-persistance-postgresql.md) | Persistance PostgreSQL et migrations | Terminée | F003, F004 |
| [F006](F006-api-soumission-job.md) | API de soumission de job | Terminée | F005 |
| [F007](F007-api-consultation-jobs.md) | API de consultation des jobs | Terminée | F005 |
| [F008](F008-stockage-artefacts.md) | Stockage et API d'artefacts | Terminée | F005 |
| [F009](F009-enregistrement-workers.md) | Enregistrement des workers (gRPC) | Terminée | F002, F005 |
| [F010](F010-attribution-par-bail.md) | Attribution des jobs par bail | Terminée | F009 |
| [F011](F011-heartbeat-et-resultat.md) | Heartbeat et remontée du résultat | Terminée | F010 |
| [F012](F012-sdk-worker-rust.md) | SDK worker Rust | Terminée | F002, F011 |
| [F013](F013-worker-csv-transform.md) | Worker CSV : `csv.transform` | Terminée | F008, F012 |
| [F014](F014-catalogue-job-types.md) | Catalogue des types de job | Terminée | F006 |
| [F015](F015-test-bout-en-bout-mvp.md) | Test bout en bout du MVP | Terminée | F013, F014 |

## Lot 2 — Fiabilité

Lot validé par l'utilisateur le 2026-12-11 : toutes les propositions des *Questions / décisions* des fiches sont retenues.

| ID | Feature | Statut | Dépend de |
|---|---|---|---|
| [F016](F016-reaper-expiration-baux.md) | Reaper : expiration des baux et reprise des jobs | Terminée | F011 |
| [F017](F017-retry-backoff-exponentiel.md) | Politique de retry avec backoff exponentiel | Terminée | F016 |
| [F018](F018-dead-letter-relance-manuelle.md) | Dead letter et relance manuelle d'un job `Failed` | Terminée | F006, F007, F017 |
| [F019](F019-annulation-job.md) | Annulation de job (file et en cours) | Terminée | F012, F016 |
| [F020](F020-timeout-execution.md) | Timeout d'exécution par type et par job | Terminée | F016, F017 |
| [F021](F021-progression-job.md) | Progression d'un job (pourcentage, message) | Terminée | F011, F012 |
| [F022](F022-arret-gracieux-drain-workers.md) | Arrêt gracieux et drain des workers | Terminée | F012, F016, F017 |

## Lot 3 — Sécurité et exploitation

Décision utilisateur du 2026-12-09 (Q3) : la notification par webhook est nécessaire, F027 est la première feature du lot.

| ID | Feature | Statut |
|---|---|---|
| F027 | Notification de fin de job par webhook | Proposée |
| F023 | Authentification des applications clientes (OAuth2/OIDC, [ADR-0012](../adr/0012-authentification-clients-oidc.md)) | Proposée |
| F024 | Observabilité OpenTelemetry bout en bout | Proposée |
| F025 | Métriques de file et de workers, health checks | Proposée |
| F026 | Authentification des workers (jeton ou mTLS) | Proposée |
| F028 | Priorités et jobs différés (`runAt`) | Proposée |
| F029 | Rétention et purge des jobs (30 j) et artefacts (7 j), y compris les fichiers temporaires d'artefacts laissés par un plantage du Control Plane | Proposée |
| F030 | Stockage d'artefacts S3 compatible | Proposée |

Question ouverte pour F026 (2026-12-11, issue de [F015](F015-test-bout-en-bout-mvp.md#questions--décisions)) : en production, un worker n'approuve qu'un seul certificat, celui de `FORGE_CONTROL_PLANE_CA_CERT`. Le SDK approuve aujourd'hui les racines du système en plus de ce certificat, comme le prévoit l'[ADR-0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md) ; seule l'image sans `ca-certificates` du worker CSV garantit la règle. Imposer le certificat unique dans le SDK (variable obligatoire ou non) demande un ADR qui remplace l'ADR-0013.

## Lot 4 — Post-MVP : nouveaux workers

| ID | Feature | Statut |
|---|---|---|
| F031 | Worker SQL (`sql.query`, export vers artefact) | Proposée |
| F032 | Worker HTTP (`http.request`, avec clé d'idempotence) | Proposée |

## Idées non planifiées

- Console web d'administration (jobs, workers, relance).
- Workflows (enchaînement de jobs, DAG).
- Quotas et équité par application cliente.
- SDK clients (.NET, TypeScript) pour l'API de soumission.
