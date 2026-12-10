# F001 — Squelette du monorepo et CI

- **Statut** : Terminée
- **Lot** : 0 — Fondations
- **Dépend de** : —
- **ADR liées** : [0002](../adr/0002-monorepo-contrats-partages.md), [0003](../adr/0003-control-plane-dotnet-execution-plane-rust.md)

## Objectif

Disposer d'une structure de dépôt qui compile, se teste et se vérifie automatiquement des deux côtés, avant toute logique métier.

## Comportement attendu

- Arborescence décrite dans `AGENTS.md` §2.
- `control-plane/Forge.sln` avec les projets `Forge.Domain`, `Forge.Application`, `Forge.Infrastructure`, `Forge.Api` et un projet de tests par couche ; références entre projets conformes à [control-plane.md](../architecture/control-plane.md#2-découpage-en-projets).
- `Directory.Build.props` : `net10.0`, `Nullable`, `TreatWarningsAsErrors`, analyseurs ; `Directory.Packages.props` (gestion centralisée des versions) ; `.editorconfig`.
- `execution-plane/Cargo.toml` (workspace) avec `forge-worker-sdk` (lib) et `forge-worker-csv` (bin) vides ; `rust-toolchain.toml`, `rustfmt.toml`, lints Clippy au niveau workspace.
- `Forge.Api` répond `200` sur `GET /health`.
- `forge-worker-csv` démarre, journalise sa version et s'arrête proprement sur Ctrl+C.
- CI GitHub Actions sur `ubuntu-latest` : jobs .NET (build, test, format) et Rust (build, test, clippy, fmt), déclenchés selon les chemins modifiés.
- `.gitignore` adapté aux deux écosystèmes.

## Critères d'acceptation

- [x] Les commandes de `AGENTS.md` §5 et §6 passent en local sous Windows et en CI sous Linux (`ubuntu-latest`). *Windows : vérifié le 2026-12-09 sur le poste de développement. Linux : constaté après le push sur GitHub (confirmation utilisateur du 2026-12-10). Il n'y a pas de CI Windows (décision utilisateur du 2026-12-10, voir [F005](F005-persistance-postgresql.md#questions--décisions)).*
- [x] Une PR qui ne touche que `docs/` ne déclenche ni le job .NET ni le job Rust. *Assuré par les filtres `paths` des workflows ; réserve levée après le push sur GitHub (confirmation utilisateur du 2026-12-10).*
- [x] Un warning de compilation .NET ou Clippy fait échouer la CI. *`TreatWarningsAsErrors`, `RUSTFLAGS=-D warnings`, `clippy -D warnings` ; vérifié en local en injectant un warning de chaque côté.*
- [x] Un test d'architecture vérifie que `Forge.Domain` ne référence aucun autre projet ni package d'infrastructure. *`Forge.Domain.Tests/ArchitectureTests` ; les autres couches ont aussi leur test de dépendances.*

## Hors périmètre

Contrats Protobuf (F002), docker-compose (F003), toute logique métier.

## Notes techniques

- `global.json` (SDK .NET 10, runner de test) et `rust-toolchain.toml` (canal stable, `rustfmt` + `clippy`) sont à la **racine** : les deux outils les recherchent depuis le répertoire courant, et les commandes d'`AGENTS.md` sont lancées depuis la racine.
- Tests .NET : xUnit v3 sur **Microsoft.Testing.Platform** (`"test": { "runner": "Microsoft.Testing.Platform" }` dans `global.json`) ; le SDK .NET 10 refuse VSTest avec xUnit v3 4.x.
- Les tests d'architecture lisent les `.csproj` (références déclarées) et les métadonnées des assemblies compilées (références effectives) ; utilitaire partagé `control-plane/tests/Shared/ProjectDependencies.cs`.
- Fins de ligne : `.gitattributes` force LF partout, pour que `dotnet format` et `cargo fmt` donnent le même résultat sous Windows et Linux.
- `forge-worker-csv` gère lui-même Ctrl+C en attendant le SDK (F012) : c'est un écart temporaire à la règle « l'arrêt gracieux vit uniquement dans le SDK » d'`AGENTS.md` §6, qui disparaît quand F012 fournit `run_until_shutdown`. Seul Ctrl+C (SIGINT) est géré ; SIGTERM relève de F022.

## Questions / décisions

- Plateforme CI : GitHub Actions — confirmé par l'utilisateur le 2026-12-09 (le dépôt n'a pas encore de remote).
