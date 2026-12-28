# Dark Factory

Une usine logicielle locale pilotée par l'agent que tu as déjà : GitHub Copilot, Claude Code, Codex ou Gemini. Sans agent installé, une clé API suffit. Et si ton entreprise n'autorise que Copilot dans l'IDE, l'usine fonctionne depuis le chat de VS Code ou Visual Studio. Tu écris un ticket, tu valides la spec, la boucle code jusqu'au vert, tu relis la PR.

> **État : expérimental.** Flux complet validé sous Linux avec les vrais CLI Claude Code, Codex et Gemini branchés sur un faux modèle, et en simulation pour Copilot. Le mode IDE est validé pour sa commande de contrôle et ses hooks, pas encore dans un vrai chat Copilot. Rien n'a encore été éprouvé avec de vrais modèles. Sous Windows, l'installation passe ; le reste du parcours n'y a pas encore été joué.

```mermaid
flowchart LR
    T[Ticket] --> E{Code existant ?}
    E -->|neuf| B[Cadrage<br/>BMAD léger]
    E -->|existant| Z[Base verte<br/>zones]
    B --> S[Spec OpenSpec]
    Z --> S
    S --> G[Relecture sans<br/>contexte, EGM]
    G -->|manques| S
    G --> H1{Tu valides<br/>la spec}
    H1 -->|correction| S
    H1 -->|gelée| C[Code et tests]
    C --> K[Portes : zones, tests, sécurité,<br/>traçabilité, golden master]
    K -->|rouge| C
    K --> R[Revue par une<br/>session séparée]
    R -->|FAIL| C
    R -->|PASS| P{Tu signes<br/>les preuves}
    P -->|copie renvoyée| C
    P -->|signées| O[Ta PR, puis<br/>la recette]
```

## Démarrer sans terminal

1. Télécharge le dossier (Code, puis Download ZIP) et décompresse-le.
2. Double-clique sur `Dark Factory.cmd`. S'il manque le SDK .NET 10, il propose de l'installer.
3. La page Installation s'ouvre dans le navigateur. Choisis ton agent ou colle une clé API, puis « Installer et tester ».
4. Écris ton ticket : **nouveau logiciel** (l'usine crée le projet) ou **logiciel existant** (elle s'y ajoute sur une branche à part, `dark-factory/setup`). Un logiciel neuf naît avec son repo Git. Un logiciel existant garde le sien ; s'il n'en a pas, l'usine le crée et commite d'abord l'existant tel quel sur `main`. Ensuite, la branche principale ne bouge plus : chaque ticket a sa branche, et c'est toi qui pousses et ouvres la PR. Tous les langages conviennent, tant qu'une commande sait compiler ou tester le code. Pour un nouveau logiciel, seuls les langages installés sur le poste sont proposés.

Garde la fenêtre noire ouverte : c'est l'application. Si Windows affiche un avertissement, c'est que le fichier vient d'Internet et n'est pas signé. Le lanceur propose alors de retirer cette marque, dans ce dossier seulement. Si une GPO impose des scripts signés, il faut passer par l'IT.

## Démarrer en ligne de commande

```powershell
.\setup.ps1 -CheckOnly            # diagnostic, ne modifie rien
.\setup.ps1 -Engine claude        # copilot, claude, codex, gemini, ou ide (Copilot dans VS Code ou Visual Studio)
.\start.ps1                       # l'interface
.\setup.ps1 -RepoPath C:\src\Neuf -New -Template python   # nouveau projet
.\setup.ps1 -RepoPath C:\src\App -Commit                  # logiciel existant
.\setup.ps1 -RepoPath C:\src\App -Commit -Build 'make' -Test 'make test'   # tout autre langage
```

Si PowerShell refuse les scripts : `powershell -ExecutionPolicy Bypass -File .\setup.ps1 -CheckOnly`. Si une GPO l'interdit, il faut passer par l'IT.

