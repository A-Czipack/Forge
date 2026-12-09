# ADR-0001 — Enregistrer les décisions d'architecture

- **Statut** : Accepté
- **Date** : 2026-12-09

## Contexte

Forge associe deux écosystèmes (.NET et Rust) et sera développé en partie par des agents IA, feature par feature. Sans trace écrite, les choix structurants seront redécouverts, contredits ou contournés au fil des sessions.

## Options envisagées

1. **Pas de formalisme** — ➕ aucun coût. ➖ les raisons d'un choix se perdent.
2. **Document d'architecture unique** — ➕ simple. ➖ l'historique des décisions et leurs alternatives disparaissent à chaque réécriture.
3. **ADR (un fichier par décision, immuable une fois accepté)** — ➕ historique, justification, revue facile. ➖ discipline à tenir.

## Décision

Option 3 : ADR au format [template.md](template.md) dans `docs/adr/`, en complément de `docs/architecture/` qui décrit l'état courant.

## Conséquences

- Toute décision structurante (technologie, protocole, sémantique, découpage) donne lieu à un ADR avant implémentation.
- `AGENTS.md` impose cette règle aux agents.
