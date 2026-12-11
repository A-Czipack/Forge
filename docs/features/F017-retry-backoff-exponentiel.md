# F017 — Politique de retry avec backoff exponentiel

- **Statut** : Validée
- **Lot** : 2 — Fiabilité
- **Dépend de** : F016
- **ADR liées** : [0007](../adr/0007-semantique-at-least-once.md)

## Objectif

Espacer les tentatives d'un job qui échoue, pour laisser à une panne transitoire (base indisponible, service tiers saturé, worker redémarré) le temps de se résorber, au lieu d'épuiser ses tentatives en quelques secondes. Aujourd'hui, un job remis en file est disponible immédiatement.

## Comportement attendu

- Toute remise en file après une tentative échouée fixe `available_at` = instant de l'échec + délai de backoff. Cela concerne :
  - `FailJob RETRYABLE` avec des tentatives restantes (F011) ;
  - un bail expiré avec des tentatives restantes (F016) ;
  - un timeout avec des tentatives restantes (F020, quand il sera livré).
- Délai après l'échec de la tentative `n` (`n` ≥ 1), formule de [job-lifecycle.md §2](../architecture/job-lifecycle.md#2-tentatives-et-retries) :

  `délai = min(base × 2^(n−1), max) × (1 + u)`, avec `u` tiré uniformément dans [−gigue, +gigue].

  Avec les valeurs par défaut (`base` 5 s, `max` 5 min, gigue 20 %) : ~5 s après la 1ʳᵉ tentative, ~10 s après la 2ᵉ, ~20 s après la 3ᵉ… plafonné à 5 min, soit entre 4 min et 6 min une fois le plafond atteint.
- Le calcul ne déborde jamais, quel que soit `n` (l'exposant est borné avant le calcul).
- La politique est portée par le domaine (`RetryPolicy` dans `Forge.Domain`), qui reçoit le tirage aléatoire de l'appelant : le domaine reste déterministe et testable.
- Un job en attente de backoff est `Queued` : `LeaseJobs` ne l'attribue pas avant `available_at` et l'attribue au plus 1 s après (re-scan du long poll, [control-plane.md §5](../architecture/control-plane.md#5-attribution-des-jobs)). Il peut être annulé comme tout job `Queued` (F019).
- Pas de délai quand le job ne repart pas : `FATAL`, tentatives épuisées, annulation.
- `GET /api/v1/jobs/{id}` expose un nouveau champ `availableAt` : instant à partir duquel un job `Queued` peut être attribué (prochaine tentative après un backoff), `null` dans les autres statuts. Ajout rétrocompatible au contrat OpenAPI.

### Configuration

- Section `Retry` : `BaseDelay` (défaut `00:00:05`), `MaxDelay` (défaut `00:05:00`), `Jitter` (défaut `0.2`). Le démarrage échoue en listant chaque problème : délai non positif, `MaxDelay` < `BaseDelay`, `Jitter` hors de [0, 1[.
- Valeurs globales, communes à tous les types de job (voir Q1).

## Critères d'acceptation

- [ ] Étant donné un job à 3 tentatives et la gigue fixée à 0 dans le test, quand sa tentative 1 échoue en `RETRYABLE` à l'instant T, alors il est `Queued` avec `available_at` = T + 5 s ; une prise de bail à T + 4 s ne l'obtient pas, une prise de bail à T + 5 s l'obtient.
- [ ] Étant donné la même configuration, quand les tentatives 1, 2, 3… échouent, alors les délais valent 5 s, 10 s, 20 s… puis 5 min dès que `5 × 2^(n−1)` dépasse 300 s, y compris pour `n` = 1 000.
- [ ] Étant donné la gigue par défaut et un tirage aléatoire réel, quand 1 000 délais de la tentative 1 sont calculés, alors tous sont dans [4 s, 6 s] et ils ne sont pas tous égaux.
- [ ] Étant donné un bail expiré avec des tentatives restantes, quand le reaper passe à T, alors `available_at` = T + délai de la tentative expirée.
- [ ] Étant donné un `FailJob FATAL`, ou un `RETRYABLE` sur la dernière tentative, alors le job est `Failed` sans délai et `availableAt` est `null`.
- [ ] Étant donné un job en backoff, quand on le consulte, alors `availableAt` porte l'instant de la prochaine tentative ; le contrat OpenAPI publié est régénéré et identique au contrat servi.
- [ ] Étant donné une configuration `Retry` incohérente, alors le Control Plane refuse de démarrer en listant chaque problème.

## Hors périmètre

- Délai de retry imposé par le worker (ex. `Retry-After` d'un service tiers) : demanderait un champ dans `FailJobRequest`, à planifier avec le worker HTTP (F032) si le besoin se confirme.
- Relance manuelle d'un job `Failed` : F018.
- Retentatives côté SDK des appels gRPC (backoff réseau déjà livré par F012) : sans rapport avec les tentatives d'un job.

## Notes techniques

- `Job.Fail(…)` et `Job.ExpireLease(…)` reçoivent la politique (ou le délai déjà calculé) en paramètre ; le tirage est fourni par un port injecté dans les cas d'usage (ex. `IRandom`, implémenté sur `Random.Shared`, remplacé dans les tests).
- Pas de migration : `available_at` existe depuis F005 et l'index `ix_jobs_queued` le couvre.
- Docs à mettre à jour : [job-lifecycle.md §2](../architecture/job-lifecycle.md#2-tentatives-et-retries) (formule précisée), [worker-protocol.md §2.4](../architecture/worker-protocol.md#24-issue-dune-tentative-f011) (« backoff en F017 »), [data-model.md §4](../architecture/data-model.md#4-notes), [control-plane.md §3.1](../architecture/control-plane.md#31-api-publique-rest-applications-clientes) (champ `availableAt`).

## Questions / décisions

- *Q1 — Politique globale ou par type de job (2026-12-11)* ? Un type pourrait vouloir des délais plus longs (appel à un service lent à revenir) ou plus courts.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, politique globale seulement dans F017 ; ajout de surcharges facultatives `retryBaseDelay` / `retryMaxDelay` au catalogue (F014) le jour où un type en a besoin.
- *Q2 — Gigue appliquée après le plafond (2026-12-11)* : la formule documentée applique ±20 % après le `min`, donc un délai peut atteindre 6 min pour un plafond de 5 min.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, garder la formule documentée (la gigue reste utile au plafond, où les jobs d'une même panne se synchronisent le plus) et l'écrire explicitement dans [job-lifecycle.md §2](../architecture/job-lifecycle.md#2-tentatives-et-retries).
- *Q3 — Exposer `availableAt` dans `GET /jobs/{id}` (2026-12-11)* ?
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, oui, dans le détail seulement (pas dans la liste), pour qu'un client sache quand la prochaine tentative aura lieu.
