# F009 — Enregistrement des workers (gRPC)

- **Statut** : Terminée
- **Lot** : 1 — MVP
- **Dépend de** : F002, F005
- **ADR liées** : [0011](../adr/0011-workers-specialises-par-capacites.md)

## Objectif

Connaître les workers présents et leurs capacités.

## Comportement attendu

- `RegisterWorker` : crée ou met à jour (upsert) le worker, statut `Online`, renvoie `lease_duration` et `heartbeat_interval` issus de la configuration.
- Réenregistrement d'un `worker_id` existant : mise à jour des capacités, pas d'erreur (redémarrage).
- `DeregisterWorker` : statut `Offline` ; les baux en cours ne sont **pas** libérés (ils expireront).
- `job_types` vide ⇒ `INVALID_ARGUMENT`.
- Endpoint de lecture `GET /api/v1/workers` (liste, capacités, dernier heartbeat) pour le diagnostic.

## Critères d'acceptation

- [x] Enregistrer, réenregistrer avec d'autres capacités, désenregistrer : état en base conforme à chaque étape. *`WorkerGrpcServiceTests.Register_reregister_with_other_capabilities_then_deregister_store_each_state` : ligne `workers` relue après chaque appel (capacités, concurrence, version, labels, statut, horodatages). Également : réenregistrement d'un worker `Offline`, enregistrements concurrents d'un même nouvel id (une seule ligne), désenregistrement rejoué, baux conservés au désenregistrement, `NOT_FOUND` et `INVALID_ARGUMENT` (un cas par règle, toutes les erreurs ensemble, rien d'écrit), durées configurées ; `ListWorkersTests` pour `GET /api/v1/workers` ; `WorkerTests` (domaine) et `WorkerPersistenceTests` (aller-retour, tableau `text[]`, contraintes `CHECK`).*
- [x] Test d'intégration via un client gRPC .NET de test. *`WorkerTestClient` (Grpc.Net.Client sur le serveur de test en mémoire, appels décrits à partir des messages générés) contre `ForgeApiDatabaseFactory` (PostgreSQL Testcontainers).*

## Hors périmètre

`unknown_job_types` (F014), authentification des workers (F026).

## Notes techniques

- Code : `Worker` et `WorkerStatus` (`Forge.Domain/Workers`) ; `RegisterWorker`, `DeregisterWorker`, `ListWorkers`, `WorkerSettings` (`Forge.Application/Workers`) ; `LabelRules` (`Forge.Application`, bornes des labels partagées avec `SubmitJob`) ; `WorkerGrpcService`, `WorkerEndpoints`, `WorkerListResponse` (`Forge.Api/Workers`). Migration `AddWorkerRegistration`. Comportement détaillé : [worker-protocol.md §2.1](../architecture/worker-protocol.md#21-enregistrement-f009), [control-plane.md §3](../architecture/control-plane.md#3-interfaces-exposées) et [data-model.md](../architecture/data-model.md).
- `workers` était une entité EF sans classe depuis F005 ; elle est désormais mappée sur `Worker` (capacités en collection primitive `text[]` de `JobType` convertis, labels en `jsonb` comme ceux des jobs). La migration rend `last_heartbeat_at` obligatoire (valeur reprise de `registered_at` pour les lignes existantes) et ajoute `ck_workers_job_types` et `ck_workers_max_concurrency`.
- Configuration : `Workers:LeaseDuration` (30 s) et `Workers:HeartbeatInterval` (10 s), vérifiées au démarrage (positives, heartbeat plus court que le bail).
- Erreurs `INVALID_ARGUMENT` : une seule `RpcException` dont le détail liste `champ: message` pour chaque règle violée (noms des champs du `.proto`).
- `GET /api/v1/workers` trie en mémoire par ordre ordinal, indépendamment de la collation de PostgreSQL (peu de workers, pas de pagination).
- Le test d'interopérabilité Rust de F002 (`forge-proto/tests/interop.rs`, workflow `interop`) attendait `UNIMPLEMENTED` sur `RegisterWorker` : il enregistre puis désenregistre désormais un worker (durées de bail et de heartbeat reçues) et vérifie qu'un enregistrement sans type de job revient en `INVALID_ARGUMENT`. Vérifié en local contre `Forge.Api` en HTTPS.

## Questions / décisions

- *Règles de validation de `RegisterWorker` au-delà de `job_types` vide (2026-12-10)*.
  - **Réponse (décision utilisateur)** : validation stricte, en `INVALID_ARGUMENT` : `worker_id` de 1 à 128 caractères ASCII imprimables (pas uniquement des espaces), chaque `job_type` au format `domaine.action[.vN]`, `max_concurrency` ≥ 1, `labels` aux bornes des labels de job (≤ 20, clé 1–63, valeur ≤ 256). `version` libre, vide permise. Doublons de `job_types` fusionnés.
- *Horodatages à l'enregistrement et au réenregistrement (2026-12-10)*.
  - **Réponse (décision utilisateur)** : `registered_at` = instant du dernier enregistrement ; `last_heartbeat_at` = même instant, l'enregistrement comptant comme signe de vie (jamais null).
- *`DeregisterWorker` pour un `worker_id` jamais enregistré (2026-12-10)*.
  - **Réponse (décision utilisateur)** : `NOT_FOUND`, conformément à worker-protocol.md ; désenregistrer deux fois un worker connu reste un succès.
- *Forme de `GET /api/v1/workers` (2026-12-10)*.
  - **Réponse (décision utilisateur)** : `{ items }` sans filtre ni pagination, tous les workers (`Offline` compris) triés par `id`, chaque élément portant `id`, `jobTypes`, `maxConcurrency`, `version`, `labels`, `status`, `registeredAt`, `lastHeartbeatAt` ; publié dans le contrat OpenAPI.
