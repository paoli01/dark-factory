using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DarkFactory;

/// <summary>
/// Le rapport de test : matrice exigence, design, code, tests, puis les preuves et de quoi tester à la main.
/// Un seul fichier HTML, sans script ni ressource externe : il se commite, s'archive et s'imprime.
/// </summary>
public static class Report
{
    public const string FileName = "test-report.html";

    public static string PathOf(Store store, FactoryRun run) => Path.Combine(store.Dir(run), FileName);
    static string TestsOf(Store store, FactoryRun run, string file = "tests.json") => Path.Combine(store.Dir(run), file);
    static string TraceOf(Store store, FactoryRun run) => Path.Combine(store.Dir(run), "trace.json");

    /// <summary>Dossier où les outils de test écrivent leurs résultats, vidé avant chaque contrôle.</summary>
    public static string FreshResults(Store store, FactoryRun run)
    {
        var dir = Path.Combine(store.Dir(run), "results");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        File.Delete(TestsOf(store, run));
        File.Delete(SecurityOf(store, run));
        File.Delete(QualityOf(store, run));
        return Directory.CreateDirectory(dir).FullName;
    }

    public static Task SaveTests(Store store, FactoryRun run, List<TestResult> tests, string file = "tests.json") => File.WriteAllTextAsync(TestsOf(store, run, file), JsonSerializer.Serialize(tests, Json.Options));

    public static async Task<List<TestResult>> Tests(Store store, FactoryRun run, string file = "tests.json") =>
        File.Exists(TestsOf(store, run, file)) ? JsonSerializer.Deserialize<List<TestResult>>(await File.ReadAllTextAsync(TestsOf(store, run, file)), Json.Options)! : [];

    static string SecurityOf(Store store, FactoryRun run) => Path.Combine(store.Dir(run), "security.json");
    public static Task SaveSecurity(Store store, FactoryRun run, SecurityReport r) => File.WriteAllTextAsync(SecurityOf(store, run), JsonSerializer.Serialize(r, Json.Options));
    public static async Task<SecurityReport?> LoadSecurity(Store store, FactoryRun run) =>
        File.Exists(SecurityOf(store, run)) ? JsonSerializer.Deserialize<SecurityReport>(await File.ReadAllTextAsync(SecurityOf(store, run)), Json.Options) : null;

    static string QualityOf(Store store, FactoryRun run) => Path.Combine(store.Dir(run), "test-quality.json");
    public static Task SaveQuality(Store store, FactoryRun run, QualityReport r) => File.WriteAllTextAsync(QualityOf(store, run), JsonSerializer.Serialize(r, Json.Options));
    static async Task<QualityReport?> LoadQuality(Store store, FactoryRun run) =>
        File.Exists(QualityOf(store, run)) ? JsonSerializer.Deserialize<QualityReport>(await File.ReadAllTextAsync(QualityOf(store, run)), Json.Options) : null;

    /// <summary>Le contrôle de traçabilité. La version contrôlée est mise de côté : c'est elle que le rapport montre, même si l'agent change le fichier après.</summary>
    public static async Task<Check> Trace(Store store, Pipeline pipeline, FactoryRun run)
    {
        var repo = store.Worktree(run);
        var file = Path.Combine(repo, ".factory", "trace.json");
        var (trace, problem) = await DarkFactory.Trace.Load(file);
        if (trace is not null) File.Copy(file, TraceOf(store, run), true); else File.Delete(TraceOf(store, run));
        return DarkFactory.Trace.Verify(DarkFactory.Trace.Scenarios(pipeline.SpecFolder(run)), trace, problem, await Tests(store, run), repo);
    }

