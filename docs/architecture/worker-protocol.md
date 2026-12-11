# Protocole worker ↔ Control Plane

> La source de vérité est [`contracts/proto/forge/v1/worker.proto`](../../contracts/proto/forge/v1/worker.proto) ; l'extrait ci-dessous en donne la forme. En cas d'écart, le `.proto` fait foi.

## 1. Principes

- gRPC sur HTTP/2 **chiffré par TLS**, sur le même port HTTPS que l'API REST ([ADR-0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md)), appels **unaires** ([ADR-0004](../adr/0004-grpc-protobuf-workers.md)). Pas de stream bidirectionnel au MVP : plus simple à équilibrer, déboguer et rendre robuste aux coupures.
- Le worker **initie** tous les appels ([ADR-0005](../adr/0005-modele-pull-avec-bail.md)).
- Chaque opération sur un job porte le `lease_id` de la tentative : c'est le **jeton de fencing**.
- Le contexte de trace W3C (`traceparent`) est propagé dans les métadonnées gRPC, et celui de la soumission d'origine est transmis avec le job.
- Les fichiers (artefacts) transitent par l'API REST `/api/v1/artifacts` en flux HTTP, pas par gRPC.

## 2. Service

```protobuf
syntax = "proto3";
package forge.v1;

service WorkerService {
  rpc RegisterWorker(RegisterWorkerRequest) returns (RegisterWorkerResponse);
  rpc LeaseJobs(LeaseJobsRequest)           returns (LeaseJobsResponse);
  rpc Heartbeat(HeartbeatRequest)           returns (HeartbeatResponse);
  rpc CompleteJob(CompleteJobRequest)       returns (CompleteJobResponse);
  rpc FailJob(FailJobRequest)               returns (FailJobResponse);
  rpc DeregisterWorker(DeregisterWorkerRequest) returns (DeregisterWorkerResponse);
  rpc DrainWorker(DrainWorkerRequest)       returns (DrainWorkerResponse);       // F022
}

message RegisterWorkerRequest {
  string worker_id = 1;
  repeated string job_types = 2;     // capacités
  uint32 max_concurrency = 3;
  string version = 4;                // version du binaire worker
  map<string, string> labels = 5;    // ex. zone, os
}
message RegisterWorkerResponse {
  google.protobuf.Duration lease_duration = 1;      // ex. 30 s
  google.protobuf.Duration heartbeat_interval = 2;  // ex. 10 s
  repeated string unknown_job_types = 3;            // types absents du catalogue
}

message LeaseJobsRequest {
  string worker_id = 1;
  uint32 max_jobs = 2;                       // slots libres
  google.protobuf.Duration wait_timeout = 3; // long poll, plafonné côté serveur
}
message LeaseJobsResponse { repeated LeasedJob jobs = 1; }

message LeasedJob {
  string job_id = 1;
  string job_type = 2;
  string lease_id = 3;
  uint32 attempt = 4;
  google.protobuf.Timestamp lease_expires_at = 5;
  google.protobuf.Timestamp deadline = 6;     // timeout d'exécution
  google.protobuf.Struct payload = 7;
  map<string, string> trace_context = 8;      // traceparent d'origine
}

message HeartbeatRequest {
  string worker_id = 1;
  repeated LeaseProgress leases = 2;
}
message LeaseProgress {
  string lease_id = 1;
  optional float progress = 2;               // 0.0 – 1.0
  optional string message = 3;
}
message HeartbeatResponse {
  google.protobuf.Timestamp extended_until = 1;
  repeated string cancel_requested = 2;      // lease_id à annuler
  repeated string lost = 3;                  // lease_id inconnus / expirés → abandonner
}

message CompleteJobRequest {
  string lease_id = 1;
  google.protobuf.Struct result = 2;
}
message CompleteJobResponse {}

message FailJobRequest {
  string lease_id = 1;
  FailureKind kind = 2;
  string error_code = 3;
  string error_message = 4;
}
enum FailureKind {
  FAILURE_KIND_UNSPECIFIED = 0;
  FAILURE_KIND_RETRYABLE = 1;
  FAILURE_KIND_FATAL = 2;
  FAILURE_KIND_CANCELLED = 3;   // confirmation d'annulation
}
message FailJobResponse {}

message DeregisterWorkerRequest { string worker_id = 1; }
message DeregisterWorkerResponse {}

message DrainWorkerRequest { string worker_id = 1; }
message DrainWorkerResponse {}
```

### 2.1 Enregistrement (F009)

