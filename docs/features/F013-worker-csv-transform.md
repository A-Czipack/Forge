# F013 — Worker CSV : `csv.transform`

- **Statut** : Terminée
- **Lot** : 1 — MVP
- **Dépend de** : F008, F012
- **ADR liées** : [0009](../adr/0009-donnees-volumineuses-par-reference.md), [0007](../adr/0007-semantique-at-least-once.md)

## Objectif

Premier worker spécialisé : transformer un fichier CSV en flux et produire un nouvel artefact.

## Comportement attendu

Payload et résultat conformes à [execution-plane.md](../architecture/execution-plane.md#5-worker-csv-csvtransform).

Format d'entrée : `delimiter` (1 caractère, défaut `,`), `hasHeader` (défaut `true`), `encoding` (`utf-8` uniquement au MVP), guillemets RFC 4180.

Opérations du MVP, appliquées dans l'ordre :

| `op` | Paramètres | Effet |
|---|---|---|
| `select` | `columns: string[]` | Garde et ordonne ces colonnes. |
| `rename` | `from`, `to` | Renomme une colonne. |
| `filter` | `column` + un seul de `equals`, `notEquals`, `contains`, `isEmpty: bool` | Garde les lignes satisfaisant la condition (comparaison textuelle). |

Sortie : `delimiter` (défaut identique à l'entrée), toujours avec en-tête.

Erreurs :

- payload invalide, colonne inconnue, opération inconnue ⇒ `Fatal` (code `invalid_payload`, `unknown_column`…) ;
- ligne CSV mal formée ⇒ `Fatal` (code `malformed_csv`, numéro de ligne dans le message) ;
- artefact d'entrée introuvable ⇒ `Fatal` ; erreur réseau ⇒ `Retryable`.

Idempotence : l'artefact de sortie est créé pour la tentative ; rejouer produit un nouvel artefact identique, seul celui de la tentative gagnante est référencé.

## Critères d'acceptation

- [x] Tests unitaires par opération et pour chaque cas d'erreur. *`transform::tests` : `select` (`select_keeps_and_orders_the_columns`), `rename` (dont vers son propre nom, vers un nom existant ⇒ `duplicate_column`), `filter` (`equals`, `notEquals`, `contains`, `isEmpty` vrai/faux, cumul), ordre des opérations (`operations_apply_in_order`, `an_operation_sees_the_columns_left_by_the_previous_ones`), sans en-tête (`column1`…), BOM, entrée vide ; erreurs `unknown_column`, `duplicate_column`, `malformed_csv` et `invalid_encoding` avec leur ligne (CRLF, LF, champ sur plusieurs lignes, ligne 100 002), lecture et écriture en échec, annulation. `payload::tests` : défauts, délimiteurs refusés, encodage, `unknown_operation`, opérations invalides. `tests/handler.rs` (faux Control Plane d'artefacts en TLS) : `invalid_payload` et `unknown_operation` sans aucune requête, référence d'entrée invalide, `input_not_found`, colonne inconnue et CSV mal formé sans artefact laissé, UTF-8 invalide, Control Plane injoignable (`Retryable input_read_failed`), téléversement refusé `503` (`Retryable`) / `413` (`Fatal`) avec la raison, annulation en cours de traitement sans artefact.*
- [x] Fichier de 1 Go traité avec une mémoire résidente < 50 Mo. *`tests/memory.rs` (seul test de son binaire) : 1 073 805 180 octets générés au téléchargement par le faux Control Plane, sortie comptée sans être stockée ; pic de mémoire résidente du processus entier (worker et faux serveur) échantillonné toutes les 5 ms : ~23 Mo (13 Mo avant), en ~3 s. `rowsIn`, `rowsOut` et nombre de lignes de la sortie vérifiés.*
- [x] Champs contenant délimiteur, guillemets et sauts de ligne préservés à l'identique. *`fields_with_delimiters_quotes_and_line_breaks_are_preserved` (virgule, `"`, LF, CRLF, vide, espaces, Unicode, relus après changement de délimiteur `,` → `,` `;` tabulation), `the_output_quotes_only_when_needed`, et de bout en bout `transforms_the_input_artifact_into_a_new_artifact` (octets exacts de la sortie).*
- [x] `rowsIn` / `rowsOut` exacts (en-tête exclu). *Vérifiés dans les tests de transformation (dont en-tête seul ⇒ 0/0, sans en-tête ⇒ toutes les lignes), de bout en bout et sur le fichier de 1 Go.*

## Notes techniques

- Code : `forge-worker-csv` devient bibliothèque + binaire : `payload` (`TransformSpec`, lecture et contrôle du payload), `transform` (transformation synchrone en flux, `Plan` compilé contre l'en-tête), `handler` (`CsvTransformHandler`, `transform_artifact`, codes d'erreur) ; `main.rs` lance `WorkerBuilder::from_env()` avec ce handler. Comportement détaillé : [execution-plane.md §5](../architecture/execution-plane.md#5-worker-csv-csvtransform).
- Le parseur `csv` est synchrone : la transformation tourne dans `spawn_blocking`, l'artefact d'entrée (`AsyncRead`) et la sortie (`AsyncWrite`) lui sont passés par `tokio_util::io::SyncIoBridge`. Tampons de 64 Kio en lecture et en écriture, enregistrement réutilisé d'une ligne à l'autre. Une écriture en échec signifie que le téléversement s'est terminé : sa raison est lue dans `ArtifactWriter::finish()`. Sur toute autre erreur, l'écrivain est abandonné, ce qui coupe le téléversement (pas d'artefact).
- Numéros de ligne : le parseur termine un enregistrement sur le CR d'un CRLF et ne consomme le LF qu'avec l'enregistrement suivant, dont la position compte alors une ligne de moins. Le worker garde les 128 derniers Kio lus (`RecentBytes`) pour savoir si l'enregistrement commence par ce LF et corriger.
- `X-Forge-Job-Id` : `Artifact.ProducedByJobId` (domaine) remplace la propriété fantôme d'EF, sans nouvelle migration (même colonne). `UploadArtifact` vérifie l'existence du job avant de lire le corps. Côté SDK, `ArtifactClient::for_job` (interne) donne au `JobContext` un client qui envoie l'en-tête, utilisé aussi pour `result.json` (`artifacts_created_by_a_handler_record_its_job`, `a_result_over_1_mib_is_sent_as_an_artifact`).
- Le test de mémoire tient en ~3 s en debug : `csv` et `csv-core` sont compilés optimisés même en profil `dev` (`[profile.dev.package.*]` du workspace). Mesure : crate `memory-stats` (dépendance de test).

## Questions / décisions

- *Lien entre l'artefact de sortie et son job (2026-12-10, reporté par F008)* : la colonne `artifacts.produced_by_job_id` existe (nullable, `ON DELETE SET NULL`) mais `POST /api/v1/artifacts` ne la renseigne pas. À décider pendant F013 : comment le worker l'indique (en-tête de téléversement, résultat du job…) et si elle est renseignée au MVP.
  - **Réponse (décision utilisateur, 2026-12-10)** : en-tête `X-Forge-Job-Id` sur `POST /api/v1/artifacts`, renseigné au MVP. Le SDK l'ajoute à tout artefact créé par le client d'artefacts d'un `JobContext` (sortie CSV, `result.json`) ; le Control Plane le lit et répond `400` si ce n'est pas un UUID ou si aucun job ne le porte. Sans l'en-tête (applications clientes), la colonne reste null.
- *Colonnes d'un fichier sans en-tête (`hasHeader: false`, 2026-12-10)* : comment les opérations les désignent, et quel en-tête écrire en sortie.
  - **Réponse (décision utilisateur)** : noms générés `column1`, `column2`… `columnN` (N = nombre de champs de la première ligne), utilisés par les opérations et écrits comme en-tête de sortie.
- *Cas limites (2026-12-10)*.
  - **Réponse (décision utilisateur)** : ligne au nombre de champs différent de la première ⇒ `malformed_csv` ; nom en double dans l'en-tête, ou `rename` vers un nom existant ⇒ `Fatal duplicate_column` ; délimiteur = un caractère ASCII autre que `"`, CR, LF, sinon `invalid_payload` ; BOM UTF-8 ignoré ; UTF-8 invalide ⇒ `Fatal invalid_encoding` ; sortie avec guillemets seulement si nécessaire et fins de ligne CRLF (RFC 4180).
- *Test du critère de mémoire (2026-12-10)*.
  - **Réponse (décision utilisateur)** : test lancé par `cargo test` (binaire de test dédié, 1 Go généré à la volée par le faux Control Plane, pic résident mesuré dans le processus), `csv` compilé optimisé en dev pour rester rapide.
- *Choix d'implémentation laissés au worker (2026-12-10, non soumis)* : champ inconnu dans le payload ⇒ `invalid_payload` (une faute de frappe ne passe pas inaperçue) ; `encoding` accepte `utf-8`/`utf8` sans casse ; `select` vide ou avec doublon ⇒ `invalid_payload` ; un filtre peut porter sur une colonne qu'un `select` ultérieur retire ; entrée vide ⇒ sortie vide ; sortie `text/csv; charset=utf-8` nommée `output.csv` ; codes `input_not_found`, `input_read_failed`, `output_write_failed`, `cancelled` ([execution-plane.md §5](../architecture/execution-plane.md#5-worker-csv-csvtransform)).

## Hors périmètre

Autres encodages, typage des colonnes, tri, agrégations, jointures : candidats pour une future `csv.transform.v2` ou d'autres types.
