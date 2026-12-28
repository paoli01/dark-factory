namespace DarkFactory;

/// <summary>The prompts of the factory. This is where fine-tuning happens.</summary>
public static class Prompts
{
    static string Ticket(FactoryRun r) => $"""
        <ticket title="{r.Title}">
        {r.Description}
        </ticket>
        """;

    public static string Spec(FactoryRun r, string? comment, string? problem) => $"""
        Use the `openspec-propose` skill to write the change named exactly `{r.Id}` for the ticket below.
        Planning only: touch nothing outside `openspec/changes/{r.Id}/`. Nobody can answer questions, so record
        every assumption in proposal.md under "Assumptions". Read the relevant code first.

        Requirements for the spec:
        - Every observable behaviour is a requirement with at least one `#### Scenario:` using WHEN / THEN.
        - State concrete values for boundaries, rounding, and invalid input. No scenario may be open to interpretation.
        - Smallest change that satisfies the ticket.
        - {Provenance.Format(r.Id).Replace("\n", "\n  ")}
        - {TestPlan.Format(r.Id).Replace("\n", "\n  ")}
        {(r.Kind == TicketKind.SafetyNet ? SafetyNet : r.Kind == TicketKind.NewSoftware ? "- " + NewSoftware + Framing(r.Id) : "")}
        {Ticket(r)}
        {TestCases.Guide(r)}
        {(comment is null ? "" : $"\nThe change already exists. The human reviewer asks for this correction:\n<correction>\n{comment}\n</correction>\n")}
        {(problem is null ? "" : $"\nThe change exists but a check fails. Fix it:\n<output>\n{problem}\n</output>\n")}
        """;

    /// <summary>
    /// IDE mode: everything needed to write the spec, in one file. Without it the agent asks OpenSpec for its instructions document by
    /// document and validates after each one: about twenty model round trips for a small ticket. The formats are those of OpenSpec 2.4,
    /// and `factory spec` still has OpenSpec validate the result.
    /// </summary>
    public static string Guide(FactoryRun r) => $"""
        # Guide for `{r.Id}`

        Read this file once, write all the files below in one go, then run `factory spec` once: it validates everything and lists every problem.
        Do not run `openspec` yourself, do not load other skills, do not re-read or re-check a file you have just written.
        Write only under `openspec/changes/{r.Id}/`, in the language of the ticket. Keep SHALL or MUST, WHEN and THEN in English.
        {(r.Kind == TicketKind.NewSoftware ? "The project is an empty skeleton: look at its file list, no more." : "Read the code and the tests that the ticket touches first.")}

        {Ticket(r)}

        {TestCases.Guide(r)}
        ## Files
        {(r.Kind == TicketKind.NewSoftware ? """

        ### brief.md, half a page
        ## Need, ## Users, ## In scope, ## Out of scope, ## Principles (three to five rules every later spec must respect), ## Risks.
        Only if the ticket is too vague to specify, use the skill `bmad-agent-analyst` to ask the user what is missing.
        """ : "")}
        ### proposal.md, half a page
        # Proposal, ## Why (two sentences), ## What Changes (bullets), ## Capabilities with ### New Capabilities and ### Modified Capabilities
        (one bullet each: `kebab-case-name`: what it covers; reuse a name of `openspec/specs/` when the behaviour is already there), ## Impact,
        ## Assumptions (every choice the ticket does not settle){(r.Kind == TicketKind.NewSoftware ? ", ## Later tickets (what you leave out)" : "")}.

        ### specs/<capability>/spec.md, one per capability
        # Spec Delta

        ## Purpose
        New capability only: one or two sentences, 50 characters or more.

        ## ADDED Requirements

        ### Requirement: <name>
        The system SHALL <one behaviour, 500 characters at most, no implementation detail>.

        #### Scenario: <name>
        - **WHEN** <concrete input>
        - **THEN** <exact observable result>

        Existing behaviour goes under `## MODIFIED Requirements`, with the whole requirement copied from `openspec/specs/` and then changed, or under
        `## REMOVED Requirements`, with **Reason** and **Migration**. Every observable behaviour is a requirement with at least one scenario.
        Concrete values for bounds, rounding and invalid input. The smallest set of scenarios that leaves nothing to interpretation: do not add
        behaviour the ticket does not need.
        {(r.Kind == TicketKind.SafetyNet ? "\n" + SafetyNet : "")}
        ### tasks.md, 3 to 8 lines
        # Tasks, then ## 1. <group> with `- [ ] 1.1 <task>, verified by <test or command>`. Tests go with the code they cover.

        ### design.md: only for a change across several modules, a new dependency, a data model change or a real technical choice. Otherwise do not write it.

        ### provenance.json
        {Provenance.Format(r.Id)}

        ### test-plan.json
        {TestPlan.Format(r.Id)}
        """;

