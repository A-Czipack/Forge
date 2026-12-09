# F008 — Stockage et API d'artefacts

- **Statut** : Validée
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

- [ ] Téléverser puis télécharger un fichier de 500 Mo sans dépasser 100 Mo de mémoire supplémentaire sur le Control Plane.
- [ ] Le sha256 renvoyé correspond au contenu.
- [ ] Une coupure pendant l'upload ne laisse ni artefact visible ni fichier final.

## Hors périmètre

S3 (F030), purge (F029), contrôle d'accès (F023/F026).
