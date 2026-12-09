# ADR-0004 — gRPC et Protobuf entre workers et Control Plane

- **Statut** : Accepté
- **Date** : 2026-12-09

## Contexte

Les workers Rust dialoguent fréquemment avec le Control Plane .NET (bail, heartbeat, résultat). Il faut un contrat fortement typé, généré dans les deux langages, efficace et évolutif.

## Options envisagées

1. **REST/JSON + OpenAPI** — ➕ universel, facile à déboguer. ➖ génération de client Rust moins mature, pas de long polling idiomatique, typage plus lâche.
2. **gRPC + Protobuf** — ➕ génération de premier plan des deux côtés (`Grpc.AspNetCore`, `tonic`), HTTP/2 multiplexé, deadlines et codes d'erreur standard, règles d'évolution claires. ➖ moins lisible à la main, nécessite HTTP/2 de bout en bout (proxys).
3. **Broker de messages (RabbitMQ, NATS…)** — ➕ découplage. ➖ composant d'infrastructure supplémentaire et double source de vérité avec la base ; voir [ADR-0006](0006-postgresql-stockage-et-file.md).

## Décision

Option 2, en **appels unaires** (pas de stream bidirectionnel au MVP), contrat dans `contracts/proto/forge/v1/`. L'API publique pour les applications clientes reste en REST ([ADR-0008](0008-api-rest-soumission.md)).

## Conséquences

- `buf lint` et `buf breaking` en CI pour garantir la compatibilité.
- Le long polling de `LeaseJobs` utilise les deadlines gRPC.
- Révision : si la latence d'annulation via heartbeat devient insuffisante, introduire un stream serveur → worker pour les notifications (ajout compatible).
