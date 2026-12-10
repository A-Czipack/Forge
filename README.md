# Forge

Forge est un **moteur distribué d'exécution de tâches asynchrones** (jobs). Une application soumet un job, reçoit immédiatement son identifiant, puis suit son état jusqu'au résultat. Le travail est exécuté par une flotte de **workers spécialisés** ; on en ajoute de nouveaux sans modifier le moteur central.

> **État du projet** : conception terminée, implémentation en cours. Le squelette du dépôt, la CI et le contrat gRPC des workers ([F001](docs/features/F001-squelette-monorepo-ci.md), [F002](docs/features/F002-contrats-protobuf-v1.md)) sont en place ; le code métier arrive feature par feature, dans l'ordre du [backlog](docs/features/README.md).

## Architecture en bref

```mermaid
flowchart LR
    App["Application cliente"] -- "REST/JSON" --> CP
    subgraph Forge
      CP["Control Plane<br/>(.NET)"]
      DB[("PostgreSQL")]
      W["Workers spécialisés<br/>(Rust)"]
      CP --- DB
      W -- "gRPC : bail, heartbeat, résultat" --> CP
    end
```

| Composant | Technologie | Rôle |
|---|---|---|
| **Control Plane** | .NET 10, ASP.NET Core | API REST publique, service gRPC pour les workers, ordonnancement, suivi du cycle de vie des jobs. Seule autorité sur l'état d'un job. |
| **PostgreSQL** | PostgreSQL 17 | Source de vérité unique, et file d'attente des jobs (`FOR UPDATE SKIP LOCKED`). |
| **Stockage d'artefacts** | Système de fichiers (MVP), S3 compatible (cible) | Fichiers volumineux d'entrée et de sortie, passés par référence. |
| **Workers** | Rust, tokio | Déclarent les types de jobs qu'ils savent traiter, viennent chercher du travail (modèle *pull* avec bail), l'exécutent et remontent le résultat. |

Principes clés :

- **Pull avec bail** : les workers demandent du travail et prolongent leur bail par heartbeat ; un worker perdu voit ses jobs remis en file.
- **At-least-once** : un job accepté n'est jamais perdu, mais peut être exécuté plus d'une fois ; les handlers sont idempotents.
- **Contrats d'abord** : le protocole worker (Protobuf) et l'API publique (OpenAPI) vivent dans `contracts/`.

Détails : [docs/architecture](docs/architecture/README.md).

## Exemple d'usage (cible du MVP)

```http
POST /api/v1/jobs
Idempotency-Key: 7f3c1e0a-report-2026-12
Content-Type: application/json

{ "type": "csv.transform", "payload": { … } }
```

```http
HTTP/1.1 202 Accepted
Location: /api/v1/jobs/0193a5f2-…

{ "id": "0193a5f2-…", "status": "Queued", "createdAt": "2026-12-09T10:00:00Z" }
```

L'application consulte ensuite `GET /api/v1/jobs/{id}` jusqu'à la fin du job, puis télécharge le fichier résultat. Le MVP s'arrête là : un job `csv.transform` exécuté de bout en bout par le worker CSV.

## Organisation du dépôt

```
contracts/          contrats partagés : proto gRPC (workers) et OpenAPI (API publique)
control-plane/      Control Plane .NET (Forge.sln)
execution-plane/    workspace Cargo : SDK worker et workers spécialisés
deploy/             docker-compose local, manifests
docs/
  architecture/     description de l'architecture et glossaire
  adr/              décisions d'architecture
  features/         backlog et spécifications fonctionnelles
```


## Prérequis

