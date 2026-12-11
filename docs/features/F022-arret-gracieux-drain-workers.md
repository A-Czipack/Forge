# F022 — Arrêt gracieux et drain des workers

- **Statut** : Validée
- **Lot** : 2 — Fiabilité
- **Dépend de** : F012, F016, F017
- **ADR liées** : [0004](../adr/0004-grpc-protobuf-workers.md), [0005](../adr/0005-modele-pull-avec-bail.md), [0011](../adr/0011-workers-specialises-par-capacites.md)

## Objectif

Permettre de redéployer ou de réduire la flotte de workers sans perdre de travail : à l'arrêt, un worker cesse de prendre des jobs, termine ceux qu'il a en cours dans un délai de grâce, rend la main proprement pour les autres, puis se désenregistre. Aujourd'hui l'arrêt est immédiat (F012) : les jobs en cours sont annulés et ne repartent qu'à l'expiration de leur bail.

## Comportement attendu

### Côté worker (SDK)

À la réception de SIGTERM ou SIGINT (Ctrl+C sous Windows) par `run_until_shutdown` :

1. **Drain annoncé** : le SDK appelle la nouvelle RPC `DrainWorker(worker_id)` (voir Q1) et ne lance plus de `LeaseJobs`. Le long poll en cours se termine sans job (côté serveur, voir ci-dessous) ; les jobs qu'il aurait pris malgré tout sont exécutés comme les autres.
2. **Attente** : les handlers en cours continuent ; heartbeats, progression, annulations et rapports d'issue fonctionnent normalement. Le drain se termine dès qu'il n'y a plus de job en cours.
3. **Fin du délai de grâce** `FORGE_SHUTDOWN_GRACE` (défaut `30s`, `0s` = arrêt immédiat comme avant F022) : le SDK annule le jeton des handlers restants, abandonne leurs tâches et envoie pour chacun `FailJob RETRYABLE` code `worker_shutdown` (voir Q2), pour que le job reparte sans attendre l'expiration du bail.
4. **Désenregistrement** : `DeregisterWorker`, puis fin du processus.

- Un second signal pendant le drain passe directement à l'étape 3, sans attendre la fin du délai.
- Si le Control Plane est injoignable pendant le drain, les appels suivent les retentatives habituelles (F012) dans la limite du délai de grâce ; à son terme, le worker s'arrête quand même. Ses baux expirent et ses jobs sont repris par le reaper (F016).
- Si `DrainWorker` échoue de façon définitive (worker inconnu…), le SDK le journalise et poursuit le drain localement.
- Journalisation : début du drain (nombre de jobs en cours), chaque job terminé pendant le drain, jobs rendus à la fin du délai, fin de l'arrêt.

### Côté Control Plane

- `DrainWorker(worker_id)` passe le worker `Draining` (statut existant depuis F005, visible dans `GET /workers`). Rejouer l'appel réussit ; `worker_id` jamais enregistré ou `Offline` ⇒ `NOT_FOUND` ; `worker_id` invalide ⇒ `INVALID_ARGUMENT`.
- Un worker `Draining` ne reçoit plus aucun job : `LeaseJobs` répond immédiatement par une liste vide, et un long poll en attente se termine vide au plus tard au re-scan suivant (1 s), quelle que soit l'instance du Control Plane qui le sert.
- `Heartbeat`, `CompleteJob` et `FailJob` fonctionnent normalement pour un worker `Draining`.
- `RegisterWorker` (redémarrage) repasse le worker `Online` ; `DeregisterWorker` le passe `Offline`.
- `onlineWorkers` de `GET /job-types` ne compte pas les workers `Draining` (déjà le cas : seul `Online` compte).

### Déploiement

- Le délai d'arrêt de l'orchestrateur doit dépasser `FORGE_SHUTDOWN_GRACE` : `stop_grace_period` du service worker dans `deploy/docker-compose.yml` (ex. 40 s pour 30 s de grâce) ; `terminationGracePeriodSeconds` en Kubernetes, documenté.

## Critères d'acceptation

