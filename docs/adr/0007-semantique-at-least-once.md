# ADR-0007 — Livraison at-least-once et handlers idempotents

- **Statut** : Accepté
- **Date** : 2026-12-09

## Contexte

Dans un système distribué, un worker peut terminer un traitement puis tomber (ou perdre le réseau) avant d'avoir rendu compte. Le Control Plane ne peut pas distinguer ce cas d'un worker tombé en cours de traitement.

## Options envisagées

1. **At-most-once** — ➕ jamais de double exécution. ➖ des jobs peuvent être perdus : inacceptable pour un moteur de tâches.
2. **At-least-once** — ➕ aucun job perdu. ➖ double exécution possible : les traitements doivent être idempotents.
3. **Exactly-once** — ➖ impossible en général avec des effets de bord externes ; nécessite des transactions distribuées.

## Décision

Option 2, avec ces garanties :

- **Côté Control Plane** : une seule tentative peut faire passer un job en état terminal (fencing par `lease_id`). Le résultat enregistré est donc unique, même si le traitement a tourné deux fois.
- **Côté soumission** : clé d'idempotence (`Idempotency-Key`) pour qu'une application qui rejoue sa requête ne crée pas deux jobs.
- **Côté worker** : chaque handler doit être idempotent. Le SDK fournit `job_id` et `attempt` pour construire des clés de déduplication ; les artefacts de sortie sont écrits sous un nom dérivé de la tentative et seul celui de la tentative gagnante est référencé.

## Conséquences

- La documentation de chaque `JobType` précise comment son idempotence est assurée.
- Les handlers qui appellent des systèmes externes (HTTP, SQL, post-MVP) devront propager une clé d'idempotence vers ces systèmes.
- Les artefacts des tentatives perdantes deviennent orphelins : prévoir une purge.
