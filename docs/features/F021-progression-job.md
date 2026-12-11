# F021 — Progression d'un job (pourcentage, message)

- **Statut** : Terminée
- **Lot** : 2 — Fiabilité
- **Dépend de** : F011, F012
- **ADR liées** : [0005](../adr/0005-modele-pull-avec-bail.md)

## Objectif

Donner à une application une idée de l'avancement d'un job long (« 42 %, 50 000 lignes traitées ») au lieu d'un simple `Running`. Le protocole transporte déjà la progression dans le heartbeat (`LeaseProgress.progress` et `message`), mais le Control Plane l'ignore et le SDK ne l'envoie pas.

## Comportement attendu

### SDK worker

- `JobContext::report_progress(fraction: f32, message: Option<String>)` : enregistre la dernière progression de la tentative, sans appel réseau ni attente. Seule la plus récente est envoyée, avec le heartbeat groupé suivant ; un handler peut donc l'appeler aussi souvent qu'il veut.
- Une progression n'est envoyée que si elle a changé depuis le dernier heartbeat accepté ; sinon le bail est prolongé sans progression (champs absents).
- Côté SDK, une fraction NaN est ignorée, une fraction hors de [0, 1] est ramenée dans l'intervalle, un message de plus de 512 caractères est tronqué (sans couper un caractère).

### Control Plane

- Pour chaque bail prolongé par le heartbeat, une progression présente est enregistrée sur le job : `progress` (0,0 à 1,0), `progress_message`, `progress_updated_at` (instant du heartbeat). Un champ absent laisse la valeur précédente inchangée.
- Le Control Plane applique les mêmes règles que le SDK (NaN ignoré, valeur ramenée dans [0, 1], message tronqué à 512 caractères) : une progression invalide ne fait jamais échouer le heartbeat.
- La progression d'un bail dans `lost` est ignorée.
- La progression est remise à zéro (champs `null`) à chaque nouvelle tentative (`Job.Lease`) ; elle est conservée telle quelle quand le job se termine.
- `GET /api/v1/jobs/{id}` expose `progress { value, message, updatedAt }`, `null` tant qu'aucune progression n'a été reçue pour la tentative courante ou la dernière. Ajout rétrocompatible au contrat OpenAPI ; la liste ne l'expose pas.

### Worker CSV

- `csv.transform` rapporte sa progression toutes les 1 024 lignes (au rythme de sa vérification d'annulation) : fraction = octets d'entrée lus / taille de l'artefact d'entrée, message `"<n> rows read"`. La taille est celle de l'artefact (`size_bytes`) ; une entrée vide rapporte 1,0.

## Critères d'acceptation

- [x] Étant donné un handler qui appelle `report_progress` 1 000 fois entre deux heartbeats, alors le heartbeat suivant porte une seule progression pour son bail, la dernière, et aucun appel supplémentaire n'est fait.
- [x] Étant donné un heartbeat portant `progress = 0.42` et `message = "step 2"` pour un bail détenu, alors `GET /jobs/{id}` renvoie `progress { value: 0.42, message: "step 2", updatedAt: <instant du heartbeat> }`.
- [x] Étant donné un heartbeat avec une progression de 1,5, −0,2, NaN, ou un message de 600 caractères, alors le heartbeat réussit et la valeur enregistrée est respectivement 1,0, 0,0, inchangée, ou le message tronqué à 512 caractères.
- [x] Étant donné un heartbeat qui porte une progression pour un bail perdu, alors elle n'est pas enregistrée.
- [x] Étant donné un job remis en file puis attribué à nouveau, alors sa progression est `null` jusqu'au premier rapport de la nouvelle tentative.
- [x] Étant donné un job `Succeeded`, alors sa dernière progression reste consultable.
- [x] Bout en bout : pendant un `csv.transform` sur un gros fichier, deux consultations espacées d'au moins deux intervalles de heartbeat montrent une progression strictement croissante, avec un message en lignes lues.
- [x] Le contrat OpenAPI publié est régénéré (champ `progress`) et identique au contrat servi.

## Hors périmètre

- Historique de la progression, ou flux de progression en temps réel (SSE, WebSocket) : non prévu.
- Notification de la progression par webhook : F027 ne notifie que la fin d'un job.
- Estimation du temps restant : à la charge du client.

## Notes techniques

- Migration : colonnes `jobs.progress real NULL` (`CHECK progress BETWEEN 0 AND 1`), `jobs.progress_message text NULL`, `jobs.progress_updated_at timestamptz NULL`. Le heartbeat écrit déjà la ligne du job (prolongation du bail, `row_version`) : la progression n'ajoute pas d'écriture.
- Domaine : `Job.ExtendLease(leaseId, now, duration, progress?)` ou méthode dédiée appelée dans la même transition ; la normalisation des valeurs vit dans un value object `Progress`.
- Pas de changement du `.proto` : `LeaseProgress.progress` et `message` existent (champs `optional`, présence détectable).
- SDK : la dernière progression est rangée dans le registre des baux (`leases`) ; le worker CSV obtient la taille de l'entrée par le client d'artefacts (en-tête `Content-Length` de `GET /artifacts/{id}`), à exposer sur `ArtifactReader` si ce n'est pas déjà le cas.
- Docs à mettre à jour : [worker-protocol.md §2.3](../architecture/worker-protocol.md#23-heartbeat-f011), [execution-plane.md §3 et §5](../architecture/execution-plane.md#3-contrat-dun-handler), [control-plane.md §3.1](../architecture/control-plane.md#31-api-publique-rest-applications-clientes), [data-model.md](../architecture/data-model.md).

## Questions / décisions

- *Q1 — Progression au-delà d'un heartbeat (2026-12-11)* : elle n'est visible qu'au heartbeat suivant (10 s par défaut). Faut-il un appel dédié pour une progression plus fraîche ?
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, non : le heartbeat suffit pour l'usage visé (suivi humain d'un job long) et évite une RPC et une écriture de plus.
- *Q2 — Progression du worker CSV dans cette feature (2026-12-11)* ?
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, oui, pour que la feature soit démontrable de bout en bout avec le seul worker livré.
- *Q3 — Progression dans la liste `GET /jobs` (2026-12-11)* ?
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, non, détail seulement ; à ajouter avec la console d'administration si besoin.
- *Q4 — Message sans fraction (2026-12-11, implémentation)* : un heartbeat peut porter un message sans `progress` alors qu'aucune fraction n'a encore été reçue pour la tentative.
  - **Réponse (appliquée, à confirmer)** : le message est enregistré seul : `progress.value` vaut `null` dans `GET /jobs/{id}` (le contrat le déclare nullable) et la colonne `progress` reste null. Côté SDK, `report_progress` avec une fraction NaN envoie de même le message seul ; un appel sans fraction ni message ne change rien.
- *Q5 — Dernier rapport du worker CSV (2026-12-11, implémentation)* : « une entrée vide rapporte 1,0 » suppose un rapport hors du rythme des 1 024 lignes.
  - **Réponse (appliquée, à confirmer)** : le worker CSV rapporte aussi une fois à la fin de l'entrée (fraction 1,0, `"<n> rows read"`). Ce rapport n'atteint le Control Plane que si un heartbeat part avant la fin de la tentative.
- *Q6 — Rythme des heartbeats du test bout en bout (2026-12-11, implémentation)* : le fichier d'environ 570 Mo des tests F019 et F020 est transformé en 1 à 2 s sur un poste de développement : avec un heartbeat par seconde, la première progression lue était déjà à 92 % et le job fini avant la seconde lecture.
  - **Réponse (appliquée, à confirmer)** : l'environnement bout en bout envoie un heartbeat toutes les 250 ms (`FORGE_HEARTBEAT_INTERVAL`, au lieu d'une seconde), ce qui garde le gros fichier tel quel ; les deux lectures sont espacées de 2,5 intervalles. Les autres scénarios n'en dépendent pas (l'annulation arrive plus vite).
