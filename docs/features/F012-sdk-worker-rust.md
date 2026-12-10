# F012 — SDK worker Rust

- **Statut** : Terminée
- **Lot** : 1 — MVP
- **Dépend de** : F002, F011
- **ADR liées** : [0005](../adr/0005-modele-pull-avec-bail.md), [0011](../adr/0011-workers-specialises-par-capacites.md)

## Objectif

Fournir dans `forge-worker-sdk` toute la mécanique commune, pour qu'un worker spécialisé se réduise à ses handlers.

## Comportement attendu

Conforme à [execution-plane.md](../architecture/execution-plane.md) §3–4 :

- `WorkerBuilder::from_env()`, `.handler(...)`, `.run_until_shutdown()`.
- Enregistrement avec les `job_type()` des handlers.
- Boucle de bail bornée par la concurrence ; un `tokio::task` par job.
- Tâche de heartbeat groupé ; un bail signalé `lost` annule le handler et abandonne son résultat.
- Mapping `Ok` → `CompleteJob`, `JobError::Retryable` → `FailJob RETRYABLE`, `JobError::Fatal` → `FailJob FATAL`, panique → `RETRYABLE`.
- Retentative des appels `CompleteJob`/`FailJob` avec backoff sur `UNAVAILABLE` tant que le bail n'a pas expiré.
- Reconnexion avec backoff si le Control Plane est injoignable au démarrage ou en cours de route.
- Client d'artefacts (`ctx.artifacts().open_read(uri)` / `create(...)`) en flux HTTP.
- Logs `tracing` structurés avec `job_id`, `attempt`, `lease_id`.

## Critères d'acceptation

- [x] Tests avec un faux `WorkerService` (serveur tonic en mémoire) : concurrence respectée, résultat remonté, erreur mappée, panique capturée. *Faux Control Plane servi dans le processus de test (`tests/support`) : `never_runs_more_jobs_than_its_concurrency` (concurrence 2, 5 jobs bloqués : 2 en cours au plus, `max_jobs` ≤ 2, 2 baux détenus), `registers_runs_a_job_and_reports_its_result` (enregistrement, résultat, désenregistrement), `maps_handler_errors_to_failed_attempts` (`RETRYABLE`/`FATAL`, code, chaîne des causes, code vide), `a_panic_fails_the_attempt_as_retryable_and_frees_its_slot`.*
- [x] Un bail `lost` déclenche l'annulation du handler en moins d'un intervalle de heartbeat. *`a_lost_lease_cancels_its_handler_within_a_heartbeat_interval` : heartbeat toutes les 300 ms, handler abandonné et jeton annulé moins d'un intervalle après la perte du bail côté Control Plane (borne : intervalle + 250 ms pour l'appel lui-même) ; aucun résultat envoyé, slot libéré.*
- [x] Le Control Plane redémarré pendant l'exécution d'un job : le worker se reconnecte et rend le résultat si le bail est encore valide. *`reports_the_result_after_a_control_plane_restart` : serveur arrêté pendant le job, résultat non remis pendant la coupure puis remis au redémarrage. Aussi : `connects_once_the_control_plane_is_reachable` (injoignable au démarrage), `registers_again_once_when_the_control_plane_forgets_the_worker`, `a_lease_that_expires_while_the_control_plane_is_unreachable_cancels_its_handler`.*
- [x] Documentation `rustdoc` du trait `JobHandler` avec un exemple compilé. *Exemple complet (handler, `WorkerBuilder`) en doc-test de `JobHandler`.*

## Hors périmètre

Arrêt gracieux avec drain (F022), annulation demandée par le client (F019), OpenTelemetry (F024).

## Notes techniques

