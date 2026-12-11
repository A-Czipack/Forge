# F017 — Politique de retry avec backoff exponentiel

- **Statut** : Terminée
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

- [x] Étant donné un job à 3 tentatives et la gigue fixée à 0 dans le test, quand sa tentative 1 échoue en `RETRYABLE` à l'instant T, alors il est `Queued` avec `available_at` = T + 5 s ; une prise de bail à T + 4 s ne l'obtient pas, une prise de bail à T + 5 s l'obtient. *`FailJobTests.A_retryable_failure_with_attempts_left_queues_the_job_again_after_the_retry_delay` (gRPC, PostgreSQL, horloge manuelle, `Retry:Jitter` = 0 dans `WorkerProtocolHarness`).*
- [x] Étant donné la même configuration, quand les tentatives 1, 2, 3… échouent, alors les délais valent 5 s, 10 s, 20 s… puis 5 min dès que `5 × 2^(n−1)` dépasse 300 s, y compris pour `n` = 1 000. *`JobRetryDelayTests.Each_retryable_failure_doubles_the_delay_up_to_5_minutes_even_after_1000_attempts` (job à 1 001 tentatives, 1 000 échecs successifs) ; `RetryPolicyTests.The_delay_doubles_after_each_attempt_up_to_the_cap` (jusqu'à `n` = `int.MaxValue`) et `The_delay_never_overflows` (plafond `TimeSpan.MaxValue`).*
- [x] Étant donné la gigue par défaut et un tirage aléatoire réel, quand 1 000 délais de la tentative 1 sont calculés, alors tous sont dans [4 s, 6 s] et ils ne sont pas tous égaux. *`SystemRandomTests.With_the_default_jitter_the_delays_after_attempt_1_are_between_4_and_6_seconds_and_not_all_equal` (`SystemRandom`, l'implémentation de production) ; bornes exactes : `RetryPolicyTests.The_jitter_moves_the_delay_after_the_cap`.*
- [x] Étant donné un bail expiré avec des tentatives restantes, quand le reaper passe à T, alors `available_at` = T + délai de la tentative expirée. *`LeaseReaperTests.An_expired_lease_ends_its_attempt_and_queues_the_job_again_for_another_worker` (T + 5 s ; un autre worker n'obtient rien avant, l'obtient à T + 5 s) ; tentative 2 expirée ⇒ T + 10 s : `JobRetryDelayTests.An_expired_lease_delays_the_next_attempt_by_the_delay_of_the_expired_attempt`. Test d'interopérabilité de reprise (F016) exécuté en local (2026-12-11) contre `Forge.Api` en Development : réussi en ~40 s.*
- [x] Étant donné un `FailJob FATAL`, ou un `RETRYABLE` sur la dernière tentative, alors le job est `Failed` sans délai et `availableAt` est `null`. *`FailJobTests.A_fatal_failure_fails_the_job_even_with_attempts_left` et `A_retryable_failure_of_the_last_attempt_fails_the_job_and_keeps_the_error` (via `GET /api/v1/jobs/{id}`) ; `JobRetryDelayTests.A_job_that_does_not_go_back_to_the_queue_gets_no_delay` et `A_job_cancelled_after_a_failure_or_an_expired_lease_gets_no_delay` (`available_at` inchangé).*
- [x] Étant donné un job en backoff, quand on le consulte, alors `availableAt` porte l'instant de la prochaine tentative ; le contrat OpenAPI publié est régénéré et identique au contrat servi. *`FailJobTests.A_retryable_failure_with_attempts_left_queues_the_job_again_after_the_retry_delay` et `GetJobTests.A_job_queued_again_after_a_failure_has_no_error_but_its_failed_attempt_and_its_next_attempt_time` (`null` dans les autres statuts : autres tests de `GetJobTests`) ; contrat régénéré, vérifié par `OpenApiContractTests`.*
- [x] Étant donné une configuration `Retry` incohérente, alors le Control Plane refuse de démarrer en listant chaque problème. *`TimingSettingsStartupTests.An_invalid_value_prevents_the_startup` et `Every_invalid_value_is_listed` ; `RetrySettingsTests`.*

## Hors périmètre

- Délai de retry imposé par le worker (ex. `Retry-After` d'un service tiers) : demanderait un champ dans `FailJobRequest`, à planifier avec le worker HTTP (F032) si le besoin se confirme.
- Relance manuelle d'un job `Failed` : F018.
- Retentatives côté SDK des appels gRPC (backoff réseau déjà livré par F012) : sans rapport avec les tentatives d'un job.

## Notes techniques

- `Job.Fail(…)` et `Job.ExpireLease(…)` reçoivent la politique (ou le délai déjà calculé) en paramètre ; le tirage est fourni par un port injecté dans les cas d'usage (ex. `IRandom`, implémenté sur `Random.Shared`, remplacé dans les tests).
- Pas de migration : `available_at` existe depuis F005 et l'index `ix_jobs_queued` le couvre.
- Docs à mettre à jour : [job-lifecycle.md §2](../architecture/job-lifecycle.md#2-tentatives-et-retries) (formule précisée), [worker-protocol.md §2.4](../architecture/worker-protocol.md#24-issue-dune-tentative-f011) (« backoff en F017 »), [data-model.md §4](../architecture/data-model.md#4-notes), [control-plane.md §3.1](../architecture/control-plane.md#31-api-publique-rest-applications-clientes) (champ `availableAt`).

### Réalisation (2026-12-11)

- **Domaine** : `RetryPolicy` (`BaseDelay`, `MaxDelay`, `Jitter`, invariants vérifiés à la construction) et `DelayAfter(attempt, draw)`, où `draw` est un tirage uniforme dans [0, 1] (0 ⇒ délai le plus court, 0,5 ⇒ sans gigue, 1 ⇒ le plus long). L'exposant est borné à 63 avant le calcul ; le délai est arrondi à la milliseconde (valeurs lisibles dans l'API, sans effet sur la précision des tests). `Job.Fail(…, now, retryPolicy, draw)` et `Job.ExpireLease(now, retryPolicy, draw)` calculent le délai de la tentative qui se termine et ne l'appliquent que si le job repart en file.
- **Application** : port `IRandom` (`NextDouble()`), implémenté par `SystemRandom` (`Random.Shared`) dans `Forge.Infrastructure`. `FailJob` et `ReapExpiredLeases` reçoivent la `RetryPolicy` et `IRandom` ; le reaper les passe à `IJobQueue.ExpireLeasesAsync`, un tirage par job. `RetrySettings` (section `Retry`) liste ses problèmes et donne la politique (`ToPolicy()`).
- **Hôte** : `TimingSettings` lit aussi la section `Retry` (`Jitter` : nombre fini au format invariant) et fait échouer le démarrage avec les autres problèmes de temporisation ; la `RetryPolicy` est un singleton. Valeurs ajoutées à `appsettings.json`.
- **API** : `availableAt` dans `GET /api/v1/jobs/{id}`, après `createdAt` : `available_at` si le job est `Queued` (sa soumission, ou sa prochaine tentative), `null` sinon. Absent de la liste.
- **Tests** : l'hôte de test du protocole worker (`WorkerProtocolHarness`) fixe `Retry:Jitter` à 0 ; les tests qui reprenaient un job aussitôt après un échec avancent l'horloge du délai.

## Questions / décisions

- *Q1 — Politique globale ou par type de job (2026-12-11)* ? Un type pourrait vouloir des délais plus longs (appel à un service lent à revenir) ou plus courts.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, politique globale seulement dans F017 ; ajout de surcharges facultatives `retryBaseDelay` / `retryMaxDelay` au catalogue (F014) le jour où un type en a besoin.
- *Q2 — Gigue appliquée après le plafond (2026-12-11)* : la formule documentée applique ±20 % après le `min`, donc un délai peut atteindre 6 min pour un plafond de 5 min.
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, garder la formule documentée (la gigue reste utile au plafond, où les jobs d'une même panne se synchronisent le plus) et l'écrire explicitement dans [job-lifecycle.md §2](../architecture/job-lifecycle.md#2-tentatives-et-retries).
- *Q3 — Exposer `availableAt` dans `GET /jobs/{id}` (2026-12-11)* ?
  - **Réponse (décision utilisateur, 2026-12-11)** : proposition retenue, oui, dans le détail seulement (pas dans la liste), pour qu'un client sache quand la prochaine tentative aura lieu.
