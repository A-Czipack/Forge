# Contrats partagés

Source de vérité des échanges entre les composants de Forge ([ADR-0002](../docs/adr/0002-monorepo-contrats-partages.md)).

| Chemin | Contenu | Consommé par |
|---|---|---|
| `proto/forge/v1/worker.proto` | Protocole gRPC worker ↔ Control Plane ([worker-protocol.md](../docs/architecture/worker-protocol.md)) | `Forge.Api` (serveur, `Grpc.Tools`), crate `forge-proto` (client, `tonic-prost-build` + `protox`) |
| `openapi/forge-api.v1.json` | API REST publique (OpenAPI 3.1), générée depuis le Control Plane (F006) | applications clientes |

Le code issu du `.proto` est **généré au build** des deux côtés et n'est jamais commité. Le contrat OpenAPI, lui, est commité : c'est le document que publie `Forge.Api` (`GET /openapi/v1.json`).

## Contrat OpenAPI

Le test `OpenApiContractTests` (`Forge.Api.Tests`) échoue si le document servi par l'API diffère du fichier commité. Après une évolution voulue de l'API (rétrocompatible au sein de `v1` : on ajoute, on ne renomme ni ne supprime), régénérer le fichier puis le commiter :

```powershell
$env:FORGE_UPDATE_OPENAPI = "1"; dotnet test --project control-plane/tests/Forge.Api.Tests; Remove-Item Env:FORGE_UPDATE_OPENAPI
```

## Règles d'évolution

Au sein de `forge.v1` : on ajoute des champs et des RPC ; on ne renomme, ne supprime ni ne réutilise jamais un numéro de champ. Un changement incompatible crée `forge.v2` ([worker-protocol.md §4](../docs/architecture/worker-protocol.md#4-compatibilité)).

## Vérifications (buf)

La CI (workflow `contracts`) exécute `buf lint`, `buf format` et `buf breaking` contre le commit de base de la PR. En local, buf tourne dans son image Docker officielle, à la même version que la CI. Depuis la racine du dépôt :

```powershell
docker run --rm -v "${PWD}/contracts:/workspace" -w /workspace bufbuild/buf:1.76.0 lint
```

```powershell
docker run --rm -v "${PWD}/contracts:/workspace" -w /workspace bufbuild/buf:1.76.0 format --diff --exit-code
```

```powershell
docker run --rm -v "${PWD}:/workspace" -w /workspace bufbuild/buf:1.76.0 breaking contracts --against ".git#branch=main,subdir=contracts"
```

La dernière commande compare à `main` : elle échoue tant que `main` ne contient pas encore `contracts/`.

## Test d'interopérabilité .NET ↔ Rust

Le test `execution-plane/crates/forge-proto/tests/interop.rs` appelle `RegisterWorker` et `DeregisterWorker` (F009) sur un `Forge.Api` démarré, en TLS, et vérifie la réponse comme un statut d'erreur (`INVALID_ARGUMENT`) ([ADR-0013](../docs/adr/0013-tls-sur-tous-les-endpoints-control-plane.md)). Le test `execution-plane/crates/forge-worker-sdk/tests/interop.rs` fait tourner le SDK (F012) contre ce même `Forge.Api` : artefact téléversé puis relu, job soumis par l'API REST et exécuté jusqu'à `Succeeded`, échec `FATAL` jusqu'à `Failed`, worker `Offline` après l'arrêt ; un job pris par un worker qui s'arrête sans rien rendre est repris, une fois son bail expiré, par un second worker qui le termine en tentative 2, et le `CompleteJob` tardif du premier est refusé en `FAILED_PRECONDITION` (F016, type `interop.recover` du catalogue de Development ; dure environ un bail, 30 s par défaut, plus un passage du reaper et le backoff de la tentative 1, ~5 s depuis F017) ; un worker arrêté pendant son job passe `Draining`, rend le job à la fin de son délai de grâce (`worker_shutdown`) puis passe `Offline`, et un second worker le termine en tentative 2 (F022, type `interop.drain`, ~10 s). Ils sont ignorés par défaut ; la CI les lance dans le workflow `interop`. En local :

1. Exporter le certificat de développement ASP.NET Core en PEM (il est créé par `dotnet dev-certs https` s'il n'existe pas) :

   ```powershell
   dotnet dev-certs https --export-path "$env:TEMP\forge-dev.pem" --format Pem
   ```

2. Démarrer PostgreSQL (`docker compose -f deploy/docker-compose.yml up -d`), puis le Control Plane dans un terminal séparé (il écoute sur `https://localhost:7080` et applique les migrations au démarrage) :

   ```powershell
   dotnet run --project control-plane/src/Forge.Api --launch-profile https
   ```

3. Lancer le test :

   ```powershell
   $env:FORGE_CONTROL_PLANE_URL = "https://localhost:7080"; $env:FORGE_CONTROL_PLANE_CA_CERT = "$env:TEMP\forge-dev.pem"; cargo test --manifest-path execution-plane/Cargo.toml -p forge-proto -p forge-worker-sdk --test interop -- --ignored
   ```
