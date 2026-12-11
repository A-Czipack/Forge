# F021 — Progression d'un job (pourcentage, message)

- **Statut** : Validée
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

- [ ] Étant donné un handler qui appelle `report_progress` 1 000 fois entre deux heartbeats, alors le heartbeat suivant porte une seule progression pour son bail, la dernière, et aucun appel supplémentaire n'est fait.
- [ ] Étant donné un heartbeat portant `progress = 0.42` et `message = "step 2"` pour un bail détenu, alors `GET /jobs/{id}` renvoie `progress { value: 0.42, message: "step 2", updatedAt: <instant du heartbeat> }`.
- [ ] Étant donné un heartbeat avec une progression de 1,5, −0,2, NaN, ou un message de 600 caractères, alors le heartbeat réussit et la valeur enregistrée est respectivement 1,0, 0,0, inchangée, ou le message tronqué à 512 caractères.
- [ ] Étant donné un heartbeat qui porte une progression pour un bail perdu, alors elle n'est pas enregistrée.
- [ ] Étant donné un job remis en file puis attribué à nouveau, alors sa progression est `null` jusqu'au premier rapport de la nouvelle tentative.
- [ ] Étant donné un job `Succeeded`, alors sa dernière progression reste consultable.
- [ ] Bout en bout : pendant un `csv.transform` sur un gros fichier, deux consultations espacées d'au moins deux intervalles de heartbeat montrent une progression strictement croissante, avec un message en lignes lues.
- [ ] Le contrat OpenAPI publié est régénéré (champ `progress`) et identique au contrat servi.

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
