namespace DarkFactory;

/// <summary>Les trois prompts de l'usine. C'est ici que se fait le réglage fin.</summary>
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
        {(r.Kind == TicketKind.SafetyNet ? SafetyNet : r.Kind == TicketKind.NewSoftware ? "- " + NewSoftware : "")}
        {Ticket(r)}
        {(comment is null ? "" : $"\nThe change already exists. The human reviewer asks for this correction:\n<correction>\n{comment}\n</correction>\n")}
        {(problem is null ? "" : $"\nThe change exists but `openspec validate {r.Id} --strict` fails. Fix it:\n<output>\n{problem}\n</output>\n")}
        """;

    public const string NewSoftware = """
        The software does not exist yet, only an empty project does. Specify the smallest version a user can try end to end. List what you leave out in proposal.md under "Later tickets".
        """;

    /// <summary>L'humain a refusé les preuves.</summary>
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
        2. a test is weakened, tautological, special-cased, or does not prove the scenario that trace.json links it to;
        3. a bug you can demonstrate with a concrete input;
        4. a change unrelated to the spec.
        Style preferences are not a reason to reject.

        Give each finding with file and line, in at most 15 lines total. Finish with exactly one line:
        VERDICT: PASS
        or
        VERDICT: FAIL
        """;
}
