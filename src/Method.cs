namespace DarkFactory;

/// <summary>State : « done », « now », « red », « todo » ou « off » (cette étape n'existe pas pour ce ticket).</summary>
public record MethodStep(string Name, string Who, string How, string Proof, string State);

/// <summary>Ce qui a été fait, par qui, avec quelle méthode, et où en est la preuve. Montré par la page et par le rapport.</summary>
public static class Method
{
    public static async Task<List<MethodStep>> Steps(Store store, FactoryRun run)
    {
        var chat = run.Engine == Engines.Ide;
        var agent = chat ? "L'agent du chat Copilot" : $"L'agent, {Engines.LabelOf(run.Engine)}";
        var repo = store.Worktree(run);
        var last = run.Iterations.LastOrDefault();
        FactoryConfig? cfg = null;
        try { cfg = FactoryConfig.Load(run.Repo); } catch (FactoryException) { }

        var stopped = run.Status is RunStatus.Failed or RunStatus.Stopped;
        var finished = run.Status is RunStatus.Ready or RunStatus.Published || run.Signature is not null;
        var signing = run.Stage == Stage.Sign;
        var approved = run.SpecCommit != "";
        Check? Found(Func<Check, bool> f) => last?.Checks.FirstOrDefault(f);
        string Of(Check? c, bool reached) => c is null ? (reached && !stopped ? "now" : "todo") : c.Ok ? "done" : "red";

        var trace = Found(c => c.Name.StartsWith("traceability"));
        var holdout = Found(c => c.Name.StartsWith("holdout"));
        var review = Found(c => c.Name == "revue");
        var sensors = last?.Checks.Where(c => c != trace && c != holdout && c != review).ToList() ?? [];
        var approval = approved ? (await Shell.Git(repo, "log", "-1", "--format=%an, commit %h", run.SpecCommit)).Output.Trim() : "";
        var checking = run.Stage is Stage.Sensors or Stage.Holdout;

        return [
            new("Ticket", "Toi", "Le besoin, en texte libre", run.Title, "done"),
            new("Base de départ", "L'usine", "Contrôles lancés avant tout changement", run.Kind == TicketKind.NewSoftware ? "Projet neuf : une base rouge est admise" : "La base doit être verte, sinon le ticket ne s'ouvre pas", run.Stage == Stage.Prepare ? "now" : "done"),
            new("Spec", agent, "OpenSpec : exigences et scénarios Quand / Alors", "openspec validate --strict", approved || run.Stage == Stage.Approve ? "done" : run.Stage == Stage.Spec ? "now" : "todo"),
            new("Ta validation", "Toi", "Relecture, puis spec gelée dans un commit", approval, approved ? "done" : run.Stage == Stage.Approve ? "now" : "todo"),
            new("Code et tests", agent, "OpenSpec, skill openspec-apply-change : au moins un test par scénario", run.Iterations.Count > 0 ? $"{run.Iterations.Count} passage(s)" : "", finished || signing || run.Stage == Stage.Review || checking ? "done" : approved ? "now" : "todo"),
            new("Contrôles", "L'usine", cfg is null ? "Commandes de factory.json, fichiers verrouillés" : string.Join(", ", cfg.Sensors.Select(s => s.Name)) + ", fichiers verrouillés", string.Join(", ", sensors.Select(c => $"{c.Name} {(c.Ok ? "✔" : "✘")}")), sensors.Count == 0 ? (checking ? "now" : "todo") : sensors.All(c => c.Ok) ? "done" : "red"),
            new("Traçabilité", "L'usine", "Chaque scénario relié à du code qui existe et à des tests passés", trace is null ? "" : trace.Ok ? "Matrice complète" : "Matrice incomplète", Of(trace, false)),
            cfg?.Holdout is null && holdout is null
                ? new("Golden Master (holdout)", "L'usine", "Cas de référence cachés à l'agent", "Non configuré dans factory.json : rien n'a été comparé", "off")
                : new("Golden Master (holdout)", "L'usine", "Cas de référence cachés à l'agent, comparés à la sortie réelle", holdout is null ? "" : holdout.Name.Replace("holdout ", "") + " identiques", Of(holdout, false)),
            new("Revue", chat ? "Un second agent du chat, contexte séparé" : "Une session séparée de l'agent, en lecture seule", "Relit le diff, la spec et les tests cités" + (chat ? ". Réponse recopiée par l'agent principal" : ""), finished || signing ? "VERDICT: PASS" : "", finished || signing ? "done" : review is { Ok: false } ? "red" : run.Stage == Stage.Review ? "now" : "todo"),
            new("Signature des preuves", "Toi", "Lecture du rapport, essai à la main, puis signature ou renvoi au code", (run.Signature is { } s ? $"Signé par {s.Name}" : "") + (run.Returns.Count > 0 ? $"{(run.Signature is null ? "" : ", ")}{run.Returns.Count} renvoi(s)" : ""), finished ? "done" : signing ? "now" : "todo"),
            new("PR", "Toi", "Relecture du diff, puis fusion", run.PrUrl ?? "", run.Status == RunStatus.Published ? "done" : finished ? "now" : "todo"),
        ];
    }
}
