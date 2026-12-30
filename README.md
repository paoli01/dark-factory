# Forward Factory

**The AI delivery lifecycle, from business requirement to acceptance.**

The business writes what it needs, in its own words, and brings its test cases. The factory turns them into a spec that anyone can read, and asks for approval. An AI agent then writes the code, and each requirement comes back with the test that proves it, in a report that the business signs. Business and IT work on the same page, from the request to the evidence.

It is made for the person between the two: a forward deployed engineer, a tech lead, a product owner.

It runs on your machine, with the agent you already have: GitHub Copilot, Claude Code, Codex or Gemini. With no agent installed, an API key is enough. And if your company only allows Copilot in the IDE, the factory runs from the VS Code or Visual Studio chat.

> **Status: early release.** A complete ticket, from the request to the signed evidence, has been delivered on new software with a real Copilot chat in VS Code, then a second one on the same project. Existing software that never saw the factory has not been tried on a real project yet. With the Claude Code, Codex and Gemini CLIs, the full flow has been validated on Linux with a fake model, and in simulation for Copilot CLI: it has not been tested against their real models yet.

```mermaid
flowchart LR
    I[Idea] --> R{Refine it?}
    R -->|yes| Q[Questions, then a brief<br/>BMAD]
    R -->|ignore| T[Ticket]
    Q --> T
    T --> E{Existing code?}
    E -->|new| B[Framing<br/>lightweight BMAD]
    E -->|existing| Z[Green baseline<br/>zones]
    B --> S[OpenSpec spec]
    Z --> S
    S --> G[Review without<br/>context, EGM]
    G -->|gaps| S
    G --> H1{You approve<br/>the spec}
    H1 -->|correction| S
    H1 -->|frozen| C[Code and tests]
    C --> K[Gates: zones, tests, test quality,<br/>security, traceability, golden master]
    K -->|red| C
    K --> R[Review by a<br/>separate session]
    R -->|FAIL| C
    R -->|PASS| P{You sign<br/>the evidence}
    P -->|sent back| C
    P -->|signed| O[Your PR, then<br/>acceptance testing]
```

## Getting started without a terminal

