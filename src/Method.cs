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
        var quality = Found(c => c.Name.StartsWith("test quality"));
        var folder = new Pipeline(store, null!, null!).SpecFolder(run);
        var plan = TestPlan.Read(folder);
        var security = Found(c => c.Name.StartsWith("security"));
        var holdout = Found(c => c.Name.StartsWith("holdout"));
        var review = Found(c => c.Name == "revue");
        var sensors = last?.Checks.Where(c => c != trace && c != holdout && c != review && c != security && c != quality && c.Name != "zones").ToList() ?? [];
        var approval = approved ? (await Shell.Git(repo, "log", "-1", "--format=%an, commit %h", run.SpecCommit)).Output.Trim() : "";
        var checking = run.Stage is Stage.Sensors or Stage.Holdout;

        return [
            new("Ticket", "Toi", "Le besoin, en texte libre", run.Title, "done"),
            new("Base de départ", "L'usine", "Contrôles lancés avant tout changement", run.Kind == TicketKind.NewSoftware ? "Projet neuf : une base rouge est admise" : "La base doit être verte, sinon le ticket ne s'ouvre pas", run.Stage == Stage.Prepare ? "now" : "done"),
            run.Kind == TicketKind.NewSoftware
                ? new("Cadrage", agent, "BMAD léger, méthode de l'analyste : besoin, périmètre, principes, risques", "brief.md, relu avec la spec", run.Stage == Stage.Prepare ? "todo" : run.Stage == Stage.Spec ? "now" : "done")
                : new("Zones", "L'usine", "Vert, jaune, rouge : ce que l'agent peut modifier", cfg is { Zones.Count: > 0 } ? $"{cfg.Zones.Count} zone(s) dans factory.json, contrôlées à chaque passage" : "Aucune zone dans factory.json : rien n'est interdit à l'agent hors fichiers verrouillés", cfg is { Zones.Count: > 0 } ? Of(Found(c => c.Name == "zones"), checking) : "off"),
            new("Spec", agent, "OpenSpec : exigences et scénarios Quand / Alors", "openspec validate --strict" + (Provenance.Added(folder).Count is > 0 and var extra ? $", {extra} scénario(s) ajouté(s) par l'agent" : ""), approved || run.Stage is Stage.Approve or Stage.SpecReview ? "done" : run.Stage == Stage.Spec ? "now" : "todo"),
            new("Plan de test", agent, "BMAD Test Architect : probabilité x impact, priorité P0 à P3, niveau de test", plan.Count > 0 ? $"{plan.Count} scénario(s) évalué(s), dont {plan.Count(p => p.Score >= 6)} à risque élevé (6 et plus sur 9)" : approved ? "Pas fait : spec validée avant cette étape" : "", plan.Count > 0 && run.Stage != Stage.Spec ? "done" : approved ? "off" : run.Stage == Stage.Spec ? "now" : "todo"),
            new("Relecture de la spec", "Un agent sans contexte", "EGM, le poisson rouge : il ne lit que la spec et dit ce qui manque", run.SpecReview is { } sr ? $"{(Pipeline.Ready(sr) == true ? "VERDICT: READY" : "Des manques restent, à toi de juger")}, {run.SpecReviews} passage(s)" : approved || run.Stage == Stage.Approve ? "Pas faite : repo préparé avant cette étape" : "", run.SpecReview is not null && run.Stage != Stage.SpecReview ? "done" : run.Stage == Stage.SpecReview ? "now" : approved || run.Stage == Stage.Approve ? "off" : "todo"),
            new("Ta validation", "Toi", "Relecture, puis spec gelée dans un commit", approval, approved ? "done" : run.Stage == Stage.Approve ? "now" : "todo"),
            new("Code et tests", agent, "OpenSpec, skill openspec-apply-change : au moins un test par scénario", run.Iterations.Count > 0 ? $"{run.Iterations.Count} passage(s)" : "", finished || signing || run.Stage == Stage.Review || checking ? "done" : approved ? "now" : "todo"),
            new("Contrôles", "L'usine", cfg is null ? "Commandes de factory.json, fichiers verrouillés" : string.Join(", ", cfg.Sensors.Select(s => s.Name)) + ", fichiers verrouillés", string.Join(", ", sensors.Select(c => $"{c.Name} {(c.Ok ? "✔" : "✘")}")), sensors.Count == 0 ? (checking ? "now" : "todo") : sensors.All(c => c.Ok) ? "done" : "red"),
            new("Qualité des tests", "L'usine, puis la revue", "Critères de BMAD Test Architect : un test doit pouvoir échouer", quality is null ? "" : !quality.Ok ? "Un test ne respecte pas les critères" : quality.Name.Contains("no test file") ? "Aucun fichier de test trouvé" : "Rien trouvé dans les tests nouveaux ou cités", Of(quality, false)),
            new("Sécurité", "L'usine", "Règles de sécurité du code, dépendances vulnérables, secrets", security is null ? "" : security.Ok ? security.Name.Contains("not verified") ? "Rien trouvé, mais une partie n'a pas pu être vérifiée" : "Rien trouvé dans les fichiers du ticket" : "Problème dans un fichier du ticket", Of(security, false)),
            new("Traçabilité", "L'usine", "Chaque scénario relié à du code qui existe et à des tests passés", trace is null ? "" : trace.Ok ? "Matrice complète" : "Matrice incomplète", Of(trace, false)),
            cfg?.Holdout is null && holdout is null
                ? new("Golden Master (holdout)", "L'usine", "Cas de référence cachés à l'agent", "Non configuré dans factory.json : rien n'a été comparé", "off")
                : new("Golden Master (holdout)", "L'usine", "Cas de référence cachés à l'agent, comparés à la sortie réelle", holdout is null ? "" : holdout.Name.Replace("holdout ", "") + " identiques", Of(holdout, false)),
            new("Revue", chat ? "Un second agent du chat, contexte séparé" : "Une session séparée de l'agent, en lecture seule", "Relit le diff, la spec et les tests cités, les plus risqués d'abord (critères de BMAD Test Architect)" + (chat ? ". Réponse recopiée par l'agent principal" : ""), finished || signing ? "VERDICT: PASS" : "", finished || signing ? "done" : review is { Ok: false } ? "red" : run.Stage == Stage.Review ? "now" : "todo"),
            new("Signature des preuves", "Toi", "Lecture du rapport, essai à la main, puis signature ou renvoi au code", (run.Signature is { } s ? $"Signé par {s.Name}" : "") + (run.Returns.Count > 0 ? $"{(run.Signature is null ? "" : ", ")}{run.Returns.Count} renvoi(s)" : ""), finished ? "done" : signing ? "now" : "todo"),
            new("PR", "Toi", "Relecture du diff, puis fusion", run.PrUrl ?? "", run.Status == RunStatus.Published ? "done" : finished ? "now" : "todo"),
        ];
    }
}
