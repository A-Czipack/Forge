# Glossaire

| Terme | Définition |
|---|---|
| **Job** | Unité de travail soumise par une application cliente (« tâche » en français). Possède un identifiant, un `JobType`, un payload, un statut et éventuellement un résultat. Nommé `Job` dans le code pour éviter la collision avec `System.Threading.Tasks.Task`. |
| **JobType** | Nom stable et versionnable du traitement demandé, au format `domaine.action[.vN]` en minuscules (ex. `csv.transform`, `csv.transform.v2`). Détermine quels workers peuvent exécuter le job. Seuls les types du **catalogue** (configuration du Control Plane : tentatives, timeout par défaut, taille de payload) sont acceptés à la soumission. |
| **Payload** | Paramètres d'entrée du job, en JSON, de taille limitée par son `JobType` (1 Mio au plus). Les données volumineuses sont passées par référence (`artifact://…`). |
| **Résultat** | Sortie d'un job réussi, en JSON, de taille limitée ; peut référencer des artefacts produits. |
| **Artefact** | Fichier stocké par Forge (entrée ou sortie d'un job), identifié par une URI `artifact://{id}`. |
| **Attempt** (tentative) | Une exécution d'un job par un worker. Un job a 1..N tentatives (retries, reprise après panne). |
| **Lease** (bail) | Droit exclusif et temporaire accordé à un worker pour exécuter une tentative. Porte un `lease_id` (jeton de fencing) et une date d'expiration prolongée par heartbeat. |
| **Timeout / échéance** (deadline) | Durée maximale d'une tentative (`timeout` du job, par défaut celui de son `JobType`). L'échéance d'une tentative est son début + `timeout` : son bail n'est jamais prolongé au-delà et elle se conclut alors en `Timeout`, réessayable (F020). |
| **Heartbeat** | Signal périodique du worker qui prolonge ses baux, porte la progression de ses tentatives et lui transmet les demandes d'annulation. |
| **Progression** (progress) | Avancement de la tentative en cours rapporté par son handler (`report_progress`) : fraction de 0 à 1 et message libre, transmis par le heartbeat et exposé par `GET /jobs/{id}` (F021). Remise à zéro à chaque nouvelle tentative, conservée à la fin du job. |
| **Reaper** | Tâche de fond du Control Plane qui détecte les baux expirés et remet les jobs en file (ou les passe en échec). |
| **Worker** | Processus Rust de l'Execution Plane qui exécute des jobs. Possède un `worker_id`, des capacités et une concurrence maximale. |
| **Drain** | Arrêt gracieux d'un worker (F022) : statut `Draining`, il ne reçoit plus de job et termine ceux qu'il détient pendant son délai de grâce (`FORGE_SHUTDOWN_GRACE`), puis rend les restants (`worker_shutdown`) et se désenregistre. |
| **Capacité** | `JobType` qu'un worker déclare savoir exécuter. |
| **Handler** | Implémentation, dans un worker, du traitement d'un `JobType` (trait `JobHandler`). |
| **Control Plane** | Moteur central .NET : API, persistance, ordonnancement, suivi d'état. |
| **Execution Plane** | Ensemble des workers Rust. |
| **Application cliente** | Système tiers qui soumet des jobs et consulte leur état via l'API REST. |
| **Clé d'idempotence** | Identifiant fourni par le client à la soumission ; deux soumissions avec la même clé renvoient le même job. |
| **Dead letter** | État final `Failed` d'un job après épuisement des tentatives ; conservé pour diagnostic et relance manuelle (`GET /jobs?status=Failed&errorCode=`). |
| **Relance (retry manuel)** | Nouveau job créé à partir d'un job `Failed` (`POST /jobs/{id}/retry`), lié à lui par `retryOf` ; l'original reste `Failed`. À distinguer des tentatives automatiques (`Attempt`) d'un même job. |
