# ADR-0013 — TLS sur tous les endpoints du Control Plane

- **Statut** : Accepté (décision utilisateur)
- **Date** : 2026-12-09

## Contexte

`Forge.Api` héberge l'API REST publique ([ADR-0008](0008-api-rest-soumission.md)), `GET /health` et le service gRPC des workers ([ADR-0004](0004-grpc-protobuf-workers.md)). gRPC exige HTTP/2. Sans TLS, Kestrel ne négocie pas le protocole (pas d'ALPN) : un endpoint en clair qui accepte HTTP/1.1 et HTTP/2 ne sert en pratique que HTTP/1.1, et le HTTP/2 en clair (h2c) n'est disponible que sur un endpoint « HTTP/2 seul », inutilisable par `curl`, les sondes de santé et la plupart des clients REST.

## Options envisagées

1. **Deux ports en clair** — REST et `/health` en HTTP/1.1+2 sur un port, gRPC en h2c sur un autre. ➕ aucun certificat en local. ➖ trafic en clair, deux ports à configurer partout, écart avec la production qui chiffrera de toute façon.
2. **TLS partout, un seul port** — un endpoint HTTPS qui négocie HTTP/1.1 ou HTTP/2 par ALPN, pour le REST comme pour le gRPC. ➕ un seul port, comportement identique au développement et en production, trafic chiffré dès le départ (pré-requis de l'authentification OIDC, [ADR-0012](0012-authentification-clients-oidc.md), et de l'authentification des workers, F026). ➖ certificats à gérer en local, en CI et dans les conteneurs.

## Décision

Option 2. `Forge.Api` n'expose **que des endpoints HTTPS**, en `Http1AndHttp2`. Il n'y a pas d'endpoint HTTP en clair, donc pas de redirection HTTP → HTTPS.

## Conséquences

- Endpoint par défaut : `https://localhost:7080`, défini dans `appsettings.json` (`Kestrel:Endpoints:Https`) et surchargé par configuration au déploiement (ex. `Kestrel__Endpoints__Https__Url=https://+:7080`).
- Développement et CI : certificat de développement ASP.NET Core (`dotnet dev-certs https`), utilisé automatiquement par Kestrel. Le faire approuver par le système (`--trust`) n'est utile que pour les navigateurs et `curl` sans `-k`.
- Production : certificat fourni par configuration Kestrel standard (`Kestrel:Certificates:Default:Path`/`KeyPath` ou magasin de certificats), jamais commité.
- Workers : `FORGE_CONTROL_PLANE_URL` est une URL `https://`. Un certificat non reconnu par les racines du système (certificat de développement, PKI interne) se déclare par `FORGE_CONTROL_PLANE_CA_CERT` (chemin d'un PEM). Les clients Rust utilisent `tonic` avec `rustls`.
- docker-compose (F003) devra monter un certificat dans le conteneur du Control Plane et le PEM correspondant dans les workers.
- Révision : si une terminaison TLS en amont (load balancer, maillage de services) devient la norme de déploiement, un endpoint en clair interne pourra être réintroduit par un nouvel ADR.
