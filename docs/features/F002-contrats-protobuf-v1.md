# F002 — Contrats Protobuf v1 et génération de code

- **Statut** : Validée
- **Lot** : 0 — Fondations
- **Dépend de** : F001
- **ADR liées** : [0004](../adr/0004-grpc-protobuf-workers.md), [0002](../adr/0002-monorepo-contrats-partages.md)

## Objectif

Poser le contrat `WorkerService` comme source de vérité unique, et générer automatiquement serveur (.NET) et client (Rust).

## Comportement attendu

- `contracts/proto/forge/v1/worker.proto` conforme à [worker-protocol.md](../architecture/worker-protocol.md).
- `contracts/buf.yaml` : `buf lint` (règles par défaut) et `buf breaking` contre la branche principale.
- .NET : `Forge.Api` référence le `.proto` via `Grpc.Tools` (`GrpcServices="Server"`) ; implémentation vide renvoyant `UNIMPLEMENTED`.
- Rust : crate `forge-proto` générée par `tonic-build` dans `build.rs` ; aucun fichier généré commité.
- CI : job `contracts` (lint + breaking), et build des deux planes si `contracts/` change.

## Critères d'acceptation

- [ ] `buf lint` passe.
- [ ] Supprimer un champ dans une branche de test fait échouer `buf breaking`.
- [ ] Un test Rust appelle `RegisterWorker` sur un `Forge.Api` démarré et reçoit `UNIMPLEMENTED` (preuve d'interopérabilité).

## Hors périmètre

Implémentation des RPC (F009–F011).