    /// <summary>Les commandes pour essayer le logiciel, telles que l'agent les donne.</summary>
    public static async Task<List<string>> TryIt(Store store, FactoryRun run)
    {
        var (t, _) = await DarkFactory.Trace.Load(TraceOf(store, run));
        return [.. t?.Setup ?? [], .. string.IsNullOrWhiteSpace(t?.Start) ? (t?.Scenarios?.Select(s => s.Manual).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)) is { } m ? new[] { m } : []) : [t.Start]];
    }

    static string When(DateTimeOffset t) => t.ToString("dd/MM/yyyy à HH:mm", CultureInfo.InvariantCulture);
    static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    static string Md(string? s) => Regex.Replace(Regex.Replace(E(s), @"\*\*([^*]+)\*\*", "<b>$1</b>"), "`([^`]+)`", "<code>$1</code>");
    static string Sec(double s) => s < 1 ? $"{Math.Max(1, Math.Round(s * 1000))} ms" : s.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " s";
    static readonly Dictionary<string, string> Words = new(StringComparer.OrdinalIgnoreCase) { ["GIVEN"] = "Étant donné", ["WHEN"] = "Quand", ["THEN"] = "Alors", ["AND"] = "Et", ["BUT"] = "Mais" };

    static (string? Word, string Text) Step(string s) =>
        Regex.Match(s, @"^(?:\*\*)?(GIVEN|WHEN|THEN|AND|BUT)(?:\*\*)?:?\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline) is { Success: true } m ? (m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value) : (null, s);

    static string Steps(IEnumerable<string> steps) => string.Concat(steps.Select(Step).Select(s => $"<div>{(s.Word is null ? "" : $"<b class=w>{Words[s.Word]}</b> ")}{Md(s.Text)}</div>"));

    /// <summary>Ce qui suit THEN : le résultat attendu.</summary>
    static IEnumerable<string> Expected(SpecScenario s) => s.Steps.SkipWhile(x => Step(x).Word != "THEN");

    static readonly Dictionary<string, string> Kinds = new() { ["MODIFIED"] = "Modifiée", ["REMOVED"] = "Retirée", ["RENAMED"] = "Renommée" };

    static string Badge(string outcome) => outcome switch
    {
        "passed" => "<span class='b ok'>✔ vert</span>", "failed" => "<span class='b ko'>✘ rouge</span>", "skipped" => "<span class='b na'>sauté</span>",
        "unverified" => "<span class='b na'>non vérifié</span>", _ => "<span class='b na'>non exécuté</span>",
    };

    public static async Task Write(Store store, Pipeline pipeline, FactoryRun run, string? copyTo = null)
    {
        var tests = await Tests(store, run);
        var spec = DarkFactory.Trace.Scenarios(pipeline.SpecFolder(run));
        var (trace, _) = await DarkFactory.Trace.Load(TraceOf(store, run));
        var last = run.Iterations.LastOrDefault();
        var testsRan = last?.Checks.Any(c => c.Name.StartsWith("traceability")) == true;
        var repo = store.Worktree(run);

        var reqs = spec.GroupBy(s => s.Requirement).ToList();
        var rows = reqs.SelectMany((g, r) => g.Select((s, n) =>
        {
            var item = DarkFactory.Trace.For(trace, s);
            var cited = (item?.Tests ?? []).Select(t => (Name: t, Runs: DarkFactory.Trace.Matching(t, tests))).ToList();
            var runs = cited.SelectMany(c => c.Runs).ToList();
            var status = runs.Any(t => t.Outcome == "failed") ? "failed" : cited.Count == 0 ? "missing"
                : tests.Count == 0 ? (testsRan ? "unverified" : "missing") : cited.Any(c => c.Runs.Count == 0) ? "missing" : runs.Any(t => t.Outcome == "skipped") ? "skipped" : "passed";
            return (Id: $"R{r + 1}.{n + 1}", Spec: s, Item: item, Cited: cited, Status: status);
        })).ToList();

        var origins = Provenance.Read(pipeline.SpecFolder(run));
        string From(SpecScenario s) => Provenance.Of(origins, s) switch
        {
            { Source: "ticket" } o => $"<b>Ticket</b><br>« {E(o.Quote)} »", { Source: "user" } => "<b>Toi</b><br>corrigé sur la page", { Source: "chat" } o => $"<b>Toi, dans le chat</b><br>« {E(o.Quote)} », rapporté par l'agent",
            { } o => $"<b>Ajouté par l'agent</b><br>{E(o.Why)}{(run.AcceptedAdditions.Contains(Provenance.Key(s)) ? "<br>Accepté sur la page" : run.SpecCommit != "" ? "<br>Accepté avec la spec" : "")}", _ => "",
        };

        var plan = TestPlan.Read(pipeline.SpecFolder(run));
        string Risk(SpecScenario s) => TestPlan.Of(plan, s) is { } p ? $"<b class='{(p.Score >= 6 ? "hot" : "")}'>{p.Score}/9</b> {E(p.Priority)}<br>{LevelOf(p)}" : "";

        var business = rows.SelectMany(r => r.Cited.SelectMany(c => c.Runs)).Distinct().ToList();
        var technical = tests.Except(business).ToList();
        var proved = rows.Count(r => r.Status == "passed");
        var done = run.Signature is not null;
        var allGood = proved == rows.Count && rows.Count > 0 && last?.Green == true;
        var approval = run.SpecCommit == "" ? "" : (await Shell.Git(repo, "log", "-1", "--format=%an, le %ad", "--date=format:%d/%m/%Y à %H:%M", run.SpecCommit)).Output.Trim();

        var h = new StringBuilder();
        h.Append($"<!doctype html><html lang=fr><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>Rapport de test : {E(run.Title)}</title><style>{Css}</style></head><body>");
        h.Append($"<h1>Rapport de test</h1><p class=sub>{E(run.Title)}</p>");
        h.Append($"<div class='verdict {(allGood ? "ok" : "ko")}'><b>{(allGood ? "Toutes les exigences sont prouvées" : rows.Count > 0 && rows.All(r => r.Status is "passed" or "unverified") && last?.Green == true ? "Contrôles verts, mais les liens vers les tests ne sont pas vérifiés" : "Il reste des exigences non prouvées ou des contrôles rouges")}</b>"
            + $"<span>{proved} scénario{(proved > 1 ? "s" : "")} prouvé{(proved > 1 ? "s" : "")} sur {rows.Count}{(done ? "" : run.Stage == Stage.Sign ? ". Preuves à signer" : ". Rapport provisoire : le ticket n'est pas terminé")}</span></div>");
        h.Append("<table class=facts>");
        void Fact(string k, string v) { if (v != "") h.Append($"<tr><th>{k}</th><td>{v}</td></tr>"); }
        Fact("Ticket", E(run.Id));
        Fact("Branche", $"<code>{E(run.Branch)}</code>, destinée à <code>{E(run.Target)}</code>, qui n'a pas été modifiée");
        Fact("Spec validée par", approval == "" ? "" : $"{E(approval)}, commit <code>{E(run.SpecCommit[..Math.Min(10, run.SpecCommit.Length)])}</code>");
        Fact("Code contrôlé", run.GreenTree is { Length: > 10 } g ? $"arbre git <code>{E(g[..10])}</code>" : "");
        Fact("Tests métier", Count(business));
        Fact("Tests techniques", Count(technical));
        Fact("Preuves signées par", run.Signature is { } by ? $"{E(by.Name)}, le {When(by.At)}" : "pas encore signées");
        Fact("Rapport généré le", DateTimeOffset.Now.ToString("dd/MM/yyyy à HH:mm", CultureInfo.InvariantCulture));
        h.Append("</table>");

        h.Append("<h2>1. Matrice de traçabilité</h2><div class=scroll><table class=grid><thead><tr><th>Réf.</th><th>Exigence</th><th>Scénario</th><th>Origine</th><th>Risque</th><th>Design</th><th>Code</th><th>Tests</th><th>Statut</th></tr></thead><tbody>");
        foreach (var r in rows)
            h.Append($"<tr><td><a href='#{r.Id}'>{r.Id}</a></td><td>{Md(r.Spec.Requirement)}</td><td>{Md(r.Spec.Name)}</td><td>{From(r.Spec)}</td><td>{Risk(r.Spec)}</td><td>{Md(r.Item?.Design)}</td><td>{string.Join("<br>", (r.Item?.Code ?? []).Select(c => $"<code>{E(c)}</code>"))}</td>"
                + $"<td>{string.Join("<br>", r.Cited.Select(c => $"<code>{E(Short(c.Name))}</code>{(c.Runs.Count > 1 ? $" ({c.Runs.Count} cas)" : "")}"))}</td><td>{Badge(r.Status)}</td></tr>");
        h.Append("</tbody></table></div>");

        h.Append("<h2>2. Plan de test par le risque</h2>");
        if (plan.Count == 0) h.Append("<p>Pas de plan : cette spec a été écrite avant cette étape.</p>");
        else
        {
            h.Append("<p>Méthode BMAD Test Architect. Risque = probabilité (1 à 3) x impact (1 à 3). À partir de 6, le risque est élevé et doit être réduit par les tests. Les notes sont proposées par l'agent et validées avec la spec.</p>");
            h.Append("<table class='facts cover'><tr><th>Priorité</th><th>Scénarios prouvés</th></tr>" + string.Concat(rows.GroupBy(r => TestPlan.Of(plan, r.Spec)?.Priority ?? "Sans priorité").OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"<tr><td>{E(g.Key)}</td><td>{g.Count(r => r.Status == "passed")} sur {g.Count()}</td></tr>")) + "</table>");
            h.Append("<div class=scroll><table class=grid><thead><tr><th>Réf.</th><th>Scénario</th><th>Prob.</th><th>Impact</th><th>Risque</th><th>Niveau</th><th>Ce qui se passe si ça casse</th><th>Ce que les tests doivent couvrir</th><th>Statut</th></tr></thead><tbody>");
            foreach (var r in rows.OrderByDescending(r => TestPlan.Of(plan, r.Spec)?.Score ?? 0))
                if (TestPlan.Of(plan, r.Spec) is { } p)
                    h.Append($"<tr><td><a href='#{r.Id}'>{r.Id}</a></td><td>{Md(r.Spec.Name)}</td><td>{p.Probability}</td><td>{p.Impact}</td><td><b class='{(p.Score >= 6 ? "hot" : "")}'>{p.Score}/9</b> {E(p.Priority)}</td><td>{LevelOf(p)}</td><td>{Md(p.Why)}</td><td>{Md(p.Mitigation)}</td><td>{Badge(r.Status)}</td></tr>");
            h.Append("</tbody></table></div>");
        }

        h.Append("<h2>3. Preuves par exigence (tests métier)</h2>");
        foreach (var r in rows)
        {
            h.Append($"<section id='{r.Id}'><h3>{r.Id} {Md(r.Spec.Requirement)} : {Md(r.Spec.Name)} {Badge(r.Status)}</h3><p class=rule>{Md(r.Spec.Rule)}</p><div class=steps>{Steps(r.Spec.Steps)}</div>");
            if (r.Cited.Count == 0) h.Append("<p>Aucun test ne prouve ce scénario.</p>");
            else h.Append(Table(r.Cited.SelectMany(c => c.Runs.Count > 0 ? c.Runs : [new TestResult(c.Name, tests.Count == 0 && testsRan ? "unverified" : "missing", 0, "")])));
            h.Append("</section>");
        }

        h.Append("<h2>4. Tests techniques</h2><p>Ils vérifient le code sans prouver directement une exigence.</p>");
        h.Append(technical.Count == 0 ? "<p>Aucun.</p>" : Table(technical));

        h.Append("<h2>5. Qualité des tests</h2>");
        if (await LoadQuality(store, run) is not { } quality) h.Append("<p>Pas encore contrôlée.</p>");
        else if (quality.Files.Count == 0) h.Append("<p>Aucun fichier de test trouvé, ni nouveau ni cité comme preuve.</p>");
        else
        {
            h.Append($"<p>Un test vert ne prouve quelque chose que s'il peut échouer. Critères de BMAD Test Architect, contrôlés par l'usine dans {quality.Files.Count} fichier(s) : {string.Join(", ", quality.Files.Select(f => $"<code>{E(f)}</code>"))}.</p>");
            void Weak(string title, List<Finding> f) { if (f.Count > 0) h.Append($"<h3>{title} ({f.Count})</h3><table class=grid><thead><tr><th>Critère</th><th>Où</th><th>Problème</th></tr></thead><tbody>" + string.Concat(f.Take(200).Select(x => $"<tr><td>{E(x.Rule)}</td><td><code>{E(x.File)}:{x.Line}</code></td><td>{E(x.Message)}</td></tr>")) + "</tbody></table>"); }
            Weak("Dans les tests nouveaux ou cités comme preuve : bloquant", [.. quality.Findings.Where(f => f.InTicket)]);
            Weak("À vérifier, non bloquant", [.. quality.Findings.Where(f => !f.InTicket)]);
            if (quality.Findings.Count == 0) h.Append("<p>Aucun test désactivé, isolé, sans assertion, impossible à faire échouer, qui avale une exception ou qui attend sur un minuteur.</p>");
        }

        var impact = await Impact.Of(store, pipeline, run);
        h.Append("<h2>6. Impact sur l'existant</h2>");
        if (run.Kind == TicketKind.NewSoftware) h.Append("<p>Logiciel neuf : rien n'existait avant.</p>");
        else
        {
            if (impact.Requirements.Count == 0) h.Append("<p>Aucune exigence existante n'est modifiée ni retirée.</p>");
            else h.Append("<table class=grid><thead><tr><th>Changement</th><th>Exigence existante</th><th>Prouvée par le ticket</th><th>Tests métier touchés</th></tr></thead><tbody>" + string.Concat(impact.Requirements.Select(x =>
                $"<tr><td>{Kinds[x.Kind]}</td><td>{Md(x.Requirement)}</td><td>{E(x.Ticket ?? "aucune preuve enregistrée")}</td><td>{string.Join("<br>", x.Items.SelectMany(i => i.Tests).Distinct().Select(t => $"<code>{E(t)}</code>"))}</td></tr>")) + "</tbody></table>");
            void Names(string title, List<string> names) { if (names.Count > 0) h.Append($"<h3>{title}</h3><ul>{string.Concat(names.Select(n => $"<li><code>{E(n)}</code></li>"))}</ul>"); }
            Names("Tests existants modifiés ou supprimés (fichiers)", impact.EditedTests);
            Names("Tests qui passaient avant et ont disparu", impact.Gone);
            Names("Tests qui passaient avant et ne passent plus", impact.Broken);
            h.Append(impact.Compared ? $"<p>{impact.Added.Count} test(s) ajouté(s). {(impact.Gone.Count + impact.Broken.Count == 0 ? "Tous les tests d'avant passent encore." : "")}</p>" : "<p>Comparaison des tests avant et après impossible : l'outil de test ne les nomme pas, ou n'a pas tourné.</p>");
        }

        h.Append("<h2>7. Sécurité</h2>");
        if (await LoadSecurity(store, run) is not { } sec) h.Append("<p>Pas encore exécuté.</p>");
        else
        {
            h.Append("<table class=grid><thead><tr><th>Contrôle</th><th>État</th></tr></thead><tbody>" + string.Concat(sec.Tools.Select(t => $"<tr><td>{E(t.Name)}</td><td>{E(t.State)}</td></tr>")) + "</tbody></table>");
            void Found(string title, List<Finding> f) { if (f.Count > 0) h.Append($"<h3>{title} ({f.Count})</h3><table class=grid><thead><tr><th>Règle</th><th>Où</th><th>Problème</th></tr></thead><tbody>" + string.Concat(f.Take(200).Select(x => $"<tr><td>{E(x.Tool)}<br><code>{E(x.Rule)}</code></td><td><code>{E(x.File)}{(x.Line > 0 ? ":" + x.Line : "")}</code></td><td>{E(x.Message)}</td></tr>")) + "</tbody></table>"); }
            Found("Dans les fichiers du ticket : bloquant", [.. sec.Findings.Where(f => f.InTicket)]);
            Found("Dette d'avant le ticket : signalée, non bloquante", [.. sec.Findings.Where(f => !f.InTicket)]);
            if (sec.Findings.Count == 0) h.Append("<p>Aucun problème trouvé par les contrôles exécutés.</p>");
        }

        h.Append("<h2>8. Comment ça a été fait</h2><table class=grid><thead><tr><th>Étape</th><th>Par qui</th><th>Méthode</th><th>Preuve</th><th>État</th></tr></thead><tbody>");
        foreach (var s in await Method.Steps(store, run))
            h.Append($"<tr><td>{E(s.Name)}</td><td>{E(s.Who)}</td><td>{E(s.How)}</td><td>{E(s.Proof)}</td><td>{(s.State switch { "done" => "✔ fait", "now" => "en cours", "red" => "✘ rouge", "off" => "non utilisé", _ => "à faire" })}</td></tr>");
        h.Append("</tbody></table>");
        if (run.SpecReview is { Length: > 0 } goldfish) h.Append($"<h3>Relecture de la spec sans contexte (EGM)</h3><pre>{E(goldfish)}</pre>");

        h.Append("<h2>9. Passages de contrôle</h2><table class=grid><thead><tr><th>Passage</th><th>Heure</th><th>Contrôles</th></tr></thead><tbody>");
        foreach (var i in run.Iterations)
            h.Append($"<tr><td>{i.Number}</td><td>{i.StartedAt.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture)}</td><td>{string.Join("<br>", i.Checks.Select(c => $"{(c.Ok ? "✔" : "✘")} {E(c.Name)}{(c.Seconds > 0 ? $" <small>{Sec(c.Seconds)}</small>" : "")}"))}</td></tr>");
        h.Append("</tbody></table>");
        if (last is not null && !last.Green && Pipeline.Red(last) is { } red) h.Append($"<h3>Dernier échec</h3><pre>{E(red)}</pre>");
        if (run.Stage is Stage.Sign or Stage.Publish && run.ReviewSummary is { Length: > 0 } review) h.Append($"<h3>Revue indépendante</h3><pre>{E(review)}</pre>");

        h.Append("<h2>10. Tester à la main</h2><ol>");
        h.Append($"<li>Récupère le code : <pre>git switch {E(run.Branch)}</pre></li>");
        if (trace?.Setup is { Count: > 0 } setup) h.Append($"<li>Prépare le logiciel : <pre>{E(string.Join('\n', setup))}</pre></li>");
        if (!string.IsNullOrWhiteSpace(trace?.Start)) h.Append($"<li>Lance-le : <pre>{E(trace.Start)}</pre></li>");
        h.Append("<li>Déroule chaque cas ci-dessous et note ce que tu obtiens. Le résultat attendu vient de la spec validée.</li><li>Un écart ? Avant la signature, renvoie la copie avec la référence du cas. Après, ouvre un nouveau ticket.</li></ol>");
        h.Append("<div class=scroll><table class='grid hand'><thead><tr><th>Réf.</th><th>À faire</th><th>Attendu</th><th>Obtenu</th><th>OK / KO</th></tr></thead><tbody>");
        foreach (var r in rows)
            h.Append($"<tr><td>{r.Id}</td><td>{(string.IsNullOrWhiteSpace(r.Item?.Manual) ? Steps(r.Spec.Steps.TakeWhile(x => Step(x).Word != "THEN")) : $"<code class=cmd>{E(r.Item.Manual)}</code>")}</td><td>{Steps(Expected(r.Spec))}</td><td></td><td></td></tr>");
        h.Append("</tbody></table></div><p class=sign>Testeur : ____________________ &nbsp; Date : ______________</p>");

        h.Append("<h2>11. Signature des preuves</h2>");
        if (run.Returns.Count > 0) h.Append("<p>Copies renvoyées avant la signature :</p><ul>" + string.Concat(run.Returns.Select(x => $"<li>{When(x.At)} : {E(x.Reason)}</li>")) + "</ul>");
        h.Append(run.Signature is { } sig
            ? $"<div class='verdict ok'><b>Preuves acceptées par {E(sig.Name)}</b><span>Le {When(sig.At)}, depuis {E(sig.Via)}. Spec <code>{E(run.SpecCommit[..10])}</code>, code <code>{E(run.GreenTree?[..10])}</code>.</span></div>"
            : "<p>Pas encore signé.</p>");
        h.Append("<h2>Ce que ce rapport prouve</h2><ul><li>Les résultats des tests sont relevés par l'usine dans la sortie de l'outil de test, pas recopiés par l'agent.</li>"
            + "<li>Le lien entre un scénario et ses tests est déclaré par l'agent. L'usine vérifie que chaque test cité existe et passe. Qu'il prouve bien le scénario relève de la revue, puis de toi.</li>"
            + "<li>L'origine de chaque scénario est déclarée par l'agent. Une phrase attribuée au ticket y a été retrouvée par l'usine ; qu'elle justifie bien le scénario relève de la revue et de toi. Ce qui est dit venir du chat n'est pas vérifié.</li>"
            + "<li>Le contrôle de qualité lit le texte des tests : il repère un test vide ou désactivé, pas un test mal pensé. Ce jugement relève de la revue, puis de toi.</li>"
            + "<li>Les textes « Design » et les commandes de test manuel viennent de l'agent et ne sont pas vérifiés.</li>"
            + "<li>La signature est une déclaration enregistrée par l'usine puis figée dans le commit. Ce n'est pas une signature électronique certifiée.</li>"
            + "<li>Seules les exigences de ce ticket sont couvertes.</li></ul></body></html>");

        var html = h.ToString();
        await File.WriteAllTextAsync(PathOf(store, run), html);
        if (copyTo is not null)
        {
            Directory.CreateDirectory(copyTo);
            await File.WriteAllTextAsync(Path.Combine(copyTo, FileName), html);
            foreach (var name in new[] { Provenance.FileName, TestPlan.FileName })
                if (pipeline.SpecFolder(run) is { } from && File.Exists(Path.Combine(from, name))) File.Copy(Path.Combine(from, name), Path.Combine(copyTo, name), true);
            var evidence = new Evidence(run.Id, run.Title, DateTimeOffset.Now, run.Signature?.Name, [.. rows.Select(r => new EvidenceItem(r.Spec.Requirement, r.Spec.Name, [.. r.Cited.SelectMany(c => c.Runs.Count > 0 ? c.Runs.Select(t => t.Name) : [c.Name]).Distinct()], Provenance.Of(origins, r.Spec)?.Source, Provenance.Of(origins, r.Spec)?.Quote))]);
            await File.WriteAllTextAsync(Path.Combine(copyTo, Impact.EvidenceFile), JsonSerializer.Serialize(evidence, Json.Options));
        }

        string Count(List<TestResult> t) => tests.Count == 0 ? "" : $"{t.Count(x => x.Outcome == "passed")} verts sur {t.Count}";
    }

    static string LevelOf(PlanItem p) => p.Level switch { "unit" => "unitaire", "integration" => "intégration", "e2e" => "bout en bout", _ => E(p.Level) };

    static string Short(string name) => name.Split('(')[0] is var n && n.Split('.') is { Length: > 2 } p ? string.Join('.', p[^2..]) : name;

    static string Table(IEnumerable<TestResult> tests) => "<table class=grid><thead><tr><th>Test</th><th>Durée</th><th>Résultat</th></tr></thead><tbody>" + string.Concat(tests.Select(t =>
        $"<tr><td><code>{E(t.Name)}</code>{(t.Message == "" ? "" : $"<pre>{E(t.Message)}</pre>")}</td><td>{(t.Seconds > 0 ? Sec(t.Seconds) : "")}</td><td>{Badge(t.Outcome)}</td></tr>")) + "</tbody></table>";

    const string Css = """
        *{box-sizing:border-box}body{font:14.5px/1.5 "Segoe UI",system-ui,sans-serif;color:#1d1f21;background:#fff;max-width:1180px;margin:0 auto;padding:28px 24px 60px}
        h1{font-size:26px;margin:0}h2{font-size:19px;margin:36px 0 10px}h3{font-size:15.5px;margin:0 0 6px}.sub{font-size:17px;color:#555;margin:2px 0 18px}
        .verdict{border-left:5px solid;padding:12px 16px;margin-bottom:18px}.verdict b{display:block;font-size:17px}.verdict.ok{border-color:#1f7a3d;background:#eaf5ed}.verdict.ko{border-color:#b3261e;background:#fbecea}
        table{border-collapse:collapse;width:100%}.facts{width:auto}.facts th{text-align:left;font-weight:600;padding:3px 22px 3px 0;vertical-align:top;white-space:nowrap}.facts td{padding:3px 0}
        .grid th,.grid td{border:1px solid #cfd3d6;padding:7px 9px;text-align:left;vertical-align:top}.grid th{background:#f1f3f4;font-weight:600}.scroll{overflow-x:auto}
        code,pre{font-family:"Cascadia Code",Consolas,monospace;font-size:12.5px;overflow-wrap:anywhere}pre{background:#f5f6f7;padding:9px 11px;white-space:pre-wrap;margin:6px 0}
        section{border-top:1px solid #cfd3d6;padding:14px 0}.rule{color:#555;margin:0 0 6px}.steps{margin-bottom:10px}.w{color:#8a5a00}
        .hot{color:#b3261e}.cover{margin-bottom:12px}.b{white-space:nowrap;font-weight:600;font-size:13px}.ok.b{color:#1f7a3d}.ko.b{color:#b3261e}.na.b{color:#6b7075}.hand td:nth-child(4){min-width:130px}.hand td:nth-child(5){min-width:70px}.sign{margin-top:22px}
        @media print{@page{size:A4 landscape;margin:12mm}body{padding:0;max-width:none;font-size:11.5px}section,tr{break-inside:avoid}h2{break-after:avoid}*{-webkit-print-color-adjust:exact;print-color-adjust:exact}}
        """;
}
