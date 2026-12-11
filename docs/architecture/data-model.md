# Modèle de données (PostgreSQL)

> Les migrations EF Core de `control-plane/src/Forge.Infrastructure/Persistence/Migrations` font foi ([F005](../features/F005-persistance-postgresql.md)). Tables `jobs`, `job_attempts` et `workers` créées par F005 ; `artifacts` par F008 ; `workers` portée par l'entité `Worker` depuis F009.

## 1. Schéma

```mermaid
erDiagram
    jobs ||--o{ job_attempts : "a"
    workers ||--o{ job_attempts : "exécute"
    artifacts }o--o| jobs : "produit par"
    jobs }o--o| jobs : "relance de"

    jobs {
        uuid id PK "UUIDv7"
        text job_type
        text status "Queued|Running|Succeeded|Failed|Cancelled"
        jsonb payload
        jsonb result
        int priority
        int attempt_count
        int max_attempts
        interval timeout
        timestamptz available_at
        uuid current_lease_id
        timestamptz lease_expires_at
        bool cancel_requested
        text idempotency_key
        text client_id
        jsonb labels
        jsonb trace_context
        text last_error_code
        text last_error_message
        real progress "0..1"
        text progress_message
        timestamptz progress_updated_at
        uuid retry_of_job_id FK
        timestamptz created_at
        timestamptz started_at
        timestamptz finished_at
        bigint row_version
    }
    job_attempts {
        uuid lease_id PK
        uuid job_id FK
        int attempt
        text worker_id FK
        text outcome "Running|Succeeded|Retryable|Fatal|Cancelled|LeaseExpired|Timeout"
        text error_code
        text error_message
        timestamptz started_at
        timestamptz finished_at
    }
    workers {
        text id PK
        text[] job_types
        int max_concurrency
        text version
        jsonb labels
        text status "Online|Draining|Offline"
        timestamptz registered_at
        timestamptz last_heartbeat_at
    }
    artifacts {
        uuid id PK
        text storage_key
        bigint size_bytes
        text sha256
        text content_type
        text file_name
        uuid produced_by_job_id FK
        timestamptz created_at
    }
```

## 2. Index clés

| Index | Nom | Usage |
|---|---|---|
| `jobs (job_type, priority DESC, available_at) WHERE status = 'Queued'` | `ix_jobs_queued` | Prise de bail (index partiel, reste petit). |
| `jobs (lease_expires_at) WHERE status = 'Running'` | `ix_jobs_running_lease_expires_at` | Reaper. |
| `UNIQUE jobs (client_id, idempotency_key) WHERE idempotency_key IS NOT NULL` | `ux_jobs_client_id_idempotency_key` | Idempotence de la soumission. |
| `jobs (created_at DESC)` + `(status, created_at DESC)` | `ix_jobs_created_at`, `ix_jobs_status_created_at` | Listes paginées. |
| `UNIQUE job_attempts (job_id, attempt)` | `ux_job_attempts_job_id_attempt` | Tentatives d'un job, dans l'ordre. |
| `job_attempts (worker_id)` | `ix_job_attempts_worker_id` | Clé étrangère vers `workers`. |
| `artifacts (produced_by_job_id)` | `ix_artifacts_produced_by_job_id` | Clé étrangère vers `jobs`. |
| `jobs (retry_of_job_id)` | `ix_jobs_retry_of_job_id` | Relances d'un job (`GET /jobs?retryOf=`, F018) et clé étrangère vers `jobs`. |

## 3. Requête de prise de bail (F010)

`PostgresJobQueue` (implémentation de `IJobQueue`), en une transaction :

```sql
SELECT id
FROM jobs
WHERE status = 'Queued'
  AND job_type = ANY(@job_types)     -- capacités du worker
  AND available_at <= @now           -- instant de l'horloge injectée (IClock), à la microseconde
ORDER BY priority DESC, available_at, id
LIMIT @max_jobs
FOR UPDATE SKIP LOCKED;              -- servie par ix_jobs_queued
```

puis chargement EF Core des jobs verrouillés (avec leurs tentatives), `Job.Lease(worker_id, @now, lease_duration)` du domaine sur chacun (`lease_id` UUIDv7, tentative `Running`, `attempt_count`, `started_at`, `lease_expires_at`), `SaveChanges` (mise à jour de `jobs` et `row_version`, insertion dans `job_attempts`) et commit. Les lignes verrouillées par une prise de bail concurrente sont sautées : un job n'est attribué qu'à un seul worker. La transition passe ainsi par le domaine, et non par un `UPDATE` SQL qui la dupliquerait (décision du 2026-12-10, F010).

## 4. Notes