- [ ] Étant donné un worker exécutant un job de 3 s et un délai de grâce de 30 s, quand il reçoit SIGTERM, alors il est `Draining` pendant l'exécution, le job finit `Succeeded`, puis le worker est `Offline` et le processus se termine avant la fin du délai.
- [ ] Étant donné un worker en drain, quand un job de son type est soumis, alors il ne l'obtient pas ; un autre worker `Online` l'obtient.
- [ ] Étant donné un worker en long poll, quand il est passé `Draining` par une autre instance du Control Plane, alors son `LeaseJobs` se termine vide en moins de 1,5 s.
- [ ] Étant donné un handler qui dure plus que le délai de grâce, quand le délai expire, alors son jeton est annulé, `FailJob RETRYABLE worker_shutdown` est envoyé, le job est `Queued` (backoff F017) puis terminé par un autre worker.
- [ ] Étant donné un worker en drain, quand il reçoit un second signal, alors il rend ses jobs et s'arrête sans attendre la fin du délai.
- [ ] Étant donné `FORGE_SHUTDOWN_GRACE=0s`, alors l'arrêt rend aussitôt les jobs en cours (comportement de F012, plus l'envoi de `worker_shutdown`).
- [ ] Étant donné le Control Plane injoignable pendant le drain, quand le délai expire, alors le worker s'arrête et ses jobs sont repris après expiration de leur bail.
- [ ] Étant donné un worker `Draining` qui redémarre avec le même `worker_id`, alors `RegisterWorker` le repasse `Online`.
- [ ] `buf lint` et `buf breaking` passent avec la nouvelle RPC ; le faux Control Plane des tests SDK l'implémente.

## Hors périmètre

- Drain déclenché à distance (par l'API REST ou la console d'administration) : idée « console d'administration ».
- Arrêt gracieux du Control Plane lui-même (fin des long polls en cours, drain des requêtes HTTP) : géré par l'hôte ASP.NET Core, hors de cette feature.
- Mise à l'échelle automatique de la flotte selon la file : non prévu.

## Notes techniques

- Contrat : nouvelle RPC `rpc DrainWorker(DrainWorkerRequest) returns (DrainWorkerResponse);` avec `DrainWorkerRequest { string worker_id = 1; }` et une réponse vide. Ajout rétrocompatible dans `forge.v1` ([contracts/README.md](../../contracts/README.md)).
- Domaine : `Worker.Drain()` (`Online`/`Draining` → `Draining`) ; `LeaseJobs` vérifie le statut du worker à chaque re-scan du long poll, pas seulement à l'entrée.
- SDK : la tâche de bail s'arrête au signal ; `runtime` attend la fin des tâches de job avec `tokio::time::timeout(grace, …)` ; l'envoi de `worker_shutdown` réutilise le rapport d'issue existant (retentatives tant que le bail court, plafonnées par la fin du délai).
- `FORGE_SHUTDOWN_GRACE` est déjà documentée ([execution-plane.md §6](../architecture/execution-plane.md#6-configuration)) : format durée (`30s`, `2m`), ≥ 0.
- Tests SDK avec le faux Control Plane (signal simulé par un jeton d'arrêt injecté, pas de vrai SIGTERM) ; test d'interopérabilité contre `Forge.Api` pour `Draining` et la reprise par un autre worker.
- Docs à mettre à jour : [worker-protocol.md §2](../architecture/worker-protocol.md#2-service) (RPC, statut `Draining`), [execution-plane.md §4](../architecture/execution-plane.md#4-boucle-dexécution-du-sdk), [control-plane.md §3.2 et §5](../architecture/control-plane.md#32-service-grpc-workers), [deploy](../../deploy/).

## Questions / décisions

- *Q1 — Annoncer le drain au Control Plane par une nouvelle RPC (2026-12-11)* ? Sans annonce, le SDK doit couper son long poll en cours ; un job pris juste avant la coupure reste `Running` sans worker jusqu'à l'expiration de son bail ([control-plane.md §5](../architecture/control-plane.md#5-attribution-des-jobs)), et `GET /workers` ne montre jamais `Draining`.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, nouvelle RPC `DrainWorker` (ajout rétrocompatible au protocole `v1`, consigné dans [worker-protocol.md](../architecture/worker-protocol.md) ; pas d'ADR, l'[ADR-0004](../adr/0004-grpc-protobuf-workers.md) prévoit l'ajout de RPC).
- *Q2 — Un job rendu à la fin du délai de grâce consomme-t-il une tentative (2026-12-11)* ?
  - Option A : `FailJob RETRYABLE worker_shutdown` : la tentative compte, avec backoff. Aucun changement de contrat ni de domaine ; mais un job long interrompu par plusieurs déploiements successifs peut finir `Failed`.
  - Option B : nouvelle issue « rendu » (`FAILURE_KIND_RELEASED`) qui remet le job en file aussitôt sans décompter la tentative. Plus juste pour les déploiements, mais change le décompte des tentatives (nouvelle valeur d'issue, migration de la contrainte `ck_job_attempts_outcome`, ADR).
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, option A dans F022 ; option B à reconsidérer si les déploiements font échouer des jobs en pratique.
- *Q3 — Délai de grâce par défaut (2026-12-11)* : 30 s, déjà documenté.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, conserver 30 s, et `stop_grace_period: 40s` pour le worker CSV de docker-compose.
