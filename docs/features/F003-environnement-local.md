# F003 — Environnement local (docker-compose)

- **Statut** : Terminée
- **Lot** : 0 — Fondations
- **Dépend de** : F001
- **ADR liées** : [0006](../adr/0006-postgresql-stockage-et-file.md), [0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md)

## Objectif

Lancer en une commande les dépendances nécessaires au développement et aux tests.

## Comportement attendu

- `deploy/docker-compose.yml` avec PostgreSQL 17 (volume nommé, healthcheck).
- Variables par défaut dans `deploy/.env.example` ; `.env` ignoré par Git.
- Profil optionnel `apps` qui construit et démarre `Forge.Api` et `forge-worker-csv` (Dockerfiles multi-étapes).
- Section « Démarrage local » ajoutée au `README.md` racine.

## Critères d'acceptation

- [x] `docker compose -f deploy/docker-compose.yml up -d` rend PostgreSQL disponible et sain en moins de 30 s. *Vérifié le 2026-12-09 : sain en 6 s sur un volume neuf (image déjà téléchargée).*
- [x] `docker compose --profile apps up` démarre le Control Plane (`/health` = 200) et un worker CSV. *Vérifié le 2026-12-09 (`-f deploy/docker-compose.yml`) : `/health` = 200 depuis l'hôte et par le nom `forge-api` avec la CA locale ; le test d'interopérabilité Rust de F002 passe contre ce Control Plane ; le worker démarre, journalise sa version et s'arrête avec le code 0 sur `docker compose stop`.*
- [x] Aucun secret réel dans le dépôt. *Seules des valeurs de développement figurent dans `docker-compose.yml` et `.env.example` ; `deploy/.env` est ignoré par Git ; les certificats sont générés dans un volume Docker, jamais sur disque ni dans Git.*

## Hors périmètre

Collecteur OpenTelemetry et visualisation (F024), stockage S3 (F030).

## Notes techniques

- Fichiers : `deploy/docker-compose.yml`, `deploy/.env.example`, `deploy/certs/` (image openssl et script de génération), `deploy/docker/*.Dockerfile` (contexte de build : racine du dépôt, filtré par `.dockerignore`).
- Le `docker-compose.yml` porte des valeurs par défaut (`${VAR:-défaut}`) identiques à `.env.example` : la commande du critère 1 fonctionne sans créer `deploy/.env`. Ports hôte configurables (`FORGE_POSTGRES_PORT`, `FORGE_API_PORT`).
- TLS : le service `certs` (Alpine + openssl) crée une CA locale et un certificat serveur valable pour `forge-api`, `localhost` et `127.0.0.1`, dans le volume `forge-certs` ; il ne fait rien si les fichiers existent. La clé privée de la CA est détruite après signature. `Forge.Api` lit son certificat par la configuration Kestrel standard (`Kestrel__Certificates__Default__Path`/`KeyPath`) ; le worker reçoit `FORGE_CONTROL_PLANE_URL=https://forge-api:7080` et `FORGE_CONTROL_PLANE_CA_CERT=/certs/ca.crt`, prêts pour le SDK (F012).
- Image `Forge.Api` : utilisateur non root de l'image `aspnet`, port en clair de l'image (`ASPNETCORE_HTTP_PORTS=8080`) désactivé pour respecter l'ADR-0013, `curl` ajouté pour la sonde de santé.
- Image `forge-worker-csv` : binaire `--release` sur `debian:trixie-slim`, utilisateur non root. Le worker ne gérant que Ctrl+C, le service déclare `stop_signal: SIGINT` (SIGTERM relève de F022).
- `Forge.Api` attend PostgreSQL sain (`depends_on`) mais ne s'y connecte pas encore : la chaîne de connexion arrive avec F005.
- Les images ne sont pas construites en CI : rien dans la fiche ne le demande. Un Dockerfile cassé par une évolution du code ne serait détecté qu'au prochain `--build` local.

## Questions / décisions

- *Impact de [ADR-0013](../adr/0013-tls-sur-tous-les-endpoints-control-plane.md) (2026-12-09, relevé par F002)* : le Control Plane n'écoute qu'en HTTPS. Le profil `apps` doit monter un certificat (et sa clé) dans le conteneur `Forge.Api`, le PEM correspondant dans le worker (`FORGE_CONTROL_PLANE_CA_CERT`), et la sonde `/health` doit appeler `https://`. Comment produire ce certificat (dev cert exporté, certificat auto-signé généré par un script) reste à trancher lors de la planification de F003.
  - **Réponse (2026-12-09, décision utilisateur)** : un service d'initialisation de docker-compose génère une CA locale et le certificat serveur dans un volume nommé, monté dans `Forge.Api` et le worker. Aucune étape manuelle, rien sur disque ni dans Git.
