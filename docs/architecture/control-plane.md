# Control Plane (.NET)

## 1. Rôle

Autorité centrale : il accepte les jobs, les persiste, les attribue aux workers par bail, valide les transitions d'état et expose l'état aux applications clientes. Il est **sans état en mémoire** : tout l'état vit dans PostgreSQL, ce qui permet plusieurs instances actives derrière un load balancer.

## 2. Découpage en projets

```mermaid
flowchart TB
    Api["Forge.Api<br/>hôte ASP.NET Core"] --> App["Forge.Application<br/>cas d'usage"]
    Api --> Infra["Forge.Infrastructure<br/>Npgsql/EF Core, stockage, horloge"]
    Infra --> App
    App --> Dom["Forge.Domain<br/>Job, Attempt, Lease, règles"]
```

| Projet | Contenu | Dépend de |
|---|---|---|
| `Forge.Domain` | Agrégat `Job` (machine à états, tentatives, bail), `JobType`, `Artifact`, `Worker`, erreurs métier, politique de retry. Aucune dépendance technique. | — |
| `Forge.Application` | Cas d'usage : `SubmitJob`, `GetJob`, `ListJobs`, `CancelJob`, `RegisterWorker`, `LeaseJobs`, `Heartbeat`, `CompleteJob`, `FailJob`, `ReapExpiredLeases`, `ListJobTypes` ; catalogue des types `JobTypeCatalog`. Interfaces des ports (`IForgeDbContext`, `IJobQueue`, `IArtifactStore`, `IClock`, `IRandom`). | Domain, `Microsoft.EntityFrameworkCore` |
| `Forge.Infrastructure` | Implémentations PostgreSQL (EF Core + SQL explicite pour la prise de bail), `LISTEN/NOTIFY`, stockage d'artefacts (fichiers puis S3), migrations. | Application, Domain |
| `Forge.Api` | Endpoints REST (Minimal APIs), service gRPC `WorkerService`, `BackgroundService` (reaper des baux et des timeouts, liveness des workers), configuration, OpenTelemetry, health checks. | tous |

## 3. Interfaces exposées

Toutes les interfaces (REST, `/health`, gRPC) sont servies en **HTTPS sur un seul port**, HTTP/1.1 et HTTP/2 négociés par ALPN ; aucun endpoint en clair ([ADR-0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md)).

### 3.1 API publique REST (applications clientes)

Préfixe `/api/v1`, JSON, erreurs au format `application/problem+json` (RFC 9457). Détails dans [ADR-0008](../adr/0008-api-rest-soumission.md). Contrat OpenAPI 3.1 servi par `GET /openapi/v1.json` et publié dans [contracts/openapi/forge-api.v1.json](../../contracts/openapi/forge-api.v1.json) ; un test vérifie qu'ils sont identiques.

| Méthode | Route | Description |
|---|---|---|
| `POST` | `/jobs` | Soumettre un job. En-tête `Idempotency-Key` recommandé. → `202 Accepted` + `Location`. |
| `GET` | `/jobs/{id}` | État, progression, tentatives, résultat ou dernière erreur. |
| `GET` | `/jobs?type=&status=&errorCode=&retryOf=&cursor=` | Liste paginée (curseur) ; `?status=Failed` est la dead letter. |
| `POST` | `/jobs/{id}/retry` | Relancer un job `Failed` en créant un nouveau job lié (`retryOf`). → `202` + `Location`, ou `409` s'il n'est pas `Failed`. |
| `POST` | `/jobs/{id}/cancel` | Annuler un job (F019). → `202 { id, status, cancelRequested }`, ou `409` s'il est `Succeeded` ou `Failed`. |
| `POST` | `/artifacts` | Téléverser un fichier (flux). → `201 { id, uri, sizeBytes, sha256, contentType }`. |
| `GET` | `/artifacts/{id}` | Télécharger un fichier (flux), `ETag` = sha256. |
| `GET` | `/workers` | Workers enregistrés, leurs capacités et leur dernier signe de vie (diagnostic). |
| `GET` | `/job-types` | Catalogue des types de job, leurs paramètres et le nombre de workers en ligne par type. |

