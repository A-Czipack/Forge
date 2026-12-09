# ADR-0009 — Données volumineuses passées par référence (artefacts)

- **Statut** : Accepté
- **Date** : 2026-12-09

## Contexte

Le premier worker traite des fichiers CSV potentiellement volumineux. Mettre ces données dans le payload JSON du job alourdirait la base, les requêtes de prise de bail et les messages gRPC.

## Options envisagées

1. **Données inline dans le payload** — ➕ trivial. ➖ taille limitée, base gonflée, non adapté au streaming.
2. **URI fournies par le client vers son propre stockage** (S3, partage réseau) — ➕ pas de transit par Forge. ➖ les workers doivent avoir accès et identifiants vers chaque stockage client ; sécurité dispersée.
3. **Artefacts gérés par Forge** : API `/api/v1/artifacts` (upload/download en flux) devant un stockage enfichable ; le payload référence `artifact://{id}`. ➕ point d'accès unique et sécurisé, workers sans identifiants de stockage, traçabilité entrée → sortie. ➖ le Control Plane est sur le chemin des données.

## Décision

Option 3, avec un `IArtifactStore` enfichable :

- **MVP** : stockage sur système de fichiers local du Control Plane (suffisant pour une instance unique et le développement).
- **Cible** : stockage S3 compatible ; le Control Plane pourra alors rediriger vers des URL pré-signées pour sortir du chemin des données, sans changer les URI `artifact://`.

Payload et résultat JSON sont plafonnés à 1 Mio.

## Conséquences

- Un artefact est immuable une fois écrit ; son SHA-256 est calculé à l'écriture.
- Le multi-instance du Control Plane nécessite le stockage S3 (ou un volume partagé).
- Rétention et purge des artefacts à définir (Q5).
