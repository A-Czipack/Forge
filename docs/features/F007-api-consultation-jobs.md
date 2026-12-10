# F007 — API de consultation des jobs

- **Statut** : Terminée
- **Lot** : 1 — MVP
- **Dépend de** : F005
- **ADR liées** : [0008](../adr/0008-api-rest-soumission.md)

## Objectif

Permettre à l'application de suivre ses jobs jusqu'au résultat.

## Comportement attendu

- `GET /api/v1/jobs/{id}` → `200` avec `id`, `type`, `status`, `attemptCount`, `maxAttempts`, `createdAt`, `startedAt`, `finishedAt`, `result` (si `Succeeded`), `error { code, message }` (si `Failed`), `attempts[]` (numéro, worker, issue, dates). `404` si inconnu.
- `GET /api/v1/jobs?type=&status=&limit=&cursor=` → liste triée par `createdAt` décroissant, pagination par curseur opaque, `limit` ≤ 100 (défaut 20).
- Le payload n'est pas renvoyé dans la liste (seulement dans le détail).

## Critères d'acceptation

- [x] Détail correct pour un job dans chacun des statuts. *`GetJobTests` (PostgreSQL Testcontainers) : `Queued` sans tentative, `Running` avec sa tentative en cours, `Succeeded` avec `result`, `Failed` avec `error` et ses deux tentatives (`Retryable` puis `Fatal`, chacune avec son erreur), `Cancelled` dans la file et par le worker, `Queued` de nouveau après un échec (sans `error`, tentative en échec conservée), `cancelRequested` d'un job `Running` ; jeu exact de champs, `null` pour les champs sans valeur ; `404` pour un identifiant inconnu, vide ou qui n'est pas un UUID ; un job soumis par l'API se relit avec le `createdAt` du `202`.*
- [x] Parcourir 250 jobs par pages de 100 renvoie chaque job exactement une fois, même si des jobs sont créés pendant le parcours. *`Paging_250_jobs_by_100_returns_each_job_exactly_once_even_while_jobs_are_submitted` : 250 jobs dont cinq par `createdAt`, deux jobs soumis après chaque page ; pages de 100, 100 et 50, puis `nextCursor` null, chaque job une fois dans l'ordre `(createdAt, id)` décroissant. Également : pages de 20 par défaut, pas de `nextCursor` quand la page contient les derniers jobs, résumé sans `payload`.*
- [x] Filtres `type` et `status` combinables. *`The_type_and_status_filters_combine` ; `400` détaillant le paramètre pour 15 valeurs invalides de `limit`, `status`, `type` et `cursor`, toutes signalées ensemble ; paramètres vides acceptés.*

## Hors périmètre

Restriction aux jobs du client authentifié (F023).

## Notes techniques

- Code : `GetJob`, `ListJobs` (et `ListJobsQuery`, `JobPage`, `ListJobsInvalid`), `JobSummary`, `JobCursor` dans `Forge.Application/Jobs/` ; `ValidationErrors` (`Forge.Application`) est désormais partagé avec `SubmitJob` ; endpoints dans `Forge.Api/Jobs/JobEndpoints.cs`, réponses `JobResponse` et `JobListResponse`, description OpenAPI des paramètres de liste dans `ListJobsOpenApi`. Tests : `Forge.Api.Tests/Jobs/GetJobTests.cs`, `ListJobsTests.cs` (jobs écrits par le domaine via `JobTestData`, avec un worker inséré pour la clé étrangère des tentatives).
- Liste : projection LINQ vers `JobSummary` (le `payload`, jusqu'à 1 Mio par job, n'est jamais lu), `Take(limit + 1)` pour savoir si une page suit. La condition de reprise est écrite `created_at <= c AND (created_at < c OR id < i)` pour que l'index sur `created_at` borne le parcours. Aucune migration : les index de F005 suffisent ; un filtre `type` seul parcourt `ix_jobs_created_at` en filtrant (pas d'index `(job_type, created_at)`), acceptable au volume du MVP.
- Domaine : `JobId` devient ordonnable (`IComparable`, opérateurs `<`…) dans l'ordre de son UUID, qui est celui de PostgreSQL ; EF Core traduit `job.Id < id` en comparaison de colonnes `uuid`.
- Les paramètres de liste sont liés en texte pour que `ListJobs` signale chacun en `400` (une liaison `int` d'ASP.NET Core renverrait un `400` sans détail) ; un transformateur d'opération redonne au contrat OpenAPI leur vrai type (`limit` entier 1–100 défaut 20, `status` énuméré). `status` exige le nom exact (`Queued`, pas `queued` ni `0`).
- `GET /jobs/{id}` : la route est contrainte à un UUID (sinon `404` du routage) ; l'UUID nul répond `404`. `result` n'est renvoyé que pour `Succeeded` et `error` que pour `Failed` ; `JsonElement?` est décrit comme `JsonObject` dans OpenAPI.

## Questions / décisions

- *Paramètres de liste invalides (2026-12-10)* : `limit` hors 1–100, `status` inconnu, `type` mal formé, `cursor` illisible.
  - **Réponse (décision utilisateur)** : `400` problem+json avec `errors` par champ (`limit`, `status`, `type`, `cursor`), comme la soumission (F006). `limit` absent vaut 20.
- *Contenu du détail au-delà des champs de la fiche (2026-12-10)*.
  - **Réponse (décision utilisateur)** : champs de la fiche plus `payload`, `labels`, `timeoutSeconds` et `cancelRequested`. `error { code, message }` seulement si `Failed`. Chaque tentative porte `number`, `workerId`, `outcome`, `startedAt`, `finishedAt` et son `error` s'il en a une.
- *Forme de la liste (2026-12-10)*.
  - **Réponse (décision utilisateur)** : `{ items, nextCursor }`, `nextCursor` null sur la dernière page. Chaque élément est un résumé : `id`, `type`, `status`, `attemptCount`, `maxAttempts`, `labels`, `createdAt`, `startedAt`, `finishedAt` (ni `payload`, ni `result`, ni `error`, ni `attempts`).
- *Champs sans valeur (2026-12-10)* : `startedAt` d'un job `Queued`, `result` hors `Succeeded`…
  - **Réponse (décision utilisateur)** : présents à `null`, pour une forme de réponse constante.
