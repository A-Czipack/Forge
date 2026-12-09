# ADR-0002 — Monorepo avec contrats partagés

- **Statut** : Accepté
- **Date** : 2026-12-09

## Contexte

Le Control Plane (.NET) et les workers (Rust) partagent un protocole. Une évolution du protocole touche souvent les deux côtés en même temps. L'équipe est réduite et assistée par des agents qui doivent voir l'ensemble du système.

## Options envisagées

1. **Un dépôt par plane + dépôt de contrats** — ➕ cycles de release indépendants. ➖ changements coordonnés sur 3 dépôts, versions de contrats à publier, contexte fragmenté pour les agents.
2. **Monorepo `control-plane/`, `execution-plane/`, `contracts/`** — ➕ un changement de protocole = un seul commit cohérent, CI unique qui vérifie la compatibilité, documentation centralisée. ➖ CI à découper par chemins pour rester rapide.

## Décision

Option 2. `contracts/` est la source de vérité ; le code client/serveur est **généré** au build des deux côtés (Grpc.Tools pour .NET, `tonic-build` pour Rust), jamais commité.

## Conséquences

- La CI déclenche les jobs .NET ou Rust selon les chemins modifiés, et les deux si `contracts/` change.
- Le Control Plane et les workers restent déployables indépendamment ; la compatibilité est garantie par les règles de versionnement Protobuf (voir [worker-protocol.md](../architecture/worker-protocol.md#4-compatibilité)).
- Révision si des équipes distinctes prennent en charge des workers avec des cycles de vie séparés : les workers tiers pourraient alors vivre hors du dépôt en consommant le SDK et les contrats publiés.
