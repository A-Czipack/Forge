# F007 — API de consultation des jobs

- **Statut** : Validée
- **Lot** : 1 — MVP
- **Dépend de** : F005
- **ADR liées** : [0008](../adr/0008-api-rest-soumission.md)

## Objectif

Permettre à l'application de suivre ses jobs jusqu'au résultat.

## Comportement attendu

- `GET /api/v1/jobs/{id}` → `200` avec `id`, `type`, `status`, `attemptCount`, `maxAttempts`, `createdAt`, `startedAt`, `finishedAt`, `result` (si `Succeeded`), `error { code, message }` (si `Failed`), `attempts[]` (numéro, worker, issue, dates). `404` si inconnu.
- `GET /api/v1/jobs?type=&status=&limit=&cursor=` → liste triée par `createdAt` décroissant, pagination par curseur opaque, `limit` ≤ 100 (défaut 20).
- Le payload n'est pas renvoyé dans la liste (seulement dans le détail).

## Critères d'acceptation

- [ ] Détail correct pour un job dans chacun des statuts.
- [ ] Parcourir 250 jobs par pages de 100 renvoie chaque job exactement une fois, même si des jobs sont créés pendant le parcours.
- [ ] Filtres `type` et `status` combinables.

## Hors périmètre

Restriction aux jobs du client authentifié (F023).
