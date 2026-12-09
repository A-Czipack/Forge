# ADR-0003 — Control Plane en .NET, Execution Plane en Rust

- **Statut** : Accepté (choix imposé par le cadrage)
- **Date** : 2026-12-09

## Contexte

Le système se compose d'un moteur central orienté API, persistance et règles métier, et de workers orientés exécution intensive (I/O, transformation de données), potentiellement nombreux et déployés au plus près des ressources.

## Décision

- **Control Plane : .NET 10 (LTS)**, ASP.NET Core. Écosystème mature pour API REST/gRPC, accès PostgreSQL, hébergement, observabilité ; productivité sur la logique métier.
- **Execution Plane : Rust (stable, édition 2024)**, runtime `tokio`. Empreinte mémoire faible et prévisible, binaires autonomes faciles à déployer, performance sur le traitement en flux, sûreté mémoire et concurrence sans data race.

## Conséquences

- Deux chaînes d'outils, deux CI, deux jeux de conventions (voir `AGENTS.md`).
- Le seul couplage entre les deux est le contrat Protobuf ([ADR-0004](0004-grpc-protobuf-workers.md)) et l'API d'artefacts : aucune bibliothèque partagée.
- La logique d'ordonnancement reste entièrement côté .NET ; les workers restent « simples » (prendre, exécuter, rendre compte).
