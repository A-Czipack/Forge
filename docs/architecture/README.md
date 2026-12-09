# Architecture de Forge

> Statut : **proposition** — à valider avec le backlog. Les choix structurants sont justifiés dans [docs/adr](../adr/README.md).

## 1. Objectif

Forge permet à des applications de **déléguer des traitements asynchrones** : elles soumettent un job, reçoivent immédiatement un identifiant, puis suivent son état jusqu'au résultat. L'exécution est assurée par une flotte de **workers spécialisés**, ajoutables sans modifier le moteur central.

## 2. Documents

| Document | Contenu |
|---|---|
| [glossary.md](glossary.md) | Vocabulaire commun (Job, Attempt, Lease…) |
| [job-lifecycle.md](job-lifecycle.md) | Machine à états d'un job, retries, annulation, séquences |
| [control-plane.md](control-plane.md) | Composants du Control Plane .NET |
| [execution-plane.md](execution-plane.md) | Runtime des workers Rust et workers spécialisés |
| [worker-protocol.md](worker-protocol.md) | Protocole gRPC worker ↔ Control Plane |
| [data-model.md](data-model.md) | Schéma PostgreSQL |

## 3. Vue de contexte

```mermaid
flowchart LR
    App["Application cliente"] -- "REST/JSON<br/>soumettre, consulter, annuler" --> CP
    subgraph Forge
      CP["Control Plane<br/>(.NET)"]
      DB[("PostgreSQL<br/>jobs, workers, artefacts")]
      W1["Worker CSV<br/>(Rust)"]
      W2["Worker X<br/>(Rust, futur)"]
      CP --- DB
      W1 -- "gRPC<br/>bail, heartbeat, résultat" --> CP
      W2 -- "gRPC" --> CP
    end
    Ops["Exploitation"] -. "traces, métriques, logs<br/>(OpenTelemetry)" .- Forge
```

## 4. Vue des conteneurs

| Conteneur | Techno | Responsabilités |
|---|---|---|
| **Control Plane** | .NET 10, ASP.NET Core | API publique REST, service gRPC pour les workers, ordonnancement (attribution par bail), suivi d'état, retries, récupération des baux expirés, stockage des artefacts. Sans état en mémoire : plusieurs instances peuvent tourner derrière un load balancer. |
| **PostgreSQL** | PostgreSQL 17 | Source de vérité unique : jobs, tentatives, workers, métadonnées d'artefacts. Sert aussi de file d'attente ([ADR-0006](../adr/0006-postgresql-stockage-et-file.md)). |
| **Stockage d'artefacts** | Système de fichiers (MVP), S3 compatible (cible) | Contenu des fichiers d'entrée/sortie volumineux, adressés par `artifact://{id}` ([ADR-0009](../adr/0009-donnees-volumineuses-par-reference.md)). |
| **Workers** | Rust, tokio | Processus sans état. Déclarent leurs capacités (types de job), prennent des jobs à bail, exécutent, envoient heartbeat et résultat. Scalables horizontalement. |

## 5. Principes directeurs

1. **Le Control Plane est l'autorité** : seul lui modifie l'état d'un job. Un worker *propose* une transition (terminé, échec) que le Control Plane valide (bail encore valide, job non annulé).
2. **Pull, pas push** : les workers viennent chercher le travail ([ADR-0005](../adr/0005-modele-pull-avec-bail.md)). Pas besoin de connaître les workers à l'avance, contre-pression naturelle.
3. **At-least-once + idempotence** : un job peut être exécuté plus d'une fois en cas de panne ; jamais perdu ([ADR-0007](../adr/0007-semantique-at-least-once.md)).
4. **Contrats d'abord** : les échanges sont décrits dans `contracts/` et le code est généré des deux côtés ([ADR-0004](../adr/0004-grpc-protobuf-workers.md)).
5. **Spécialisation par type de job** : un worker n'annonce que les `JobType` qu'il sait traiter ; ajouter un nouveau type ne demande aucune modification du Control Plane ([ADR-0011](../adr/0011-workers-specialises-par-capacites.md)).
6. **Simplicité opérationnelle d'abord** : PostgreSQL seul au démarrage ; un broker de messages ne sera introduit que si une mesure le justifie.

## 6. Attributs de qualité visés (MVP)

| Attribut | Cible |
|---|---|
| Durabilité | Un job accepté (HTTP 202) n'est jamais perdu, même si le Control Plane ou un worker tombe. |
| Détection de panne worker | Job remis en file au plus `lease_duration` (30 s par défaut) après la perte du worker. |
| Débit | ≥ 100 jobs/s attribués sur un PostgreSQL unique (à mesurer, pas un engagement). |
| Latence de prise en charge | < 1 s entre la soumission et le bail lorsqu'un worker compatible est libre. |
| Extensibilité | Nouveau type de job = nouveau worker Rust, zéro changement côté Control Plane. |
| Observabilité | Une trace distribuée relie la requête de soumission à l'exécution sur le worker. |

## 7. Périmètre du MVP

Soumettre un job `csv.transform` via l'API REST, le faire exécuter par le worker CSV, récupérer le statut et le fichier résultat. Les retries, l'annulation, les timeouts et la sécurité arrivent dans les lots suivants (voir [backlog](../features/README.md)).

## 8. Questions ouvertes

| # | Question | Impact | Réponse (2026-12-09) |
|---|---|---|---|
| Q1 | Volumétrie attendue (jobs/jour, taille des fichiers) ? | Dimensionnement PostgreSQL, besoin d'un broker, choix du stockage d'artefacts. | **Modeste** : < 100 000 jobs/jour, fichiers jusqu'à quelques centaines de Mo. PostgreSQL seul suffit ([ADR-0006](../adr/0006-postgresql-stockage-et-file.md) confirmé). |
| Q2 | Les applications clientes sont-elles internes uniquement ? | Modèle d'authentification (clés d'API vs OAuth2/OIDC). | **Internes uniquement, authentifiées par OAuth2/OIDC** ([ADR-0012](../adr/0012-authentification-clients-oidc.md)). Fournisseur d'identité non choisi : implémentation OIDC générique. |
| Q3 | Faut-il notifier les applications à la fin d'un job (webhook) ou le polling suffit-il ? | Priorité de F027. | **Webhook nécessaire** : polling au MVP, F027 passe en tête du lot 3. |
| Q4 | Cible de déploiement (VM, Kubernetes, Windows/Linux) ? | Packaging, découverte des workers, mTLS. | **Ouverte** (pas encore décidé). Hypothèse de travail : conteneurs Linux, sans dépendance à un orchestrateur. |
| Q5 | Rétention des jobs terminés et des artefacts ? | Purge, taille de la base. | **Jobs terminés : 30 jours ; artefacts : 7 jours** (F029). |
