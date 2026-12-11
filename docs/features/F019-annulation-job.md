# F019 — Annulation de job (file et en cours)

- **Statut** : Terminée
- **Lot** : 2 — Fiabilité
- **Dépend de** : F012, F016
- **ADR liées** : [0005](../adr/0005-modele-pull-avec-bail.md), [0007](../adr/0007-semantique-at-least-once.md)

## Objectif

Permettre à une application d'annuler un job dont elle n'a plus besoin : immédiatement s'il attend en file, en demandant au worker de s'arrêter s'il est en cours d'exécution. Les règles du domaine existent depuis F004 (`RequestCancel`, `cancel_requested`, issue `Cancelled`) ; il manque l'API, la transmission au worker et la réaction du SDK.

## Comportement attendu

### API

- `POST /api/v1/jobs/{id}/cancel`, sans corps (cas d'usage `CancelJob`, transition `Job.RequestCancel`) :
  - job `Queued` (y compris en attente de backoff, F017) ⇒ `Cancelled` aussitôt ; il ne sera jamais attribué ;
  - job `Running` ⇒ `cancel_requested = true`, le job reste `Running` jusqu'à la réponse du worker ;
  - job `Running` déjà marqué ⇒ sans effet.
- Réponse `202` + `{ id, status, cancelRequested }` (statut après la demande : `Cancelled` ou `Running`) ; `404` problem+json pour un identifiant inconnu ou qui n'est pas un UUID ; `409` problem+json pour un job `Succeeded` ou `Failed` (extension `currentStatus`, voir Q4). Un job déjà `Cancelled` ⇒ `202` sans effet (annulation idempotente, Q1).
- Un conflit de concurrence (le job est attribué ou se termine pendant la demande) est repris depuis une nouvelle lecture (`OptimisticConcurrency`, comme F011) : la demande s'applique au nouvel état.

### Transmission au worker

- `Heartbeat` renvoie dans `cancel_requested` le `lease_id` de chaque bail prolongé par ce heartbeat dont le job porte `cancel_requested`, dans l'ordre de la requête. Le bail continue d'être prolongé : le worker garde la main pour s'arrêter proprement.
- Le `lease_id` est renvoyé à chaque heartbeat tant que la tentative n'est pas terminée.

### Issue de la tentative

Règles du domaine, inchangées ([job-lifecycle.md §5](../architecture/job-lifecycle.md#5-annulation)) :

- `FailJob CANCELLED` ⇒ tentative et job `Cancelled` ;
- `CompleteJob` ⇒ `Succeeded` (le travail est fait) ; `FailJob FATAL` ⇒ `Failed` ; `FailJob RETRYABLE` ⇒ `Cancelled` sans nouvelle tentative ;
- bail expiré (worker muet) ⇒ `Cancelled` par le reaper (F016).

### SDK worker (`forge-worker-sdk`)

- À réception d'un `lease_id` dans `cancel_requested`, le SDK annule le jeton du handler (`ctx.cancellation()`), une seule fois. Le handler n'est pas interrompu de force : il doit observer le jeton.
- Quand le handler rend la main après la demande :
  - `Ok(result)` ⇒ `CompleteJob` (le job sera `Succeeded`) ;
  - `JobError::Retryable` ⇒ `FailJob CANCELLED` (code de l'erreur conservé, `cancelled` pour la sortie standard) ;
  - `JobError::Fatal` ⇒ `FailJob FATAL` (une vraie erreur reste visible).
- Si le handler n'a pas rendu la main `FORGE_CANCEL_GRACE` après la demande (défaut `10s`), le SDK abandonne sa tâche (comme pour un bail perdu), libère le slot et envoie `FailJob CANCELLED` code `cancel_grace_exceeded`.
- Le worker CSV n'a rien à changer : il vérifie déjà le jeton toutes les 1 024 lignes et rend `Retryable cancelled`.

## Critères d'acceptation

- [x] Étant donné un job `Queued`, quand on l'annule, alors `202` avec `status: Cancelled`, `finishedAt` renseigné, et aucun `LeaseJobs` ultérieur ne l'obtient.
- [x] Étant donné un job `Running`, quand on l'annule, alors `202` avec `status: Running` et `cancelRequested: true`, et le heartbeat suivant de son worker renvoie son `lease_id` dans `cancel_requested`, son bail prolongé ; le heartbeat d'un autre worker ne le renvoie pas.
- [x] Étant donné un worker SDK exécutant un handler qui observe le jeton, quand le job est annulé, alors le jeton est annulé en moins d'un intervalle de heartbeat et le job finit `Cancelled` (tentative `Cancelled`).
- [x] Étant donné un handler qui termine avec succès malgré la demande, alors le job est `Succeeded` avec son résultat.
- [x] Étant donné un handler qui ignore le jeton, quand `FORGE_CANCEL_GRACE` est écoulé, alors le SDK libère le slot et le job est `Cancelled` (code `cancel_grace_exceeded`).
- [x] Étant donné un worker arrêté après la demande d'annulation, quand son bail expire, alors le reaper conclut le job en `Cancelled` sans nouvelle tentative.
- [x] Étant donné un job `Succeeded` ou `Failed`, quand on l'annule, alors `409` avec son statut ; un identifiant inconnu donne `404`.
- [x] Étant donné un job déjà `Cancelled`, quand on l'annule à nouveau, alors `202` avec `status: Cancelled` et le job est inchangé (`row_version` compris).
- [x] Bout en bout (worker CSV réel, gros fichier) : un `csv.transform` annulé en cours d'exécution finit `Cancelled` et aucun artefact de sortie n'est référencé.
- [x] Le contrat OpenAPI publié est régénéré (route `cancel`) et identique au contrat servi.

## Hors périmètre

- Annulation groupée (par type, par label) : idée « console d'administration ».
- Annulation demandée par le Control Plane lui-même au dépassement du timeout : F020.
- Restriction de l'annulation aux jobs du client : F023.
- Notification de l'annulation par webhook : F027.

## Notes techniques

- Pas de migration ni de changement du `.proto` : `cancel_requested` (colonne et champ de `HeartbeatResponse`) et `FAILURE_KIND_CANCELLED` existent.
- Cas d'usage `CancelJob` (`Forge.Application/Jobs`) ; route dans `JobEndpoints`. `Heartbeat` remplit `cancel_requested` à partir des jobs qu'il charge déjà pour prolonger les baux.
- SDK : `leases` garde, par bail, l'instant de la demande d'annulation ; le rapport de l'issue (`runtime`) consulte ce drapeau pour choisir `CANCELLED`. Nouvelle variable `FORGE_CANCEL_GRACE` (durée, `0s` = abandon immédiat) dans `WorkerConfig`.
- Tests SDK avec le faux Control Plane (`tests/support`) ; tests Control Plane avec `WorkerProtocolHarness` ; bout en bout dans `Forge.EndToEnd`.
- Docs à mettre à jour : [worker-protocol.md §2.3](../architecture/worker-protocol.md#23-heartbeat-f011) (`cancel_requested` rempli), [execution-plane.md §4 et §6](../architecture/execution-plane.md#4-boucle-dexécution-du-sdk) (réaction du SDK, `FORGE_CANCEL_GRACE`), [control-plane.md §3.1](../architecture/control-plane.md#31-api-publique-rest-applications-clientes), [job-lifecycle.md §5](../architecture/job-lifecycle.md#5-annulation) (`202` pour un job déjà `Cancelled`).

## Questions / décisions

- *Q1 — Annuler un job déjà `Cancelled` (2026-12-11)* : [job-lifecycle.md §5](../architecture/job-lifecycle.md#5-annulation) répond `409` pour tout job terminal. Un client qui rejoue sa demande après une coupure réseau recevrait alors `409` alors que son intention est satisfaite.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, `202` sans effet pour un job déjà `Cancelled` (annulation idempotente) ; `409` seulement pour `Succeeded` et `Failed`. Mettre à jour job-lifecycle.md.
- *Q2 — Handler qui ignore l'annulation (2026-12-11)* : sans limite, un handler sourd garde son slot et son bail jusqu'à la fin, ou jusqu'au timeout (F020) s'il y en a un.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, délai `FORGE_CANCEL_GRACE` côté SDK (10 s par défaut), puis abandon de la tâche et `FailJob CANCELLED`. Une tâche bloquante (`spawn_blocking`) ne peut pas être tuée : son thread finit seul, mais le slot est rendu.
- *Q3 — Issue envoyée par le SDK quand le handler rend `Retryable` après la demande (2026-12-11)*.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, `FailJob CANCELLED`, qui décrit l'intention ; le domaine conclurait de toute façon `Cancelled` pour un `RETRYABLE`, mais l'issue de la tentative serait `Retryable` au lieu de `Cancelled`.
- *Q4 — Nom de l'extension du `409` (2026-12-11, implémentation)* : la spec nommait `status` l'extension portant le statut du job, en collision avec le membre standard `status` de RFC 9457 (le code HTTP) : la même question que Q4 de [F018](F018-dead-letter-relance-manuelle.md#questions--décisions).
  - **Réponse (appliquée par cohérence avec la décision utilisateur F018 Q4, à confirmer)** : extension `currentStatus` (ex. `{ "status": 409, "currentStatus": "Succeeded" }`).

## Notes d'implémentation

- Domaine : `Job.RequestCancel` rend `Replayed` (sans effet) pour un job déjà `Cancelled` (Q1) ; `Succeeded` et `Failed` le refusent toujours. `CancelJob` n'enregistre rien pour un rejeu : `row_version` inchangé.
- La réponse `202` porte aussi `Location` vers le job, comme la soumission.
- Heartbeat : `HeartbeatRecorded.CancelRequested` est rempli à partir des jobs déjà chargés pour prolonger les baux ; un bail perdu n'y figure jamais.
- SDK : le registre des baux crée, par bail, le jeton du handler comme enfant du jeton de la tentative ; la demande d'annulation n'annule que le premier (le résultat reste remonté), un arrêt annule les deux (résultat abandonné). `FORGE_CANCEL_GRACE` accepte un entier suivi de `ms`, `s`, `m` ou `h`. Une panique ou un échec de téléversement du résultat après la demande (erreurs `Retryable`) part aussi en `FailJob CANCELLED`.
- Bout en bout : le compose expose `FORGE_HEARTBEAT_INTERVAL` (`Workers:HeartbeatInterval` du Control Plane, vide = 10 s) ; le test `Forge.EndToEnd` le règle à 1 s pour que l'annulation atteigne le worker pendant le traitement d'un CSV généré d'environ 570 Mo.
