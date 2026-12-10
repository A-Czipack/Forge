# Architecture Decision Records

Chaque décision structurante de Forge est consignée ici, au format décrit dans [template.md](template.md).

## Règles

- Un fichier par décision : `NNNN-titre-en-kebab-case.md`, numérotation continue.
- Statuts : `Proposé` → `Accepté` | `Rejeté` ; plus tard éventuellement `Déprécié` ou `Remplacé par ADR-XXXX`.
- Un ADR `Accepté` n'est plus modifié sur le fond : une nouvelle décision crée un nouvel ADR qui le remplace.
- Les ADR `Proposé` doivent être validés par l'utilisateur avant l'implémentation des features qui en dépendent.

## Index

| # | Titre | Statut |
|---|---|---|
| [0001](0001-enregistrer-les-decisions.md) | Enregistrer les décisions d'architecture | Accepté |
| [0002](0002-monorepo-contrats-partages.md) | Monorepo avec contrats partagés | Accepté |
| [0003](0003-control-plane-dotnet-execution-plane-rust.md) | Control Plane en .NET, Execution Plane en Rust | Accepté |
| [0004](0004-grpc-protobuf-workers.md) | gRPC et Protobuf entre workers et Control Plane | Accepté |
| [0005](0005-modele-pull-avec-bail.md) | Attribution des jobs en pull avec bail et heartbeat | Accepté |
| [0006](0006-postgresql-stockage-et-file.md) | PostgreSQL comme stockage et file d'attente | Accepté |
| [0007](0007-semantique-at-least-once.md) | Livraison at-least-once et handlers idempotents | Accepté |
| [0008](0008-api-rest-soumission.md) | API publique REST/JSON pour la soumission | Accepté |
| [0009](0009-donnees-volumineuses-par-reference.md) | Données volumineuses passées par référence (artefacts) | Accepté |
| [0010](0010-observabilite-opentelemetry.md) | Observabilité avec OpenTelemetry | Accepté |
| [0011](0011-workers-specialises-par-capacites.md) | Workers spécialisés par déclaration de capacités | Accepté |
| [0012](0012-authentification-clients-oidc.md) | Authentification des applications clientes par OAuth2/OIDC | Accepté |
| [0013](0013-tls-sur-tous-les-endpoints-control-plane.md) | TLS sur tous les endpoints du Control Plane | Accepté |
| [0014](0014-ef-core-mappe-le-domaine-sans-repository.md) | EF Core mappe le domaine directement, sans repository | Accepté |
