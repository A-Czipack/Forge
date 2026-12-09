# ADR-0012 — Authentification des applications clientes par OAuth2/OIDC

- **Statut** : Accepté
- **Date** : 2026-12-09
- **Décideurs** : Alexandre CZIPACK

## Contexte

[ADR-0008](0008-api-rest-soumission.md) prévoyait une authentification par clé d'API au premier lot sécurité (F023), « à revoir selon Q2 ». Réponse à Q2 : les applications clientes sont **uniquement internes**, et l'utilisateur veut qu'elles s'authentifient via un fournisseur d'identité d'entreprise plutôt que par des clés gérées par Forge. Le fournisseur d'identité n'est pas encore choisi.

## Options envisagées

1. **Clés d'API gérées par Forge** — ➕ simple, aucune dépendance externe. ➖ Forge doit stocker, faire tourner et révoquer des secrets ; identité des applications dupliquée hors de l'annuaire d'entreprise.
2. **OAuth2/OIDC (jetons JWT émis par un fournisseur d'identité)** — ➕ identité centralisée, rotation et révocation gérées par l'IdP, standard supporté nativement par ASP.NET Core. ➖ dépendance à un IdP, configuration initiale plus lourde.

## Décision

Option 2. L'API REST publique accepte des jetons **JWT Bearer** obtenus par le flux OAuth2 *client credentials*. Le Control Plane reste **agnostique du fournisseur** : autorité (issuer), audience et nom de la revendication identifiant l'application sont configurables. L'identifiant de l'application cliente est extrait du jeton et associé à chaque job soumis.

## Conséquences

- Positives : aucune clé à stocker côté Forge ; compatible avec tout IdP OIDC (Entra ID, Keycloak…).
- Négatives / dette acceptée : un IdP (ou un émetteur de test) est nécessaire en local et dans les tests d'intégration de F023.
- Remplace la conséquence d'ADR-0008 sur l'authentification par clé d'API ; le reste d'ADR-0008 est inchangé.
- Ne concerne pas l'authentification des workers (F026), qui reste à décider avec la cible de déploiement (Q4).
- Ce qui déclencherait une révision : ouverture de l'API à des clients externes à l'entreprise.