- [.NET SDK 10](https://dotnet.microsoft.com/download)
- [Rust stable](https://rustup.rs/) (édition 2024)
- Docker (PostgreSQL local, tests d'intégration Testcontainers, `buf` pour les contrats)

## Commandes

Depuis la racine du dépôt (les mêmes vérifications tournent en CI, voir `.github/workflows/`) :

```powershell
dotnet build control-plane/Forge.sln
dotnet test control-plane/Forge.sln
dotnet format control-plane/Forge.sln --verify-no-changes
cargo build --manifest-path execution-plane/Cargo.toml
cargo test --manifest-path execution-plane/Cargo.toml
cargo clippy --manifest-path execution-plane/Cargo.toml --all-targets -- -D warnings
cargo fmt --manifest-path execution-plane/Cargo.toml --check
```

Les tests d'intégration de `Forge.Infrastructure.Tests` démarrent PostgreSQL avec Testcontainers : Docker doit tourner.

Le Control Plane écoute en HTTPS sur `https://localhost:7080` ([ADR-0013](docs/adr/0013-tls-sur-tous-les-endpoints-control-plane.md)). Lancé avec `dotnet run` (environnement `Development`), il se connecte au PostgreSQL local de docker-compose et applique les migrations au démarrage : démarrer d'abord les dépendances (voir [Démarrage local](#démarrage-local)). Il range le contenu des artefacts dans `control-plane/src/Forge.Api/.artifacts/` (ignoré par Git ; `Artifacts__RootPath` pour le changer). Vérifications des contrats (buf) et test d'interopérabilité .NET ↔ Rust : voir [contracts/README.md](contracts/README.md).

Pour PostgreSQL et l'environnement complet en conteneurs, voir [Démarrage local](#démarrage-local).

## Démarrage local

Prérequis : Docker (Docker Desktop sous Windows). Les commandes se lancent depuis la racine du dépôt.

**Dépendances seules** (PostgreSQL 17), pour développer et tester sur le poste :

```powershell
docker compose -f deploy/docker-compose.yml up -d
```

PostgreSQL écoute sur `localhost:5432` (base et utilisateur `forge`, mot de passe `forge-local-only` : valeurs de développement uniquement). Pour les changer, copier `deploy/.env.example` en `deploy/.env` (ignoré par Git), et reporter la chaîne de connexion dans `ConnectionStrings__Forge` pour `dotnet run`.

**Migrations de la base** : le schéma est porté par les migrations EF Core de `control-plane/src/Forge.Infrastructure/Persistence/Migrations`. En développement, `Forge.Api` les applique à son démarrage ; ailleurs, `Forge.Api` lancé avec l'argument `migrate` les applique puis s'arrête. Pour ajouter une migration après un changement du modèle :

```powershell
dotnet tool restore
```

```powershell
dotnet ef migrations add <Nom> --project control-plane/src/Forge.Infrastructure --startup-project control-plane/src/Forge.Infrastructure --output-dir Persistence/Migrations
```

**Environnement complet** (profil `apps`) : PostgreSQL, Control Plane et worker CSV, construits depuis les sources :

```powershell
docker compose -f deploy/docker-compose.yml --profile apps up -d --build
```

- Le service ponctuel `forge-migrate` applique les migrations (`Forge.Api migrate`) avant le démarrage du Control Plane.
- Le contenu des artefacts est conservé dans le volume `forge_forge-artifacts`.
- Au premier lancement, le service `certs` crée une CA locale et le certificat TLS du Control Plane dans le volume `forge_forge-certs` ([ADR-0013](docs/adr/0013-tls-sur-tous-les-endpoints-control-plane.md)).
- Le Control Plane répond sur `https://localhost:7080`. Pour vérifier sa santé sans faire confiance à la CA locale :

  ```powershell
  curl.exe -k https://localhost:7080/health
  ```

- Pour faire confiance à la CA locale (outils, test d'interopérabilité de [contracts/README.md](contracts/README.md)), l'extraire du conteneur `certs` :

  ```powershell
  docker cp forge-certs-1:/certs/ca.crt "$env:TEMP\forge-ca.crt"
  ```

- Journaux du worker :

  ```powershell
  docker compose -f deploy/docker-compose.yml logs -f forge-worker-csv
  ```

Arrêt (les données sont conservées) :

```powershell
docker compose -f deploy/docker-compose.yml --profile apps down
```

Ajouter `-v` à cette commande supprime aussi la base, les artefacts et les certificats. Le port 7080 est le même que celui de `dotnet run` : pour faire tourner les deux, changer `FORGE_API_PORT` dans `deploy/.env`.

## Contribuer

Le travail suit une méthode stricte, décrite dans [AGENTS.md](AGENTS.md) et valable pour les humains comme pour les agents IA :

1. Aucune ligne de code sans fiche de feature au statut `Validée` ([backlog](docs/features/README.md)).
2. Une seule feature à la fois, dans l'ordre du backlog.
3. Toute décision structurante passe par un [ADR](docs/adr/README.md).
4. Documentation en français ; code, contrats et messages de commit en anglais ([Conventional Commits](https://www.conventionalcommits.org/)).

## Documentation

| Document | Contenu |
|---|---|
| [Architecture](docs/architecture/README.md) | Vue d'ensemble, attributs de qualité, questions ouvertes |
| [Glossaire](docs/architecture/glossary.md) | Job, JobType, Attempt, Lease, Worker… |
| [Cycle de vie d'un job](docs/architecture/job-lifecycle.md) | Machine à états, retries, annulation |
| [Protocole worker](docs/architecture/worker-protocol.md) | gRPC entre workers et Control Plane |
| [Modèle de données](docs/architecture/data-model.md) | Schéma PostgreSQL |
| [ADR](docs/adr/README.md) | Décisions d'architecture |
| [Backlog](docs/features/README.md) | Features par lot et statut |