`-Template` : `web`, `blazor`, `console`, `classlib` (.NET), `node`, `python`, `java`, `go`, `rust`, `other`. Sur un logiciel existant, les commandes sont reconnues pour .NET, Node, Python, Java, Go et Rust. Sans `-Commit`, relis `factory.json` et commite toi-même.

Derrière un proxy : renseigne « Proxy d'entreprise » sur la page Installation, ou `-Proxy http://hote:port -NoProxy .interne.exemple.com`. L'adresse va dans tes variables d'environnement `HTTP_PROXY`, `HTTPS_PROXY` et `NO_PROXY`, que lisent git, npm, NuGet et les agents. winget les ignore et garde le proxy de Windows. `-Proxy none` les retire.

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

## Copilot dans l'IDE

Choisis « Copilot dans l'IDE » à l'installation. Aucun CLI d'agent n'est installé. L'usine ajoute au repo :

| Fichier | Rôle |
|---|---|
| `.github/agents/dark-factory.agent.md` | L'agent coordinateur : spec, validation, code, contrôle, revue |
| `.github/agents/dark-factory-goldfish.agent.md` | Le relecteur de la spec, sans contexte |
| `.github/agents/dark-factory-review.agent.md` | Le relecteur, en lecture seule, avec son propre contexte |
| `.github/prompts/dark-factory.prompt.md` | La commande `/dark-factory`, qui envoie le ticket au bon agent |
| `.github/hooks/dark-factory.json` | Empêche l'agent de conclure sans contrôle vert, de pousser et de commiter |
| `.dark-factory/` | La commande `factory` que l'agent appelle à chaque étape, et l'historique du projet dans `history/` |

**Relire la spec.** Quand elle est prête, le chat donne un lien vers une page lisible sans connaître le Markdown, tant que Dark Factory est ouvert. Tu y corriges un texte, tu laisses des remarques à l'agent ou tu valides. Tu peux faire la même chose dans le chat : les deux travaillent sur les mêmes fichiers `spec.md`. Après une validation sur la page, « Continuer dans mon IDE » relance l'agent. À chaque arrêt, un encadré « À toi de jouer » dit quoi faire ensuite.

« Nouveau ticket » pose ton ticket dans le repo, puis propose les IDE trouvés sur le poste. Avec VS Code, le projet s'ouvre et le premier message part tout seul dans le chat, à l'agent « Dark Factory » (commande `code chat`). Ailleurs, le message est à coller. Tu peux aussi écrire le ticket directement dans le chat. Tout se passe sur une branche `factory/…` de ton repo, et rien n'est poussé.

```mermaid
sequenceDiagram
    participant H as Toi
    participant C as Chat Copilot
    participant F as Commande factory
    H->>C: ticket
    C->>F: start, spec
    F-->>C: spec valide
    C->>H: résumé de la spec
    H->>F: approve
    loop jusqu'au vert
        C->>F: check
        F-->>C: build, tests, verrous, holdout
    end
    C->>C: revue par un sous-agent
    C->>F: finish
    F-->>H: branche commitée en local
```

Ce que tu perds par rapport à un CLI : pas de plafond de coût, un seul contexte de la spec au code, et la revue est recopiée par l'agent, donc l'usine vérifie qu'elle existe, pas qu'elle est sincère. Relis le diff.

- **VS Code** : agents et hooks. Accepte de faire confiance au dossier, sinon les hooks ne tournent pas.
- **Visual Studio 2026** (18.5 ou plus) : agents et skills. Microsoft ne documente pas les hooks : `factory finish` refuse toujours un code non contrôlé, mais rien n'empêche l'agent de s'arrêter avant ou de lancer `approve` sans toi. Lis ce qu'il te demande d'autoriser.
- Chaque collègue lance l'installation une fois sur son poste, pour avoir la commande `factory`.

## Ce que fait chaque brique

