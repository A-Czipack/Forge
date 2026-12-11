# AGENTS.md — Forge

Ce fichier donne aux agents (IA ou humains) les règles pour travailler sur Forge. Lis-le en entier avant toute modification.

## 1. Le projet en bref

Forge est un **moteur distribué d'exécution de tâches asynchrones** (jobs).

- Des **applications clientes** soumettent des jobs au moteur et en consultent l'état.
- Le **Control Plane** (.NET) reçoit, persiste, ordonnance les jobs et suit leur cycle de vie.
- L'**Execution Plane** (Rust) est un ensemble de **workers spécialisés** : chacun déclare les types de jobs qu'il sait exécuter, récupère des jobs auprès du Control Plane, les exécute et remonte leur état.

Point d'entrée de la documentation : [docs/architecture/README.md](docs/architecture/README.md).

## 2. Organisation du dépôt (cible)

```
AGENTS.md                  ← ce fichier
contracts/                 ← contrats partagés (source de vérité)
  proto/forge/v1/*.proto   ← protocole worker ↔ Control Plane (gRPC)
  openapi/                 ← API publique de soumission (générée depuis le Control Plane)
control-plane/             ← .NET (solution Forge.sln)
  src/Forge.Domain/        ← modèle métier, machine à états, sans dépendance technique
  src/Forge.Application/   ← cas d'usage
  src/Forge.Infrastructure/← PostgreSQL, stockage d'artefacts, horloge…
  src/Forge.Api/           ← hôte : API REST publique + service gRPC workers + tâches de fond
  tests/
execution-plane/           ← Rust (workspace Cargo)
  crates/forge-proto/      ← code généré depuis contracts/proto
  crates/forge-worker-sdk/ ← runtime commun des workers (bail, heartbeat, arrêt gracieux)
  crates/forge-worker-csv/ ← worker spécialisé CSV (binaire)
deploy/                    ← docker-compose local, manifests
docs/
  architecture/            ← description de l'architecture
  adr/                     ← décisions d'architecture (ADR)
  features/                ← backlog et spécifications fonctionnelles
```

`control-plane/` et `execution-plane/` existent depuis F001, `contracts/` depuis F002, `deploy/` depuis F003 (docker-compose, Dockerfiles dans `deploy/docker/`, contexte de build = racine du dépôt). `global.json` et `rust-toolchain.toml` sont à la racine : lancer les commandes ci-dessous depuis la racine.

## 3. Méthode de travail (obligatoire)

1. **Pas de code sans spécification validée.** Toute implémentation part d'une fiche `docs/features/FXXX-*.md` au statut `Validée`.
2. **Le backlog doit être validé par l'utilisateur** avant la première ligne de code ([docs/features/README.md](docs/features/README.md)).
3. **Une seule feature à la fois**, dans l'ordre du backlog. Ne pas anticiper les features suivantes « tant qu'on y est ».
4. Cycle d'une feature : `Proposée` → `Validée` → `En cours` → `Terminée`. Mettre à jour le statut dans la fiche **et** dans l'index du backlog.
5. **Toute décision structurante passe par un ADR** (`docs/adr/`) : choix de technologie, de protocole, de format, de sémantique de livraison, de découpage. Un ADR `Accepté` n'est jamais réécrit : on en crée un nouveau qui le remplace (`Remplacé par ADR-XXXX`).
6. En cas d'ambiguïté dans une spec : **s'arrêter et poser la question** plutôt que deviner. Consigner la réponse dans la fiche.
7. Si une implémentation contredit l'architecture documentée, mettre à jour la doc (ou proposer un ADR) **dans le même changement**.

## 4. Conventions transverses

- **Langue** : documentation en français ; code, identifiants, messages de commit, logs et contrats en anglais.
- **Vocabulaire** : utiliser les termes du [glossaire](docs/architecture/glossary.md) (`Job`, `JobType`, `Attempt`, `Lease`, `Worker`…). En code .NET, ne jamais nommer une entité `Task` (collision avec `System.Threading.Tasks.Task`).
- **Contrats d'abord** : toute évolution du protocole commence par `contracts/` et passe `buf lint` / `buf breaking` ([contracts/README.md](contracts/README.md)). Les changements doivent rester rétrocompatibles au sein d'une version (`v1`) : on ajoute des champs, on ne renomme ni ne réutilise un numéro de champ Protobuf.
- **Idempotence** : la livraison est *at-least-once* ([ADR-0007](docs/adr/0007-semantique-at-least-once.md)). Tout handler de worker doit pouvoir être rejoué sans effet de bord incorrect.
- **Temps** : toujours en UTC, horloge injectée (testable).
- **Secrets** : jamais dans le dépôt. Variables d'environnement ou fichiers ignorés par Git.

