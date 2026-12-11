# Execution Plane (Rust)

## 1. Rôle

Exécuter les jobs. L'Execution Plane est une flotte de **workers spécialisés**, chacun étant un binaire Rust qui embarque un runtime commun (`forge-worker-sdk`) et un ou plusieurs handlers métier.

## 2. Workspace Cargo

| Crate | Type | Contenu |
|---|---|---|
| `forge-proto` | lib | Client gRPC généré au build par `tonic-prost-build`/`prost` depuis `contracts/proto` (compilés par `protox`, sans `protoc`). Aucun code écrit à la main hormis l'arborescence de modules. La feature `server` génère aussi le serveur, uniquement pour le faux Control Plane des tests. |
| `forge-worker-sdk` | lib | Runtime : enregistrement, boucle de bail, pool de concurrence, heartbeat, annulation, arrêt, client artefacts (`reqwest`), logs. Trait `JobHandler`. |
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
    Retryable { code: Cow<'static, str>, source: anyhow::Error },
    /// Erreur définitive (payload invalide, donnée corrompue…) : pas de retry.
    Fatal { code: Cow<'static, str>, source: anyhow::Error },
}
// Construction : JobError::retryable("network_error", err), JobError::fatal("invalid_payload", err).
```

Le code (`error_code` de `FailJob`, 1 à 128 caractères) est obligatoire ; le message envoyé est la chaîne complète des causes (`{:#}` d'`anyhow`). Un code vide devient `unspecified`, un code trop long est tronqué.

`JobContext` fournit : `job_id`, `job_type`, `attempt`, `lease_id`, `deadline()` (échéance de la tentative sur l'horloge monotone, `Option<tokio::time::Instant>`, absente sans timeout : le handler peut borner ses propres appels, par exemple avec `tokio::time::timeout_at`, F020), jeton d'annulation (`CancellationToken`), client d'artefacts (lecture/écriture en flux), et `report_progress(fraction: f32, message: Option<String>)` (F021) : enregistre la dernière progression de la tentative, sans appel réseau ni attente, envoyée avec le heartbeat groupé suivant si elle a changé depuis le dernier heartbeat qui a prolongé le bail ; un handler peut l'appeler aussi souvent qu'il veut, y compris depuis `spawn_blocking` via un clone du contexte. Une fraction NaN est ignorée (le message seul est envoyé), une fraction hors de [0, 1] y est ramenée, un message de plus de 512 caractères est tronqué (sans couper un caractère) ; un appel sans fraction ni message ne change rien. Le handler s'exécute dans un span `tracing` `job` portant `job_id`, `job_type`, `attempt` et `lease_id`. Viendra : span relié à la trace d'origine (F024).

Résultat du handler : un objet JSON (`null` vaut `{}`) ; toute autre valeur est un bug du handler, signalé en `FailJob FATAL invalid_result`. Un résultat de plus de 1 Mio (JSON UTF-8 compact, mesuré comme le Control Plane) est téléversé en artefact (`application/json`, nom `result.json`) et remplacé par `{ "resultArtifact": "artifact://…" }` ([ADR-0009](../adr/0009-donnees-volumineuses-par-reference.md)) ; un échec du téléversement fait échouer la tentative (`result_upload_failed`, réessayable selon la cause).

Payload : le `Struct` reçu ne contient que des doubles ; le SDK rend les nombres entiers jusqu'à 2⁵³ en entiers JSON (lisibles comme `u32`, `i64`…), NaN et infinis en chaînes `"NaN"`, `"Infinity"`, `"-Infinity"`.

Démarrage d'un worker :

```rust
#[tokio::main]
async fn main() -> anyhow::Result<()> {
    WorkerBuilder::from_env()?          // FORGE_CONTROL_PLANE_URL, FORGE_WORKER_CONCURRENCY…
        .version(env!("CARGO_PKG_VERSION"))
        .handler(CsvTransformHandler::default())
        .run_until_shutdown()            // SIGINT/SIGTERM (Ctrl+C sous Windows) : drain, puis arrêt
        .await?;
    Ok(())
}
```

Client d'artefacts (`ctx.artifacts()`, en flux HTTP sur `/api/v1/artifacts`, même URL et mêmes certificats que le gRPC) : `open_read("artifact://{id}")` renvoie un `AsyncRead` ; `create(content_type, file_name)` renvoie un `AsyncWrite` dont `finish()` rend l'`Artifact` créé (`id`, `uri`, `size_bytes`, `sha256`, `content_type`). Le client d'un `JobContext` envoie l'en-tête `X-Forge-Job-Id` avec chaque artefact qu'il crée (sorties du handler, `result.json`) : le Control Plane le relie au job (`artifacts.produced_by_job_id`, F013). Un écrivain abandonné sans `finish()` coupe le téléversement : aucun artefact n'est créé. `ArtifactError::is_retryable()` distingue l'artefact introuvable ou la requête refusée (définitifs) des pannes réseau, `5xx`, `408` et `429` (transitoires).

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
    Sig([SIGTERM]) --> Drain[DrainWorker, plus de LeaseJobs,<br/>attendre jobs en cours<br/>jusqu'à FORGE_SHUTDOWN_GRACE]
    Drain -- délai écoulé<br/>ou 2e signal --> GiveBack[annuler les handlers restants,<br/>FailJob RETRYABLE worker_shutdown]
    Drain -- plus de job --> Bye
    GiveBack --> Bye[DeregisterWorker] --> End([fin])
```

Règles du SDK :

- **Concurrence bornée** par un sémaphore (`FORGE_WORKER_CONCURRENCY`, défaut = nombre de CPU) : `LeaseJobs` demande autant de jobs que de slots libres (long poll de 20 s, le plafond du Control Plane), et seulement quand au moins un slot est libre.
- **Un seul heartbeat groupé** par worker pour tous ses baux, toutes les `heartbeat_interval` reçues à l'enregistrement, même sans bail. Il porte, pour chaque bail, la dernière progression rapportée par son handler (F021) si elle diffère de celle du dernier heartbeat qui a prolongé ce bail ; sinon `progress` et `message` sont absents. Une progression envoyée par un heartbeat en échec est renvoyée par le suivant. Le registre des baux (`leases`) garde, par bail, la dernière progression rapportée et la dernière acceptée.
- Si un heartbeat signale un bail perdu (`lost`), le handler correspondant est annulé et son résultat abandonné : son jeton d'annulation est annulé et sa tâche interrompue (la future est abandonnée à son prochain `.await`), le slot est libéré.
- **Expiration locale** : le SDK estime l'échéance de chaque bail sur l'horloge monotone (réception du bail, puis envoi de chaque heartbeat qui le prolonge, plus `lease_duration` : jamais plus tard que l'échéance du Control Plane), plafonnée à l'échéance de la tentative (`deadline`, F020). Un bail échu sans prolongation, Control Plane injoignable, annule son handler de la même façon.
- **Timeout** (F020) : `deadline` est convertie en durée restante sur l'horloge monotone à la réception du bail (déjà passée : arrêt immédiat). À l'échéance, le SDK annule le jeton du handler, abandonne sa tâche et son résultat et libère le slot, sans `CompleteJob` ni `FailJob` : le Control Plane conclut la tentative en `Timeout` ([job-lifecycle.md §6](job-lifecycle.md#6-timeout-dexécution)). Un décalage d'horloge entre worker et Control Plane ne change pas la conclusion, que le Control Plane décide.
- **Retentatives** avec backoff exponentiel (200 ms doublés jusqu'à 10 s, gigue entre la moitié et la totalité du délai) sur les pannes transitoires : `UNAVAILABLE`, `DEADLINE_EXCEEDED`, `CANCELLED`, `UNKNOWN` (exception du Control Plane), `INTERNAL`, `RESOURCE_EXHAUSTED`, `ABORTED`. `RegisterWorker` et `LeaseJobs` réessaient indéfiniment, au démarrage comme en cours de route ; `CompleteJob`/`FailJob` tant que le bail court ; un heartbeat manqué est refait à l'intervalle suivant. Le canal gRPC se reconnecte de lui-même (pings HTTP/2 toutes les 10 s pour détecter une connexion morte).
- `NOT_FOUND` sur `LeaseJobs` ou `Heartbeat` (worker inconnu ou `Offline`) ⇒ nouvel enregistrement, une seule fois même si les deux le constatent ; les baux en cours sont gardés et prolongés par le heartbeat suivant.
- `FAILED_PRECONDITION` sur `CompleteJob`/`FailJob` ⇒ résultat abandonné sans retentative. Tout autre code définitif arrête le worker en erreur (`WorkerError::Rejected`) pour `RegisterWorker`, `LeaseJobs` et `Heartbeat` ([worker-protocol.md §3](worker-protocol.md#3-codes-derreur)) ; pour `CompleteJob`/`FailJob`, il est journalisé et le résultat abandonné.
- **Arrêt gracieux** (F022) : `run_until_shutdown` attend SIGINT ou SIGTERM (Ctrl+C sous Windows) ; `run_until(shutdown)` et `run_until_forced(shutdown, force)` font de même avec des futures (tests, intégration dans un autre hôte), `force` jouant le second signal.
  1. *Drain* : au premier signal, le SDK ne lance plus de `LeaseJobs` et appelle `DrainWorker` (retentatives habituelles) ; le long poll en cours se poursuit, le Control Plane le termine sans job (les jobs qu'il apporterait malgré tout sont exécutés). Si `DrainWorker` est refusé définitivement (`NOT_FOUND`…), le SDK le journalise, coupe lui-même le long poll et poursuit le drain. Un worker qui n'est pas encore enregistré s'arrête aussitôt.
  2. *Attente* : heartbeats, progression, annulations et rapports d'issue continuent ; le drain se termine dès qu'il n'y a plus de job en cours.
  3. *Fin du délai* `FORGE_SHUTDOWN_GRACE`, ou second signal : le SDK annule le jeton des handlers restants, abandonne leurs tâches et envoie pour chacun `FailJob RETRYABLE` code `worker_shutdown` (`CANCELLED` si le client avait annulé le job), pour qu'il reparte sans attendre l'expiration de son bail. Ces rapports, comme ceux encore en cours, ont au plus 5 s après l'arrêt (et tant que le bail court) ; au-delà, ils sont abandonnés et les baux expirent (reprise par le reaper, F016). Avec `0s`, l'arrêt rend aussitôt les jobs en cours ; `force` terminée avant `shutdown` aussi.
  4. *Désenregistrement* : `DeregisterWorker` (5 s au plus), puis fin de `run_until_*`. L'orchestrateur doit donc laisser au moins `FORGE_SHUTDOWN_GRACE` + 10 s entre SIGTERM et SIGKILL (§7).

  Le registre des baux sert aussi au comptage des jobs en cours, journalisé au début du drain et à chaque job terminé pendant le drain, comme les jobs rendus à la fin du délai et la fin de l'arrêt. Un rejet définitif de `RegisterWorker`, `LeaseJobs` ou `Heartbeat` arrête aussi le worker sans délai, en rendant ses jobs. Si le Control Plane oublie le worker pendant le drain (`NOT_FOUND` sur un heartbeat), le SDK se réenregistre pour garder ses baux, ce qui le repasse `Online` côté Control Plane ; il ne reprend pas de job pour autant.
- Une panique dans un handler est capturée et convertie en `JobError::Retryable` de code `handler_panicked` ; un job d'un type sans handler échoue en `FATAL unsupported_job_type`.
- **Annulation par le client** (F019) : à réception d'un `lease_id` dans `cancel_requested` d'un heartbeat, le SDK annule le jeton du handler (`ctx.cancellation()`), une seule fois, sans interrompre sa tâche : le handler doit observer le jeton. Le bail continue d'être prolongé. Quand le handler rend la main : `Ok` ⇒ `CompleteJob` (le job sera `Succeeded`), `JobError::Retryable` ⇒ `FailJob CANCELLED` (code conservé, `cancelled` pour le worker CSV ; une panique ou un échec de téléversement du résultat aussi), `JobError::Fatal` ⇒ `FailJob FATAL` (une vraie erreur reste visible). S'il n'a pas rendu la main `FORGE_CANCEL_GRACE` après la réception de la demande, sa tâche est abandonnée comme pour un bail perdu (une tâche `spawn_blocking` ne peut pas être tuée : son thread finit seul, mais le slot est rendu) et le SDK envoie `FailJob CANCELLED` code `cancel_grace_exceeded`. Le registre des baux (`leases`) garde, par bail, l'instant de la demande et deux jetons : celui de la tentative (arrêt : bail perdu ou expiré, échéance atteinte ; résultat abandonné) et, son enfant, celui du handler (aussi annulé seul par la demande ; résultat remonté). L'arrêt du worker (F022) annule le jeton du handler et rend le job, sans abandonner le rapport.

## 5. Worker CSV (`csv.transform`)

Traite un fichier CSV en flux (crate `csv`), sans le charger en mémoire : l'artefact d'entrée est lu enregistrement par enregistrement et la sortie téléversée au fur et à mesure dans un nouvel artefact. Le parseur étant synchrone, la transformation tourne dans `spawn_blocking`, les artefacts lui étant passés par `SyncIoBridge` ; elle vérifie le jeton d'annulation toutes les 1 024 lignes, et rapporte au même rythme sa progression (F021), puis une dernière fois à la fin de l'entrée : fraction = octets d'entrée lus (BOM compris, avec ce que le lecteur a mis en tampon) / taille de l'artefact d'entrée (`Content-Length` de `GET /artifacts/{id}`, soit son `size_bytes` ; 1,0 pour une entrée vide, fraction absente si la taille est inconnue), message `"<n> rows read"`. Mémoire mesurée : ~23 Mo de pic résident pour un fichier de 1 Go (test `memory`).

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

Format d'entrée : `delimiter` (un caractère ASCII autre que `"`, CR et LF ; `,` par défaut), `hasHeader` (`true` par défaut), `encoding` (`utf-8` seulement). Guillemets RFC 4180 (`""` dans un champ entre guillemets) ; fins de ligne CRLF ou LF (CR seul est lu, mais les numéros de ligne des erreurs ne comptent que les LF) ; BOM UTF-8 ignoré. Sans en-tête, les colonnes s'appellent `column1`, `column2`… (nombre de champs de la première ligne). Toutes les lignes doivent avoir le nombre de champs de la première.

Opérations, appliquées dans l'ordre, chacune sur les colonnes laissées par les précédentes (une colonne renommée ne répond plus à son ancien nom, une colonne retirée par `select` n'existe plus) ; les filtres se cumulent (et) :

| `op` | Paramètres | Effet |
|---|---|---|
| `select` | `columns` : liste non vide, sans doublon | Garde et ordonne ces colonnes. |
| `rename` | `from`, `to` | Renomme une colonne ; `to` ne doit pas être le nom d'une autre colonne. |
| `filter` | `column` + exactement un de `equals`, `notEquals`, `contains` (texte), `isEmpty` (booléen) | Garde les lignes satisfaisant la condition (comparaison textuelle exacte, sensible à la casse). |

Sortie : artefact `text/csv; charset=utf-8` nommé `output.csv`, toujours avec en-tête, délimiteur `output.delimiter` (celui de l'entrée par défaut), guillemets seulement si nécessaire, fins de ligne CRLF. Les valeurs des champs (délimiteurs, guillemets, sauts de ligne compris) sont préservées à l'identique. Une entrée vide donne une sortie vide. `rowsIn` / `rowsOut` comptent les lignes de données, en-tête exclu.

Erreurs (code de `FailJob`) :

| Code | Type | Cas |
|---|---|---|
| `invalid_payload` | `Fatal` | Payload mal formé ou champ inconnu, délimiteur ou encodage refusé, `input` qui n'est pas `artifact://{id}`. |
| `unknown_operation` | `Fatal` | `op` autre que `select`, `rename`, `filter`. |
| `unknown_column` | `Fatal` | Colonne absente à l'étape de l'opération (le message liste les colonnes disponibles). |
| `duplicate_column` | `Fatal` | Nom en double dans l'en-tête, ou `rename` vers un nom existant. |
| `malformed_csv` | `Fatal` | Ligne au nombre de champs différent ; numéro de ligne (physique, à partir de 1) dans le message. |
| `invalid_encoding` | `Fatal` | UTF-8 invalide ; numéro de ligne dans le message. |
| `input_not_found` | `Fatal` | Artefact d'entrée inconnu (`404`). |
| `input_read_failed` / `output_write_failed` | `Retryable` (`Fatal` si le Control Plane refuse la requête : `4xx` hors `408`/`429`) | Lecture de l'entrée ou téléversement de la sortie en échec. |
| `cancelled` | `Retryable` | Tentative annulée : bail perdu ou arrêt du worker (résultat abandonné par le SDK, qui rend le job en `worker_shutdown` à l'arrêt, F022), ou job annulé par le client (le SDK l'envoie en `FailJob CANCELLED`, F019). |

Idempotence : chaque tentative crée son propre artefact de sortie, l'entrée n'est jamais modifiée ; une tentative rejouée produit un nouvel artefact identique, et seul celui de la tentative gagnante est référencé par le résultat. En cas d'échec, le téléversement est interrompu : aucun artefact n'est créé. Les sorties des tentatives perdues restent orphelines jusqu'à leur purge (F029).

## 6. Configuration

| Variable | Défaut | Rôle |
|---|---|---|
| `FORGE_CONTROL_PLANE_URL` | — | URL gRPC du Control Plane, en `https://` ([ADR-0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md)). |
| `FORGE_CONTROL_PLANE_CA_CERT` | — | Chemin d'un certificat PEM à approuver en plus des racines du système (certificat de développement, PKI interne). Un système sans aucune racine (image de conteneur minimale, comme celle du worker CSV) n'approuve que ce certificat. |
| `FORGE_WORKER_ID` | hostname + pid | Identifiant stable du worker. |
| `FORGE_WORKER_CONCURRENCY` | nb CPU | Nombre de jobs simultanés. |
| `FORGE_CANCEL_GRACE` | `10s` | Délai laissé à un handler pour rendre la main après l'annulation de son job par le client (F019) ; au-delà, sa tâche est abandonnée. `0s` = abandon immédiat. |
| `FORGE_SHUTDOWN_GRACE` | `30s` | Délai laissé aux jobs en cours pour se terminer après SIGTERM ou SIGINT (F022) ; au-delà, ils sont rendus au Control Plane (`worker_shutdown`). `0s` = rendus aussitôt. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | — | Export OpenTelemetry (F024). |

Une variable vide vaut absente. `FORGE_CONTROL_PLANE_URL` doit être une origine `https://hôte:port` (ni `http://`, ni chemin) ; `FORGE_WORKER_ID` compte 1 à 128 caractères ASCII imprimables (l'identifiant par défaut est réduit à ces caractères) ; `FORGE_WORKER_CONCURRENCY` est un entier ≥ 1 ; `FORGE_CANCEL_GRACE` et `FORGE_SHUTDOWN_GRACE` sont un entier suivi de son unité, `ms`, `s`, `m` ou `h` (`500ms`, `10s`). TLS : `rustls` avec le fournisseur cryptographique `ring` pour le gRPC (`tonic`) comme pour les artefacts (`reqwest`) ; `ring::default_provider` est déprécié depuis rustls 0.23.48 (pas d'échange de clés post-quantique) : passer à `aws-lc-rs` est une décision à part (compilation C avec CMake).

## 7. Déploiement

L'orchestrateur envoie SIGTERM puis, après son propre délai, SIGKILL : ce délai doit dépasser `FORGE_SHUTDOWN_GRACE` de quoi rendre les jobs restants et se désenregistrer, soit au moins 10 s de plus (F022) :

- docker-compose : `stop_grace_period` du service (40 s pour le worker CSV de [deploy/docker-compose.yml](../../deploy/docker-compose.yml), avec le délai de grâce par défaut de 30 s) ;
- Kubernetes : `terminationGracePeriodSeconds` du pod (par exemple 40 pour 30 s de grâce), sans `preStop` qui retarderait le signal.

Un worker tué avant la fin de son arrêt laisse ses baux expirer : ses jobs sont repris par le reaper (F016), comme après un plantage.
