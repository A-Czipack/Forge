# F018 — Dead letter et relance manuelle d'un job `Failed`

- **Statut** : Terminée
- **Lot** : 2 — Fiabilité
- **Dépend de** : F006, F007, F017
- **ADR liées** : [0007](../adr/0007-semantique-at-least-once.md), [0008](../adr/0008-api-rest-soumission.md)

## Objectif

Permettre à une application ou à un exploitant de retrouver les jobs en échec définitif (la *dead letter*), d'en comprendre la cause, et de les relancer une fois la cause corrigée (service tiers revenu, données réparées, worker corrigé), sans resoumettre le job à la main.

## Comportement attendu

### Dead letter

- La dead letter est l'ensemble des jobs `Failed` ; elle n'a pas de table propre. Elle se consulte par `GET /api/v1/jobs?status=Failed` (F007).
- Deux ajouts rétrocompatibles à la liste (voir Q2) :
  - filtre `errorCode` : code exact de la dernière erreur (ex. `LeaseExpired`, `input_read_failed`), combinable avec `type` et `status` ; vide = absent ; 1 à 128 caractères, sinon `400` ;
  - champ `errorCode` dans chaque élément de la liste (code de la dernière erreur, `null` si le job n'en a pas).

### Relance

- `POST /api/v1/jobs/{id}/retry` relance un job `Failed` en **créant un nouveau job** (voir Q1) : même `type`, `payload`, `labels`, `timeoutSeconds` et `client_id` que l'original, `maxAttempts` de l'original sauf s'il est donné dans le corps. Un original sans timeout donne une relance sans timeout, même si le type a désormais un `defaultTimeout`.
- Corps facultatif (JSON) : `{ "maxAttempts": n }`, de 1 à `maxMaxAttempts` du type ; absent ou vide ⇒ `maxAttempts` de l'original.
- Le nouveau job porte le lien `retryOf` (identifiant de l'original) ; l'original n'est pas modifié et reste `Failed`. `GET /jobs/{id}` expose `retryOf` (`null` pour un job soumis normalement) ; `GET /jobs?retryOf={id}` liste les relances d'un job.
- Le nouveau job est validé contre le catalogue courant comme une soumission (F006, F014) : type retiré du catalogue ⇒ `400` avec `code: "unknown_job_type"` ; payload au-delà du `maxPayloadBytes` actuel du type ⇒ `400` avec `errors.payload`.
- En-tête `Idempotency-Key` facultatif, mêmes règles que la soumission : même clé et même relance (même original, même `maxAttempts` effectif) ⇒ `200` + job existant ; même clé pour une autre requête ⇒ `409` (extension `jobId`). Sans clé, deux appels créent deux jobs.
- Réponses : `202` + `Location` + `{ id, status, createdAt }` (forme de la soumission) ; `404` pour un identifiant inconnu ou qui n'est pas un UUID ; `409` problem+json si l'original n'est pas `Failed` (extension `currentStatus` : statut courant, voir Q4) ; `400` pour un corps invalide ; `415` si le corps n'est pas du JSON.
- La relance est journalisée (`Information`) avec l'original et le nouveau job. Pas d'auteur avant l'authentification (F023).

## Critères d'acceptation

- [x] Étant donné des jobs `Failed` de codes d'erreur différents, quand on liste `?status=Failed&errorCode=LeaseExpired`, alors seuls ceux dont la dernière erreur a ce code sont renvoyés, chacun avec son `errorCode`.
- [x] Étant donné un job `Failed`, quand on le relance sans corps, alors un nouveau job `Queued` est créé avec le même type, payload, labels, timeout et `maxAttempts`, `retryOf` = l'original, et l'original est inchangé (`row_version` compris).
- [x] Étant donné ce nouveau job, quand un worker le traite avec succès, alors il est `Succeeded` et `GET /jobs?retryOf={original}` le liste.
- [x] Étant donné un job `Failed`, quand on le relance avec `{ "maxAttempts": 0 }` ou au-delà de `maxMaxAttempts`, alors `400` avec `errors.maxAttempts`, aucun job créé.
- [x] Étant donné un job `Queued`, `Running`, `Succeeded` ou `Cancelled`, quand on le relance, alors `409` avec son statut (`currentStatus`), aucun job créé.
- [x] Étant donné un job `Failed` dont le type a été retiré du catalogue, quand on le relance, alors `400` `unknown_job_type`.
- [x] Étant donné une relance avec `Idempotency-Key`, quand on la rejoue à l'identique, alors `200` et le même job ; avec la même clé et un autre `maxAttempts`, alors `409`.
- [x] Le contrat OpenAPI publié est régénéré (route `retry`, filtres `errorCode` et `retryOf`, champs `errorCode` et `retryOf`) et identique au contrat servi.

## Hors périmètre

- Relance groupée (tous les `Failed` d'un type ou d'un code d'erreur) : idée « console d'administration ».
- Relance d'un job `Cancelled` ou `Succeeded` : la resoumission reste possible par `POST /jobs`.
- Restriction de la relance aux jobs du client, ou à un rôle d'exploitant : F023.
- Purge des jobs `Failed` après 30 jours : F029.

## Notes techniques

- Cas d'usage `RetryJob` (`Forge.Application/Jobs`) : lit l'original, construit un `SubmitJobCommand` et réutilise la validation et l'idempotence de `SubmitJob` ; `Job.Submit` reçoit le lien `retryOf`.
- Migration : colonne `jobs.retry_of_job_id uuid NULL`, clé étrangère vers `jobs` avec `ON DELETE SET NULL` (la purge de l'original, F029, ne supprime pas ses relances), index `ix_jobs_retry_of_job_id`. Filtre `errorCode` sur `last_error_code` : un index n'est pas nécessaire tant que le filtre est combiné à `status=Failed` (index `ix_jobs_status_created_at`) ; à mesurer.
- Idempotence de la relance : l'index unique `(client_id, idempotency_key)` est partagé avec la soumission ; la comparaison « même requête » se fait sur l'original et le `maxAttempts` effectif.
- Docs à mettre à jour : [control-plane.md §3.1](../architecture/control-plane.md#31-api-publique-rest-applications-clientes) (route, filtres, champs), [data-model.md](../architecture/data-model.md) (colonne, index), [job-lifecycle.md](../architecture/job-lifecycle.md) (une relance ne rouvre pas un job terminal).

## Questions / décisions

- *Q1 — Relancer en créant un nouveau job ou en rouvrant le job `Failed` (2026-12-11)* ?
  - Option A, **nouveau job** lié à l'original (`retryOf`) : l'état terminal reste définitif comme le promettent [job-lifecycle.md](../architecture/job-lifecycle.md#1-machine-à-états) et le futur webhook de fin (F027, un seul événement par job) ; l'historique de l'original est intact. En contrepartie, une application qui suit l'identifiant d'origine doit suivre le lien pour voir la relance.
  - Option B, **réouverture** (`Failed` → `Queued`, nouvelles tentatives sur le même job) : l'application garde un seul identifiant, mais un état terminal cesse d'être définitif (changement de la machine à états, ADR qui remplace la règle, webhook F027 pouvant notifier deux fins pour un job, client qui a déjà réagi à `Failed`).
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, option A.
- *Q2 — Outils de consultation de la dead letter (2026-12-11)* : `?status=Failed` existe déjà ; faut-il le filtre `errorCode` et le code dans la liste ?
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, oui, tous les deux : c'est le minimum pour trier une dead letter sans ouvrir chaque job.
- *Q3 — Statuts relançables (2026-12-11)* : seulement `Failed`, ou aussi `Cancelled` ?
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, `Failed` seulement ; un job annulé l'a été volontairement et se resoumet par `POST /jobs`.
- *Q4 — Nom de l'extension du `409` (2026-12-11, implémentation)* : la spec nommait `status` l'extension portant le statut courant du job, mais `status` est déjà un membre standard de RFC 9457 (le code HTTP) : les deux entreraient en collision dans le JSON.
  - **Réponse (décision utilisateur, 2026-12-11)** : extension `currentStatus` (ex. `{ "status": 409, "currentStatus": "Succeeded" }`).

## Notes d'implémentation

- La clé d'idempotence d'une relance est rangée sous le `client_id` du nouveau job, c'est-à-dire celui de l'original. Identique au client appelant tant que tout est `anonymous` ; à reconsidérer avec F023, qui restreindra la relance aux jobs du client ou à un rôle d'exploitant (déjà hors périmètre ici).
- Le corps et ses erreurs (`415`, `400` sur le corps) sont vérifiés avant l'existence du job (`404`) et son statut (`409`).