Soumission (F006, cas d'usage `SubmitJob`) :

- Champs : `type` (présent dans le catalogue, §7) et `payload` (objet JSON, au plus `maxPayloadBytes` du type) obligatoires ; `maxAttempts` (1 à `maxMaxAttempts` du type, défaut `defaultMaxAttempts`), `timeoutSeconds` (1–86 400 quel que soit le type, défaut `defaultTimeout` du type s'il en a un, sinon aucun), `labels` (≤ 20, clé de 1 à 63 caractères, valeur ≤ 256) facultatifs. Les nombres doivent être des nombres JSON (`"3"` est refusé).
- Type absent du catalogue (F014) : `400` avec `errors.type` et l'extension `code: "unknown_job_type"`, accompagné des autres erreurs vérifiables sans le type (payload non objet ou au-delà du plafond de 1 Mio, `timeoutSeconds`, `labels`, clé d'idempotence) ; `maxAttempts` n'est alors vérifié que contre son minimum. Les autres `400` n'ont pas d'extension `code`.
- Réponses : `202` + `Location` + `{ id, status, createdAt }` ; `400` avec `errors` par champ (noms camelCase, `Idempotency-Key` pour l'en-tête, `body` pour le corps entier) ; `409` si la clé d'idempotence a servi à une soumission différente (extension `jobId`) ; `415` si le corps n'est pas du JSON. Un JSON mal typé (texte au lieu d'un nombre…) est signalé seul, sans les autres erreurs du corps.
- `Idempotency-Key` (1 à 255 caractères ASCII imprimables ; vide = absent) : même clé et même soumission ⇒ `200` + job existant (même forme de réponse, statut courant) ; « même » compare `type`, `payload` en égalité JSON (ordre des clés, espaces et écriture des nombres ignorés), `maxAttempts`, `timeoutSeconds` et `labels`, valeurs par défaut du catalogue appliquées (changer un défaut du catalogue fait donc d'un rejeu qui omet le champ un `409`). La soumission est validée avant la recherche de la clé : un rejeu dont le type a quitté le catalogue reçoit `400`. Deux soumissions concurrentes de même clé : l'index unique `(client_id, idempotency_key)` n'en laisse passer qu'une, l'autre est traitée comme un rejeu.
- Le job est validé en base avant la réponse ; `client_id` vaut `anonymous` jusqu'à l'authentification (F023). Horodatages renvoyés à la microseconde (précision de PostgreSQL).

Consultation (F007, cas d'usage `GetJob` et `ListJobs`) :

- `GET /jobs/{id}` → `200` : `id`, `type`, `status`, `payload`, `labels`, `maxAttempts`, `timeoutSeconds`, `attemptCount`, `cancelRequested`, `retryOf` (job `Failed` dont ce job est la relance manuelle, F018 ; `null` pour un job soumis), `createdAt`, `availableAt` (si `Queued` : instant à partir duquel il peut être attribué, soumission ou prochaine tentative après un backoff, F017 ; `null` sinon), `startedAt`, `finishedAt`, `progress { value, message, updatedAt }` (F021 : dernière progression rapportée par le worker de la tentative courante, ou de la dernière une fois terminée ; `value` de 0,0 à 1,0 ou `null` si le worker n'a rapporté qu'un message, `message` ou `null`, `updatedAt` instant du heartbeat qui l'a apportée ; `progress` vaut `null` tant que le worker de cette tentative n'en a rapporté aucune, et est remis à `null` par chaque nouvelle tentative), `result` (si `Succeeded`), `error { code, message }` (si `Failed`) et `attempts[]` (`number`, `workerId`, `outcome`, `startedAt`, `finishedAt`, `error`) dans l'ordre. `404` problem+json pour un identifiant inconnu ou qui n'est pas un UUID.
- `GET /jobs?type=&status=&errorCode=&retryOf=&limit=&cursor=` → `200 { items, nextCursor }` : jobs du plus récent au plus ancien, résumés sans `payload`, `result`, message d'erreur ni `attempts` (`id`, `type`, `status`, `attemptCount`, `maxAttempts`, `labels`, `errorCode`, `createdAt`, `startedAt`, `finishedAt`). `errorCode` (F018) est le code de la dernière erreur du job quel que soit son statut (un job remis en file après un échec en a un), `null` s'il n'en a pas. Filtres combinables : `type`, `status` (nom exact du statut), `errorCode` (code exact de la dernière erreur, 1 à 128 caractères, sensible à la casse ; F018) et `retryOf` (UUID d'un job : ses relances, F018) ; `limit` de 1 à 100, défaut 20 ; un paramètre vide vaut absent ; `400` avec `errors` par paramètre s'il est invalide. Le filtre `errorCode` n'a pas d'index propre : combiné à `status=Failed`, il est servi par `ix_jobs_status_created_at` ; `retryOf` est servi par `ix_jobs_retry_of_job_id`.
- Pagination par clé (*keyset*) sur `(created_at, id)` décroissants, servie par les index `ix_jobs_created_at` et `ix_jobs_status_created_at` : `nextCursor` (null sur la dernière page) désigne le dernier job de la page, la page suivante reprend strictement après. Un job n'est donc listé qu'une fois quoi qu'on soumette pendant le parcours, et les jobs soumis après la première page n'apparaissent pas dans les suivantes. Le curseur est opaque (base64url de `created_at` et de l'identifiant, non signé) et se réutilise avec les mêmes filtres.
- Tous les champs sont toujours présents, `null` quand ils n'ont pas de valeur. Pas encore de restriction aux jobs du client (F023).

Dead letter et relance manuelle (F018, cas d'usage `RetryJob`) :

- La dead letter est l'ensemble des jobs `Failed`, sans table propre : `GET /jobs?status=Failed`, triable par cause avec `errorCode` (ex. `?status=Failed&errorCode=LeaseExpired`).
- `POST /jobs/{id}/retry` crée un **nouveau job** (décision Q1 de F018) : même `type`, `payload`, `labels`, `timeoutSeconds` (aucun si l'original n'en avait pas, même si le type a désormais un défaut) et `client_id` que l'original, `maxAttempts` de l'original sauf si le corps facultatif `{ "maxAttempts": n }` en donne un (corps absent, vide ou `{}` ⇒ celui de l'original). Le nouveau job porte `retryOf` = l'original, qui n'est pas modifié (`row_version` compris) et reste `Failed` : un état terminal reste définitif ([job-lifecycle.md](job-lifecycle.md#1-machine-à-états)).
- `RetryJob` lit l'original, construit un `SubmitJobCommand` (avec `RetryOf`) et passe par `SubmitJob` : validation contre le catalogue courant (type retiré ⇒ `400` `code: "unknown_job_type"` ; payload au-delà du `maxPayloadBytes` actuel ⇒ `400` `errors.payload` ; `maxAttempts`, donné ou hérité, au-delà du `maxMaxAttempts` actuel ⇒ `400` `errors.maxAttempts`) et idempotence de la soumission. `Idempotency-Key` : même relance (même original, même `maxAttempts` effectif) ⇒ `200` + job existant ; même clé pour une autre requête, soumission comprise ⇒ `409` (extension `jobId`). La clé est rangée sous le `client_id` du nouveau job, celui de l'original (`anonymous` jusqu'à F023). Sans clé, deux appels créent deux jobs.
- Réponses : `202` + `Location` + `{ id, status, createdAt }` ; `404` problem+json (identifiant inconnu ou qui n'est pas un UUID) ; `409` problem+json si l'original n'est pas `Failed`, avec l'extension `currentStatus` (statut courant ; `status` est le code HTTP en RFC 9457, décision Q4 de F018) ; `400` pour un corps invalide (JSON qui n'est pas un objet, `maxAttempts` qui n'est pas un entier JSON) ; `415` si un corps non vide n'est pas du JSON. Le corps et ses erreurs sont vérifiés avant l'existence du job.
- Chaque relance qui crée un job est journalisée en `Information` (`OriginalJobId`, `JobId`, catégorie `Forge.Api.Jobs.JobEndpoints`). Pas d'auteur ni de restriction aux jobs du client avant F023.

Annulation (F019, cas d'usage `CancelJob`, transition `Job.RequestCancel`) :

- `POST /jobs/{id}/cancel`, sans corps. Job `Queued` (y compris en attente de backoff, F017) ⇒ `Cancelled` aussitôt (`finishedAt` renseigné), il ne sera jamais attribué ; job `Running` ⇒ `cancelRequested = true`, il reste `Running` et son worker l'apprend à son prochain heartbeat ([worker-protocol.md §2.3](worker-protocol.md#23-heartbeat-f011)), puis l'issue qu'il remonte conclut le job ([job-lifecycle.md §5](job-lifecycle.md#5-annulation)).
- Idempotente : une demande répétée sur un job `Running` déjà marqué, ou sur un job déjà `Cancelled` (décision Q1 de F019), répond `202` sans rien modifier (`row_version` compris).
- Réponses : `202` + `Location` (le job) + `{ id, status, cancelRequested }`, statut après la demande (`Cancelled` ou `Running`) ; `404` problem+json (identifiant inconnu ou qui n'est pas un UUID) ; `409` problem+json pour un job `Succeeded` ou `Failed`, avec l'extension `currentStatus` (décision Q4 de F019, comme F018).
- Un conflit de concurrence (job attribué ou terminé pendant la demande) est repris depuis une nouvelle lecture (`OptimisticConcurrency`) : la demande s'applique au nouvel état.
- Chaque demande acceptée est journalisée en `Information` (`JobId`, `Status`, catégorie `Forge.Api.Jobs.JobEndpoints`). Pas de restriction aux jobs du client avant F023.

Artefacts (F008, cas d'usage `UploadArtifact` et `DownloadArtifact`, [ADR-0009](../adr/0009-donnees-volumineuses-par-reference.md)) :

- `POST /artifacts` : le corps est le contenu brut, lu en flux, de n'importe quel type (`Content-Type` stocké tel quel, `application/octet-stream` s'il est absent ; `400` s'il est mal formé ou dépasse 255 caractères). En-tête facultatif `X-Forge-Filename` : 1 à 255 caractères, sans `/`, `\`, caractère de contrôle, ni `.`/`..` (`400` sinon ; vide = absent). En-tête facultatif `X-Forge-Job-Id` (F013), envoyé par les workers : identifiant du job dont la tentative produit l'artefact, enregistré dans `artifacts.produced_by_job_id` ; `400` s'il n'est pas un UUID ou si aucun job ne le porte, vérifié avant la lecture du corps (vide = absent). → `201` + `Location` + `{ id, uri, sizeBytes, sha256, contentType }` ; `uri` vaut `artifact://{id}` (UUIDv7) et `sha256` est en hexadécimal minuscule. Erreurs `400` par en-tête (`Content-Type`, `X-Forge-Filename`, `X-Forge-Job-Id`). La réponse ne renvoie pas le job producteur.
- Taille maximale `Artifacts:MaxSizeBytes` (défaut 1 Gio) : `413` problem+json (extension `maxSizeBytes`) dès la lecture si `Content-Length` la dépasse, sinon dès que le flux la dépasse ; rien n'est conservé. La limite de corps de Kestrel (30 Mo par défaut) est levée pour cet endpoint.
- `GET /artifacts/{id}` → `200` en flux avec le `Content-Type` du téléversement, `Content-Length`, `ETag: "<sha256>"` (`If-None-Match` correspondant → `304`) et, si un nom de fichier a été donné, `Content-Disposition: attachment; filename=…; filename*=UTF-8''…`. `404` problem+json pour un identifiant inconnu ou qui n'est pas un UUID.
- Un artefact est immuable : ni modification ni suppression par l'API (purge : F029). Deux téléversements du même contenu font deux artefacts.
- Stockage : `IArtifactStore` (`Forge.Application`), implémenté par `FileSystemArtifactStore` sous `Artifacts:RootPath` (obligatoire, relatif à la racine de contenu de l'hôte ; inutile pour `Forge.Api migrate`). Le contenu est écrit dans `{racine}/.tmp/{id}.tmp` en calculant taille et SHA-256, vidé sur disque, puis renommé en `{racine}/{xx}/{id}` (`xx` : deux derniers chiffres hexadécimaux de l'identifiant) ; la ligne `artifacts` n'est insérée qu'ensuite. Une erreur, un dépassement ou une coupure du client supprime le temporaire ; un échec de l'insertion supprime le fichier final : un artefact visible a toujours son contenu complet. Les temporaires laissés par un plantage du Control Plane seront purgés par F029.

Workers (F009, cas d'usage `ListWorkers`) :

- `GET /workers` → `200 { items }` : tous les workers enregistrés, `Offline` compris, triés par `id` (ordre ordinal), sans filtre ni pagination. Chaque élément : `id`, `jobTypes`, `maxConcurrency`, `version`, `labels` (null s'il n'en a pas), `status` (`Online`, `Draining`, `Offline`), `registeredAt`, `lastHeartbeatAt`. Lecture seule : les workers s'enregistrent par le service gRPC (§3.2).

Types de job (F014, cas d'usage `ListJobTypes`) :

- `GET /job-types` → `200 { items }` : chaque type du catalogue (§7), trié par nom (ordre ordinal), avec `type`, `defaultMaxAttempts`, `maxMaxAttempts`, `defaultTimeoutSeconds` (null s'il n'y en a pas), `maxPayloadBytes` et `onlineWorkers` (workers au statut `Online` déclarant ce type ; informationnel, un worker arrêté sans se désenregistrer reste `Online`). Les types déclarés par des workers mais absents du catalogue ne sont pas listés.

Exemple de soumission :

```http
POST /api/v1/jobs
Idempotency-Key: 7f1c2e0a-order-42-export
Content-Type: application/json

{
  "type": "csv.transform",
  "payload": {
    "input": "artifact://01a26039-0f03-7177-b170-d9abf7b1041d",
    "operations": [
      { "op": "select", "columns": ["id", "name", "country"] },
      { "op": "filter", "column": "country", "equals": "FR" }
    ]
  },
  "maxAttempts": 3,
  "timeoutSeconds": 600,
  "labels": { "tenant": "billing" }
}
```

### 3.2 Service gRPC workers

Défini dans `contracts/proto/forge/v1/worker.proto` ; voir [worker-protocol.md](worker-protocol.md). Implémenté par `WorkerGrpcService` : `RegisterWorker` et `DeregisterWorker` depuis F009, `LeaseJobs` depuis F010, `Heartbeat`, `CompleteJob` et `FailJob` depuis F011, `DrainWorker` depuis F022, chacun par le cas d'usage du même nom.

- Durées renvoyées à l'enregistrement : section `Workers`, `LeaseDuration` (défaut 30 s) et `HeartbeatInterval` (défaut 10 s), au format `hh:mm:ss`. La même section porte `OfflineAfter` (défaut 30 s, F016, voir §6). Le démarrage échoue, en listant chaque valeur invalide (sections `Workers` et `LeaseReaper` ensemble, `TimingSettings`), si une durée est mal formée ou n'est pas positive, si le heartbeat n'est pas plus court que le bail ou si `OfflineAfter` n'est pas plus long que le heartbeat.
- `DrainWorker` (F022) passe le worker `Draining` par le domaine (`Worker.Drain`, `Online`/`Draining` → `Draining`), journalisé en `Information` ; `Offline` ou inconnu ⇒ `NOT_FOUND`. Le worker garde ses baux, ses heartbeats et ses rapports ; `LeaseJobs` ne lui attribue plus rien (§5). `RegisterWorker` le repasse `Online`, `DeregisterWorker` `Offline`.
- Enregistrements concurrents d'un même `worker_id` inconnu : la clé primaire n'en laisse passer qu'une insertion, les autres sont rejouées en réenregistrement. Pas de concurrence optimiste sur `workers` : le dernier enregistrement gagne.
- `Heartbeat`, `CompleteJob` et `FailJob` (F011) retrouvent le job par sa tentative (`job_attempts.lease_id`, clé primaire), puis appliquent la transition du domaine (`ExtendLease`, `Complete`, `Fail`), qui porte le fencing et l'idempotence. Un conflit de concurrence optimiste (par exemple un heartbeat pendant la fin d'un de ses jobs) est repris depuis une nouvelle lecture, jusqu'à 5 essais (`OptimisticConcurrency`).

## 4. Persistance

- `ForgeDbContext` (EF Core + Npgsql, noms en snake_case) et ses migrations vivent dans `Forge.Infrastructure/Persistence`. Il mappe directement l'agrégat `Job` et ses `Attempt` en fluent API ; il n'y a ni classes de persistance ni repository ([ADR-0014](../adr/0014-ef-core-mappe-le-domaine-sans-repository.md)).
- Les cas d'usage passent par `IForgeDbContext` (déclaré dans `Forge.Application`, une instance par portée) : `Jobs` pour lire et ajouter (LINQ), `SaveChangesAsync` pour valider en une transaction. Un job est toujours chargé avec ses tentatives. Concurrence optimiste sur `row_version` : un job modifié en base depuis sa lecture fait échouer la sauvegarde (`DbUpdateConcurrencyException`), et l'opération est à reprendre depuis une nouvelle lecture.
- Chaîne de connexion : `ConnectionStrings__Forge` (obligatoire au démarrage).
- Migrations : appliquées au démarrage en `Development` ; ailleurs, `Forge.Api migrate` les applique puis s'arrête. Détails du schéma : [data-model.md](data-model.md).

## 5. Attribution des jobs

Cas d'usage `LeaseJobs` (F010), derrière le port `IJobQueue` (`Forge.Application/Jobs`) implémenté par `PostgresJobQueue` et `JobNotificationListener` (`Forge.Infrastructure/Persistence`) :

- Les workers appellent `LeaseJobs` en **long polling** (attente max 20 s, `LeaseJobs.MaxWaitTimeout`).
- La requête de prise de bail sélectionne les jobs `Queued`, `available_at <=` maintenant, d'un type déclaré par le worker, triés par `priority DESC, available_at ASC`, avec `FOR UPDATE SKIP LOCKED`, puis les passe en `Running` par le domaine (`Job.Lease`) dans la même transaction ([data-model.md §3](data-model.md#3-requête-de-prise-de-bail-f010)). Au plus `min(max_jobs, max_concurrency du worker)` jobs.
- Pour éviter le polling de la base, chaque insertion émet `NOTIFY forge_jobs, '<job_type>'` (émis par `ForgeDbContext` dans la transaction de l'insertion, donc délivré après le commit, depuis F006).
- **Une seule connexion d'écoute par instance** : `JobNotificationListener` (singleton) tient une connexion dédiée hors pool (`Pooling=false`, `application_name = forge-job-listener`, keepalive 15 s), ouverte au premier appel en attente, et réveille en mémoire les appels en attente sur le type notifié. Une connexion du pool ne convient pas : rendue au pool, elle garderait son `LISTEN` et mettrait les notifications en tampon pour son prochain utilisateur. Connexion perdue : nouvelle tentative après 1 s, délai doublé jusqu'à 30 s ; à la reconnexion, tous les appels en attente sont réveillés (des notifications ont pu être perdues).
- Un appel en attente ne retient **aucune connexion PostgreSQL** : il s'abonne avant de chercher des jobs (aucune notification n'est manquée entre la recherche et l'attente), puis alterne recherche et attente du signal, au plus 1 s (`LeaseJobs.RescanInterval`) : ce re-scan couvre les notifications perdues et les jobs différés. L'annulation de l'appel (deadline gRPC, coupure) met fin à l'attente aussitôt.
- Des jobs pris juste avant l'annulation d'un appel restent `Running` sans worker : ils sont repris à l'expiration du bail par le `LeaseReaper` (F016, §6).
- **Worker en drain** (F022) : un worker `Draining` reçoit aussitôt une liste vide. Pendant l'attente, le statut du worker est relu à chaque re-scan (et à chaque réveil), avant de chercher des jobs : un worker passé `Draining` entre-temps, par n'importe quelle instance, reçoit une liste vide au plus 1 s après ; passé `Offline`, `NOT_FOUND`. Un drain enregistré pendant la prise de bail elle-même peut laisser partir un dernier job : le SDK l'exécute comme les autres.

## 6. Tâches de fond

| Tâche | Fréquence | Rôle | Depuis |
|---|---|---|---|
| `LeaseReaper` | `LeaseReaper:Interval` (5 s) | Baux expirés → tentative `LeaseExpired`, ou `Timeout` si le bail avait atteint l'échéance de la tentative (F020) ; job remis en file ou terminé. | F016 |
| `WorkerLivenessTracker` | 15 s | Marque `Offline` les workers sans heartbeat depuis plus de `Workers:OfflineAfter` (30 s). Informationnel (les baux font foi). | F016 |

Chaque tâche est un `BackgroundService` de `Forge.Api` (`BackgroundTasks/`, base `PeriodicBackgroundTask`) qui lance un passage par période, la première fois une période après le démarrage, dans un scope DI propre, en appelant un cas d'usage de `Forge.Application`. Un passage en échec (PostgreSQL indisponible…) est journalisé en `Error` et le suivant a lieu normalement : une tâche de fond n'arrête jamais l'hôte. La commande `migrate` ne les démarre pas.

**`LeaseReaper` (F016).** Cas d'usage `ReapExpiredLeases`, derrière `IJobQueue.ExpireLeasesAsync` (`PostgresJobQueue`). Un passage prend l'instant courant une fois (horloge injectée) et traite les jobs `Running` dont le bail est échu à cet instant (`lease_expires_at <= now`, même règle que le fencing), du plus anciennement échu au plus récent, par lots de `LeaseReaper:BatchSize` (100) ; il enchaîne les lots tant qu'un lot est plein. Un lot est une transaction : `SELECT id … ORDER BY lease_expires_at, id LIMIT @batch FOR UPDATE SKIP LOCKED` (index partiel `ix_jobs_running_lease_expires_at`), chargement EF Core avec les tentatives, `Job.ExpireLease(now, retryPolicy, tirage)`, `SaveChanges`, commit. Chaque expiration est journalisée en `Warning` (`JobId`, `LeaseId`, `WorkerId`, `Attempt`, `Status`), avec un message propre aux timeouts.

**Timeouts (F020).** Pas de tâche `TimeoutEnforcer` : le bail d'une tentative est plafonné à son échéance (début + `timeout`, [job-lifecycle.md §6](job-lifecycle.md#6-timeout-dexécution)), si bien qu'une tentative qui l'atteint a un bail échu que le `LeaseReaper` conclut au passage suivant, par l'issue `Timeout` (`ExpiredLease.Outcome`). Ni nouvel index ni migration : `lease_expires_at <= now` couvre les échéances. Le job remis en file (`available_at` = instant du passage + backoff de la tentative expirée, F017) est repris au plus tard au re-scan de `LeaseJobs` qui suit (§5), sans `NOTIFY` : un job est donc repris au plus `lease_duration` + `Interval` + backoff + 1 s après le dernier heartbeat de son worker.

Concurrence : plusieurs instances peuvent faire tourner le reaper en même temps ; les lignes verrouillées par l'une sont sautées par l'autre, chaque bail n'est expiré qu'une fois. Un heartbeat, un `CompleteJob` ou un `FailJob` concurrent sur un job verrouillé attend le commit, échoue sur `row_version` puis relit le job (`OptimisticConcurrency`) : bail perdu, `FAILED_PRECONDITION`. Le verrou rend ce conflit impossible côté reaper ; si un lot échoue malgré tout, il est annulé en entier et ses jobs sont repris au passage suivant.

**`WorkerLivenessTracker` (F016).** Cas d'usage `MarkSilentWorkersOffline` : les workers `Online` ou `Draining` dont `last_heartbeat_at` est antérieur à `now - Workers:OfflineAfter` passent `Offline` par le domaine (`Worker.GoOfflineIfSilent`), journalisé en `Information`. Leurs jobs ne sont pas touchés. Un tel worker qui rappelle reçoit `NOT_FOUND` et se réenregistre ; `GET /workers` et `onlineWorkers` de `GET /job-types` ne le comptent plus. La table `workers` n'a pas de concurrence optimiste : un worker qui se réenregistre pendant l'enregistrement d'un passage peut repasser `Offline` aussitôt ; son appel suivant reçoit `NOT_FOUND` et il se réenregistre encore.

## 7. Configuration des types de job

Un catalogue (fichier de configuration au MVP, section `JobTypes`, F014) définit par `JobType` : `maxAttempts` par défaut et maximal, `timeout` par défaut, taille maximale de payload. Un job dont le type est inconnu du catalogue est **refusé** à la soumission (`400`, `unknown_job_type`), ce qui évite les jobs orphelins sans worker. Un worker qui déclare un type absent est enregistré quand même, mais `RegisterWorker` le lui signale dans `unknown_job_types` (le SDK journalise un avertissement, le Control Plane aussi).

```json
"JobTypes": {
  "csv.transform": { "defaultMaxAttempts": 3, "maxMaxAttempts": 10, "defaultTimeout": "00:10:00", "maxPayloadBytes": 65536 }
}
```

- `defaultMaxAttempts`, `maxMaxAttempts` et `maxPayloadBytes` sont obligatoires, `defaultTimeout` facultatif (aucun timeout par défaut sans lui).
- Le Control Plane refuse de démarrer, en listant chaque problème, sur un catalogue vide ou une entrée incohérente : nom qui n'est pas un `JobType`, valeur manquante, `maxMaxAttempts` < 1, `defaultMaxAttempts` hors de 1–`maxMaxAttempts`, `defaultTimeout` qui n'est pas un nombre entier de secondes entre 1 s et 24 h, `maxPayloadBytes` hors de 1 octet–1 Mio (plafond de [ADR-0009](../adr/0009-donnees-volumineuses-par-reference.md)). `Forge.Api migrate` ne lit pas le catalogue.
- Le catalogue est lu au démarrage : le modifier demande un redémarrage. Par variable d'environnement : `JobTypes__csv.transform__maxPayloadBytes`.
