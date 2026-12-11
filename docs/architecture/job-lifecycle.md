# Cycle de vie d'un job

## 1. Machine à états

```mermaid
stateDiagram-v2
    [*] --> Queued : soumission acceptée
    Queued --> Running : bail accordé à un worker
    Running --> Succeeded : CompleteJob (bail valide)
    Running --> Queued : échec réessayable / bail expiré / timeout<br/>(tentatives restantes, après backoff)
    Running --> Failed : échec définitif / tentatives épuisées
    Queued --> Cancelled : annulation
    Running --> Cancelled : annulation confirmée par le worker<br/>ou bail expiré après demande d'annulation
    Succeeded --> [*]
    Failed --> [*]
    Cancelled --> [*]
```

| Statut | Terminal | Signification |
|---|---|---|
| `Queued` | non | En attente d'un worker. `available_at` peut être dans le futur (backoff de retry, job différé). |
| `Running` | non | Une tentative est en cours sous un bail valide. |
| `Succeeded` | oui | Résultat disponible. |
| `Failed` | oui | Échec définitif (dead letter) : dernière erreur conservée. |
| `Cancelled` | oui | Annulé à la demande du client. |

Règles :

- Seul le Control Plane effectue les transitions, via les méthodes du domaine (`Forge.Domain`).
- Toute transition depuis `Running` déclenchée par un worker exige un `lease_id` correspondant à la tentative courante et non expiré (**fencing**). Sinon : rejet (`FAILED_PRECONDITION`), le worker abandonne le résultat. Le bail d'une tentative ne dépasse jamais son échéance (§6, F020).
- Un état terminal est définitif. La relance manuelle d'un job `Failed` (F018, `POST /jobs/{id}/retry`) ne le rouvre pas : elle crée un nouveau job `Queued`, lié à l'original par `retryOf`, avec ses propres tentatives.
- `cancel_requested` est un drapeau, pas un statut : il est posé sur un job `Running` et transmis au worker par le heartbeat.
- Rejouer `CompleteJob` / `FailJob` avec le `lease_id` et l'issue déjà appliqués est accepté sans effet (idempotence) ; avec une autre issue, c'est un rejet de fencing.

## 2. Tentatives et retries

- `max_attempts` (défaut 3) est fixé à la soumission, borné par la configuration du `JobType`.
- Backoff exponentiel avec gigue (F017) : toute remise en file après l'échec de la tentative `n` (`FailJob RETRYABLE`, bail expiré, timeout) fixe `available_at` = instant de l'échec + `delay`, avec

  `delay = min(base × 2^(n−1), max) × (1 + u)`, `u` tiré uniformément dans [−gigue, +gigue].

  Valeurs par défaut (section `Retry`, communes à tous les types) : `base` 5 s, `max` 5 min, gigue 20 %, soit ~5 s, ~10 s, ~20 s… La gigue s'applique **après** le plafond : une fois celui-ci atteint, le délai est entre 4 et 6 min, ce qui désynchronise les jobs d'une même panne. L'exposant est borné avant le calcul (pas de débordement, quel que soit `n`) ; le délai est arrondi à la milliseconde.
- La politique est portée par le domaine (`RetryPolicy`), qui reçoit le tirage aléatoire de l'appelant (port `IRandom`) : le domaine reste déterministe.
- Un job en attente de backoff est `Queued` : il n'est pas attribué avant `available_at`, puis au plus 1 s après (re-scan de `LeaseJobs`) ; il s'annule comme tout job `Queued`. `GET /jobs/{id}` expose cet instant (`availableAt`).
- Pas de délai quand le job ne repart pas : `FATAL`, tentatives épuisées, annulation.
- Un échec peut être marqué **non réessayable** par le worker (ex. payload invalide) : passage direct en `Failed`.
- Un bail expiré compte comme une tentative échouée (cause `LeaseExpired`), un timeout aussi (cause `Timeout`, §6).

## 3. Séquence nominale

```mermaid
sequenceDiagram
    autonumber
    participant App as Application
    participant CP as Control Plane
    participant DB as PostgreSQL
    participant W as Worker CSV

    App->>CP: POST /api/v1/artifacts (fichier CSV)
    CP-->>App: 201 { id: art_in }
    App->>CP: POST /api/v1/jobs { type: csv.transform, payload, idempotencyKey }
    CP->>DB: INSERT job (Queued) + NOTIFY
    CP-->>App: 202 { id, status: Queued }

    W->>CP: LeaseJobs(worker_id, [csv.transform], max=4) — long poll
    CP->>DB: SELECT … FOR UPDATE SKIP LOCKED → UPDATE Running, INSERT attempt
    CP-->>W: [ { job, lease_id, expires_at } ]

    W->>CP: GET artifact art_in (flux)
    loop toutes les lease_duration / 3
        W->>CP: Heartbeat([lease_id, progress, message])
        CP->>DB: UPDATE lease_expires_at, progress (F021)
        CP-->>W: { extended_until, cancel_requested: [] }
    end
    W->>CP: POST /api/v1/artifacts (flux) → art_out
    W->>CP: CompleteJob(lease_id, result { output: artifact://art_out })
    CP->>DB: UPDATE Succeeded (si bail valide)

    App->>CP: GET /api/v1/jobs/{id}
    CP-->>App: 200 { status: Succeeded, progress, result }
```

## 4. Panne d'un worker

