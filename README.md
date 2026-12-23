# Dark Factory

Une usine logicielle locale pilotée par GitHub Copilot CLI, sans clé LLM. Tu écris un ticket, tu valides la spec, la boucle code jusqu'au vert, tu relis la PR.

> **État : expérimental.** Flux validé en simulation sous Linux. Pas encore éprouvé avec le vrai Copilot CLI ni sous Windows.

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

## Démarrer

```powershell
.\setup.ps1 -CheckOnly            # diagnostic, ne modifie rien
.\setup.ps1 -Demo                 # outils + repo de démo dans ~\dark-factory-demo
.\start.ps1 -DryRun               # joue le ticket de démo, sans appeler Copilot
.\start.ps1                       # le vrai flux
```

Si PowerShell refuse les scripts : `powershell -ExecutionPolicy Bypass -File .\setup.ps1 -CheckOnly`. Si une GPO l'interdit, il faut passer par l'IT.

Le ticket à saisir est dans `demo\TICKET.md`. Pour un repo existant : `.\setup.ps1 -RepoPath C:\src\MonApp`, relire `factory.json`, commiter, puis lancer.

Prérequis : git, Node 22+, SDK .NET 10. `gh` sert à ouvrir la PR, `uv` à exécuter les skills BMAD. `-InstallMissing` les installe par winget.

## Ce que fait chaque brique

| Brique | Rôle |
|---|---|
| Copilot CLI | L'agent. Une session neuve par étape, authentifiée par ta licence. |
| OpenSpec | Le contrat : spec, scénarios, tâches. Utilisé par la boucle. |
| BMAD | Le cadrage en amont, dans VS Code : PRD, architecture, découpage. **La boucle ne l'appelle pas.** |
| Cette appli | L'orchestrateur : capteurs, verrous, holdout, budget, PR. |

BMAD et OpenSpec savent tous les deux écrire des specs. Les empiler dans la boucle paierait deux fois le même travail. BMAD ajoute aussi ses skills au contexte de chaque session : `-SkipBmad` si tu ne t'en sers pas.

## factory.json

- `sensors` : commandes exécutées dans l'ordre, arrêt au premier rouge. Elles doivent déjà être vertes.
- `holdout` : cas entrée/sortie stockés **hors du repo**. `{args}` est remplacé, `stdin` est possible. L'agent n'apprend que le nombre d'échecs, le détail est dans `~/.dark-factory/runs/<ticket>/holdout.log`.
- `locked` : fichiers existants que l'agent ne peut pas modifier. Ils sont restaurés s'il le fait. Il peut en ajouter.
- `maxIterations`, `maxCreditsPerSession` (30 minimum), `maxCreditsPerRun` : les plafonds. Celui de session est souple côté Copilot, une réponse peut le dépasser.
- `models` : un modèle par rôle.
- `sandbox` : `true` ajoute `--sandbox` de Copilot CLI.

## Code existant

Commence par un ticket de type « Filet de sécurité ». L'agent ajoute des tests qui figent le comportement actuel, bugs compris, et toute modification d'un fichier existant est annulée. Les évolutions viennent après.

## Limites

- **L'agent exécute du code sur ton poste.** `dotnet` est autorisé, donc un test qu'il écrit peut faire tout ce que ton compte peut faire. Push, commit et `gh` lui sont refusés, mais ce sont des garde-fous, pas une isolation. Même chose pour le holdout, caché mais pas chiffré. Active `sandbox` si ton poste le supporte.
- Le code du repo part chez Copilot. Reste dans le périmètre autorisé par ton entreprise.
- Un ticket à la fois.
- Le merge n'est jamais automatique.
- L'état vit dans `~/.dark-factory`. Pour nettoyer un ticket : `git worktree remove --force <chemin>`, puis supprimer son dossier dans `runs`.

Prompts à régler : `src/Prompts.cs`.

## Licence

[MIT](LICENSE). Projet indépendant, sans lien avec GitHub, OpenSpec ou BMAD, qui sont installés séparément sous leurs propres licences.