- Code : `forge-worker-sdk` : `config` (`WorkerConfig`), `connect` (canal gRPC et client HTTP en TLS), `handler` (`JobHandler`, `JobError`, `JobContext`), `artifacts` (`ArtifactClient`, `ArtifactReader`, `ArtifactWriter`), `runtime` (`WorkerBuilder`, boucles de bail et de heartbeat, exécution et rapport), `leases` (baux détenus), `retry` (backoff, codes transitoires), `convert` (`Struct` ↔ JSON). Comportement détaillé : [execution-plane.md §3–4 et §6](../architecture/execution-plane.md#3-contrat-dun-handler).
- Le faux Control Plane des tests sert le service gRPC généré (feature `server` de `forge-proto`) et les routes d'artefacts (`axum`) sur 127.0.0.1, **en TLS** avec un certificat autosigné (`rcgen`) passé au worker comme `FORGE_CONTROL_PLANE_CA_CERT` : les tests passent par le même chemin que la production. Son état survit à l'arrêt et au redémarrage du serveur, comme la base d'un vrai Control Plane.
- Autres tests : résultat de exactement 1 Mio envoyé tel quel, d'un octet de plus déposé en artefact (`a_result_over_1_mib_is_sent_as_an_artifact`) ; `null` ⇒ `{}`, tableau ⇒ `FATAL invalid_result` ; type sans handler ⇒ `FATAL unsupported_job_type` ; retentatives transitoires de `RegisterWorker` et `CompleteJob` ; `FAILED_PRECONDITION` sans retentative ; enregistrement refusé ⇒ `WorkerError::Rejected` ; arrêt (handler annulé, `DeregisterWorker`, aucun résultat) ; client d'artefacts (`tests/artifacts.rs` : aller-retour en flux, écrivain abandonné sans artefact, refus `413`, artefact introuvable, Control Plane injoignable) ; tests unitaires de configuration, conversions, backoff, registre des baux.
- Interopérabilité : `tests/interop.rs` (ignoré, lancé par le workflow `interop`) fait tourner le SDK contre un vrai `Forge.Api` : artefact, job jusqu'à `Succeeded` avec le résultat attendu, échec `FATAL` jusqu'à `Failed` en une tentative, worker `Offline` après l'arrêt.
- Le temps du SDK est celui de `tokio::time` (horloge monotone) ; les tests utilisent des baux et heartbeats courts (5 s / 300 ms) plutôt qu'une horloge figée, incompatible avec de vraies connexions réseau.

## Questions / décisions

- *Code d'erreur d'un `JobError` (2026-12-10)* : `FailJob` exige un `error_code` (1 à 128 caractères) que `Retryable(anyhow)` / `Fatal(anyhow)` ne portent pas.
  - **Réponse (décision utilisateur)** : le code est obligatoire : `JobError::retryable("network_error", err)` / `JobError::fatal("invalid_payload", err)`, chaque variante porte un code et l'erreur `anyhow`. Une panique devient `RETRYABLE` avec le code `handler_panicked`.
- *Forme d'un résultat de plus de 1 Mio déposé en artefact (2026-12-10, suite de F011)*.
  - **Réponse (décision utilisateur)** : le résultat JSON complet est téléversé (`application/json`, nom `result.json`) et `CompleteJob` reçoit `{ "resultArtifact": "artifact://…" }`. Un résultat `null` vaut `{}` ; un résultat qui n'est pas un objet JSON est un bug du handler : `FailJob FATAL invalid_result`.
- *Arrêt (Ctrl+C / SIGTERM) avant le drain de F022 (2026-12-10)*.
  - **Réponse (décision utilisateur)** : arrêt immédiat : plus de prise de bail, handlers en cours annulés et résultats abandonnés (les baux expirent, reprise par F016), puis `DeregisterWorker`. C'est le comportement d'[execution-plane.md §4](../architecture/execution-plane.md#4-boucle-dexécution-du-sdk) avec un délai de grâce nul.
- *Codes gRPC réessayés avec backoff (2026-12-10)*.
  - **Réponse (décision utilisateur)** : les pannes transitoires `UNAVAILABLE`, `DEADLINE_EXCEEDED`, `CANCELLED` (délai côté client), `UNKNOWN` (exception du Control Plane, ex. PostgreSQL indisponible), `INTERNAL`, `RESOURCE_EXHAUSTED`, `ABORTED`, pour tous les appels. Les autres codes suivent [worker-protocol.md §3](../architecture/worker-protocol.md#3-codes-derreur).
