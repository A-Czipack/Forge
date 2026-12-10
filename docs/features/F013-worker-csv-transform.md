# F013 — Worker CSV : `csv.transform`

- **Statut** : Validée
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

- [ ] Tests unitaires par opération et pour chaque cas d'erreur.
- [ ] Fichier de 1 Go traité avec une mémoire résidente < 50 Mo.
- [ ] Champs contenant délimiteur, guillemets et sauts de ligne préservés à l'identique.
- [ ] `rowsIn` / `rowsOut` exacts (en-tête exclu).

## Questions / décisions

- *Lien entre l'artefact de sortie et son job (2026-12-10, reporté par F008)* : la colonne `artifacts.produced_by_job_id` existe (nullable, `ON DELETE SET NULL`) mais `POST /api/v1/artifacts` ne la renseigne pas. À décider pendant F013 : comment le worker l'indique (en-tête de téléversement, résultat du job…) et si elle est renseignée au MVP.

## Hors périmètre

Autres encodages, typage des colonnes, tri, agrégations, jointures : candidats pour une future `csv.transform.v2` ou d'autres types.
