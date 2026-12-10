# Execution Plane (Rust)

## 1. Rôle

Exécuter les jobs. L'Execution Plane est une flotte de **workers spécialisés**, chacun étant un binaire Rust qui embarque un runtime commun (`forge-worker-sdk`) et un ou plusieurs handlers métier.

## 2. Workspace Cargo

| Crate | Type | Contenu |
|---|---|---|
| `forge-proto` | lib | Client gRPC généré au build par `tonic-prost-build`/`prost` depuis `contracts/proto` (compilés par `protox`, sans `protoc`). Aucun code écrit à la main hormis l'arborescence de modules. |
| `forge-worker-sdk` | lib | Runtime : enregistrement, boucle de bail, pool de concurrence, heartbeat, annulation, arrêt gracieux, client artefacts, télémétrie. Trait `JobHandler`. |
| `forge-worker-csv` | bin | Worker spécialisé exposant le handler `csv.transform`. |

Workers futurs (post-MVP) : `forge-worker-sql`, `forge-worker-http`… sur le même modèle.

## 3. Contrat d'un handler

```rust
#[async_trait]
pub trait JobHandler: Send + Sync + 'static {
    /// JobType géré, ex. "csv.transform".
    fn job_type(&self) -> &'static str;

    /// Exécute une tentative. Doit être idempotent et réagir à `ctx.cancellation()`.
    async fn handle(&self, ctx: JobContext, payload: serde_json::Value)
        -> Result<serde_json::Value, JobError>;
}

pub enum JobError {
    /// Erreur transitoire : le Control Plane pourra réessayer.
    Retryable(anyhow::Error),
    /// Erreur définitive (payload invalide, donnée corrompue…) : pas de retry.
    Fatal(anyhow::Error),
}
```

`JobContext` fournit : `job_id`, `attempt`, jeton d'annulation, client d'artefacts (lecture/écriture en flux), rapport de progression, span `tracing` relié à la trace d'origine.

Démarrage d'un worker :

```rust
#[tokio::main]
async fn main() -> anyhow::Result<()> {
    WorkerBuilder::from_env()?          // FORGE_CONTROL_PLANE_URL, FORGE_WORKER_CONCURRENCY…
        .handler(CsvTransformHandler::default())
        .run_until_shutdown()            // SIGINT/SIGTERM (Ctrl+C sous Windows)
        .await
}
```

## 4. Boucle d'exécution du SDK

```mermaid
flowchart TD
    Start([démarrage]) --> Reg[RegisterWorker<br/>capacités, concurrence]
    Reg --> Loop{slots libres ?}
    Loop -- oui --> Lease[LeaseJobs max = slots libres<br/>long poll]
    Lease --> Spawn[tokio::spawn handler<br/>par job reçu]
    Spawn --> Loop
    Loop -- non --> Wait[attendre fin d'un job]
    Wait --> Loop
    HB[[Tâche heartbeat<br/>toutes les lease/3]] -. prolonge baux,<br/>reçoit annulations .-> Spawn
    Spawn --> Report[CompleteJob / FailJob]
    Sig([SIGTERM]) --> Drain[stop LeaseJobs,<br/>attendre jobs en cours<br/>jusqu'à grace period]
    Drain --> Bye[Deregister] --> End([fin])
```

Règles du SDK :

- **Concurrence bornée** par un sémaphore (`FORGE_WORKER_CONCURRENCY`, défaut = nombre de CPU).
- **Un seul heartbeat groupé** par worker pour tous ses baux.
- Si un heartbeat signale un bail perdu (inconnu, expiré), le handler correspondant est annulé et son résultat abandonné.
- **Reconnexion** au Control Plane avec backoff exponentiel ; les jobs en cours continuent tant que leur bail n'est pas expiré.
- **Arrêt gracieux** : on cesse de prendre des baux, on laisse finir les jobs en cours pendant `FORGE_SHUTDOWN_GRACE` (défaut 30 s), puis on annule le reste (ils seront repris ailleurs après expiration du bail).
- Une panique dans un handler est capturée et convertie en `JobError::Retryable`.

## 5. Worker CSV (`csv.transform`)

Traite un fichier CSV en flux (crate `csv`), sans le charger en mémoire.

Payload :

```json
{
  "input": "artifact://01a26039-0f03-7177-b170-d9abf7b1041d",
  "format":  { "delimiter": ",", "hasHeader": true, "encoding": "utf-8" },
  "operations": [
    { "op": "select", "columns": ["id", "name", "country"] },
    { "op": "rename", "from": "name", "to": "fullName" },
    { "op": "filter", "column": "country", "equals": "FR" }
  ],
  "output": { "delimiter": ";" }
}
```

Résultat :

```json
{ "output": "artifact://01a2603b-5c1e-7a40-9d2f-3b8e0c6f1a27", "rowsIn": 120000, "rowsOut": 18342 }
```

Les opérations exactes du MVP sont fixées dans la fiche [F013](../features/F013-worker-csv-transform.md).

## 6. Configuration

| Variable | Défaut | Rôle |
|---|---|---|
| `FORGE_CONTROL_PLANE_URL` | — | URL gRPC du Control Plane, en `https://` ([ADR-0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md)). |
| `FORGE_CONTROL_PLANE_CA_CERT` | — | Chemin d'un certificat PEM à approuver en plus des racines du système (certificat de développement, PKI interne). |
| `FORGE_WORKER_ID` | hostname + pid | Identifiant stable du worker. |
| `FORGE_WORKER_CONCURRENCY` | nb CPU | Nombre de jobs simultanés. |
| `FORGE_SHUTDOWN_GRACE` | `30s` | Délai d'arrêt gracieux. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | — | Export OpenTelemetry. |
