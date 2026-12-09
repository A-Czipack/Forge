# F014 — Catalogue des types de job

- **Statut** : Validée
- **Lot** : 1 — MVP
- **Dépend de** : F006
- **ADR liées** : [0011](../adr/0011-workers-specialises-par-capacites.md)

## Objectif

Refuser à la soumission les jobs que personne ne saura exécuter, et porter les paramètres par défaut de chaque type.

## Comportement attendu

- Section de configuration `JobTypes` :

  ```json
  "JobTypes": {
    "csv.transform": { "defaultMaxAttempts": 3, "maxMaxAttempts": 10, "defaultTimeout": "00:10:00", "maxPayloadBytes": 65536 }
  }
  ```

- Soumission d'un type absent ⇒ `400` (`unknown_job_type`).
- Valeurs par défaut appliquées quand le client ne les précise pas ; bornes vérifiées sinon.
- `RegisterWorker` renvoie dans `unknown_job_types` les capacités absentes du catalogue (le worker journalise un avertissement mais démarre).
- `GET /api/v1/job-types` liste le catalogue et le nombre de workers en ligne par type.

## Critères d'acceptation

- [ ] Type inconnu refusé, type connu accepté avec les défauts appliqués.
- [ ] `maxAttempts` au-delà de `maxMaxAttempts` ⇒ `400`.
- [ ] Un worker déclarant `foo.bar` reçoit `unknown_job_types = ["foo.bar"]`.

## Hors périmètre

Validation du schéma de payload par type (idée future : JSON Schema dans le catalogue).
