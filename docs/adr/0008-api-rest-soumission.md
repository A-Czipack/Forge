# ADR-0008 — API publique REST/JSON pour la soumission

- **Statut** : Accepté — authentification précisée par [ADR-0012](0012-authentification-clients-oidc.md)
- **Date** : 2026-12-09

## Contexte

Les applications clientes sont hétérogènes (langages, équipes). Elles doivent soumettre des jobs, consulter leur état et récupérer leurs résultats avec un minimum d'outillage.

## Options envisagées

1. **REST/JSON + OpenAPI** — ➕ utilisable depuis n'importe quel langage ou `curl`, passe tous les proxys, documentation et clients générables. ➖ moins efficace que gRPC (négligeable pour cet usage).
2. **gRPC** — ➕ cohérent avec le protocole worker. ➖ barrière d'entrée pour les clients, HTTP/2 requis.
3. **Soumission par message (file)** — ➕ découplage. ➖ pas de retour synchrone de l'identifiant, outillage requis côté client.

## Décision

Option 1, préfixe versionné `/api/v1`, contrat OpenAPI généré depuis le Control Plane et publié dans `contracts/openapi/`.

- Soumission → `202 Accepted` avec `Location: /api/v1/jobs/{id}`.
- `Idempotency-Key` : même clé + même payload ⇒ même job (`200`) ; même clé + payload différent ⇒ `409`.
- Erreurs en `application/problem+json` (RFC 9457).
- Pagination par curseur.
- Noms de champs JSON en camelCase.

## Conséquences

- Notification de fin par **polling** au MVP ; webhooks prévus (F027) selon la réponse à la question ouverte Q3.
- Authentification par clé d'API au premier lot sécurité (F023), à revoir selon Q2.
