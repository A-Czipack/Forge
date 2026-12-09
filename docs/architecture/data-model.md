# Modèle de données (PostgreSQL)

> Esquisse. Les migrations EF Core feront foi (feature [F005](../features/F005-persistance-postgresql.md)).

## 1. Schéma

```mermaid
erDiagram
    jobs ||--o{ job_attempts : "a"
    workers ||--o{ job_attempts : "exécute"
    artifacts }o--o| jobs : "produit par"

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
        uuid produced_by_job_id
        timestamptz created_at
    }
```

## 2. Index clés

| Index | Usage |
|---|---|
| `jobs (job_type, priority DESC, available_at) WHERE status = 'Queued'` | Prise de bail (index partiel, reste petit). |
| `jobs (lease_expires_at) WHERE status = 'Running'` | Reaper. |
| `UNIQUE jobs (client_id, idempotency_key) WHERE idempotency_key IS NOT NULL` | Idempotence de la soumission. |
| `jobs (created_at DESC)` + `(status, created_at DESC)` | Listes paginées. |

## 3. Requête de prise de bail (principe)

```sql
WITH picked AS (
  SELECT id
  FROM jobs
  WHERE status = 'Queued'
    AND job_type = ANY(@job_types)
    AND available_at <= now()
  ORDER BY priority DESC, available_at
  LIMIT @max_jobs
  FOR UPDATE SKIP LOCKED
)
UPDATE jobs j
SET status = 'Running',
    attempt_count = j.attempt_count + 1,
    current_lease_id = gen_random_uuid(),
    lease_expires_at = now() + @lease_duration,
    started_at = COALESCE(j.started_at, now()),
    row_version = j.row_version + 1
FROM picked
WHERE j.id = picked.id
RETURNING j.*;
-- puis INSERT INTO job_attempts … dans la même transaction
```

## 4. Notes

- Identifiants **UUIDv7** (triables dans le temps) générés par le Control Plane.
- `row_version` pour la concurrence optimiste sur les mises à jour hors prise de bail.
- `payload` et `result` plafonnés (1 Mio) ; au-delà, passer par un artefact.
- Rétention (Q5, réponse du 2026-12-09) : jobs terminés conservés 30 jours, artefacts 7 jours ; purge livrée par F029.
