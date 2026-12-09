# ADR-0010 — Observabilité avec OpenTelemetry

- **Statut** : Accepté
- **Date** : 2026-12-09

## Contexte

Un job traverse plusieurs processus et deux langages (application cliente → Control Plane → base → worker). Diagnostiquer un job lent ou en échec exige de suivre ce parcours de bout en bout.

## Options envisagées

1. **Logs seuls, corrélés par `job_id`** — ➕ simple. ➖ pas de vue de latence ni de métriques agrégées.
2. **Outil propriétaire (APM d'un éditeur)** — ➕ clé en main. ➖ dépendance, SDK différents en .NET et Rust.
3. **OpenTelemetry (traces, métriques, logs) exporté en OTLP** — ➕ standard, SDK officiels en .NET et Rust, backend interchangeable. ➖ configuration initiale.

## Décision

Option 3.

- Le contexte W3C `traceparent` de la requête de soumission est **persisté avec le job** et transmis au worker dans `LeasedJob.trace_context` : l'exécution apparaît dans la même trace que la soumission, même des heures plus tard (lien de span).
- Logs structurés JSON avec `job_id`, `attempt`, `lease_id`, `worker_id`, `trace_id`.
- Métriques minimales : jobs soumis/terminés par type et statut, profondeur de file et âge du plus vieux job par type, durée d'exécution, baux expirés, workers en ligne.

## Conséquences

- Docker-compose local avec un collecteur et un backend de visualisation (ex. Jaeger/Grafana) — détail dans F024.
- Nommage des métriques et attributs suivant les conventions sémantiques OpenTelemetry, préfixe `forge.`.