- `RegisterWorker` crée le worker ou, pour un `worker_id` déjà connu (redémarrage), remplace ses capacités, `max_concurrency`, `version` et `labels`. Dans les deux cas le worker passe `Online`, et `registered_at` comme `last_heartbeat_at` prennent l'instant de l'enregistrement. La réponse porte `lease_duration` et `heartbeat_interval` (configuration du Control Plane) , et `unknown_job_types` les types déclarés absents du catalogue du Control Plane (F014), dans l'ordre de déclaration et sans doublon. Ces types ne bloquent pas l'enregistrement : aucun job ne peut en être soumis, le worker journalise un avertissement et démarre.
- Règles, toutes signalées ensemble en `INVALID_ARGUMENT` (détail `champ: message; …`) : `worker_id` de 1 à 128 caractères ASCII imprimables, pas uniquement des espaces ; au moins un `job_types`, chacun au format `domaine.action[.vN]` (doublons fusionnés, ordre de déclaration conservé) ; `max_concurrency` ≥ 1 ; `labels` aux bornes des labels de job (≤ 20, clé de 1 à 63 caractères, valeur ≤ 256). `version` est libre, vide permise.
- `DeregisterWorker` passe le worker `Offline` sans libérer ses baux : ils expirent (F016). Le rejouer réussit ; un `worker_id` jamais enregistré ⇒ `NOT_FOUND`, un `worker_id` invalide ⇒ `INVALID_ARGUMENT`.
- Un worker sans signe de vie (enregistrement ou heartbeat) depuis plus de `Workers:OfflineAfter` (30 s, soit 3 heartbeats) est passé `Offline` par le `WorkerLivenessTracker` du Control Plane (F016) ; ses baux ne sont pas touchés et expirent. Ses appels suivants (`Heartbeat`, `LeaseJobs`) reçoivent `NOT_FOUND` : il se réenregistre, comme le fait le SDK (F012).

### 2.2 Prise de bail (F010)

