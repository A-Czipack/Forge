# F009 — Enregistrement des workers (gRPC)

- **Statut** : Validée
- **Lot** : 1 — MVP
- **Dépend de** : F002, F005
- **ADR liées** : [0011](../adr/0011-workers-specialises-par-capacites.md)

## Objectif

Connaître les workers présents et leurs capacités.

## Comportement attendu

- `RegisterWorker` : crée ou met à jour (upsert) le worker, statut `Online`, renvoie `lease_duration` et `heartbeat_interval` issus de la configuration.
- Réenregistrement d'un `worker_id` existant : mise à jour des capacités, pas d'erreur (redémarrage).
- `DeregisterWorker` : statut `Offline` ; les baux en cours ne sont **pas** libérés (ils expireront).
- `job_types` vide ⇒ `INVALID_ARGUMENT`.
- Endpoint de lecture `GET /api/v1/workers` (liste, capacités, dernier heartbeat) pour le diagnostic.

## Critères d'acceptation

- [ ] Enregistrer, réenregistrer avec d'autres capacités, désenregistrer : état en base conforme à chaque étape.
- [ ] Test d'intégration via un client gRPC .NET de test.

## Hors périmètre

`unknown_job_types` (F014), authentification des workers (F026).
