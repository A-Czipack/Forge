# F015 — Test bout en bout du MVP

- **Statut** : Terminée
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

- [x] Le test passe en CI de façon stable (10 exécutions consécutives sans échec). *En local (2026-12-11) : 10 exécutions consécutives réussies (~20 s chacune, images en cache), chacune sur un environnement neuf. En CI : lancement du workflow `e2e` avec `repeat` = 10 réussi, confirmé par l'utilisateur le 2026-12-11.*
- [x] Le scénario manuel du README fonctionne sur un poste neuf avec Docker. *Exécuté tel quel (2026-12-11) sous Windows PowerShell 5.1 avec le `curl.exe` de Windows et Docker seulement (aucun outil .NET ni Rust), sur un environnement neuf (images construites, volumes vides ; projet compose et port distincts pour ne pas toucher l'environnement local existant) : 20 jobs `Succeeded` répartis 9/11 sur les deux workers, sortie téléchargée identique à l'attendu, job invalide `Failed` avec `attemptCount` 1 sur 3 et `invalid_payload`. Limite : poste de développement et non machine vierge.*

## Hors périmètre

Scénarios de panne (lot 2 : chaque feature de fiabilité ajoutera son scénario E2E).

## Notes techniques

- Code : `control-plane/tests/Forge.EndToEnd`, dans `Forge.sln`, sans référence aux projets du Control Plane (boîte noire : CLI `docker` et API publique HTTPS). `ForgeEnvironment` (fixture de classe) lance `docker compose --project-name forge-e2e --profile apps` : `down --volumes` d'abord (environnement neuf), puis `up --detach --build --wait --scale forge-worker-csv=2`, lit le port hôte (`docker compose port`) et la CA locale (`exec forge-api cat /certs/ca.crt`), puis attend que `GET /api/v1/job-types` compte 2 workers `csv.transform` en ligne (60 s). À la fin : journaux compose écrits dans `TestResults/e2e/forge-e2e-{horodatage}.log` (ignoré par Git), puis `down --volumes`. Le client HTTP n'approuve que la CA de l'environnement (`X509ChainTrustMode.CustomRootTrust`, nom d'hôte vérifié).
- Variables passées à compose : `FORGE_API_PORT=0` et `FORGE_POSTGRES_PORT=0` (ports hôtes éphémères : le test tourne à côté d'un environnement local démarré), `FORGE_WORKER_CONCURRENCY=2` (au plus 2 jobs à la fois par worker, pour que les jobs se répartissent quel que soit le nombre de CPU). `deploy/docker-compose.yml` transmet désormais `FORGE_WORKER_CONCURRENCY` au worker (vide = nombre de CPU, comme avant) ; ajouté à `deploy/.env.example`.
- `MvpScenarioTests` : `Csv_transform_jobs_succeed_on_both_workers_and_give_the_expected_outputs` téléverse `Data/customers.csv` (6 lignes : virgule et guillemets dans un champ, champ sur deux lignes, champ vide, accents), soumet 20 jobs qui alternent 4 transformations (select/rename/filter `equals` avec sortie `;` ; filtre `isEmpty` ; copie sans opération ; filtres `contains` + `notEquals` avec sortie tabulation), attend leur fin (60 s après la dernière soumission, sondage toutes les 200 ms), vérifie `Succeeded`, `rowsIn`/`rowsOut` et la sortie téléchargée octet pour octet (UTF-8 sans BOM, CRLF, guillemets seulement si nécessaire), puis que la dernière tentative des 20 jobs a été exécutée par 2 `workerId` distincts. `A_job_with_an_invalid_payload_fails_after_a_single_attempt` : `input` qui n'est pas une référence d'artefact ⇒ `Failed`, `attemptCount` 1 alors que `maxAttempts` vaut 3, `invalid_payload`, tentative `Fatal`.
- Opt-in : `[Fact(SkipUnless = nameof(ForgeEnvironment.IsEnabled))]` ; sans `FORGE_E2E=1`, les 2 tests sont ignorés et la fixture ne fait rien (`dotnet test control-plane/Forge.sln` reste sans Docker Compose).
- Workflow `.github/workflows/e2e.yml` : sur PR et push `main` touchant contrats, planes, `deploy/` ou la chaîne d'outils, et à la main (`workflow_dispatch`, entrée `repeat`, défaut 1). Construit le test, construit les images sous le nom de projet du test (le `up --build` du test les retrouve), puis lance `dotnet test` `repeat` fois ; les journaux compose sont publiés en artefact du workflow.
- **Défaut trouvé par le test** : le worker CSV ne démarrait pas dans docker-compose (« the Control Plane CA certificate is invalid: transport error »). tonic refuse `ClientTlsConfig::with_native_roots()` quand le système n'a aucun certificat racine (`NativeCertsNotFound`), ce qui est le cas de l'image `debian:trixie-slim` du worker, alors que le client d'artefacts du SDK tolérait déjà ce cas. Corrigé dans `forge-worker-sdk` (`connect::grpc_endpoint`) : les racines du système ne sont demandées à tonic que s'il y en a ; le certificat de `FORGE_CONTROL_PLANE_CA_CERT` est alors le seul approuvé. Test `trusts_the_configured_certificate_alone_without_system_roots` ; [execution-plane.md §6](../architecture/execution-plane.md#6-configuration) précisé. L'image n'embarque volontairement pas `ca-certificates` (voir *Questions / décisions*).
- Scénario manuel ([README](../../README.md#scénario-bout-en-bout-mvp)) : `--ssl-no-revoke` est nécessaire avec le `curl.exe` de Windows (Schannel vérifie la révocation, que la CA locale ne publie pas) ; le corps JSON passe par un fichier car Windows PowerShell 5.1 retire les guillemets des arguments des commandes natives ; la CA est extraite par `docker compose cp certs:…` (indépendant du nom de projet).

## Questions / décisions

- *Forme du test (2026-12-11)* : projet de test .NET, Testcontainers ou script.
  - **Réponse (décision utilisateur)** : projet xUnit `control-plane/tests/Forge.EndToEnd` qui démarre `deploy/docker-compose.yml` (profil `apps`, worker CSV à 2 réplicas, projet compose dédié) et dialogue en HTTPS avec l'API publique : même déploiement que le scénario manuel.
- *Exécution du test (2026-12-11)* : la construction des images prend plusieurs minutes.
  - **Réponse (décision utilisateur)** : le projet fait partie de `Forge.sln` mais ses tests sont ignorés sauf si `FORGE_E2E=1` ; un workflow dédié `.github/workflows/e2e.yml` les lance.
- *Preuve des 10 exécutions consécutives (2026-12-11)*.
  - **Réponse (décision utilisateur)** : le workflow `e2e` accepte une entrée `repeat` (`workflow_dispatch`, défaut 1) et rejoue le scénario N fois, chaque fois sur un environnement fraîchement démarré ; un lancement à 10 sert de preuve, consignée dans cette fiche.
- *Outils du scénario manuel (2026-12-11)* : poste neuf avec Docker seulement.
  - **Réponse (décision utilisateur)** : commandes PowerShell (Windows PowerShell 5.1 suffit) avec `curl.exe` et `docker compose`, la CA locale étant extraite du conteneur `certs`.
- *Certificats racines dans l'image du worker CSV (2026-12-11)* : l'image `debian:trixie-slim` n'embarque pas `ca-certificates`. Le MVP n'en a pas besoin (CA locale fournie par `FORGE_CONTROL_PLANE_CA_CERT`), mais un Control Plane au certificat public ne serait pas approuvé, contrairement à ce que documente le SDK (racines du système + certificat optionnel). Ajouter `ca-certificates` à l'image maintenant, ou le rattacher à une feature d'exploitation du lot 3 ?
  - **Réponse (décision utilisateur)** : ne pas ajouter `ca-certificates`. En production, un worker n'approuve qu'un seul certificat, celui de `FORGE_CONTROL_PLANE_CA_CERT` ; les racines publiques élargiraient la confiance à toute autorité publique. L'image sans racines respecte cette règle (le SDK n'approuve alors que le certificat configuré).
  - **Écart reporté à F026** : la règle n'est garantie que par l'image, pas par le code. Le SDK approuve les racines du système *en plus* du certificat configuré, et l'[ADR-0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md) prévoit les racines du système, `FORGE_CONTROL_PLANE_CA_CERT` ne servant qu'aux certificats qu'elles ne reconnaissent pas. Imposer le certificat unique dans le SDK (et le cas échéant rendre la variable obligatoire) demande un ADR qui remplace l'ADR-0013 ; question ouverte rattachée à F026 dans l'[index du backlog](README.md#lot-3--sécurité-et-exploitation).
