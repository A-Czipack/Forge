# F006 — API de soumission de job

- **Statut** : Terminée
- **Lot** : 1 — MVP
- **Dépend de** : F005
- **ADR liées** : [0008](../adr/0008-api-rest-soumission.md), [0007](../adr/0007-semantique-at-least-once.md)

## Objectif

Permettre à une application de soumettre un job et d'obtenir immédiatement son identifiant.

## Comportement attendu

`POST /api/v1/jobs` — corps : `type`, `payload`, `maxAttempts?`, `timeoutSeconds?`, `labels?` ; en-tête `Idempotency-Key?`.

| Cas | Réponse |
|---|---|
| Valide | `202` + `Location` + `{ id, status: "Queued", createdAt }` |
| Même `Idempotency-Key` et même corps | `200` + job existant |
| Même `Idempotency-Key`, corps différent | `409` problem+json |
| `type` mal formé, payload absent ou > 1 Mio, `maxAttempts` hors bornes | `400` problem+json détaillant les champs |

- Le job est persisté **avant** la réponse (durabilité) et un `NOTIFY forge_jobs` est émis après commit.
- Au MVP, `client_id` vaut une constante (`anonymous`) en attendant F023.

## Critères d'acceptation

- [x] Tests d'intégration couvrant chaque ligne du tableau. *`SubmitJobTests` (PostgreSQL Testcontainers) : `202` avec `Location` et job relu en base ; `200` pour la même clé et le même corps, y compris réécrit (ordre des clés, espaces, `1.0` pour `1`, défauts explicités) ; `409` pour chaque champ qui diffère ; `400` détaillant le champ pour 28 corps invalides (type absent, mal formé ou trop long, payload absent, nul, non-objet ou de 1 Mio + 1 octet, `maxAttempts` hors bornes ou non entier, `timeoutSeconds` et `labels` hors bornes, JSON invalide) et 3 clés d'idempotence invalides ; payload d'exactement 1 Mio accepté ; `415` hors JSON.*
- [x] 50 requêtes concurrentes avec la même clé créent exactement un job. *`Fifty_concurrent_submissions_with_the_same_key_create_exactly_one_job` : un `202`, 49 `200`, un seul identifiant, une seule ligne en base.*
- [x] Le contrat OpenAPI est généré et exporté dans `contracts/openapi/forge-api.v1.json`. *`OpenApiContractTests` compare le document servi au fichier commité.*

Également : le job est lu en base (statut `Queued`) dès la réception du `202` et `NOTIFY forge_jobs` porte son type (`The_job_is_committed_before_the_response_and_notified_on_forge_jobs`) ; `JobNotificationTests` vérifie qu'une insertion annulée ne notifie rien et qu'une mise à jour ne notifie pas.

## Hors périmètre

Validation par catalogue de types (F014), authentification (F023), priorités et `runAt` (F028).

## Notes techniques

- Code : `SubmitJob` (cas d'usage), `SubmitJobCommand` et ses résultats dans `Forge.Application/Jobs/` ; endpoint `Forge.Api/Jobs/JobEndpoints.cs` ; document OpenAPI `Forge.Api/OpenApi/OpenApiExtensions.cs` ; horloge `Forge.Infrastructure/SystemClock.cs`. Tests : `Forge.Api.Tests/Jobs/SubmitJobTests.cs` sur un conteneur `postgres:17` partagé par l'assembly (`ForgeApiDatabaseFactory`), `OpenApiContractTests`, `Forge.Infrastructure.Tests/Persistence/JobNotificationTests.cs`.
- Domaine : `Job` porte désormais `Timeout` et `Labels` (colonnes déjà créées par F005 : aucune migration). `labels` est stocké en `jsonb` par un convertisseur ; des `labels` vides sont stockés null.
- Idempotence concurrente : `SubmitJob` cherche d'abord la clé ; s'il ne la trouve pas, il insère. Si l'index unique `ux_jobs_client_id_idempotency_key` refuse l'insertion (`DbUpdateException`), il relit le job gagnant et répond comme un rejeu (`200` ou `409`). Pas de verrou ni de SQL spécifique.
- `NOTIFY` : `ForgeDbContext.SaveChanges` exécute `pg_notify('forge_jobs', <job_type>)` pour chaque type inséré, dans la transaction de l'insertion (ouverte au besoin). Le cas d'usage n'en sait rien.
- Le corps est lu à la main (`ReadFromJsonAsync`) pour renvoyer un `400` problem+json détaillant le champ fautif même quand le JSON est mal typé ; `Accepts<SubmitJobRequest>` le décrit dans OpenAPI. Une erreur de typage JSON est signalée seule (la désérialisation s'arrête).
- Choix d'implémentation (sans impact sur la spec) : nombres JSON stricts (`"3"` refusé, l'option web par défaut l'acceptait) ; un en-tête `Idempotency-Key` vide est traité comme absent (ASP.NET Core ne le distingue pas d'un en-tête manquant) ; `SystemClock` tronque l'heure à la microseconde pour que `createdAt` du `202` soit celui que renverra la lecture en base (F007) ; `UseExceptionHandler` + `UseStatusCodePages` mettent toutes les erreurs HTTP en problem+json.
- Vérifié le 2026-12-10 : `dotnet run` (HTTPS, `Development`) sur le PostgreSQL de docker-compose répond `202` puis `200` (même `Location`) puis `409` pour une même clé, `400` détaillé et sert `/openapi/v1.json`.

## Questions / décisions

- *Bornes et valeurs par défaut avant le catalogue F014 (2026-12-10)* : la fiche dit « `maxAttempts` hors bornes » sans les donner.
  - **Réponse (décision utilisateur)** : `maxAttempts` facultatif, défaut 3, bornes 1–10. `timeoutSeconds` facultatif, sans défaut, bornes 1–86 400 (24 h). `labels` : objet texte → texte, au plus 20 entrées, clé de 1 à 63 caractères, valeur d'au plus 256 caractères. `Idempotency-Key` : 1 à 255 caractères ASCII imprimables. Toute violation ⇒ `400` détaillant le champ. F014 remplacera ces bornes par celles du catalogue.
- *Ce que « même corps » veut dire pour une `Idempotency-Key` rejouée (2026-12-10)*.
  - **Réponse (décision utilisateur)** : comparaison sémantique des valeurs effectives avec le job stocké : `type`, `payload` (égalité JSON : ordre des clés et espaces ignorés), `maxAttempts`, `timeoutSeconds` et `labels` ; un champ omis vaut sa valeur par défaut. Pas de colonne supplémentaire.
- *Génération et export du contrat OpenAPI (2026-12-10)*.
  - **Réponse (décision utilisateur)** : `Microsoft.AspNetCore.OpenApi` sert `/openapi/v1.json` dans tous les environnements (sans Swagger UI). Un test compare le document produit par l'API en mémoire à `contracts/openapi/forge-api.v1.json` et échoue s'il diffère ; `FORGE_UPDATE_OPENAPI=1` réécrit le fichier.
