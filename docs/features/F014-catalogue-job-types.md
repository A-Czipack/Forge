# F014 — Catalogue des types de job

- **Statut** : Terminée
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

- [x] Type inconnu refusé, type connu accepté avec les défauts appliqués. *`SubmitJobTests` : `A_job_type_missing_from_the_catalogue_returns_400_unknown_job_type` (`foo.bar`, `csv.transform.v2` : `400`, extension `code`, rien d'écrit), `An_unknown_job_type_is_reported_with_the_errors_that_do_not_depend_on_it`, `Omitted_optional_fields_take_the_defaults_of_the_job_type` (`csv.transform` : 3 tentatives et 600 s ; type de test borné : 2 et 90 s ; type sans `defaultTimeout` : aucun), tailles de payload exactement au maximum du type acceptées et au-delà refusées (64 Kio pour `csv.transform`, 100 octets, 1 Mio), plafond de 1 Mio appliqué à un type inconnu, aucun `code` sur les autres `400`.*
- [x] `maxAttempts` au-delà de `maxMaxAttempts` ⇒ `400`. *`InvalidBodies` (11 pour `csv.transform`, 5 pour un type de maximum 4) et `Max_attempts_up_to_the_maximum_of_the_job_type_are_accepted` (1, 10, 4).*
- [x] Un worker déclarant `foo.bar` reçoit `unknown_job_types = ["foo.bar"]`. *`WorkerGrpcServiceTests.A_worker_declaring_foo_bar_is_registered_and_told_that_foo_bar_is_not_in_the_catalogue` (worker enregistré `Online` quand même) et `Only_the_job_types_missing_from_the_catalogue_are_returned_in_the_declared_order_without_duplicates`.*

Également : `ListJobTypesTests` pour `GET /api/v1/job-types` (paramètres de chaque type, tri, `onlineWorkers` qui ignore les workers `Offline`, types hors catalogue non listés) ; `JobTypeCatalogTests` (Application, 15 entrées incohérentes refusées, toutes les erreurs en une fois, bornes 1 s et 24 h) ; `JobTypeCatalogStartupTests` (l'hôte ne démarre pas sur une entrée incohérente). Le SDK Rust journalisait déjà l'avertissement sur `unknown_job_types` depuis F012.

## Hors périmètre

Validation du schéma de payload par type (idée future : JSON Schema dans le catalogue).

## Notes techniques

- Code : `JobTypeSettings` (entrée de configuration), `JobTypeCatalog` et `JobTypeDefinition` (catalogue validé, singleton), `ListJobTypes` dans `Forge.Application/JobTypes/` ; `JobTypeEndpoints` et `JobTypeListResponse` dans `Forge.Api/JobTypes/`. `SubmitJob` et `RegisterWorker` reçoivent le catalogue par injection. Comportement détaillé : [control-plane.md §3.1 et §7](../architecture/control-plane.md#7-configuration-des-types-de-job), [worker-protocol.md §2.1](../architecture/worker-protocol.md#21-enregistrement-f009).
- Configuration : section `JobTypes` de `appsettings.json`, qui déclare `csv.transform` (valeurs de la fiche). `Program.cs` la lie en `Dictionary<string, JobTypeSettings?>` puis `JobTypeCatalog.Create` la valide ; une erreur arrête le démarrage avec la liste des problèmes. Catalogue vide refusé (choix d'implémentation : un Control Plane qui refuse toute soumission est une erreur de configuration). `Forge.Api migrate` ne lit pas le catalogue. Aucune migration : le catalogue n'est pas en base.
- Les constantes de bornes de `SubmitJob` (`DefaultMaxAttempts`, `MaxMaxAttempts`, `MaxPayloadBytes`…) disparaissent au profit du catalogue ; les bornes communes (`MinMaxAttempts`, bornes du timeout, plafond `PayloadBytesCeiling` de 1 Mio) vivent dans `JobTypeCatalog`. Le plafond du résultat (`CompleteJob.MaxResultBytes`) reste 1 Mio.
- Les valeurs par défaut du catalogue entrent dans la comparaison d'un rejeu d'`Idempotency-Key` (valeurs effectives, F006) ; la soumission est validée avant la recherche de la clé, donc un rejeu dont le type a quitté le catalogue reçoit `400`.
- `GET /api/v1/job-types` compte en mémoire les capacités des workers `Online` (peu de workers). Sans détection des workers silencieux (F016 et suivantes), un worker arrêté sans se désenregistrer reste compté.
- Tests : les hôtes de test ajoutent au catalogue des types `api_tests.*` (`TestJobTypes`) ; les tests qui soumettaient un type aléatoire (long poll de `LeaseJobsTests`, `409` sur un autre type) utilisent un de ces types. Les tests qui écrivent les jobs directement en base gardent leurs types aléatoires (le catalogue ne joue qu'à la soumission). Contrat OpenAPI régénéré (`ListJobTypes`, descriptions de la soumission).
- Test d'interopérabilité du SDK (`forge-worker-sdk/tests/interop.rs`, workflow `interop`) : il soumettait un type unique par exécution, désormais refusé. Il utilise le type fixe `interop.echo`, déclaré dans le catalogue de `appsettings.Development.json` (environnement du workflow et des exécutions locales). La base étant conservée entre deux exécutions locales, le worker peut aussi exécuter des jobs laissés par une exécution interrompue, sans effet sur les assertions qui suivent leurs propres identifiants. Vérifié en local : les 3 tests `--ignored` passent contre `Forge.Api` en HTTPS sur le PostgreSQL de docker-compose, qui sert aussi `GET /api/v1/job-types` et refuse `foo.bar` avec `unknown_job_type`.
- `LargeArtifactTests` (F008) a échoué en CI sur cette branche (« The upload took 152 MB of additional memory », limite 100 Mo) : il mesure le tas managé de tout le processus de test, où les autres classes tournaient en parallèle, et F014 y a ajouté des soumissions de 1 Mio. Mesuré en local : 3 Mo seul, 22–23 Mo dans la suite complète. La classe passe dans la collection `Memory`, non parallélisée (exécutée seule, après les autres) : 3 Mo dans la suite complète.
- Vérification : build, tests (413), `dotnet format` ; côté Rust (inchangé), build, clippy, fmt et tests passent, sauf le doctest de `forge-worker-sdk`, qui échoue sans sortie lorsqu'il est lancé avec tout le workspace et passe avec `cargo test -p forge-worker-sdk --doc` (problème d'environnement du poste, déjà observé avant F014).

## Questions / décisions

- *Forme du `400` pour un type inconnu (2026-12-10)*.
  - **Réponse (décision utilisateur)** : problème de validation comme les autres `400` de la soumission : `errors.type` porte le message, et l'extension `code` vaut `unknown_job_type` au niveau du problème. Les autres erreurs vérifiables sans le type (payload non objet, labels, clé d'idempotence) sont aussi rapportées.
- *Bornes de `timeoutSeconds` (2026-12-10)* : le catalogue donne `defaultTimeout` sans maximum par type.
  - **Réponse (décision utilisateur)** : bornes globales 1–86 400 s conservées pour tous les types ; `defaultTimeout`, facultatif dans le catalogue, s'applique quand le client n'en donne pas. Un maximum par type pourra venir avec F020.
- *`maxPayloadBytes` et la limite globale de 1 Mio (2026-12-10)*.
  - **Réponse (décision utilisateur)** : la limite du type remplace 1 Mio à la soumission ; 1 Mio reste un plafond : une entrée du catalogue au-delà, ou incohérente (défaut > maximum, nom invalide…), empêche le Control Plane de démarrer.
- *Forme de `GET /api/v1/job-types` (2026-12-10)*.
  - **Réponse (décision utilisateur)** : `{ items }` trié par type, chaque élément portant `type`, `defaultMaxAttempts`, `maxMaxAttempts`, `defaultTimeoutSeconds` (null si absent), `maxPayloadBytes` et `onlineWorkers` (workers au statut `Online` déclarant ce type). Les types déclarés par des workers mais absents du catalogue n'apparaissent pas.
