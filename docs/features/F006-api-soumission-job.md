# F006 — API de soumission de job

- **Statut** : Validée
- **Lot** : 1 — MVP
- **Dépend de** : F005
- **ADR liées** : [0008](../adr/0008-api-rest-soumission.md), [0007](../adr/0007-semantique-at-least-once.md)

## Objectif

Permettre à une application de soumettre un job et d'obtenir immédiatement son identifiant.

## Comportement attendu

`POST /api/v1/jobs` — corps : `type`, `payload`, `maxAttempts?`, `timeoutSeconds?`, `labels?` ; en-tête `Idempotency-Key?`.

| Cas | Réponse |
|---|---|
| Valide | `202` + `Location` + `{ id, status: "Queued", createdAt }` |
| Même `Idempotency-Key` et même corps | `200` + job existant |
| Même `Idempotency-Key`, corps différent | `409` problem+json |
| `type` mal formé, payload absent ou > 1 Mio, `maxAttempts` hors bornes | `400` problem+json détaillant les champs |

- Le job est persisté **avant** la réponse (durabilité) et un `NOTIFY forge_jobs` est émis après commit.
- Au MVP, `client_id` vaut une constante (`anonymous`) en attendant F023.

## Critères d'acceptation

- [ ] Tests d'intégration couvrant chaque ligne du tableau.
- [ ] 50 requêtes concurrentes avec la même clé créent exactement un job.
- [ ] Le contrat OpenAPI est généré et exporté dans `contracts/openapi/forge-api.v1.json`.

## Hors périmètre

Validation par catalogue de types (F014), authentification (F023), priorités et `runAt` (F028).
