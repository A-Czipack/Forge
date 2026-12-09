# ADR-0006 — PostgreSQL comme stockage et file d'attente

- **Statut** : Accepté
- **Date** : 2026-12-09

## Contexte

Il faut persister durablement les jobs et leur état, et les distribuer aux workers. Utiliser un broker de messages en plus d'une base impose de garder deux systèmes cohérents (outbox, double écriture) et d'exploiter un composant de plus.

## Options envisagées

1. **PostgreSQL seul** (`FOR UPDATE SKIP LOCKED` + `LISTEN/NOTIFY`) — ➕ une seule source de vérité, transitions d'état transactionnelles, requêtes riches (filtres, priorités, différés), un seul composant à opérer. ➖ plafond de débit (de l'ordre de quelques milliers de jobs/s selon le matériel), attention au vacuum sur une table très mise à jour.
2. **PostgreSQL + RabbitMQ/Kafka** — ➕ très haut débit, fan-out. ➖ double écriture (outbox), cohérence à gérer, complexité opérationnelle.
3. **Redis** — ➕ rapide. ➖ durabilité plus faible, requêtes limitées pour l'historique.

## Décision

Option 1 pour le MVP et tant que les mesures ne montrent pas de limite. L'accès à la file passe par une abstraction (`IJobQueue`) pour permettre une évolution.

## Conséquences

- Index partiels sur `status = 'Queued'` et `status = 'Running'` pour garder les requêtes chaudes rapides ; réglage d'autovacuum de la table `jobs`.
- Historique des tentatives dans une table séparée pour limiter les mises à jour de lignes larges.
- Déclencheur de révision : débit soutenu > 1 000 jobs/s, ou contention mesurée sur la prise de bail (question ouverte Q1).
