using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentBridge.Quality;

// A source-shape lint, not a sandbox against an author who can edit the pin itself.
static class ProductOsPin
{
    internal static List<string> Problems(string source)
    {
        var tree = SyntaxFactory.ParseCompilationUnit(source);
        var problems = new List<string>();
        var safe = new List<SyntaxNode>();
        static string Text(string text) => string.Join(" ", SyntaxFactory.ParseTokens(text).Where(t => t.Text.Length > 0).Select(t => t.Text));
        void Pin(IEnumerable<SyntaxNode> nodes, string text)
        {
            var matches = nodes.ToArray();
            if (matches.Length != 1 || Text(matches[0].ToString()) != Text(text))
                problems.Add($"PlanCommand.cs must have exactly this source shape: {text}");
            else safe.Add(matches[0]);
        }
        bool Safe(SyntaxNode node) => safe.Any(s => s.Span.Contains(node.Span));
        var all = tree.DescendantNodes().ToArray();
        if (tree.ContainsDirectives || tree.GetDiagnostics().Any()) problems.Add("PlanCommand.cs has directives or syntax diagnostics");
        var classes = all.OfType<ClassDeclarationSyntax>().ToArray();
        var spaces = all.OfType<FileScopedNamespaceDeclarationSyntax>().ToArray();
        if (tree.Members.Count != 1 || spaces.Length != 1 || spaces[0].Name.ToString() != "AgentBridge.Quality" ||
            spaces[0].Members.Count != 1 || spaces[0].Usings.Count != 0 || classes.Length != 1 ||
            classes[0].Identifier.ValueText != "PlanCommand" || classes[0].Modifiers.ToString() != "static" ||
            classes[0].BaseList is not null || classes[0].TypeParameterList is not null || classes[0].AttributeLists.Count != 0)
            problems.Add("PlanCommand.cs must contain only the static PlanCommand class in its original namespace");
        string[] imports = ["using System.Text;", "using System.Text.Encodings.Web;", "using System.Text.Json;", "using System.Text.RegularExpressions;"];
        if (!tree.Usings.Select(u => Text(u.ToString())).Order(StringComparer.Ordinal).SequenceEqual(imports.Select(Text).Order(StringComparer.Ordinal)))
            problems.Add("PlanCommand.cs changes its imports");
        safe.AddRange(tree.Usings);
        var fields = all.OfType<FieldDeclarationSyntax>().ToArray();
        var methods = all.OfType<MethodDeclarationSyntax>().ToArray();
        if (classes.Length == 1 && classes[0].Members.Count != fields.Length + methods.Length) problems.Add("PlanCommand.cs adds a non-field/method member");
        string[] fieldPins = [
            "static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };",
            """static readonly string[] Platforms = ["linux-x64", "win-x64", "win-arm64"];""",
            $"static readonly string[] Runners = [{string.Join(", ", RunnerRouting.ProductRunners.Select(r => $"\"{r}\""))}];",
            """static readonly string[] AppInputs = ["AgentBridge.slnx", "nuget.config", "global.json", "**/Directory.Build.*", "**/Directory.Packages.props"];""",
            """static readonly Regex InstallerInput = new(@"^(\.github/workflows/ci\.yml|\.github/actions/arm64-foreground/.+|build/(pack-app|host-identity|app-[^/]+)\.ps1|build/notices/.+|Directory\.Packages\.props|src/AgentBridge\.App/[^/]+\.csproj)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);"""];
        foreach (var pin in fieldPins) Pin(fields.Where(f => Text(f.ToString()) == Text(pin)), pin);
        var usage = fields.Where(f => f.Declaration.Variables.Count == 1 && f.Declaration.Variables[0].Identifier.ValueText == "Usage").ToArray();
        if (fields.Length != 6 || usage.Length != 1 || usage[0].Modifiers.ToString() != "const" ||
            usage[0].Declaration.Type.ToString() != "string" || usage[0].Declaration.Variables[0].Initializer?.Value is not LiteralExpressionSyntax)
            problems.Add("PlanCommand.cs changes its constant help or fields");
        if (usage.Length == 1) safe.Add(usage[0]);
        var helpers = SyntaxFactory.ParseCompilationUnit("static class Pins { " + Helpers + " }").DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
        foreach (var pin in helpers) Pin(methods.Where(m => m.Identifier.ValueText == pin.Identifier.ValueText), pin.ToString());
        if (methods.Length != helpers.Length + 1) problems.Add("PlanCommand.cs changes its owned methods");
        var runs = methods.Where(m => m.Identifier.ValueText == "Run").ToArray();
        if (runs.Length != 1 || runs[0].Body is null)
        {
            problems.Add("PlanCommand.cs has no single block-bodied Run method");
            return problems;
        }
        var run = runs[0];
        var body = run.Body!;
        Pin([run.ParameterList], "(IReadOnlyList<string> args, TextWriter output)");
        if (Text($"{run.AttributeLists} {run.Modifiers} {run.ReturnType} {run.Identifier}") != Text("""[QualityCommand("plan", Usage)] internal static int Run"""))
            problems.Add("PlanCommand.cs changes plan registration or Run signature");
        var expected = (BlockSyntax)SyntaxFactory.ParseStatement(Prefix);
        for (var i = 0; i < expected.Statements.Count; i++) Pin(body.Statements.Skip(i).Take(1), expected.Statements[i].ToString());
        string[] tails = [
            """Write(lines, options.GetValueOrDefault("--github-output")?.Single() ?? Environment.GetEnvironmentVariable("GITHUB_OUTPUT"), output);""",
            """Write(md, options.GetValueOrDefault("--summary")?.Single() ?? Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"), output);""", "return 0;"];
        for (var i = 0; i < tails.Length; i++) Pin(body.Statements.Skip(body.Statements.Count - tails.Length + i).Take(1), tails[i]);
        var locals = all.OfType<VariableDeclaratorSyntax>().Where(n => !Safe(n)).Select(n => n.Identifier.ValueText).Order(StringComparer.Ordinal);
        if (string.Join(",", locals) != "legs,md,prJobs,tier,whys") problems.Add("PlanCommand.cs changes its presentation locals, which could alias an output or shadow a helper");
        foreach (var loop in all.OfType<ForEachStatementSyntax>().Where(n => !Safe(n)))
            if (loop.Identifier.ValueText is not ("g" or "job" or "s") || loop.Type.ToString() != "var") problems.Add("PlanCommand.cs changes a presentation loop variable");
        string[] calls = ["Add", "AddRange", "Text", "Min", "Count", "SelectMany", "WholeReason", "GroupBy", "OrderBy", "Code", "Files", "Order", "Distinct", "GetValueOrDefault", "IsNullOrEmpty", "Select", "Where", "StartsWith", "Join", "Has", "ToArray"];
        string[] names = [
            "Add", "AddRange", "baseRef", "ci", "Code", "compare", "Count", "CurrentCultureIgnoreCase", "Distinct",
            "docsOnly", "f", "fast", "files", "Files", "g", "GetValueOrDefault", "GroupBy", "Has", "head", "Id", "IsNullOrEmpty",
            "j", "job", "jobs", "Join", "Key", "Keys", "legs", "Length", "Math", "md", "mergeBase", "Min", "Mode",
            "Order", "OrderBy", "Ordinal", "OrdinalIgnoreCase", "os", "outputs", "p", "postMerge", "prJobs",
            "projects", "r", "Reasons", "ring", "ring1", "ring1Ci", "Rule", "s", "Select", "selection", "SelectMany",
            "StartsWith", "Status", "StringComparer", "StringComparison", "Suite", "Suites", "Text", "tier",
            "tiers", "ToArray", "train", "ValidationPlan", "var", "Where", "whole", "WholeReason", "whys"];
        foreach (var node in all.Where(n => !Safe(n)))
        {
            if (node is IdentifierNameSyntax id)
            {
                var name = id.Identifier.ValueText;
                if (body.Span.Contains(id.Span) && !names.Contains(name)) problems.Add($"PlanCommand.cs has an unpinned presentation identifier or method group: {name}");
                if (name is "outputs" or "os" or "lines" or "Runners" or "Platforms" or "Json" or "output")
                {
                    var read = Text(id.Parent!.ToString());
                    if (read is not ("outputs [ job ]" or "outputs [ \"test-filter\" ]" or "outputs . GetValueOrDefault") &&
                        Text(id.Parent?.Parent?.Parent?.ToString() ?? "") != "string . Join ( \", \" , os )") problems.Add($"PlanCommand.cs has an unpinned reference: {read}");
                }
            }
            if (node is InvocationExpressionSyntax call && !calls.Contains(call.Expression is MemberAccessExpressionSyntax member ? member.Name.Identifier.ValueText : call.Expression.ToString()))
                problems.Add($"PlanCommand.cs has an unpinned call: {call.Expression}");
            if (node is BaseObjectCreationExpressionSyntax && Text(node.ToString()) != "new List < string > { \"## What runs and why\" , \"\" }") problems.Add("PlanCommand.cs has an unpinned object creation");
            if (node is AssignmentExpressionSyntax or PostfixUnaryExpressionSyntax ||
                node is PrefixUnaryExpressionSyntax unary && unary.OperatorToken.Text != "!" ||
                node is LocalFunctionStatementSyntax or VariableDesignationSyntax or DeclarationPatternSyntax or DeclarationExpressionSyntax or
                ReturnStatementSyntax or TryStatementSyntax or TypeOfExpressionSyntax or CastExpressionSyntax)
                problems.Add($"PlanCommand.cs has unpinned control or mutation syntax: {node.GetType().Name}");
        }
        return problems.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    const string Helpers = """"
        static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
        static string[] Split(IEnumerable<string> values) => values.SelectMany(v => Regex.Split(v, @"[,\s]+")).Where(v => v.Length > 0).ToArray();
        static bool Has(IEnumerable<string> values, string value) => values.Contains(value, StringComparer.OrdinalIgnoreCase);
        static bool WholeReason(string rule) => rule.StartsWith("global_triggers ", StringComparison.Ordinal) || rule.StartsWith("unclaimed path", StringComparison.Ordinal);
        static Dictionary<string, List<string>> Jobs(Selection selection) => Program.JobsOf(selection).GetValueOrDefault("ci.yml")?.ToDictionary(StringComparer.Ordinal) ?? [];
        static string Runner(string platform) => Runners[Array.IndexOf(Platforms, platform)];
        static string Cell(string text) => Regex.Replace(text.Replace("|", "\\|", StringComparison.Ordinal), "\\r?\\n", " ");
        static string Text(string text) => Cell(text).Replace("*", "\\*", StringComparison.Ordinal);
        static string Code(string text) => text.Length == 0 ? "" : "`" + Cell(text) + "`";
        static string Files(IEnumerable<string> files)
        {
            var all = files.ToArray();
            return string.Join(", ", all.Take(3).Select(Code)) + (all.Length > 3 ? $" (+{all.Length - 3} more)" : "");
        }
        internal static string[] OutputLines(Dictionary<string, string> outputs) {
            var lines = outputs.Select(p => $"{p.Key}={p.Value}").ToArray();
            if (lines.Any(l => l.IndexOfAny(['\r', '\n']) >= 0)) throw new ArgumentException("plan output holds a line break, which would write a second output line.");
            return lines;
        }
        static void Write(IEnumerable<string> lines, string? path, TextWriter output) {
            if (!string.IsNullOrEmpty(path)) File.AppendAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false));
            else foreach (var line in lines) output.WriteLine(line);
        }
        static IEnumerable<KeyValuePair<string, string[]>> Parse(IReadOnlyList<string> args) {
            string[] flags = ["--fast-ring", "--pull-request", "--main-push", "--compare-ring1", "--release-train"];
            string[] lists = ["--jobs", "--narrow", "--exclude-platform"];
            string[] valued = ["--base", "--head", "--repo", "--ring", "--github-output", "--summary"];
            for (var i = 0; i < args.Count; i++) {
                var key = args[i];
                if (flags.Contains(key)) { yield return new(key, []); continue; }
                if (!lists.Contains(key) && !valued.Contains(key)) throw new ArgumentException($"Unknown plan option {key}.");
                var values = new List<string>();
                while (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && (values.Count == 0 || lists.Contains(key))) values.Add(args[++i]);
                if (values.Count == 0 || values.Any(string.IsNullOrEmpty)) throw new ArgumentException($"plan needs a value for {key}.");
                yield return new(key, values.ToArray());
            }
        }
        """";

    const string Prefix = """
        {
            if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
            var options = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var group in Parse(args))
                if (!options.TryAdd(group.Key, group.Value)) throw new ArgumentException($"Duplicate option {group.Key}.");
            string Need(string key) => options.TryGetValue(key, out var value) ? value[0] : throw new ArgumentException($"plan needs {key}.");
            bool Flag(string key) => options.ContainsKey(key);
            var baseRef = Need("--base");
            var head = Need("--head");
            _ = Need("--jobs");
            var jobs = Split(options["--jobs"]);
            var narrow = Split(options.GetValueOrDefault("--narrow") ?? []);
            var excluded = options.GetValueOrDefault("--exclude-platform") ?? [];
            var ring = Program.ParseRing(options.GetValueOrDefault("--ring")?.SingleOrDefault() ?? "1");
            var fast = Flag("--fast-ring");
            var compare = Flag("--compare-ring1");
            if (fast && compare) throw new ArgumentException("--compare-ring1 is for a ring-2 run, not --fast-ring.");
            if (fast) ring = 0;
            if (compare && ring <= 1) throw new ArgumentException("--compare-ring1 needs a ring-2 or later run.");
            var train = Flag("--release-train");
            if (train && !Flag("--main-push")) throw new ArgumentException("--release-train is for a --main-push plan.");
            var root = options.GetValueOrDefault("--repo")?.Single() ?? ChangedFiles.RepoRoot(Directory.GetCurrentDirectory());
            var catalog = Catalog.Load(Path.Combine(root, "quality", "catalog.yml"));
            var graph = ProjectGraph.Load(root);
            var errors = catalog.Validate(graph.CsprojCount).Where(p => p.Kind != "tier").ToArray();
            if (errors.Length > 0) throw new FormatException("quality/catalog.yml breaks its schema: " + errors[0].Message);
            var (files, mergeBase) = ChangedFiles.Since(root, baseRef, head);
            var selector = new Selector(catalog, graph);
            var selection = selector.Select(files, ring, fast ? "linux-x64" : null);
            var ci = Jobs(selection);
            var docsOnly = Flag("--pull-request") && selection.DocumentationOnly;
            var whole = !docsOnly && selection.Mode is "full" or "everything";
            var product = selection.Suites.Where(s => Has(ci.GetValueOrDefault("product") ?? [], s.Suite.Id)).ToArray();
            var projects = product.Select(s => s.Suite.Project).OfType<string>().Order(StringComparer.CurrentCultureIgnoreCase).Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray();
            var productPlatforms = product.SelectMany(s => s.Suite.Platforms).ToArray();
            var os = Platforms.Where(p => (whole || Has(productPlatforms, p)) && (!fast || p == "linux-x64") && !Has(excluded, p)).Select(Runner).ToArray();
            if (os.Length == 0 && product.Length > 0) os = Platforms.Where(p => !fast || p == "linux-x64").Select(Runner).ToArray();
            var ring1 = ring > 1 && (narrow.Length > 0 || compare) ? selector.Select(files, 1) : null;
            var ring1Ci = ring1 is null ? [] : Jobs(ring1);
            var packaging = ring1 is not null && ChangedFiles.Git(root, "diff", "--name-only", "--find-renames=100%", $"{baseRef}...{head}").Split('\n', StringSplitOptions.TrimEntries).Any(f =>
                f.Equals(".github/workflows/ci.yml", StringComparison.OrdinalIgnoreCase) || f.StartsWith(".github/actions/install-trivy/", StringComparison.OrdinalIgnoreCase));
            bool Own(string job) => packaging && Has(["app-pack", "app", "app-installer"], job) || ring1!.Suites.Any(s =>
                Has(ring1Ci.GetValueOrDefault(job) ?? [], s.Suite.Id) && s.Reasons.Any(r =>
                    !r.Rule.StartsWith("unclaimed path", StringComparison.Ordinal) &&
                    (!r.Rule.StartsWith("global_triggers ", StringComparison.Ordinal) || Has(AppInputs, r.Rule["global_triggers ".Length..]))));
            var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var job in jobs) {
                var runs = Has(narrow, job) && ring1 is not null ? Own(job) : ci.ContainsKey(job);
                if (Flag("--main-push") && job.Equals("product", StringComparison.OrdinalIgnoreCase) && !whole && selection.NonProductOnly) runs = false;
                if (docsOnly && Has(["product", "app-pack", "app", "app-installer"], job)) runs = false;
                if (train && job.Equals("app-installer", StringComparison.OrdinalIgnoreCase) && !files.Any(InstallerInput.IsMatch)) runs = false;
                outputs[job] = runs ? "true" : "false";
            }
            var tiers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var postMerge = selection.PostMergeJobs.Order(StringComparer.Ordinal).ToArray();
            foreach (var job in jobs) tiers[job] = postMerge.Contains(job, StringComparer.Ordinal) ? "post-merge" : "blocking";
            foreach (var name in postMerge) tiers[name] = "post-merge";
            outputs["suites"] = Serialize(selection.Suites.Select(s => s.Suite.Id).ToArray());
            outputs["test-projects"] = Serialize(projects);
            outputs["whole-solution"] = whole ? "true" : "false";
            outputs["product-os"] = Serialize(os);
            outputs["test-filter"] = ring == 0 ? string.Join('&', RingCommand.Ring0Exclusions) : "";
            outputs["tiers"] = Serialize(tiers);
            var lines = OutputLines(outputs);
        }
        """;
}