## 5. Control Plane (.NET)

- .NET 10 (LTS), C# avec `Nullable` activé et `TreatWarningsAsErrors`.
- ASP.NET Core : Minimal APIs pour le REST public, gRPC (`Grpc.AspNetCore`) pour les workers.
- PostgreSQL via Npgsql ; EF Core pour le CRUD et les migrations, SQL explicite pour les requêtes critiques (prise de bail `FOR UPDATE SKIP LOCKED`).
- `Forge.Domain` ne référence aucun package d'infrastructure. Les transitions d'état passent exclusivement par les méthodes du domaine.
- Tests : xUnit v3 sur Microsoft.Testing.Platform (configuré dans `global.json`) ; tests d'intégration PostgreSQL avec Testcontainers.
- Versions de packages centralisées dans `control-plane/Directory.Packages.props` : un `.csproj` ne porte jamais de numéro de version.
- Persistance : le schéma est défini par les migrations EF Core de `Forge.Infrastructure/Persistence/Migrations`, jamais modifiées une fois commitées ; tout changement du modèle EF s'accompagne d'une nouvelle migration (un test échoue sinon). EF Core mappe directement le domaine (fluent API dans `ForgeDbContext`) et tient lieu de repository : les cas d'usage passent par `IForgeDbContext` ([ADR-0014](docs/adr/0014-ef-core-mappe-le-domaine-sans-repository.md)). `Forge.Application` ne référence que `Microsoft.EntityFrameworkCore`, jamais le fournisseur Npgsql.

Commandes :

```powershell
dotnet build control-plane/Forge.sln
dotnet test control-plane/Forge.sln
dotnet format control-plane/Forge.sln --verify-no-changes
$env:FORGE_UPDATE_OPENAPI = "1"; dotnet test --project control-plane/tests/Forge.Api.Tests   # régénère contracts/openapi/forge-api.v1.json
$env:FORGE_E2E = "1"; dotnet test --project control-plane/tests/Forge.EndToEnd   # test bout en bout du MVP via docker-compose (ignoré sans FORGE_E2E)
dotnet tool restore   # dotnet-ef, puis : dotnet ef migrations add <Nom> --project control-plane/src/Forge.Infrastructure --startup-project control-plane/src/Forge.Infrastructure --output-dir Persistence/Migrations
```

## 6. Execution Plane (Rust)

- Rust stable, édition 2024. `tokio`, `tonic`/`prost`, `reqwest` (artefacts), `serde`, `tracing`, `thiserror` (bibliothèques) / `anyhow` (binaires).
- Pas de `unwrap()`/`expect()` hors tests et initialisation explicitement justifiée.
- Un worker spécialisé = un binaire qui enregistre un ou plusieurs `JobHandler` auprès de `forge-worker-sdk`. La logique de bail, heartbeat, annulation et arrêt gracieux vit **uniquement** dans le SDK.
- Les traitements de données volumineuses sont en flux (streaming), jamais chargés entièrement en mémoire.

Commandes :

```powershell
cargo build --manifest-path execution-plane/Cargo.toml
cargo test --manifest-path execution-plane/Cargo.toml
cargo clippy --manifest-path execution-plane/Cargo.toml --all-targets -- -D warnings
cargo fmt --manifest-path execution-plane/Cargo.toml --check
```

## 7. Définition de « Terminé »

Une feature est terminée quand :

- [ ] tous les critères d'acceptation de la fiche sont couverts par des tests automatisés qui passent ;
- [ ] build, tests, format et lint passent sur les deux planes ;
- [ ] contrats, documentation d'architecture et ADR sont à jour ;
- [ ] la fiche et l'index du backlog sont passés à `Terminée` ;
- [ ] aucun TODO non tracé : tout reste à faire devient une feature ou une question ouverte.

## 8. Git

- Branche par feature : `feature/F00X-slug-court`.
- Commits au format Conventional Commits (`feat:`, `fix:`, `docs:`, `refactor:`, `test:`, `chore:`), préfixés par l'identifiant de feature quand il y en a un : `feat(F006): accept job submission`.
- Ne jamais committer ni pousser sans demande explicite de l'utilisateur.
