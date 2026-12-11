# F008 — Stockage et API d'artefacts

- **Statut** : Terminée
- **Lot** : 1 — MVP
- **Dépend de** : F005
- **ADR liées** : [0009](../adr/0009-donnees-volumineuses-par-reference.md)

## Objectif

Permettre aux applications et aux workers d'échanger des fichiers volumineux par référence `artifact://{id}`.

## Comportement attendu

- `POST /api/v1/artifacts` : corps binaire en flux, en-têtes `Content-Type` et `X-Forge-Filename?` → `201 { id, uri, sizeBytes, sha256, contentType }`.
- `GET /api/v1/artifacts/{id}` : contenu en flux, `Content-Length`, `ETag` = sha256 ; `404` si inconnu.
- `IArtifactStore` avec implémentation système de fichiers (`Artifacts:RootPath`), écriture dans un fichier temporaire puis renommage atomique.
- Table `artifacts` (métadonnées) ; artefact immuable.
- Taille maximale configurable (défaut 1 Gio).

## Critères d'acceptation

- [x] Téléverser puis télécharger un fichier de 500 Mo sans dépasser 100 Mo de mémoire supplémentaire sur le Control Plane. *`LargeArtifactTests.A_500_MB_artifact_is_uploaded_then_downloaded_with_less_than_100_MB_of_additional_memory` : vrai Kestrel et client socket (`KestrelForgeApiFactory`), contenu de 500 Mo généré à la lecture ; pic du tas managé du processus de test (Control Plane et client) au-dessus de son niveau initial < 100 Mo à l'upload comme au téléchargement (mesuré : ~5 Mo et ~12 Mo), taille, sha256 et `ETag` vérifiés à l'arrivée.*
- [x] Le sha256 renvoyé correspond au contenu. *`UploadArtifactTests` (contenu aléatoire, contenu vide), `DownloadArtifactTests` (même sha256 en `ETag` et sur le contenu relu), test de 500 Mo, `FileSystemArtifactStoreTests`.*
- [x] Une coupure pendant l'upload ne laisse ni artefact visible ni fichier final. *`LargeArtifactTests.An_upload_cut_by_the_client_leaves_neither_a_visible_artifact_nor_a_final_file` : connexion coupée par le client après 20 Mo sur 50 ; mêmes lignes `artifacts`, mêmes fichiers et aucun temporaire avant et après. Également : dépassement de la taille maximale annoncé ou en flux (`413`), en-têtes invalides (`400`), et côté stockage source en erreur, annulation et dépassement (`FileSystemArtifactStoreTests`).*

## Hors périmètre

S3 (F030), purge (F029), contrôle d'accès (F023/F026).

## Notes techniques

- Code : `Artifact` et `ArtifactId` (`Forge.Domain/Artifacts`) ; `IArtifactStore`, `UploadArtifact`, `DownloadArtifact`, `ArtifactLimits` (`Forge.Application/Artifacts`) ; `FileSystemArtifactStore` (`Forge.Infrastructure/Artifacts`) ; `ArtifactEndpoints`, `ArtifactResponse`, `ArtifactsOpenApi` (`Forge.Api/Artifacts`). Migration `AddArtifacts`. Comportement détaillé : [control-plane.md §3.1](../architecture/control-plane.md#31-api-publique-rest-applications-clientes) et [data-model.md](../architecture/data-model.md).
- Ordre d'écriture : temporaire → vidage sur disque → renommage → insertion de la ligne. Un artefact visible a donc toujours un contenu complet ; un échec de l'insertion supprime le fichier final.
- Le corps est lu par `request.Body` (pas de liaison) et la limite de Kestrel est levée par `IHttpMaxRequestBodySizeFeature` : la taille maximale est appliquée par le stockage pendant la lecture, pour répondre un `413` problem+json. Pas de métadonnée `Accepts` sur l'endpoint (elle ferait refuser par le routage tout autre `Content-Type`) : le corps « tout type, binaire » est décrit par un transformateur OpenAPI.
- Téléchargement par `TypedResults.Stream` avec `entityTag` : `Content-Length` vient de la longueur du fichier, `If-None-Match` est géré par ASP.NET Core. Pas de requêtes partielles (`Range`).
- Le serveur de test en mémoire (TestServer) bufferise les corps de requête : les tests de mémoire et de coupure tournent sur un vrai Kestrel (`WebApplicationFactory.UseKestrel`, .NET 10). Les tests d'artefacts sont dans une même collection xUnit, exécutée en série, pour comparer le stockage avant et après.
- Déploiement : volume `forge-artifacts` monté sur `/var/lib/forge/artifacts` (`Artifacts__RootPath`), répertoire créé dans l'image avec l'utilisateur de l'application pour propriétaire. `Forge.Api migrate` n'exige pas `Artifacts:RootPath`.
- Les noms de fichier arrivent par un en-tête HTTP, donc en ASCII ; `Content-Disposition` porte aussi `filename*` (UTF-8).

## Questions / décisions

- *`Content-Type` absent au téléversement (2026-12-10)*.
  - **Réponse (décision utilisateur)** : vaut `application/octet-stream`, enregistré et renvoyé tel quel. Un `Content-Type` mal formé est refusé en `400`.
- *Devenir de `X-Forge-Filename` (2026-12-10)*.
  - **Réponse (décision utilisateur)** : stocké dans une colonne `artifacts.file_name` (null si absent ; 1 à 255 caractères, sans séparateur de chemin ni caractère de contrôle), renvoyé au téléchargement par `Content-Disposition: attachment; filename=…`. La réponse `201` reste `{ id, uri, sizeBytes, sha256, contentType }`.
- *Renseignement de `produced_by_job_id` (2026-12-10)*.
  - **Réponse (décision utilisateur)** : colonne nullable créée par F008, toujours null ; le worker CSV (F013) décide comment la renseigner.
- *Fichiers temporaires laissés par un plantage du Control Plane pendant un téléversement (2026-12-10)*.
  - **Réponse (décision utilisateur)** : F008 supprime le temporaire sur toute erreur ou coupure côté client ; les restes d'un plantage serveur sont purgés par F029.
