# ADR-0011 — Workers spécialisés par déclaration de capacités

- **Statut** : Accepté
- **Date** : 2026-12-09

## Contexte

Forge doit accueillir des traitements de natures différentes (CSV d'abord, puis SQL, HTTP…), avec des besoins de ressources et de dépendances distincts. Ajouter un type de traitement ne doit pas exiger de redéployer le moteur.

## Options envisagées

1. **Worker générique unique avec tous les handlers** — ➕ un seul binaire. ➖ dépendances et surfaces d'attaque cumulées, scaling non différencié, un bug d'un handler affecte tous les types.
2. **Exécution de scripts/conteneurs arbitraires** — ➕ flexibilité maximale. ➖ sandboxing, sécurité et complexité hors de portée du MVP.
3. **Workers spécialisés** : un binaire par famille de traitements, construit sur un SDK commun, qui **déclare ses `JobType`** à l'enregistrement. ➕ isolation, scaling par type, dépendances ciblées, zéro changement du Control Plane pour un nouveau type de worker. ➖ plus de binaires à déployer.

## Décision

Option 3.

- Le `JobType` (`domaine.action`) est la clé de routage : un worker ne reçoit que les jobs des types qu'il a déclarés.
- Le Control Plane tient un **catalogue des `JobType`** (limites, timeouts, retries par défaut) ; un type absent du catalogue est refusé à la soumission.
- Un changement incompatible de payload crée un nouveau type (`csv.transform.v2` ou nouveau nom), pour permettre la cohabitation de versions de workers.

## Conséquences

- Le SDK Rust concentre toute la mécanique commune ; un nouveau worker se résume à des handlers.
- Ajouter un `JobType` = nouvelle entrée de catalogue (configuration) + handler Rust.
- Post-MVP : alerter quand un `JobType` du catalogue a des jobs en file mais aucun worker en ligne.