    /// <summary>The lightweight framing of new software, before its spec.</summary>
    public static string Framing(string id) => $"""
        Framing first, because this is new software. Write `openspec/changes/{id}/brief.md`, one page at most, in the language of the ticket, with these headings:
        ## Need, ## Users, ## In scope, ## Out of scope, ## Principles (three to five rules that every later spec must respect), ## Risks.
        If the skill `bmad-agent-analyst` exists, apply its method, without playing its persona. Ask the user only what the ticket leaves truly open.
        Then derive the spec from the brief.
        """;

    public const string Gaps = "The spec is valid, but a reader without context found gaps. Close each Blocker and Major in the spec files. When the ticket does not say, choose the simplest answer and record it under \"Assumptions\". Do not widen the scope.\n";

    /// <summary>Spec review by an agent that knows only the document (Google's EGM).</summary>
    public static string Goldfish(FactoryRun r) => $"""
        You are a goldfish reviewer of the Elephant-Goldfish Model: you know software, you know nothing about this project. You cannot modify files.
        Read only `openspec/changes/{r.Id}/` and the files it cites. If `.agents/agents/comprehension.md` and `.agents/agents/implementation_readiness.md`
        exist, read them first and apply their REVIEW criteria, not their output format.
        Under **What this proposes**, say in 3 to 5 sentences what will be built. Then list what a developer would have to guess: undefined terms, missing limits,
        invalid input, contradictions, scenarios that cannot be tested, side effects on existing behaviour.
        `provenance.json` weighs each scenario: "ticket", "user" and "chat" come from the user and win over the rest; "added" was invented by the author.
        Be hardest on "added": is it needed, does it contradict or narrow what the user asked? Report a user scenario only if it is unclear or cannot be tested.
        `test-plan.json` gives the risk of each scenario (probability x impact), its priority and its test level. Report a risk that is clearly too low, or a requirement on money, data or security with no scenario for the failure case.
        One line each: `[Blocker|Major|Nit] file, heading: what is missing`. At most 12 lines. Do not propose features.
        Finish with exactly one line: `VERDICT: READY`, or `VERDICT: GAPS` if there is at least one Blocker or Major.
        """;

    public const string NewSoftware = """
        The software does not exist yet, only an empty project does. Specify the smallest version a user can try end to end. List what you leave out in proposal.md under "Later tickets".
        """;

    /// <summary>The human refused the evidence.</summary>
    public const string Returned = "The human read the test report and refused the evidence. Fix the code or the tests so that the evidence holds, and update .factory/trace.json. The spec stays frozen. Their remark:\n";

    const string SafetyNet = """
        - This ticket adds characterization tests only. Describe what the code does TODAY, bugs included.
          Production code will not change. List suspicious behaviour in proposal.md instead of fixing it.
        """;

    public static string Code(FactoryRun r, string? feedback) => $"""
        Use the `openspec-apply-change` skill to implement the approved change `{r.Id}`.

        Rules:
        - The spec is approved and frozen. Only tick boxes in its tasks.md; do not edit anything else under openspec/.
        - Add tests for every scenario, in new files. Existing tests are {(r.AllowTestChanges ? "editable only where the spec changes their behaviour" : "locked: edits to them are reverted")}.
        - Never weaken, skip or special-case a test to make it pass.
        - Do not commit or push. Do not archive the change.
        - Run the build and the tests before you finish.
        - {TestQuality.Rules.Replace("\n", "\n  ")}
        - {Trace.Format.Replace("\n", "\n  ")}
        {(r.Kind == TicketKind.SafetyNet ? "- Only ADD test files. Any edit to an existing file is reverted. Tests must pass against the current code." : "")}
        {(feedback is null ? "" : $"\nThis is a retry. Your previous work is already in the working tree. The last checks failed:\n<failures>\n{feedback}\n</failures>\nFix the cause, not the symptom.\n")}
        """;

    public static string Review(FactoryRun r) => $"""
        You are an independent reviewer. You did not write this code. You cannot modify files.
        Read the diff in `.factory/diff.patch` and the spec in `openspec/changes/{r.Id}/`.
        `.factory/trace.json` says which tests prove each scenario: open those tests.

        Reject only for one of these reasons:
        1. a spec scenario is not implemented, or is implemented differently;
        2. a test is weakened, tautological, special-cased, or does not prove the scenario that trace.json links it to. Apply the BMAD Test Architect criteria, starting with the
           highest risks of `test-plan.json`: a mock asserted against itself, an assertion that never runs or is guarded by a condition, only types or presence
           checked instead of values, expected values computed by the code under test, state shared between tests, a mitigation of the plan that no test exercises;
        3. a bug you can demonstrate with a concrete input;
        4. a change unrelated to the spec.
        Style preferences are not a reason to reject.

        Give each finding with file and line, in at most 15 lines total. Finish with exactly one line:
        VERDICT: PASS
        or
        VERDICT: FAIL
        """;
}