| Brique | Rôle |
|---|---|
| Le CLI choisi | L'agent. Une session neuve par étape. |
| OpenSpec | Le contrat : spec, scénarios, tâches. Utilisé par la boucle. |
| BMAD | Le cadrage d'un logiciel neuf : l'agent applique la méthode de l'analyste pour écrire `brief.md`. Ses autres skills restent disponibles dans le chat. |
| BMAD Test Architect | Le plan de test par le risque, écrit avec la spec, puis les critères de qualité des tests, contrôlés par l'usine et par le relecteur. |
| EGM | La relecture de la spec par un agent sans contexte, avant ta validation. Un seul aller-retour, pour limiter le coût. |
| Cette appli | L'orchestrateur : capteurs, verrous, holdout, budget, PR. |

BMAD et OpenSpec savent tous les deux écrire des specs. BMAD s'arrête donc au cadrage, et OpenSpec porte le contrat. BMAD ajoute aussi ses skills au contexte de chaque session : `-SkipBmad` si tu ne t'en sers pas.

EGM ([Elephant-Goldfish Model](https://github.com/google/elephant-goldfish-model), Google) ne charge ses skills que si tu les appelles. Google ne le prend pas officiellement en charge dans VS Code avec Copilot, et sa version 0.2.0 ne connaît pas OpenSpec 2 : réponds « classic » quand il demande le format, il écrit alors dans `docs/designs/`. `-SkipEgm` pour t'en passer.

## Les tests

La méthode est celle de [BMAD Test Architect](https://github.com/bmad-code-org/bmad-method-test-architecture-enterprise), appliquée à trois moments :

1. **Avant ta validation.** L'agent écrit `test-plan.json` avec la spec : pour chaque scénario, probabilité et impact de 1 à 3, priorité P0 à P3, niveau de test (unitaire, intégration, bout en bout) et ce que les tests doivent couvrir. L'usine calcule le risque et refuse un plan incomplet ou incohérent, par exemple un risque de 9 classé P2. Tu lis ces notes sur la page de la spec.
2. **À chaque contrôle.** L'usine lit les nouveaux tests, et les anciens dès qu'ils sont cités comme preuve, puis passe au rouge si l'un d'eux est désactivé, isolé, sans assertion, impossible à faire échouer, avale une exception, attend sur un minuteur ou si son fichier dépasse 1000 lignes. Une exception se déclare dans `factory.json` : `"testQualityAccepted": ["H1:tests/MonTest.cs"]`.
3. **À la revue.** Le relecteur commence par les risques les plus élevés et cherche ce qu'un texte ne montre pas : un mock vérifié contre lui-même, une assertion jamais atteinte, une valeur attendue calculée par le code testé.

Le tout figure dans le rapport : plan de test, scénarios prouvés par priorité, résultat de chaque test, qualité des tests. Le contrôle de l'usine lit du texte, il ne remplace pas la revue. Les exigences non fonctionnelles (`bmad-tea-nfr`) restent à la recette.

Les skills complets de Test Architect sont aussi installés pour le chat. Lancés directement, ils demandent d'abord `bmad setup tea`, et `uv`. La boucle de l'usine n'en a pas besoin.

## D'où vient chaque exemple

L'agent note l'origine de chaque scénario dans `provenance.json`, à côté de la spec : une phrase du ticket, le chat, ou son propre ajout. L'usine refuse une phrase qui n'est pas dans le ticket. Un exemple que tu corriges sur la page devient le tien.

Ce qui vient de toi prime. Les ajouts de l'agent sont relus plus durement par le relecteur EGM, surlignés sur la page et acceptés un par un avant de valider. L'origine figure dans la matrice du rapport. Ce que l'agent dit tenir du chat n'est pas vérifiable par l'usine, et c'est écrit.

**L'historique suit le projet.** `.dark-factory/history/<ticket>/` garde le rapport signé, les preuves et l'origine de chaque scénario. L'agent peut lire ce dossier, pas le modifier. Les specs restent dans `openspec/`, où OpenSpec les attend. À l'ouverture d'un ticket, l'agent reçoit la liste des exigences en vigueur, avec le ticket d'où elles viennent, et sait où lire le détail.

## Les portes

Elles tournent dans l'ordre à chaque contrôle. Un rouge renvoie l'agent au code.

| Porte | Ce qu'elle bloque |
|---|---|
| Zones | Un fichier rouge modifié, ou un jaune sans golden master. Inactive sans `zones` dans `factory.json`. |
| Build et tests | Les commandes de `sensors`. |
| Sécurité | Un secret, une règle de sécurité ou une dépendance à faille grave, dans un fichier que le ticket touche. |
| Traçabilité | Un scénario sans code ou sans test qui passe. |
| Golden Master | Un cas caché dont la sortie change. Inactive sans `holdout`. |

**Sécurité.** Pour .NET : les règles de sécurité de Roslyn, celles de Sonar si le projet référence `SonarAnalyzer.CSharp`, et `dotnet list package --vulnerable`. Pour npm : `npm audit`. Pour les autres langages : Semgrep, s'il est installé et que le repo a un `.semgrep.yml`. Les secrets sont cherchés partout. Ce qui n'a pas pu être vérifié est écrit « non vérifié » dans le rapport : c'est le cas d'une source de paquets d'entreprise qui ne publie pas les failles connues. La dette d'avant le ticket est montrée sans bloquer. Cela ne remplace pas le Quality Gate de SonarQube en CI/CD.

## La vue projet

Le bouton « Projet » montre tout le projet en onglets : exigences et leurs preuves, impact du ticket ouvert, tests métier et techniques, sécurité et zones, tickets signés. Elle lit le repo : `openspec/specs` et `.dark-factory/history`.

Quand une spec modifie ou retire une exigence existante, la page de validation et le chat le disent en premier, avec les tests métier touchés.

## Le rapport de test

À chaque contrôle, l'usine écrit un rapport HTML, imprimable en A4 paysage :

- **Matrice de traçabilité** : exigence, scénario, design, code, tests, statut.
- **Preuves** : les tests métier de chaque exigence, puis les tests techniques, avec la cause de chaque échec.
- **Comment ça a été fait** : chaque étape, par qui, avec quelle méthode. Une étape non utilisée, comme le Golden Master sans `holdout`, est affichée comme telle.
- **Tester à la main** : les commandes et chaque cas à rejouer, avec le résultat attendu.

Les résultats sont relevés par l'usine : TRX pour .NET, JUnit pour pytest, Maven et Gradle, sortie texte pour Go, Rust, Node et unittest. Le lien entre un scénario et ses tests est écrit par l'agent dans `.factory/trace.json`. Le contrôle est rouge si un scénario n'a pas de test, ou si un test cité n'existe pas ou ne passe pas.

Quand tout est vert, tu signes les preuves ou tu renvoies la copie avec une remarque, et l'agent repart du code. Le rapport signé est commité avec le code, dans `.dark-factory/history/<ticket>/`. C'est une déclaration tracée, pas une signature électronique certifiée.

## Ce qui sort de l'usine

Toujours : une branche avec le code, ses tests et sa spec. Le reste se coche dans le ticket, ou s'ajoute avec `-Exe`, `-Docker` et `-Ci` :

| Sortie | Ce que tu obtiens |
|---|---|
| Un exécutable | Dans `dist/`, pour le système du poste (`.exe` sous Windows). .NET, Go et Rust seulement. Il n'est pas signé : un poste d'entreprise peut le bloquer. |
| Un Dockerfile | L'usine construit l'image à chaque contrôle si Docker tourne sur le poste. Sinon il est livré sans être essayé, et le contrôle le dit. |
| Une CI/CD GitHub Actions | `.github/workflows/dark-factory.yml` rejoue les contrôles à chaque PR. Après la fusion, elle publie l'exécutable (Windows et Linux) et l'image dans le registre du repo. Le déploiement reste à ta charge. |

Pour essayer l'image devant quelqu'un : `docker build -t monapp .` puis `docker run --rm -p 8080:8080 monapp`.

## factory.json

- `sensors` : commandes exécutées dans l'ordre, arrêt au premier rouge. Elles doivent déjà être vertes, sauf pour un logiciel qui n'existe pas encore. Les fichiers qu'elles laissent sont ignorés localement.
  `"requires": "docker"` saute le capteur, en le disant, quand Docker ne tourne pas.
- `holdout` : cas entrée/sortie stockés **hors du repo**. `{args}` est remplacé, `stdin` est possible. L'agent n'apprend que le nombre d'échecs, le détail est dans `~/.dark-factory/runs/<ticket>/holdout.log`.
- `zones` : `[{ "path": "src/Paiement/**", "color": "red" }, { "path": "src/Regles/**", "color": "yellow", "golden": "tests/golden/regles" }]`. La première règle qui correspond l'emporte. `defaultZone` vaut `red` : dès que tu écris une zone, tout le reste est interdit à l'agent.
- `securityAccepted` : exceptions acceptées par un humain, au format `"règle:fichier"`.
- `locked` : fichiers existants que l'agent ne peut pas modifier. Ils sont restaurés s'il le fait. Il peut en ajouter.
- `maxIterations` : le nombre d'allers-retours avant abandon.
- `maxCreditsPerSession` (30 minimum), `maxCreditsPerRun` : Copilot. Le plafond de session est souple, une réponse peut le dépasser.
- `maxUsdPerSession`, `maxUsdPerRun` : Claude Code. Avec un abonnement, c'est l'équivalent au tarif API, pas une facture.
- `maxTokensPerRun` : Codex et Gemini, hors cache. Vérifié entre deux sessions : seule la durée (`agentTimeoutMinutes`) borne une session.
- `models` : un modèle par rôle. Le nom dépend de l'agent, laisse `null` si l'équipe en utilise plusieurs.
- `allowTools` : ce que l'agent peut faire, au format Copilot (`write`, `shell(dotnet:*)`), traduit pour Claude et Gemini. Codex l'ignore, il se fie à son bac à sable.
- `sandbox` : `true` active le bac à sable du CLI. Codex est toujours isolé ; `true` lui coupe en plus le réseau et le cache NuGet.

## Code existant

Commence par un ticket « Sécuriser l'existant ». L'agent ajoute des tests qui figent le comportement actuel, bugs compris, et toute modification d'un fichier existant est annulée. Les évolutions viennent après.

## Limites

- **L'agent exécute du code sur ton poste.** Les outils de build et de tests sont autorisés, donc un test qu'il écrit peut faire tout ce que ton compte peut faire. Push, commit et `gh` lui sont refusés, mais ce sont des garde-fous, pas une isolation. Même chose pour le holdout, caché mais pas chiffré. Active `sandbox` si ton poste le supporte.
- Le code du repo part chez le fournisseur de l'agent choisi. Reste dans le périmètre autorisé par ton entreprise.
- Une clé API est visible de l'agent qui l'utilise. Prends une clé dédiée, avec un plafond de dépense chez le fournisseur.
- Un ticket à la fois.
- Le merge n'est jamais automatique. Quand un ticket fini n'est pas encore dans la branche de départ, le ticket suivant propose de le fusionner en local.
- L'état vit dans `~/.dark-factory`. Pour nettoyer un ticket : `git worktree remove --force <chemin>`, puis supprimer son dossier dans `runs`.

Prompts à régler : `src/Prompts.cs`, et `ide/.github/agents` pour le mode IDE. Ajouter un agent : `src/Engines.cs` et la table `$Engines` de `setup.ps1`.

## Licence

[MIT](LICENSE). Projet indépendant, sans lien avec GitHub, OpenSpec ou BMAD. OpenSpec est installé séparément. `bmad/` contient une copie des skills de [BMAD](https://github.com/bmad-code-org/BMAD-METHOD) 7.3.0 (commit 2047f07), sous sa [licence MIT](bmad/LICENSE), et ceux de [BMAD Test Architect](https://github.com/bmad-code-org/bmad-method-test-architecture-enterprise) 4.10.3 (commit bd8a25f), sous [licence MIT](bmad/LICENSE-TEA) : l'installation n'a pas besoin de cloner GitHub. `egm/` contient de même une copie partielle d'EGM 0.2.0 (commit b60338c), sous [licence Apache 2.0](egm/LICENSE).