- *Q7 — Longueur d'un message (2026-12-11, implémentation)* : « 512 caractères ».
  - **Réponse (appliquée)** : 512 points de code Unicode, dans les deux planes (`chars()` en Rust, runes en .NET), pour qu'un message tronqué par le SDK ne le soit jamais une seconde fois par le Control Plane. Pour un `lease_id` répété dans un heartbeat, seule la première entrée compte (avec sa progression), comme pour la fusion des doublons de F011.

## Notes d'implémentation

- Domaine : value object `Progress` (`Value`, `Message`, `UpdatedAt`) avec `Progress.Apply(previous, value, message, now)` qui normalise (NaN ignoré, `Math.Clamp`, troncature par runes) et laisse inchangé un champ absent ; `Job.ExtendLease(leaseId, now, duration, progress?, progressMessage?)` l'applique sous un bail valide seulement ; `Job.Lease` remet `Progress` à null.
- Persistance : migration `AddJobProgress` (colonnes `progress real`, `progress_message text`, `progress_updated_at timestamptz`, `CHECK progress BETWEEN 0 AND 1`) ; `Progress` est un type complexe optionnel d'EF Core, nul tant que `progress_updated_at` l'est. Aucune écriture de plus : la progression part dans l'`UPDATE` de la prolongation.
- Application et gRPC : `HeartbeatCommand` porte des `HeartbeatLease(LeaseId, Progress?, Message?)`, remplis depuis la présence des champs `optional` du `.proto` (inchangé).
- API : `JobResponse.Progress` (`JobProgressResponse { value, message, updatedAt }`), contrat OpenAPI régénéré ; la liste n'en a pas (son test vérifie déjà ses champs exacts).
- SDK : `ProgressCell` par bail dans le registre des baux (dernière progression rapportée, dernière acceptée), partagée avec `JobContext` ; `report_progress` ne fait qu'une affectation sous verrou. Le heartbeat envoie la progression en attente de chaque bail et ne la marque acceptée que pour un bail qui n'est pas dans `lost` : une progression d'un heartbeat en échec est renvoyée.
- Worker CSV : `transform_artifact` prend un rappel de progression (`FnMut(f32, String)`), appelé depuis le thread bloquant ; `transform::run` compte les octets lus (avant le saut du BOM) et rapporte toutes les 1 024 lignes puis à la fin ; la taille vient de `ArtifactReader::content_length()` (déjà exposé). Le faux serveur d'artefacts des tests envoie désormais `Content-Length` pour les contenus générés, comme le Control Plane.
- Tests : domaine (`JobProgressTests`, `ProgressTests`), persistance (aller-retour), protocole et API contre PostgreSQL (`Workers/JobProgressTests`), SDK (registre et `tests/progress.rs` avec le faux Control Plane), worker CSV (`transform` et `tests/handler.rs`), bout en bout (`The_progress_of_a_large_transformation_grows_between_two_reads_with_the_rows_read`).
