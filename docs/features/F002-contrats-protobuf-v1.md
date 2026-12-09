# F002 — Contrats Protobuf v1 et génération de code

- **Statut** : Terminée (réserve : workflows CI au premier push)
- **Lot** : 0 — Fondations
- **Dépend de** : F001
- **ADR liées** : [0004](../adr/0004-grpc-protobuf-workers.md), [0002](../adr/0002-monorepo-contrats-partages.md), [0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md)

## Objectif

Poser le contrat `WorkerService` comme source de vérité unique, et générer automatiquement serveur (.NET) et client (Rust).

## Comportement attendu

- `contracts/proto/forge/v1/worker.proto` conforme à [worker-protocol.md](../architecture/worker-protocol.md).
- `contracts/buf.yaml` : `buf lint` (règles par défaut) et `buf breaking` contre la branche principale.
- .NET : `Forge.Api` référence le `.proto` via `Grpc.Tools` (`GrpcServices="Server"`) ; implémentation vide renvoyant `UNIMPLEMENTED`.
- Rust : crate `forge-proto` générée par `tonic-build` dans `build.rs` ; aucun fichier généré commité.
- CI : job `contracts` (lint + breaking), et build des deux planes si `contracts/` change.

## Critères d'acceptation

- [x] `buf lint` passe. *buf 1.76.0 ; vérifié en local le 2026-12-09, exécuté par le workflow `contracts`.*
- [x] Supprimer un champ dans une branche de test fait échouer `buf breaking`. *Vérifié en local sur une copie du contrat privée du champ `RegisterWorkerRequest.version` : « Previously present field "4" with name "version" … was deleted », code de sortie 100. En CI, `buf breaking` compare au commit de base de la PR.*
- [x] Un test Rust appelle `RegisterWorker` sur un `Forge.Api` démarré et reçoit `UNIMPLEMENTED` (preuve d'interopérabilité). *`forge-proto/tests/interop.rs`, en TLS avec le certificat de développement ; vérifié en local sous Windows, exécuté par le workflow `interop`.*

## Hors périmètre

Implémentation des RPC (F009–F011).

## Notes techniques

- Rust : `protox` compile les `.proto` en Rust pur, sans installation de `protoc` ; `tonic-prost-build` génère **uniquement le client** (`build_server(false)`). `tonic` est utilisé sans son serveur (features `codegen` + `channel`) ; TLS via `rustls` (`tls-ring`) dans les tests.
- .NET : `Grpc.Tools` génère le serveur dans l'espace de noms `Forge.Contracts.V1` (`option csharp_namespace`). `WorkerGrpcService` hérite de la classe de base générée sans rien redéfinir : chaque RPC répond `UNIMPLEMENTED`. Un test d'intégration en mémoire (`WorkerGrpcServiceTests`) le vérifie côté .NET.
- `Forge.Api` n'écoute plus qu'en HTTPS sur `https://localhost:7080` (REST, `/health` et gRPC sur le même port), conformément à l'[ADR-0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md).
- En CI, le contrôle `buf breaking` est sauté quand le commit de base ne contient pas encore `contracts/` (première PR).
- buf en local : image Docker `bufbuild/buf:1.76.0` ; commandes dans [contracts/README.md](../../contracts/README.md).

## Questions / décisions

- 2026-12-09 — F001 passée à `Terminée` avec réserve avant de démarrer F002 (décision utilisateur, voir la fiche F001).
- 2026-12-09 — Exposition du gRPC : **TLS partout**, un seul port HTTPS pour REST et gRPC (décision utilisateur) → [ADR-0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md).
- 2026-12-09 — Test d'interopérabilité : test Rust `#[ignore]` qui lit `FORGE_CONTROL_PLANE_URL` (et `FORGE_CONTROL_PLANE_CA_CERT`) ; un workflow CI dédié démarre `Forge.Api` puis le lance. `cargo test` ordinaire ne dépend pas du SDK .NET (décision utilisateur).
- 2026-12-09 — buf en local via l'image Docker officielle ; en CI via `bufbuild/buf-action` à la même version (décision utilisateur).
- 2026-12-09 — F002 passée à `Terminée` avec la même réserve que F001 : les workflows `contracts` et `interop` n'ont pas encore tourné sur GitHub (suivi dans l'[index du backlog](README.md#vérifications-en-attente)).
- *Ouverte, pour F003* : production et montage du certificat TLS dans docker-compose (consignée dans la fiche F003).