```mermaid
sequenceDiagram
    participant W as Worker
    participant CP as Control Plane
    participant R as Reaper (CP)
    participant W2 as Autre worker

    W->>CP: LeaseJobs → bail L1 (expire T+30s)
    Note over W: crash
    R->>R: passage toutes les 5 s : L1 échu (now >= lease_expires_at)
    R->>CP: tentative 1 = LeaseExpired ; job → Queued (available_at = now + backoff ≈ 5 s)
    W2->>CP: LeaseJobs (re-scan ≤ 1 s après available_at) → bail L2, tentative 2
    Note over W: si W revient : CompleteJob(L1) / FailJob(L1) → FAILED_PRECONDITION, Heartbeat → L1 dans lost (fencing)
```

Depuis F016, le `LeaseReaper` ([control-plane.md §6](control-plane.md#6-tâches-de-fond)) conclut la tentative dont le bail est échu par l'issue `LeaseExpired` (erreur `LeaseExpired`, qui devient la dernière erreur du job), puis le job passe `Cancelled` si une annulation a été demandée, sinon `Queued` s'il reste des tentatives (disponible après le backoff de la tentative expirée, §2), sinon `Failed`. Un job est repris au plus `lease_duration` + 5 s + backoff + 1 s après le dernier heartbeat de son worker (~42 s avec les valeurs par défaut, après la tentative 1). Le `WorkerLivenessTracker` passe en parallèle le worker silencieux `Offline` après 30 s sans heartbeat ; c'est informationnel, les baux font foi.

Un worker arrêté proprement (SIGTERM, F022) n'attend pas l'expiration de ses baux : il termine ses jobs pendant son délai de grâce, puis rend les restants par `FailJob RETRYABLE` code `worker_shutdown`. La tentative compte (issue `Retryable`) et le job repart après le backoff (§2), ou passe `Cancelled` si son annulation avait été demandée ([execution-plane.md §4](execution-plane.md#4-boucle-dexécution-du-sdk)).

## 5. Annulation

1. `POST /api/v1/jobs/{id}/cancel`.
2. Job `Queued` → `Cancelled` immédiatement.
3. Job `Running` → `cancel_requested = true` ; le prochain heartbeat renvoie le `lease_id` dans `cancel_requested`. Le SDK déclenche le `CancellationToken` du handler ; le worker confirme via `FailJob(reason=Cancelled)` → `Cancelled`.
4. Si le worker ne répond plus, l'expiration du bail conclut en `Cancelled` (pas de retry).
5. Si le worker rend compte d'une autre issue alors que `cancel_requested` est posé : `CompleteJob` → `Succeeded` (le travail est fait), `FailJob(Fatal)` → `Failed`, `FailJob(Retryable)` → `Cancelled` (pas de retry). Une confirmation `FailJob(Cancelled)` sans demande d'annulation est refusée, job inchangé (décision du 2026-12-10, F004).
6. Job `Succeeded` ou `Failed` → `409 Conflict`. Job déjà `Cancelled` → `202` sans effet : l'annulation est idempotente, un client qui rejoue sa demande voit son intention satisfaite (décision Q1 de F019).

Côté SDK ([execution-plane.md §4](execution-plane.md#4-boucle-dexécution-du-sdk)) : le handler qui rend `Retryable` après la demande est confirmé par `FailJob(Cancelled)` (tentative `Cancelled`) ; un handler qui ne rend pas la main dans `FORGE_CANCEL_GRACE` est abandonné et la tentative confirmée `FailJob(Cancelled)` code `cancel_grace_exceeded`.

## 6. Timeout d'exécution

`timeout` (par `JobType`, surchargeable à la soumission ; aucun par défaut) borne la durée de **chaque tentative** (F020). Son échéance (`Job.Deadline`) = début de la tentative + `timeout`, transmise au worker dans `LeasedJob.deadline` ; un job sans timeout n'a pas d'échéance.

- **Échéance stricte** (décision Q1 de F020) : `Job.Lease` et `Job.ExtendLease` plafonnent `lease_expires_at` à l'échéance. Après elle, le bail est échu pour tout appel du worker : `Heartbeat` ⇒ `lease_id` dans `lost`, `CompleteJob` / `FailJob` ⇒ `FAILED_PRECONDITION`, résultat abandonné, même si le reaper n'est pas encore passé. Pas d'annulation transmise au worker ni de nouveau signal dans le protocole.
- **Conclusion par le reaper** (F016) : `Job.ExpireLease` conclut la tentative par l'issue `Timeout` (erreur `Timeout`, « The attempt exceeded its timeout of N s. », qui devient la dernière erreur du job) quand le bail échu avait atteint l'échéance, par `LeaseExpired` sinon : un worker muet dont le bail expire avant l'échéance reste `LeaseExpired`, même si le reaper passe après l'échéance. Puis, comme un échec réessayable (décision Q2 de F020) : `Cancelled` si une annulation a été demandée, sinon `Queued` après backoff (§2) s'il reste des tentatives, sinon `Failed`. Un client qui veut un seul essai soumet `maxAttempts: 1`.
- Il n'y a pas de tâche dédiée : le bail étant plafonné, l'échéance est toujours ≥ `lease_expires_at` et la requête du reaper la couvre.
- Côté SDK ([execution-plane.md §4](execution-plane.md#4-boucle-dexécution-du-sdk)) : à l'échéance, le jeton du handler est annulé, sa tâche et son résultat abandonnés, le slot libéré, sans rien envoyer.
- Hors périmètre : timeout global d'un job toutes tentatives confondues.
