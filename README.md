# Dark Factory

Une usine logicielle locale pilotée par l'agent que tu as déjà : GitHub Copilot, Claude Code, Codex ou Gemini. Sans agent installé, une clé API suffit. Tu écris un ticket, tu valides la spec, la boucle code jusqu'au vert, tu relis la PR.

> **État : expérimental.** Flux complet validé sous Linux avec les vrais CLI Claude Code, Codex et Gemini branchés sur un faux modèle, et en simulation pour Copilot. Pas encore éprouvé avec de vrais modèles ni sous Windows.

```mermaid
flowchart LR
    T[Ticket] --> B[Base verte ?]
    B --> S[Spec OpenSpec]
    S --> H1{Ta validation}
    H1 -->|correction| S
    H1 -->|gelée| C[Code]
    C --> K[Capteurs<br/>build, tests]
    K -->|rouge| C
    K --> O[Holdout caché]
    O -->|rouge| C
    O --> R[Revue par une<br/>session séparée]
    R -->|FAIL| C
    R -->|PASS| H2{Ta PR}
```

## Démarrer sans terminal

1. Télécharge le dossier (Code, puis Download ZIP) et décompresse-le.
2. Double-clique sur `Dark Factory.cmd`. S'il manque le SDK .NET 10, il propose de l'installer.
3. La page Installation s'ouvre dans le navigateur. Choisis ton agent ou colle une clé API, puis « Installer et tester ».

Garde la fenêtre noire ouverte : c'est l'application. Si Windows affiche un avertissement, c'est que le fichier vient d'Internet et n'est pas signé.

## Démarrer en ligne de commande

```powershell
.\setup.ps1 -CheckOnly            # diagnostic, ne modifie rien
.\setup.ps1 -Demo                 # outils + repo de démo dans ~\dark-factory-demo
.\setup.ps1 -Demo -Engine claude  # copilot, claude, codex ou gemini
.\start.ps1 -DryRun               # joue le ticket de démo, sans appeler de modèle
.\start.ps1                       # le vrai flux
```

Si PowerShell refuse les scripts : `powershell -ExecutionPolicy Bypass -File .\setup.ps1 -CheckOnly`. Si une GPO l'interdit, il faut passer par l'IT.

Le ticket à saisir est dans `demo\TICKET.md`. Pour un repo existant : `.\setup.ps1 -RepoPath C:\src\MonApp`, relire `factory.json`, commiter, puis lancer.

Prérequis : git, Node 22+, SDK .NET 10. `gh` sert à ouvrir la PR, `uv` à exécuter les skills BMAD. `-InstallMissing` les installe par winget.

## Choisir l'agent

| Agent | Sans clé | Avec une clé | Plafond de coût |
|---|---|---|---|
| Copilot CLI | licence Copilot | non | crédits, par session et par ticket |
| Claude Code | abonnement Claude | `sk-ant-…` | dollars estimés, par session et par ticket |
| Codex CLI | compte ChatGPT | `sk-…` | tokens, par ticket seulement |
| Gemini CLI | compte Google | `AIza…` | tokens, par ticket seulement |

Une clé seule ne sait pas lire un repo ni lancer des tests : l'installation ajoute donc le CLI du fournisseur, et la clé l'alimente. Elle est chiffrée dans `~/.dark-factory/keys`, lisible par ton seul compte Windows, et ne sert qu'aux agents lancés par l'usine. En ligne de commande, définis plutôt `ANTHROPIC_API_KEY`, `CODEX_API_KEY` ou `GEMINI_API_KEY`.

Le choix est propre à chaque poste. Le repo préparé est le même pour tous : un collègue sous Copilot et un autre sous Claude travaillent sur le même `factory.json`. Un ticket garde l'agent avec lequel il a été créé.

## Ce que fait chaque brique

| Brique | Rôle |
|---|---|
| Le CLI choisi | L'agent. Une session neuve par étape. |
| OpenSpec | Le contrat : spec, scénarios, tâches. Utilisé par la boucle. |
| BMAD | Le cadrage en amont, dans VS Code : PRD, architecture, découpage. **La boucle ne l'appelle pas.** |
| Cette appli | L'orchestrateur : capteurs, verrous, holdout, budget, PR. |

BMAD et OpenSpec savent tous les deux écrire des specs. Les empiler dans la boucle paierait deux fois le même travail. BMAD ajoute aussi ses skills au contexte de chaque session : `-SkipBmad` si tu ne t'en sers pas.

## factory.json

- `sensors` : commandes exécutées dans l'ordre, arrêt au premier rouge. Elles doivent déjà être vertes.
- `holdout` : cas entrée/sortie stockés **hors du repo**. `{args}` est remplacé, `stdin` est possible. L'agent n'apprend que le nombre d'échecs, le détail est dans `~/.dark-factory/runs/<ticket>/holdout.log`.
- `locked` : fichiers existants que l'agent ne peut pas modifier. Ils sont restaurés s'il le fait. Il peut en ajouter.
- `maxIterations` : le nombre d'allers-retours avant abandon.
- `maxCreditsPerSession` (30 minimum), `maxCreditsPerRun` : Copilot. Le plafond de session est souple, une réponse peut le dépasser.
- `maxUsdPerSession`, `maxUsdPerRun` : Claude Code. Avec un abonnement, c'est l'équivalent au tarif API, pas une facture.
- `maxTokensPerRun` : Codex et Gemini, hors cache. Vérifié entre deux sessions : seule la durée (`agentTimeoutMinutes`) borne une session.
- `models` : un modèle par rôle. Le nom dépend de l'agent, laisse `null` si l'équipe en utilise plusieurs.
- `allowTools` : ce que l'agent peut faire, au format Copilot (`write`, `shell(dotnet:*)`), traduit pour Claude et Gemini. Codex l'ignore, il se fie à son bac à sable.
- `sandbox` : `true` active le bac à sable du CLI. Codex est toujours isolé ; `true` lui coupe en plus le réseau et le cache NuGet.

## Code existant

Commence par un ticket de type « Filet de sécurité ». L'agent ajoute des tests qui figent le comportement actuel, bugs compris, et toute modification d'un fichier existant est annulée. Les évolutions viennent après.

## Limites

- **L'agent exécute du code sur ton poste.** `dotnet` est autorisé, donc un test qu'il écrit peut faire tout ce que ton compte peut faire. Push, commit et `gh` lui sont refusés, mais ce sont des garde-fous, pas une isolation. Même chose pour le holdout, caché mais pas chiffré. Active `sandbox` si ton poste le supporte.
- Le code du repo part chez le fournisseur de l'agent choisi. Reste dans le périmètre autorisé par ton entreprise.
- Une clé API est visible de l'agent qui l'utilise. Prends une clé dédiée, avec un plafond de dépense chez le fournisseur.
- Un ticket à la fois.
- Le merge n'est jamais automatique.
- L'état vit dans `~/.dark-factory`. Pour nettoyer un ticket : `git worktree remove --force <chemin>`, puis supprimer son dossier dans `runs`.

Prompts à régler : `src/Prompts.cs`. Ajouter un agent : `src/Engines.cs` et la table `$Engines` de `setup.ps1`.

## Licence

[MIT](LICENSE). Projet indépendant, sans lien avec GitHub, OpenSpec ou BMAD, qui sont installés séparément sous leurs propres licences.
