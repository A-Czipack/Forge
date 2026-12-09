# F012 — SDK worker Rust

- **Statut** : Validée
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

- [ ] Tests avec un faux `WorkerService` (serveur tonic en mémoire) : concurrence respectée, résultat remonté, erreur mappée, panique capturée.
- [ ] Un bail `lost` déclenche l'annulation du handler en moins d'un intervalle de heartbeat.
- [ ] Le Control Plane redémarré pendant l'exécution d'un job : le worker se reconnecte et rend le résultat si le bail est encore valide.
- [ ] Documentation `rustdoc` du trait `JobHandler` avec un exemple compilé.

## Hors périmètre

Arrêt gracieux avec drain (F022), annulation demandée par le client (F019), OpenTelemetry (F024).