1. Download the latest version from the [releases](https://github.com/paoli01/forward-factory/releases) (Source code, zip) and unzip it. What changed is in the [changelog](CHANGELOG.md).
2. Double-click `Forward Factory.cmd`. If the .NET 10 SDK is missing, it offers to install it.
3. The Installation page opens in your browser. Choose your agent or paste an API key, then "Install and test".
4. Write your ticket: **new software** (the factory creates the project) or **existing software** (it adds itself on a separate branch, `forward-factory/setup`). New software is born with its Git repo. Existing software keeps its own; if it has none, the factory creates it and first commits the existing code as it is on `main`. After that, the main branch no longer moves: each ticket has its branch, and you are the one who pushes and opens the PR. Any language works, as long as a command can build or test the code. For new software, only the languages installed on the machine are offered. The form shows the agent that will do the work: change it there if needed.

Keep the black window open: it is the application. After downloading a new version, close the black window of the old one, then start the new one once before going back to the chat: this also updates the `factory` command that the chat calls. The version is written at the bottom of the menu. The agents and the hook of each project are updated by the next ticket, in a commit of their own. If Windows shows a warning, it is because the file comes from the Internet and is not signed. The launcher then offers to remove that mark, in this folder only. If a GPO enforces signed scripts, you need to go through IT.

## Getting started from the command line

```powershell
.\setup.ps1 -CheckOnly            # diagnostics, changes nothing
.\setup.ps1 -Engine claude        # copilot, claude, codex, gemini, or ide (Copilot in VS Code or Visual Studio)
.\start.ps1                       # the interface
.\setup.ps1 -RepoPath C:\src\New -New -Template python    # new project
.\setup.ps1 -RepoPath C:\src\App -Commit                  # existing software
.\setup.ps1 -RepoPath C:\src\App -Commit -Build 'make' -Test 'make test'   # any other language
```

If PowerShell refuses to run scripts: `powershell -ExecutionPolicy Bypass -File .\setup.ps1 -CheckOnly`. If a GPO forbids it, you need to go through IT.

`-Template`: `web`, `blazor`, `console`, `classlib` (.NET), `node`, `python`, `java`, `go`, `rust`, `other`. On existing software, the commands are recognized for .NET, Node, Python, Java, Go and Rust. Without `-Commit`, review `factory.json` and commit yourself.

Behind a proxy: fill in "Company proxy" on the Installation page, or use `-Proxy http://host:port -NoProxy .internal.example.com`. The address goes into your environment variables `HTTP_PROXY`, `HTTPS_PROXY` and `NO_PROXY`, which git, npm, NuGet and the agents read. winget ignores them and keeps the Windows proxy. `-Proxy none` removes them.

Prerequisites: git, Node 22+, .NET 10 SDK. `gh` is used to open the PR, `uv` to run the BMAD skills. `-InstallMissing` installs them through winget.

## Choosing the agent

| Agent | Without a key | With a key | Cost cap |
|---|---|---|---|
| Copilot CLI | Copilot license | no | credits, per session and per ticket |
| Claude Code | Claude subscription | `sk-ant-…` | estimated dollars, per session and per ticket |
| Codex CLI | ChatGPT account | `sk-…` | tokens, per ticket only |
| Gemini CLI | Google account | `AIza…` | tokens, per ticket only |

A key alone cannot read a repo or run tests: the installation therefore adds the provider's CLI, and the key powers it. The key is encrypted in `~/.forward-factory/keys`, readable only by your Windows account, and is used only by agents launched by the factory. From the command line, set `ANTHROPIC_API_KEY`, `CODEX_API_KEY` or `GEMINI_API_KEY` instead.

The choice is specific to each machine. The prepared repo is the same for everyone: one colleague on Copilot and another on Claude work against the same `factory.json`. A ticket keeps the agent it was created with.

## Copilot in the IDE

Choose "Copilot in the IDE" during installation. No agent CLI is installed. The factory adds to the repo:

| File | Role |
|---|---|
| `.github/agents/forward-factory.agent.md` | The coordinator agent: spec, approval, code, checks, review |
| `.github/agents/forward-factory-goldfish.agent.md` | The spec reviewer, without context |
| `.github/agents/forward-factory-review.agent.md` | The code reviewer, read-only, with its own context |
| `.github/prompts/forward-factory.prompt.md` | The `/forward-factory` command, which sends the ticket to the right agent |
| `.github/hooks/forward-factory.json` | Prevents the agent from finishing without a green check, from pushing and from committing |
| `.forward-factory/` | The `factory` command the agent calls at each step, and the project history in `history/` |

**Reviewing the spec.** When it is ready, the chat gives a link to a page anyone can read without knowing Markdown, as long as Forward Factory is open. There you correct a text, leave comments for the agent or approve. You can do the same in the chat: both work on the same `spec.md` files. A decision on the page (approve, comment, send back) moves the ticket to the next step and restarts the agent by itself, in a new chat of the IDE you chose the first time. That chat gets a short reading list, not the whole repository to analyse again. If the agent is stuck after five red checks, the page shows what still fails and lets you send it back with a hint. Every pass, red ones included, stays in the test report with its cause. At every stop, a "Your turn" box says what to do next, and the page opens by itself in your browser.

**While the agent works,** the page says which step is running and for how long. It lists what the agent is doing as it happens: the commands it runs, the files it reads and writes, the checks of the factory. "Where the time went" splits the time of the ticket between the agent, the checks and you. If it lasts longer than usual, it tells you to look at the chat, which may be waiting for you to allow a command. The IDE is asked once per machine. On Windows, the page keeps the focus while the idea is refined and the spec written. From the approval on, VS Code comes to the front: that is where the agent changes the code.

**Commands allowed in advance.** Once the ticket is started, you do not have to watch the chat. The hook of the project answers for you:

| The command | The hook |
|---|---|
| Reads, builds, runs or tests the software; the `factory` steps; deletes, moves or restores a named file of the project; `dotnet new`, `sln`, `add reference`, `restore`; `npm ci` | Allows it |
| Anything else: script, loop, folder deletion, path outside the project, network, Git history | Refuses it, and tells the agent what to do instead |
| Adds a package chosen by the agent | Leaves it to VS Code, which asks you |
| `factory approve`, `sign`, `resume`, `allow-tests` | Asks you: these decisions are yours |

Everything the agent changes stays on the branch of the ticket, and you see it in the diff. If VS Code asks before every command, it does not run the hook: the page says so. Check that the folder is trusted.

Running the software runs the code the agent just wrote. The hook knows the command, not what that code does: if it writes to a database or calls a service, use a test environment.

If your version of VS Code asks anyway, add this to your **User** settings (Windows). It applies to all your projects:

```json
"chat.tools.terminal.autoApprove": {
  "/^\\.\\\\\\.forward-factory\\\\factory\\.cmd (start|clarify|spec|spec-review|status|check|finish)$/": { "approve": true, "matchCommandLine": true },
  "/^dotnet (run|test|build)\\b/": true
}
```

**Fewer round trips.** A check lists every problem it can know at once: the tests, their quality, the traceability and the hidden tests, instead of one layer per round. The agent gets the criteria of the reviewer before it codes. The reviewer gives all its findings the first time; its next review verifies the corrections and what changed since, and rejects the rest only for a missing scenario or a bug it can demonstrate. The reviewer must try to break the code: inputs just beyond each limit, empty, of another type, or that a conversion would let through. When a rule can be read in two ways, it does not send the agent back: the question reaches you before you sign, on the page and in the report. A rejected review counts as a red round, up to `maxIterations`. And the agent may start the software by hand three times between two checks: after that, the hook refuses and asks for one data-driven test.

**Existing tests that the ticket contradicts.** They are locked. When the approved spec makes one of them wrong, the agent names it and asks you, instead of going round in circles. If you agree, it runs `factory allow-tests`, which VS Code asks you to confirm.

**What you approve is what you read.** The spec reaches you after the reviewer, who sends it back to the agent once at most. From then on the agent can no longer resubmit it: remaining gaps are shown to you, and you decide. If the files change anyway, the approval is refused and the new version is displayed. A change you ask for in the chat goes through `factory revise`.

**Where is the page?** At `http://127.0.0.1:5199`, as long as the black window is open. It follows the open ticket live. Closed it? Double-click `Forward Factory.cmd` again.

"New ticket" writes your ticket in the repo, then offers the IDEs found on the machine. With VS Code, the project opens and the first message goes to the chat by itself, to the "Forward Factory" agent (`code chat` command). Elsewhere, you paste the message. You can also write the ticket directly in the chat. Everything happens on a `factory/…` branch of your repo, and nothing is pushed.

The factory and its reports are in English. The spec follows the language of your ticket.

```mermaid
sequenceDiagram
    participant H as You
    participant C as Copilot chat
    participant F as factory command
    H->>C: ticket
    C->>F: start, spec
    F-->>C: valid spec
    C->>H: spec summary
    H->>F: approve
    loop until green
        C->>F: check
        F-->>C: build, tests, locks, hidden tests
    end
    C->>C: review by a sub-agent
    C->>F: finish
    F-->>H: evidence to sign
    H->>F: sign
    F-->>H: branch committed locally
```

What you lose compared to a CLI: no cost cap, a single context from spec to code, and the review is copied over by the agent, so the factory checks that it exists, not that it is honest. Read the diff.

- **VS Code**: agents and hooks. Accept to trust the folder, otherwise the hooks do not run.
- **Visual Studio 2026** (18.5 or later): agents and skills. Microsoft does not document hooks: `factory finish` still refuses unchecked code, but nothing stops the agent from stopping early or running `approve` without you. Read what it asks you to authorize.
- Each colleague runs the installation once on their machine, to get the `factory` command.

## What each building block does

| Block | Role |
|---|---|
| The chosen CLI | The agent. A fresh session per step. |
| OpenSpec | The contract: spec, scenarios, tasks. Used by the loop. |
| BMAD | The framing of new software, in `brief.md`: need, scope, principles, risks. The analyst skill is used only when the ticket is too vague. Its other skills remain available in the chat. |
| BMAD Test Architect | The risk-based test plan, written with the spec, then the test quality criteria, checked by the factory and by the reviewer. |
| EGM | The review of the spec by an agent without context, before your approval. A single round trip, to limit the cost. |
| This app | The orchestrator: sensors, locks, hidden tests, budget, PR. |

BMAD and OpenSpec can both write specs. BMAD therefore stops at the framing, and OpenSpec carries the contract. BMAD also adds its skills to the context of every session: use `-SkipBmad` if you do not need it.

EGM ([Elephant-Goldfish Model](https://github.com/google/elephant-goldfish-model), Google) loads its skills only if you call them. Google does not officially support it in VS Code with Copilot, and its version 0.2.0 does not know OpenSpec 2: answer "classic" when it asks for the format, it then writes in `docs/designs/`. Use `-SkipEgm` to do without it.

## The tests

The method is that of [BMAD Test Architect](https://github.com/bmad-code-org/bmad-method-test-architecture-enterprise), applied at three moments:

1. **Before your approval.** The agent writes `test-plan.json` with the spec: for each scenario, probability and impact from 1 to 3, priority P0 to P3, test level (unit, integration, end to end) and what the tests must cover. The factory computes the risk and rejects an incomplete or inconsistent plan, for example a risk of 9 ranked P2. You read these scores on the spec page.
2. **On every check.** The factory reads the new tests, and the older ones as soon as they are cited as evidence. It turns red if one of them is disabled, focused, without an assertion, unable to fail, swallows an exception, waits on a timer, or if its file exceeds 1000 lines. An exception is declared in `factory.json`: `"testQualityAccepted": ["H1:tests/MyTest.cs"]`.
3. **At review.** The reviewer starts with the highest risks and looks for what a text does not show: a mock asserted against itself, an assertion never reached, an expected value computed by the code under test.

All of it is in the report: test plan, scenarios proven by priority, result of each test, test quality. The factory's check reads text, it does not replace the review. Non-functional requirements (`bmad-tea-nfr`) are left to acceptance testing.

The full Test Architect skills are also installed for the chat. Run directly, they first ask for `bmad setup tea`, and `uv`. The factory loop does not need it.

## Where each example comes from

The agent records the origin of each scenario in `provenance.json`, next to the spec: a sentence of the ticket, the chat, or its own addition. The factory refuses a sentence that is not in the ticket. An example you correct on the page becomes yours.

What comes from you prevails. The agent's additions are reviewed more strictly by the EGM reviewer, highlighted on the page and accepted or refused one by one before approval. What you refuse leaves the spec when you approve, without another round with the agent, and the report lists it. The software may still behave that way: a refusal means that nobody asks for it and nothing proves it. The origin appears in the matrix of the report. What the agent says it got from the chat cannot be verified by the factory, and the report says so.

**The history follows the project.** `.forward-factory/history/<ticket>/` keeps the signed report, the evidence, the test plan and the origin of each scenario. The agent can read this folder, not change it. The specs stay in `openspec/`, where OpenSpec expects them. When a ticket opens, the agent receives the list of requirements in force, with the ticket they come from, and knows where to read the detail.

## The gates

They run in order on every check. A red sends the agent back to the code.

| Gate | What it blocks |
|---|---|
| Zones | A red file changed, or a yellow one without a golden master. Inactive without `zones` in `factory.json`. |
| Build and tests | The commands in `sensors`. |
| Test quality | A new or cited test that cannot fail, is disabled or checks nothing. |
| Security | A secret, a security rule or a dependency with a severe flaw, in a file the ticket touches. |
| Traceability | A scenario without code or without a passing test. |
| Hidden acceptance tests | A real case of the customer, unknown to the agent, whose result is not the expected one (Golden Master). Inactive when none is given. |

**Security.** For .NET: the Roslyn security rules, Sonar's if the project references `SonarAnalyzer.CSharp`, and `dotnet list package --vulnerable`. For npm: `npm audit`. For other languages: Semgrep, if it is installed and the repo has a `.semgrep.yml`. Secrets are searched everywhere. The audit of the dependencies is redone when they change, and once a day otherwise. What could not be verified is written "not verified" in the report: this is the case of a corporate package source that does not publish known vulnerabilities. Debt older than the ticket is shown without blocking. This does not replace the SonarQube Quality Gate in CI/CD.

## Refining the idea

When you submit a ticket, the page asks whether to refine the idea first. "Refine the idea" is put forward; "Ignore" starts the ticket as it is. A safety net ticket is not asked.

The agent asks one question at a time, five at most, on the page. One of them is a pre-mortem: this is delivered and acceptance testing fails, why? You click an option or write your answer. It then writes a short brief, with the product brief method of BMAD (Mary, the analyst). Each line says whether it comes from you, with your words, which the factory checks, or from the agent. You accept its proposals one by one, or send a correction. The ticket keeps your text, your answers, the brief and what you refused.

- **With a CLI or a key**, the factory calls the agent for each question, in a read-only session.
- **With Copilot in the IDE**, the page sends one message to the chat. The agent runs `factory clarify`, which hands over its question and waits three minutes for your answer, without a model call. If you take longer, the chat stops and your answer calls it back in a new one. `FORWARD_FACTORY_WAIT` changes this time, in seconds.

The step appears in the progress line and in the report, "done" or "ignored". The refined ticket is kept in `.forward-factory/history/<ticket>/ticket.md`.

## Context: what the ticket starts from

An email, the code of an older software, a page of rules: "+ Add context" on a new ticket takes them, for new and existing software. Add as many as you need:

| | What you give | What the agent gets |
|---|---|---|
| **Text** | Anything you paste | The text, word for word, in the ticket |
| **File or folder** | Paths, one per line. In existing software, a path may be relative to it | A copy. What is already in the project is read in place |
| **Link** | Addresses, one per line | The text of the page, as it was when the ticket was created |

A path or a link takes a note, "What to look at in it". It counts as your words: with "reproduce the rounding rules of this file", the scenarios that come from it are yours. Without such a sentence, a rule found only in the context is an addition of the agent, which you accept or refuse.

The factory reads everything itself, when you type it and when you start: the agent needs neither the network nor access to your other folders. The copies are in `.factory/context/`, outside Git. The test report lists the sources, it does not keep their content.

- **Left out, and the page says so:** files that are not text (Word, PDF and images included), files over 1 MB, files with a secret in them or made to hold one. Folders such as `.git`, `node_modules`, `bin` and `obj` are not read. A folder is limited to 2000 files and 20 MB.
- **Pages that need a sign-in** (Confluence, SharePoint, Jira) are refused, as are those that only a browser can build: paste their text.
- What you give is sent to the provider of your agent, like the code. The search for secrets knows the common forms, not all of them.

## Customer acceptance tests

You or your business analyst already prepared test cases? The "Customer acceptance tests" section of a new ticket takes them, in two families:

| | Who sees them | What the factory does |
|---|---|---|
| **To cover** | The agent | Each one must become a scenario of the spec, with the same name, then a passing test. A forgotten one blocks the spec. |
| **Hidden** (Golden Master) | You only | Replayed after every green check. The agent only learns how many fail: it cannot code just for them. The page shows you the detail. |

- **Typed**: the tests to cover in Gherkin (BDD), in English or French; the hidden ones one per line, `arguments => expected output (exit 1)`. Both also read a test sheet: the name of the test, then `Input: …` and `Expected: …`, each on its line. Titles and explanations around the tests are left out, and the page lists them.
- **Attached files**, for whole messages, such as a new version of a message type. For each one: shown to the agent or hidden, and what is expected: accepted, rejected, an exact answer, or the same answer as today.
- **A folder** of test preparation, outside the software: every `.feature` file, a scenario tagged `@golden` staying hidden (its `Examples` table needs the columns `arguments` or `input`, and `expected`); pairs `payment1.in.xml` and `payment1.out.xml`; messages in `accepted/` and `rejected/`.

On existing software, leave out the result of a hidden test: the factory records what the software answers today, then checks that nothing moved. Hidden tests need a command that runs the software: `{args}` is replaced by the arguments, `{file}` by the input file, otherwise the input goes to standard input. "Accepted" means exit code 0. The command is run once per test. With `dotnet run --project … -- {args}`, the factory builds once and starts the built program directly, which is much faster; a test that fails that way is replayed with your command before it counts. The output is compared exactly: a date or a generated identifier in it makes the test fail.

They are stored in `~/.forward-factory/holdouts`, outside the repo: hidden, not encrypted. Use anonymized data. More can be added on the page until the spec is approved.

**Conditional acceptance.** A test that is not met does not always have to block: a requirement to correct, a known limit. On the page, "Accept a test with a condition" lets it pass, with a mandatory reason. At the end, "Sign with this condition" accepts the evidence with something left to do. Neither blocks the pull request. Both are written at the top of the test report, which then says "Accepted with N conditions" instead of "All requirements are proven", and in the list of tickets of the project. The agent has no command for it.

## The overview

The first page is the overview of a project: a project is a repository, and its tickets are the stories delivered into it. It is made for whoever follows the work without reading code:

- **Key figures** over 7, 30 or 90 days: tickets delivered, median lead time from request to signature, share of tickets green at the first check, requirements proven, share of the time spent waiting for a person.
- **From ticket to signed evidence**: where the tickets went. How many were approved, how many the checks sent back to the agent before a person saw them, how many are signed, with or without a condition.
- **Waiting for you**: the specs to approve, the evidence to sign, the agents that are stuck.
- **Where the time goes**, **what the gates stopped**, and the open tickets.

A ticket can carry a **reference**: a Jira key, an Azure DevOps work item or its link. It is shown in the open tickets and in the test report, so the evidence traces back to the original request.

The figures come from the tickets of this computer. The waiting time is recorded from this version on: older tickets do not have it. "See this page with example data" shows the page after a month of use, with invented figures marked as such.

## The project view

The "Project" button shows the whole project in tabs: requirements and their evidence, impact of the open ticket, business and technical tests, security and zones, signed tickets. It reads the repo: `openspec/specs` and `.forward-factory/history`.

When a spec changes or removes an existing requirement, the approval page and the chat say so first, with the business tests affected.

## The test report

On every check, the factory writes an HTML report, printable in A4 landscape:

- **Traceability matrix**: requirement, scenario, origin, risk, design, code, tests, status.
- **Test plan**: risk, priority and level of each scenario, with what the tests must cover.
- **Evidence**: the business tests of each requirement, then the technical tests, with the cause of each failure.
- **How it was done**: each step, by whom, with which method. A step that was not used, such as the hidden acceptance tests when none is given, is shown as such.
- **Test by hand**: the commands and each case to replay, with the expected result.

The results are collected by the factory: TRX for .NET, JUnit for pytest, Maven and Gradle, text output for Go, Rust, Node and unittest. The link between a scenario and its tests is written by the agent in `.factory/trace.json`. The check is red if a scenario has no test, or if a cited test does not exist or does not pass.

When everything is green, you sign the evidence or send it back with a remark, and the agent starts again from the code. The signed report is committed with the code, in `.forward-factory/history/<ticket>/`. It is a tracked statement, not a certified electronic signature.

## What comes out of the factory

Always: a branch with the code, its tests and its spec. The rest is ticked in the ticket, or added with `-Exe`, `-Docker` and `-Ci`:

| Output | What you get |
|---|---|
| An executable | In `dist/`, for the system of the machine (`.exe` on Windows). .NET, Go and Rust only. It is not signed: a company machine may block it. |
| A Dockerfile | The factory builds the image on every check if Docker runs on the machine. Otherwise it is delivered without being tried, and the check says so. |
| A GitHub Actions CI/CD | `.github/workflows/forward-factory.yml` replays the checks on every PR. After the merge, it publishes the executable (Windows and Linux) and the image in the repo's registry. Deployment is up to you. |

To try the image in front of someone: `docker build -t myapp .` then `docker run --rm -p 8080:8080 myapp`.

## factory.json

- `sensors`: commands run in order, stopping at the first red. They must already be green, except for software that does not exist yet. The files they leave behind are ignored locally.
  `"requires": "docker"` skips the sensor, and says so, when Docker is not running.
- `holdout`: `{ "command", "cases" }`, to version the command and share one file of hidden acceptance tests, stored **outside the repo**. It replaces those given on the page.
- `zones`: `[{ "path": "src/Payment/**", "color": "red" }, { "path": "src/Rules/**", "color": "yellow", "golden": "tests/golden/rules" }]`. The first matching rule wins. `defaultZone` is `red`: as soon as you write one zone, everything else is off limits to the agent.
- `securityAccepted`: exceptions accepted by a human, as `"rule:file"`.
- `testQualityAccepted`: test quality criteria waived by a human, as `"criterion:file"`.
- `locked`: existing files the agent cannot change. They are restored if it does. It can add new ones.
- `maxIterations`: the number of round trips before giving up.
- `maxCreditsPerSession` (minimum 30), `maxCreditsPerRun`: Copilot. The session cap is soft, a single response can exceed it.
- `maxUsdPerSession`, `maxUsdPerRun`: Claude Code. With a subscription, this is the equivalent at API pricing, not a bill.
- `maxTokensPerRun`: Codex and Gemini, excluding cache. Checked between two sessions: only the duration (`agentTimeoutMinutes`) bounds a session.
- `models`: one model per role. The name depends on the agent; leave `null` if the team uses several.
- `allowTools`: what the agent may do, in Copilot format (`write`, `shell(dotnet:*)`), translated for Claude and Gemini. Codex ignores it and relies on its sandbox.
- `sandbox`: `true` enables the CLI's sandbox. Codex is always isolated; `true` additionally cuts off its network and the NuGet cache.

## Existing code

Start with a "Safety net" ticket. The agent adds tests that freeze the current behaviour, bugs included, and any change to an existing file is reverted. Changes come afterwards.

## Limitations

- **The agent runs code on your machine.** The build and test tools are allowed, so a test it writes can do anything your account can do. Push, commit and `gh` are denied to it, but these are guardrails, not isolation. The same goes for the holdout, hidden but not encrypted. Enable `sandbox` if your machine supports it.
- The repo's code is sent to the provider of the chosen agent. Stay within what your company allows.
- An API key is visible to the agent that uses it. Use a dedicated key, with a spending limit set at the provider.
- One ticket at a time.
- Merging is never automatic. When a finished ticket is not yet in the starting branch, the next ticket offers to merge it locally.
- State lives in `~/.forward-factory`. To clean up a ticket: `git worktree remove --force <path>`, then delete its folder in `runs`.

Prompts to tune: `src/Prompts.cs`, and `ide/.github/agents` for IDE mode. Adding an agent: `src/Engines.cs` and the `$Engines` table in `setup.ps1`.

## License

[MIT](LICENSE). Independent project, not affiliated with GitHub, OpenSpec or BMAD. OpenSpec is installed separately. `bmad/` contains a copy of the skills of [BMAD](https://github.com/bmad-code-org/BMAD-METHOD) 7.3.0 (commit 2047f07), under its [MIT license](bmad/LICENSE), and those of [BMAD Test Architect](https://github.com/bmad-code-org/bmad-method-test-architecture-enterprise) 4.10.3 (commit bd8a25f), under the [MIT license](bmad/LICENSE-TEA): the installation does not need to clone GitHub. `egm/` likewise contains a partial copy of EGM 0.2.0 (commit b60338c), under the [Apache 2.0 license](egm/LICENSE).
