# ADR-0005 — Attribution des jobs en pull avec bail et heartbeat

- **Statut** : Accepté
- **Date** : 2026-12-09

## Contexte

Les workers apparaissent et disparaissent (déploiement, scaling, panne). Le Control Plane doit leur distribuer des jobs sans les surcharger, et détecter qu'un worker a disparu pour reprendre son travail.

## Options envisagées

1. **Push** : le Control Plane choisit un worker et lui envoie le job. ➕ contrôle fin du placement. ➖ le Control Plane doit connaître l'adresse et la charge de chaque worker, workers joignables en entrant (pare-feu, NAT), gestion de la contre-pression complexe.
2. **Pull avec bail** : le worker demande N jobs selon ses slots libres ; il reçoit un bail à durée limitée qu'il prolonge par heartbeat. ➕ contre-pression naturelle, workers uniquement en sortant, détection de panne par expiration, scaling trivial. ➖ légère latence (atténuée par long polling + `LISTEN/NOTIFY`), placement moins fin.

## Décision

Option 2.

- Durée de bail par défaut **30 s**, heartbeat toutes les **10 s**, groupé pour tous les baux d'un worker.
- Chaque tentative reçoit un `lease_id` unique qui sert de **jeton de fencing** : toute opération avec un `lease_id` obsolète est rejetée.
- Bail expiré ⇒ tentative `LeaseExpired`, job remis en file selon la politique de retry.

## Conséquences

- Un worker figé mais vivant (GC, swap) peut perdre son bail : son résultat sera rejeté, d'où l'exigence d'idempotence ([ADR-0007](0007-semantique-at-least-once.md)).
- La durée de bail est un compromis réactivité / faux positifs, configurable.
- Le placement avancé (affinité, quotas par client) se fera dans la requête de prise de bail, sans changer le modèle.
