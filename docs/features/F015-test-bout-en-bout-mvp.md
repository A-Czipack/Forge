# F015 — Test bout en bout du MVP

- **Statut** : Validée
- **Lot** : 1 — MVP
- **Dépend de** : F013, F014
- **ADR liées** : —

## Objectif

Prouver automatiquement que le MVP fonctionne : c'est le critère de fin du lot 1.

## Comportement attendu

Un test automatisé (projet `tests/Forge.EndToEnd` ou script exécuté en CI) qui :

1. démarre PostgreSQL, le Control Plane et deux instances du worker CSV (docker-compose ou Testcontainers) ;
2. téléverse un CSV de référence ;
3. soumet 20 jobs `csv.transform` ;
4. attend que tous soient `Succeeded` (timeout 60 s) ;
5. télécharge chaque sortie et la compare au résultat attendu ;
6. vérifie que les deux workers ont exécuté des jobs ;
7. soumet un job au payload invalide et vérifie qu'il finit `Failed` avec `attemptCount = 1`.

Un scénario manuel équivalent (commandes PowerShell / `curl`) est documenté dans le `README.md`.

## Critères d'acceptation

- [ ] Le test passe en CI de façon stable (10 exécutions consécutives sans échec).
- [ ] Le scénario manuel du README fonctionne sur un poste neuf avec Docker.

## Hors périmètre

Scénarios de panne (lot 2 : chaque feature de fiabilité ajoutera son scénario E2E).