- `LeaseJobs` attribue au worker au plus `max_jobs` jobs `Queued` de ses types déclarés, plafonné sans erreur à son `max_concurrency`, du plus prioritaire au plus anciennement disponible. Chaque job reçu est `Running` sous un nouveau bail : `lease_id` (UUIDv7, jeton de fencing), `attempt` (rang de la tentative, à partir de 1), `lease_expires_at` (début de la tentative + `lease_duration`, plafonné à `deadline`), `deadline` (échéance de la tentative : son début + timeout du job ; absent si le job n'a pas de timeout, [job-lifecycle.md §6](job-lifecycle.md#6-timeout-dexécution)), `payload` (l'objet JSON soumis ; les nombres d'un `Struct` sont des doubles, un entier au-delà de 2⁵³ perd sa précision) ; `trace_context` reste vide jusqu'à F024.
- Sans job disponible, l'appel attend jusqu'à `wait_timeout`, plafonné à 20 s, puis renvoie une liste vide ; `wait_timeout` absent ou nul : réponse immédiate. Un job soumis pendant l'attente est remis en moins de 500 ms.
- Un worker `Draining` (§2.5) ne reçoit aucun job : l'appel répond aussitôt par une liste vide, et une attente en cours se termine vide au plus tard au re-scan suivant (1 s) une fois le worker passé `Draining`, quelle que soit l'instance du Control Plane qui a reçu `DrainWorker`.
- Erreurs : `worker_id` jamais enregistré ou worker `Offline` (désenregistré), à l'entrée ou à un re-scan de l'attente ⇒ `NOT_FOUND` (se réenregistrer) ; `worker_id` invalide, `max_jobs = 0`, `wait_timeout` négatif ou mal formé ⇒ `INVALID_ARGUMENT` (toutes les règles ensemble, comme `RegisterWorker`).
- Un appel annulé (deadline) se termine aussitôt côté serveur ; il est sans effet s'il n'avait encore pris aucun job, sinon les jobs pris expirent avec leur bail (F016). Garder une deadline d'appel supérieure à `wait_timeout`.

### 2.3 Heartbeat (F011)

- Un seul `Heartbeat` par worker pour tous ses baux, toutes les `heartbeat_interval`. Chaque bail encore détenu (bail courant et non expiré d'un job `Running`, accordé à ce worker) est prolongé jusqu'à l'instant du heartbeat + `lease_duration` (jamais raccourci), sans dépasser l'échéance (`deadline`) de sa tentative (F020) ; `extended_until` porte l'échéance commune instant du heartbeat + `lease_duration`, absent si aucun bail n'est prolongé (liste vide comprise) : un bail plafonné expire plus tôt, ce que le worker sait par `deadline`. Après l'échéance, le bail figure dans `lost`.
- `lost` liste, tels qu'envoyés et dans l'ordre de la requête (doublons fusionnés), les `lease_id` mal formés, inconnus, expirés, d'une tentative terminée ou détenus par un autre worker : le worker abandonne le travail et son résultat. Aucun n'est prolongé.
- `cancel_requested` (F019) liste, tels qu'envoyés et dans l'ordre de la requête, les `lease_id` prolongés par ce heartbeat dont le job porte `cancel_requested` (annulation demandée par le client) : le worker doit arrêter la tentative et rendre compte de son issue ([job-lifecycle.md §5](job-lifecycle.md#5-annulation)). Le bail reste prolongé, pour que le worker s'arrête proprement, et le `lease_id` est renvoyé à chaque heartbeat tant que la tentative n'est pas terminée. Un bail perdu n'y figure jamais.
- Progression (F021) : `progress` (0,0 à 1,0) et `message` d'un bail prolongé sont enregistrés sur le job, à l'instant du heartbeat, dans la même écriture que la prolongation ; un champ absent laisse sa valeur précédente inchangée. Une progression invalide ne fait jamais échouer le heartbeat : NaN ignoré, valeur ramenée dans [0, 1], message tronqué à 512 caractères (points de code). La progression d'un bail dans `lost` est ignorée ; pour un `lease_id` répété, seule la première entrée compte. Le SDK n'envoie une progression que si elle a changé depuis le dernier heartbeat qui a prolongé le bail.
- Le heartbeat met à jour `last_heartbeat_at` du worker, même sans bail.
- Erreurs : `worker_id` jamais enregistré ou worker `Offline` ⇒ `NOT_FOUND` (aucun bail prolongé, se réenregistrer) ; `worker_id` invalide ⇒ `INVALID_ARGUMENT`.

### 2.4 Issue d'une tentative (F011)

- `CompleteJob` sous le bail courant et non expiré : job et tentative `Succeeded`, `result` enregistré (absent ⇒ objet vide `{}`). Le résultat est plafonné à 1 Mio (JSON UTF-8 compact) : au-delà, le worker le dépose en artefact et renvoie sa référence `artifact://…` ([ADR-0009](../adr/0009-donnees-volumineuses-par-reference.md)). Les nombres NaN et infinis d'un `Struct` sont enregistrés comme les chaînes `"NaN"`, `"Infinity"`, `"-Infinity"`.
- `FailJob` sous le bail courant et non expiré : la tentative prend l'issue `kind` et l'erreur (`error_code`, `error_message`), qui devient la dernière erreur du job. `RETRYABLE` ⇒ job remis en file après un backoff exponentiel (`available_at` = maintenant + délai, [job-lifecycle.md §2](job-lifecycle.md#2-tentatives-et-retries), F017) s'il reste des tentatives, sinon `Failed` ; `FATAL` ⇒ `Failed` ; `CANCELLED` n'est accepté qu'après une demande d'annulation (F019), sinon `FAILED_PRECONDITION`. Le message est tronqué à 4 096 caractères.
- Validation (`INVALID_ARGUMENT`, toutes les règles ensemble, job inchangé) : `lease_id` qui n'est pas un UUID (`xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx`), `result` de plus de 1 Mio ou contenant une valeur sans type, `kind` absent ou inconnu, `error_code` vide ou de plus de 128 caractères.
- Fencing et idempotence : voir §3. Rejouer le même appel sous le même `lease_id` avec la même issue réussit sans nouvelle transition (le résultat et l'erreur enregistrés la première fois sont conservés) ; une autre issue sous ce bail, un bail expiré, obsolète ou inconnu ⇒ `FAILED_PRECONDITION`, job inchangé.

### 2.5 Arrêt gracieux : drain (F022)

- `DrainWorker` passe le worker `Draining` : il ne reçoit plus de job (§2.2) et termine ceux qu'il détient ; `Heartbeat`, `CompleteJob` et `FailJob` fonctionnent normalement. Le rejouer réussit ; un `worker_id` jamais enregistré ou `Offline` ⇒ `NOT_FOUND`, un `worker_id` invalide ⇒ `INVALID_ARGUMENT`.
- `RegisterWorker` (redémarrage) repasse un worker `Draining` à `Online` ; `DeregisterWorker` le passe `Offline` ; sans signe de vie, il passe `Offline` comme un worker `Online` (§2.1).
- Ajout rétrocompatible au protocole `v1` (§4) : un worker qui n'appelle pas `DrainWorker` s'arrête comme avant, ses baux expirent.
- Un job que le worker rend à la fin de son délai d'arrêt l'est par `FailJob RETRYABLE` code `worker_shutdown` : la tentative compte et le job repart après le backoff (décision Q2 de [F022](../features/F022-arret-gracieux-drain-workers.md#questions--décisions)). Côté SDK : [execution-plane.md §4](execution-plane.md#4-boucle-dexécution-du-sdk).

## 3. Codes d'erreur

| Situation | Code gRPC | Réaction du worker |
|---|---|---|
| `lease_id` inconnu, expiré ou d'une tentative obsolète | `FAILED_PRECONDITION` | Abandonner le résultat, ne pas réessayer. |
| Worker non enregistré | `NOT_FOUND` | Se réenregistrer. |
| Control Plane indisponible | `UNAVAILABLE` | Réessayer avec backoff. |
| Requête invalide | `INVALID_ARGUMENT` | Bug : journaliser, ne pas réessayer. |
| Authentification (post-MVP) | `UNAUTHENTICATED` | Arrêt du worker. |

`CompleteJob` et `FailJob` sont **idempotents** : rejouer le même appel avec le même `lease_id` après une coupure réseau renvoie succès si la transition a déjà été appliquée.

## 4. Compatibilité

- Package versionné `forge.v1`. Ajouts de champs et de RPC autorisés ; renommage, suppression et réutilisation de numéros interdits.
- Un changement incompatible crée `forge.v2`, servi en parallèle de `v1` le temps de migrer les workers.
- Contrôle automatique en CI : `buf lint` et `buf breaking` contre la branche principale (workflow `contracts`). En local : voir [contracts/README.md](../../contracts/README.md).
