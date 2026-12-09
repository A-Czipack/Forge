# F001 — Squelette du monorepo et CI

- **Statut** : Validée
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
- CI GitHub Actions : jobs .NET (build, test, format) et Rust (build, test, clippy, fmt), déclenchés selon les chemins modifiés.
- `.gitignore` adapté aux deux écosystèmes.

## Critères d'acceptation

- [ ] Les commandes de `AGENTS.md` §5 et §6 passent en local sous Windows et Linux.
- [ ] Une PR qui ne touche que `docs/` ne déclenche ni le job .NET ni le job Rust.
- [ ] Un warning de compilation .NET ou Clippy fait échouer la CI.
- [ ] Un test d'architecture vérifie que `Forge.Domain` ne référence aucun autre projet ni package d'infrastructure.

## Hors périmètre

Contrats Protobuf (F002), docker-compose (F003), toute logique métier.

## Questions / décisions

- Plateforme CI : GitHub Actions — confirmé par l'utilisateur le 2026-12-09 (le dépôt n'a pas encore de remote).
