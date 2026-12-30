# Changelog

What changes for the user, version by version. The version number is shown in the side menu of the application.

Versions follow [Semantic Versioning](https://semver.org). Before 1.0, a minor version may change how the factory works.

## 0.9.2 - 2026-12-30

- A new ticket starts with the choice of the agent, at the top, with a link to install another one. It suggests the one this software already works with.
- The factory no longer picks a CLI by itself because it is installed on the machine. Without a choice, it asks, and "Copilot in the IDE" is put forward.
- When the company blocks Copilot CLI, the page says so and offers to start the same ticket again with Copilot in the IDE.
- On existing software, files not committed no longer stop the ticket: the form shows them and offers to commit them on a new branch. You give its name and the message, then choose whether the ticket starts from it or from the main branch.

## 0.9.1 - 2026-12-30

- Context on a ticket: "+ Add context" takes texts, files, folders and links, as many as needed, each with a note on what to look at. The page says at once what the agent will get, and what it will not.
- The test report lists the files, folders and pages given as context.

## 0.9.0 - 2026-12-29

First public version.

### From the requirement to the spec

- A ticket in business language, for new software or for existing code, in any language that a command can build or test.
- Optional refining of the idea before the ticket, one question at a time.
- Customer acceptance tests in the ticket, shown to the agent or hidden from it.
- A spec that reads as a web page. Each scenario says where it comes from: the ticket, the user or the agent. Each addition of the agent is accepted or refused one by one.
- A second agent, without the context, reviews the spec before the approval.

### From the spec to the evidence

- A risk-based test plan, with the method of BMAD Test Architect.
- Gates that the factory runs itself: zones, build and tests, quality of the tests, security, traceability, hidden tests.
- An independent review of the code by another agent session.
- A test report with the traceability matrix from requirement to code and tests, a manual test guide and the signature of the user. It is committed with the code.
- An overview of the project: requirements in force, their evidence, and the time each ticket spent waiting for a person.

### Working with it

- Runs with the Copilot chat of VS Code or Visual Studio, GitHub Copilot CLI, Claude Code, Codex, Gemini, or an API key.
- Installation on Windows without a terminal, company proxy included.
- Optional outputs: executable, Dockerfile, GitHub Actions.
- The main branch is never modified: the work stays on a branch, and the pull request is yours.
- In VS Code, the hook of the project answers the confirmations while the agent works. It leaves you the packages to add and your own decisions.
- Each new ticket brings the factory files of the project up to date.

### Known limits

- Not tried yet on a real project of existing code that never saw the factory.
- The Claude Code, Codex and Gemini CLIs were validated with a fake model, Copilot CLI in simulation.
- The factory stops at a deliverable ready for acceptance. User tests, performance and deployment stay with your team.