- Identifiants **UUIDv7** (triables dans le temps) générés par le Control Plane.
- `row_version` pour la concurrence optimiste sur les mises à jour hors prise de bail : 1 à l'insertion, incrémenté par chaque mise à jour ; une mise à jour dont la version lue n'est plus la version en base échoue (`DbUpdateConcurrencyException`). Propriété fantôme d'EF, gérée par `ForgeDbContext` ; une modification des seules tentatives d'un job incrémente aussi sa version.
- Contraintes : `CHECK` sur les valeurs de `jobs.status`, `job_attempts.outcome` et `workers.status` (listes du schéma ci-dessus), `max_attempts >= 1`, `attempt >= 1`, `cardinality(workers.job_types) >= 1` et `workers.max_concurrency >= 1` (F009), `progress BETWEEN 0 AND 1` (F021). `job_attempts.job_id` → `jobs` en cascade (la purge d'un job emporte ses tentatives) ; `job_attempts.worker_id` → `workers` sans suppression en cascade.
- `available_at` : instant de soumission, puis, à chaque remise en file, instant de l'échec + délai de backoff (F017, [job-lifecycle.md §2](job-lifecycle.md#2-tentatives-et-retries)) ; jobs différés en F028. Inchangé quand le job se termine. L'index `ix_jobs_queued` sert la prise de bail des jobs en backoff comme les autres.
- Colonnes créées par F005 mais pas encore portées par l'agrégat `Job` : `priority` (toujours 0, F028) et `trace_context` (null, F024). Ce sont des propriétés fantômes d'EF.
- `timeout` (`interval`) et `labels` (objet JSON texte → texte) sont portés par `Job` depuis F006 ; null quand le client n'en donne pas (des `labels` vides sont stockés null). Le timeout borne chaque tentative depuis F020 : l'échéance (début de la tentative + `timeout`) se calcule, sans colonne, et plafonne `lease_expires_at` ([job-lifecycle.md §6](job-lifecycle.md#6-timeout-dexécution)).
- Chaque insertion de job émet `NOTIFY forge_jobs, '<job_type>'` dans la transaction de l'insertion (`ForgeDbContext.SaveChanges`) : PostgreSQL ne le délivre qu'après le commit, et pas du tout en cas d'annulation.
- Le bail courant n'est stocké que par `current_lease_id` et `lease_expires_at` ; son worker est celui de la tentative de même `lease_id`.
- Horodatages `timestamptz` en UTC, à la microseconde (PostgreSQL) : une valeur .NET plus précise est tronquée à l'écriture.
- Autovacuum de `jobs` plus agressif que les valeurs par défaut (`autovacuum_vacuum_scale_factor = 0.05`, `autovacuum_analyze_scale_factor = 0.02`), la table étant très mise à jour ([ADR-0006](../adr/0006-postgresql-stockage-et-file.md)).
- Application des migrations : au démarrage de `Forge.Api` en environnement `Development` ; ailleurs par `Forge.Api migrate` (service `forge-migrate` de docker-compose).
- `payload` et `result` plafonnés (1 Mio) ; au-delà, passer par un artefact.
- `artifacts` (F008) : métadonnées d'un contenu rangé dans le stockage d'artefacts sous `storage_key` (clé relative, propre au stockage). Ligne insérée une seule fois, une fois le contenu complet, et jamais mise à jour. `CHECK size_bytes >= 0` et `sha256 ~ '^[0-9a-f]{64}$'`. `file_name` : nom donné au téléversement (`X-Forge-Filename`), null sinon. `produced_by_job_id` → `jobs` avec `ON DELETE SET NULL` (l'artefact survit à la purge de son job) : job dont la tentative a téléversé l'artefact, donné par l'en-tête `X-Forge-Job-Id` que le SDK worker envoie pour tout artefact créé par un handler (F013) ; null pour un artefact téléversé par une application.
- `workers` (F009) : une ligne par `worker_id`, jamais supprimée, mise à jour à chaque enregistrement (upsert), désenregistrement et heartbeat. `job_types` (`text[]`) sans doublon, dans l'ordre de déclaration ; `labels` null si le worker n'en déclare pas ; `registered_at` = dernier enregistrement ; `last_heartbeat_at` = dernier signe de vie (enregistrement ou heartbeat, F011), jamais null (migration `AddWorkerRegistration`, qui reprend `registered_at` pour les lignes existantes). Pas de `row_version` : le dernier enregistrement gagne.
- `progress`, `progress_message`, `progress_updated_at` (F021, migration `AddJobProgress`) : dernière progression rapportée par le worker de la tentative courante, ou de la dernière une fois terminée (value object `Progress` du domaine, type complexe optionnel d'EF Core). Écrites par le heartbeat dans la même mise à jour que la prolongation du bail (aucune écriture de plus) ; un champ absent du heartbeat laisse la colonne inchangée, si bien que `progress` ou `progress_message` peut être null seul ; `progress_updated_at` est null tant qu'aucune progression n'a été reçue. Remises à null à chaque nouvelle tentative (`Job.Lease`), conservées quand le job se termine. `progress_message` : 512 caractères au plus (troncature par le domaine, sans contrainte en base).
- `retry_of_job_id` (F018, migration `AddJobRetryOf`) : job `Failed` dont ce job est la relance manuelle, null pour un job soumis. Clé étrangère vers `jobs` avec `ON DELETE SET NULL` : la purge de l'original (F029) ne supprime pas ses relances. Le filtre `errorCode` de la liste porte sur `last_error_code`, sans index : combiné à `status = 'Failed'`, il est servi par `ix_jobs_status_created_at` (à mesurer si la dead letter grossit).
- Rétention (Q5, réponse du 2026-12-09) : jobs terminés conservés 30 jours, artefacts 7 jours ; purge livrée par F029.
