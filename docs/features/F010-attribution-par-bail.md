# F010 — Attribution des jobs par bail

- **Statut** : Validée
- **Lot** : 1 — MVP
- **Dépend de** : F009
- **ADR liées** : [0005](../adr/0005-modele-pull-avec-bail.md), [0006](../adr/0006-postgresql-stockage-et-file.md)

## Objectif

Distribuer les jobs `Queued` aux workers compatibles, chacun à un seul worker à la fois.

## Comportement attendu

- `LeaseJobs(worker_id, max_jobs, wait_timeout)` :
  - prend au plus `max_jobs` jobs dont le type figure dans les capacités enregistrées du worker, selon la requête de [data-model.md](../architecture/data-model.md#3-requête-de-prise-de-bail-principe) ;
  - crée la tentative (`job_attempts`, issue `Running`) dans la même transaction ;
  - si aucun job : attend jusqu'à `wait_timeout` (plafonné à 20 s), réveillé par `LISTEN forge_jobs` ou par un re-scan toutes les secondes ; renvoie une liste vide à l'échéance.
- Worker inconnu ⇒ `NOT_FOUND`.
- Un `IJobQueue` isole cette logique de l'API gRPC.

## Critères d'acceptation

- [ ] 10 workers simulés en parallèle sur 1 000 jobs : chaque job est attribué exactement une fois.
- [ ] Un worker ne reçoit jamais un job d'un type qu'il n'a pas déclaré.
- [ ] Un job soumis pendant un long poll est remis au worker en attente en moins de 500 ms.
- [ ] L'annulation de l'appel par le client (deadline gRPC) libère la connexion PostgreSQL d'écoute.

## Hors périmètre

Expiration des baux (F016), priorités et différés (F028).

## Notes techniques

- *Constaté le 2026-12-10 (test de notifications, CI de F008)* : une connexion Npgsql qui a fait `LISTEN` puis retourne au pool garde son `LISTEN` côté serveur et met en tampon les notifications reçues entretemps ; le prochain utilisateur de la connexion les reçoit. L'écoute de `forge_jobs` doit donc passer par une connexion dédiée, hors pool (`Pooling=false`), ouverte pour toute la durée de l'écoute.
