#Requires -Version 7.4
<#
.SYNOPSIS
  The product-os pin (#4104, #4306): parses PlanCommand.cs with PowerShell's bundled Roslyn, or legacy plan.ps1
  with the PowerShell parser, and writes one line of JSON,
  { "problems": [...], "runners": [...] }; RunnerRouting.ProductOsProblems holds runners to ProductRunners.
  An allow-list: $runners is one [ordered] map of quoted constants; $productOs is written only as
  @($runners.Keys | Where-Object { <inert filter> } | ForEach-Object { $runners[$_] }); $outputs keys are constants,
  or $job inside 'foreach ($job in $Jobs)' before the one product-os statement; $lines and the output file appear only
  in the pinned output statements. Writing a variable or file by name (*-Variable, Invoke-Expression, [ref],
  -OutVariable, splatting into a script command, dot-sourcing, redirection, a computed command or key) is refused,
  and so is every use of these variables the pin doesn't know. So is a function plan.ps1 doesn't own (its nine, each once,
  ConvertTo-JsonArray as written), a filter, an alias, a module or a type. Only plan.ps1's own commands, types and output-file reads are allowed (R4zzB858).
  Its limit (Quality, #4306): a lint against accidents and plain-text edits, not deliberate obfuscation by an author who can edit the pin.
#>
using namespace System.Management.Automation.Language
param([Parameter(Mandatory)] [string] $Plan)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([IO.Path]::GetExtension($Plan) -ceq '.cs') {
    Add-Type -AssemblyName Microsoft.CodeAnalysis.CSharp
    $tree = [Microsoft.CodeAnalysis.CSharp.SyntaxFactory]::ParseCompilationUnit([IO.File]::ReadAllText((Resolve-Path -LiteralPath $Plan).Path))
    $problems = [Collections.Generic.List[string]]::new()
    $safe = [Collections.Generic.List[object]]::new()
    function Cs-Text([string]$Text) { ([Microsoft.CodeAnalysis.CSharp.SyntaxFactory]::ParseTokens($Text) | Where-Object { $_.Text.Length } | ForEach-Object Text) -join ' ' }
    function Cs-Pin($Nodes, [string]$Text) {
        $nodes = @($Nodes)
        if ($nodes.Count -ne 1 -or (Cs-Text $nodes[0].ToString()) -cne (Cs-Text $Text)) { $problems.Add("PlanCommand.cs must have exactly this source shape: $Text"); return }
        $safe.Add($nodes[0])
    }
    function Cs-Safe($Node) {
        foreach ($s in $safe) { if ($Node.Span.Start -ge $s.Span.Start -and $Node.Span.End -le $s.Span.End) { return $true } }
        $false
    }
    $all = @($tree.DescendantNodes())
    if ($tree.ContainsDirectives -or @($tree.GetDiagnostics()).Count) { $problems.Add('PlanCommand.cs has directives or syntax diagnostics') }
    $classes = @($all | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax] })
    $spaces = @($all | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.FileScopedNamespaceDeclarationSyntax] })
    if ($tree.Members.Count -ne 1 -or $spaces.Count -ne 1 -or
        $spaces[0].Name.ToString() -cne 'AgentBridge.Quality' -or $spaces[0].Members.Count -ne 1 -or
        $spaces[0].Usings.Count -or $classes.Count -ne 1 -or
        $classes[0].Identifier.ValueText -cne 'PlanCommand' -or $classes[0].Modifiers.ToString() -cne 'static' -or
        $classes[0].BaseList -or $classes[0].TypeParameterList -or $classes[0].AttributeLists.Count) {
        $problems.Add('PlanCommand.cs must contain only the static PlanCommand class in its original namespace')
    }
    $using = @($tree.Usings | ForEach-Object { Cs-Text $_.ToString() } | Sort-Object)
    if (($using -join '|') -cne ((@('using System.Text;', 'using System.Text.Encodings.Web;', 'using System.Text.Json;', 'using System.Text.RegularExpressions;') | ForEach-Object { Cs-Text $_ } | Sort-Object) -join '|')) { $problems.Add('PlanCommand.cs changes its imports') }
    foreach ($u in $tree.Usings) { $safe.Add($u) }
    $fields = @($all | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax] })
    $methods = @($all | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] })
    if ($classes.Count -eq 1 -and $classes[0].Members.Count -ne $fields.Count + $methods.Count) { $problems.Add('PlanCommand.cs adds a non-field/method member') }
    $fieldPins = @(
        'static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };',
        'static readonly string[] Platforms = ["linux-x64", "win-x64", "win-arm64"];',
        'static readonly string[] Runners = ["ubuntu-latest", "windows-latest", "windows-11-arm"];',
        'static readonly string[] AppInputs = ["AgentBridge.slnx", "nuget.config", "global.json", "**/Directory.Build.*", "**/Directory.Packages.props"];')
    foreach ($pin in $fieldPins) { Cs-Pin @($fields | Where-Object { (Cs-Text $_.ToString()) -ceq (Cs-Text $pin) }) $pin }
    $usage = @($fields | Where-Object { $_.Declaration.Variables.Count -eq 1 -and $_.Declaration.Variables[0].Identifier.ValueText -ceq 'Usage' })
    if ($fields.Count -ne 5 -or $usage.Count -ne 1 -or $usage[0].Modifiers.ToString() -cne 'const' -or $usage[0].Declaration.Type.ToString() -cne 'string' -or $usage[0].Declaration.Variables[0].Initializer.Value -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax]) { $problems.Add('PlanCommand.cs changes its constant help or fields') }
    if ($usage.Count -eq 1) { $safe.Add($usage[0]) }
    $pins = @'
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
    string[] flags = ["--fast-ring", "--pull-request", "--main-push", "--compare-ring1"];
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
'@
    $pinTree = [Microsoft.CodeAnalysis.CSharp.SyntaxFactory]::ParseCompilationUnit("static class Pins { $pins }")
    $pinMethods = @($pinTree.DescendantNodes() | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] })
    foreach ($p in $pinMethods) { Cs-Pin @($methods | Where-Object { $_.Identifier.ValueText -ceq $p.Identifier.ValueText }) $p.ToString() }
    if ($methods.Count -ne $pinMethods.Count + 1) { $problems.Add('PlanCommand.cs changes its owned methods') }
    $runs = @($methods | Where-Object { $_.Identifier.ValueText -ceq 'Run' })
    if ($runs.Count -ne 1 -or -not $runs[0].Body) { throw 'PlanCommand.cs has no single block-bodied Run method' }
    $run = $runs[0]
    Cs-Pin @($run.ParameterList) '(IReadOnlyList<string> args, TextWriter output)'
    if ((Cs-Text "$($run.AttributeLists) $($run.Modifiers) $($run.ReturnType) $($run.Identifier)") -cne (Cs-Text '[QualityCommand("plan", Usage)] internal static int Run')) { $problems.Add('PlanCommand.cs changes plan registration or Run signature') }
    $prefix = @'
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
    var packaging = ring1 is not null && ChangedFiles.Git(root, "diff", "--name-only", $"{baseRef}...{head}").Split('\n', StringSplitOptions.TrimEntries).Any(f =>
        f.Equals(".github/workflows/ci.yml", StringComparison.OrdinalIgnoreCase) || f.StartsWith(".github/actions/install-trivy/", StringComparison.OrdinalIgnoreCase));
    bool Own(string job) => packaging && Has(["app", "app-installer"], job) || ring1!.Suites.Any(s =>
        Has(ring1Ci.GetValueOrDefault(job) ?? [], s.Suite.Id) && s.Reasons.Any(r =>
            !r.Rule.StartsWith("unclaimed path", StringComparison.Ordinal) &&
            (!r.Rule.StartsWith("global_triggers ", StringComparison.Ordinal) || Has(AppInputs, r.Rule["global_triggers ".Length..]))));
    var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var job in jobs) {
        var runs = Has(narrow, job) && ring1 is not null ? Own(job) : ci.ContainsKey(job);
        if (Flag("--main-push") && job.Equals("product", StringComparison.OrdinalIgnoreCase) && !whole && selection.NonProductOnly) runs = false;
        if (docsOnly && Has(["product", "app", "app-installer"], job)) runs = false;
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
'@
    $expected = [Microsoft.CodeAnalysis.CSharp.SyntaxFactory]::ParseStatement($prefix)
    for ($i = 0; $i -lt $expected.Statements.Count; $i++) {
        Cs-Pin @($run.Body.Statements | Select-Object -Skip $i -First 1) $expected.Statements[$i].ToString()
    }
    $tails = @('Write(lines, options.GetValueOrDefault("--github-output")?.Single() ?? Environment.GetEnvironmentVariable("GITHUB_OUTPUT"), output);', 'Write(md, options.GetValueOrDefault("--summary")?.Single() ?? Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"), output);', 'return 0;')
    for ($i = 0; $i -lt $tails.Count; $i++) {
        Cs-Pin @($run.Body.Statements | Select-Object -Skip ($run.Body.Statements.Count - $tails.Count + $i) -First 1) $tails[$i]
    }
    $locals = @($all | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax] -and -not (Cs-Safe $_) })
    if (($locals.Identifier.ValueText | Sort-Object) -join ',' -cne 'legs,md,prJobs,tier,whys') { $problems.Add('PlanCommand.cs changes its presentation locals, which could alias an output or shadow a helper') }
    foreach ($n in $all | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.ForEachStatementSyntax] -and -not (Cs-Safe $_) }) {
        if ($n.Identifier.ValueText -cnotin @('g', 'job', 's') -or $n.Type.ToString() -cne 'var') { $problems.Add('PlanCommand.cs changes a presentation loop variable') }
    }
    $calls = 'Add', 'AddRange', 'Text', 'Min', 'Count', 'SelectMany', 'WholeReason', 'GroupBy', 'OrderBy', 'Code', 'Files', 'Order', 'Distinct', 'GetValueOrDefault', 'IsNullOrEmpty', 'Select', 'Where', 'StartsWith', 'Join', 'Has', 'ToArray'
    $names = @(
        'Add', 'AddRange', 'baseRef', 'ci', 'Code', 'compare', 'Count', 'CurrentCultureIgnoreCase', 'Distinct',
        'docsOnly', 'f', 'fast', 'files', 'Files', 'g', 'GetValueOrDefault', 'GroupBy', 'Has', 'head', 'Id', 'IsNullOrEmpty',
        'j', 'job', 'jobs', 'Join', 'Key', 'Keys', 'legs', 'Length', 'Math', 'md', 'mergeBase', 'Min', 'Mode',
        'Order', 'OrderBy', 'Ordinal', 'OrdinalIgnoreCase', 'os', 'outputs', 'p', 'postMerge', 'prJobs',
        'projects', 'r', 'Reasons', 'ring', 'ring1', 'ring1Ci', 'Rule', 's', 'Select', 'selection', 'SelectMany',
        'StartsWith', 'Status', 'StringComparer', 'StringComparison', 'Suite', 'Suites', 'Text', 'tier',
        'tiers', 'ToArray', 'ValidationPlan', 'var', 'Where', 'whole', 'WholeReason', 'whys')
    foreach ($n in $all) {
        if (Cs-Safe $n) { continue }
        if ($n -is [Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax] -and $n.Span.Start -ge $run.Body.Span.Start -and $n.Span.End -le $run.Body.Span.End -and $n.Identifier.ValueText -cnotin $names) { $problems.Add("PlanCommand.cs has an unpinned presentation identifier or method group: $($n.Identifier.ValueText)") }
        if ($n -is [Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax] -and $n.Identifier.ValueText -cin @('outputs', 'os', 'lines', 'Runners', 'Platforms', 'Json', 'output')) {
            $read = Cs-Text $n.Parent.ToString()
            if ($read -cnotin @('outputs [ job ]', 'outputs [ "test-filter" ]', 'outputs . GetValueOrDefault') -and (Cs-Text $n.Parent.Parent.Parent.ToString()) -cne 'string . Join ( ", " , os )') { $problems.Add("PlanCommand.cs has an unpinned reference: $read") }
        }
        if ($n -is [Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax]) {
            $name = if ($n.Expression -is [Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax]) { $n.Expression.Name.Identifier.ValueText } else { $n.Expression.ToString() }
            if ($name -cnotin $calls) { $problems.Add("PlanCommand.cs has an unpinned call: $($n.Expression)") }
        }
        if ($n -is [Microsoft.CodeAnalysis.CSharp.Syntax.BaseObjectCreationExpressionSyntax] -and (Cs-Text $n.ToString()) -cne 'new List < string > { "## What runs and why" , "" }') { $problems.Add('PlanCommand.cs has an unpinned object creation') }
        if ($n -is [Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax] -or
            $n -is [Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax] -or
            ($n -is [Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax] -and $n.OperatorToken.Text -cne '!') -or
            $n -is [Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax] -or
            $n -is [Microsoft.CodeAnalysis.CSharp.Syntax.VariableDesignationSyntax] -or
            $n -is [Microsoft.CodeAnalysis.CSharp.Syntax.DeclarationPatternSyntax] -or
            $n -is [Microsoft.CodeAnalysis.CSharp.Syntax.DeclarationExpressionSyntax] -or
            $n -is [Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax] -or
            $n -is [Microsoft.CodeAnalysis.CSharp.Syntax.TryStatementSyntax] -or
            $n -is [Microsoft.CodeAnalysis.CSharp.Syntax.TypeOfExpressionSyntax] -or
            $n -is [Microsoft.CodeAnalysis.CSharp.Syntax.CastExpressionSyntax]) {
            $problems.Add("PlanCommand.cs has unpinned control or mutation syntax: $($n.GetType().Name)")
        }
    }
    [pscustomobject]@{ problems = @($problems | Sort-Object -Unique); runners = @($fields | Where-Object { $_.Declaration.Variables[0].Identifier.ValueText -ceq 'Runners' } | ForEach-Object { $_.Declaration.Variables[0].Initializer.Value.Elements | ForEach-Object { $_.Expression.Token.ValueText } }) } | ConvertTo-Json -Compress
    exit
}
$errors = $null
$ast = [Parser]::ParseFile((Resolve-Path -LiteralPath $Plan).Path, [ref]$null, [ref]$errors)
$problems = [Collections.Generic.List[string]]::new()
function Add-Problem([Ast]$At, [string]$Why) { $problems.Add("plan.ps1:$($At.Extent.StartLineNumber) $Why`: $(($At.Extent.Text -replace '\s+', ' ').Substring(0, [Math]::Min(100, ($At.Extent.Text -replace '\s+', ' ').Length)))") }
if ($errors) { $problems.Add("plan.ps1 doesn't parse: $($errors[0].Message)") }
function Find([scriptblock]$Predicate) { @($ast.FindAll($Predicate, $true)) }
function Norm([Ast]$Node) { ($Node.Extent.Text -replace '\s+', ' ').Trim() }
# A variable's name without its scope (script:, global:, ...), lower-cased: PowerShell names are case-insensitive.
function Name([VariableExpressionAst]$V) { ($V.VariablePath.UserPath -replace '^(?i)(script|global|local|private|using):', '').ToLowerInvariant() }
function Is-Var($Node, [string]$Name) { $Node -is [VariableExpressionAst] -and (Name $Node) -eq $Name.ToLowerInvariant() }
function Inside([Ast]$Node, [Ast]$Outer) { for ($p = $Node; $p; $p = $p.Parent) { if ($p -eq $Outer) { return $true } }; $false }
# The two pinned output statements, as the plan writes them.
$pinnedText = @(
    'if ($env:GITHUB_OUTPUT) { $lines | Add-Content -Path $env:GITHUB_OUTPUT -Encoding utf8 } else { $lines | Write-Output }',
    'if ($env:GITHUB_STEP_SUMMARY) { $md | Add-Content -Path $env:GITHUB_STEP_SUMMARY -Encoding utf8 } else { $md | Write-Output }',
    '$lines = $outputs.GetEnumerator() | ForEach-Object { $line = "$($_.Key)=$($_.Value)"; if ($line -match ''[\r\n]'') { throw "plan output $($_.Key) holds a line break, which would write a second output line" }; $line }')
$pinned = @(Find { param($n) $n -is [StatementAst] -and (Norm $n) -in $pinnedText })
foreach ($text in $pinnedText) { if (@($pinned | Where-Object { (Norm $_) -eq $text }).Count -ne 1) { $problems.Add("plan.ps1 doesn't have exactly one: $text") } }
# The line-break throw must stay live: one $ErrorActionPreference = 'Stop', no trap, and the output statements at the top level (no try).
if (@(Find { param($n) $n -is [VariableExpressionAst] -and (Name $n) -eq 'erroractionpreference' } | Where-Object { $_.Parent -isnot [AssignmentStatementAst] -or (Norm $_.Parent) -ne "`$ErrorActionPreference = 'Stop'" -or $_.Parent.Parent -ne $ast.EndBlock }).Count -or @(Find { param($n) $n -is [TrapStatementAst] }).Count) { $problems.Add('plan.ps1 sets $ErrorActionPreference other than to Stop at the top level, or traps errors') }
foreach ($p in $pinned) { if ($p.Parent -ne $ast.EndBlock) { Add-Problem $p 'a pinned output statement not at the top level' } }
function In-Pinned([Ast]$Node) { foreach ($p in $pinned) { if (Inside $Node $p) { return $true } }; $false }
# --- Anything that can write a variable by name, or reach the output file another way. ---
$owned = 'Select-Suites', 'ConvertTo-JsonArray', 'Test-WholeRing', 'Test-NotOwn', 'Test-OwnReason', 'Cell', 'Text', 'Code', 'Files'
$commands = 'Add-Content', 'ConvertFrom-Json', 'ConvertTo-Json', 'dotnet', 'git', 'Group-Object', 'Join-Path', 'ForEach-Object', 'Select-Object', 'Sort-Object', 'Split-Path', 'Test-Path', 'Where-Object', 'Write-Output' # and plan.ps1's own functions ($owned)
foreach ($c in Find { param($n) $n -is [CommandAst] }) {
    $name = $c.GetCommandName()
    if (-not $name) { Add-Problem $c 'a command whose name is computed'; continue }
    if ($name -notin $commands + $owned) { Add-Problem $c "$name isn't a command plan.ps1 uses" }
    if ($name -in 'Add-Content', 'Write-Output' -and -not (In-Pinned $c)) { Add-Problem $c 'a file write outside the two pinned output statements' }
    if ($c.InvocationOperator -eq 'Dot' -or ($c.InvocationOperator -eq 'Ampersand' -and $c.CommandElements[0] -isnot [StringConstantExpressionAst])) { Add-Problem $c 'a dot-sourced or computed call' }
    foreach ($e in $c.CommandElements) {
        if ($e -is [CommandParameterAst] -and $e.ParameterName -match '^(?i)(OutVariable|ov|PipelineVariable|pv|ErrorVariable|ev|WarningVariable|wv|InformationVariable|iv)$') { Add-Problem $e "-$($e.ParameterName) writes a variable by name" }
        if ($e -is [VariableExpressionAst] -and $e.Splatted -and $name -notmatch '^(dotnet|git)$') { Add-Problem $e "splatting into $name, which could carry any parameter" }
    }
}
foreach ($r in Find { param($n) $n -is [FileRedirectionAst] }) { Add-Problem $r 'a file redirection' }
# Only plan.ps1's own functions, each defined once; ConvertTo-JsonArray, which builds the output, exactly as written.
$defined = @(Find { param($n) $n -is [FunctionDefinitionAst] })
foreach ($d in $defined) { if ($d.IsFilter -or $d.IsWorkflow -or $d.Name -notin $owned) { Add-Problem $d "a function plan.ps1 doesn't own, which could replace a command" } }
foreach ($o in $owned) { if (@($defined | Where-Object Name -eq $o).Count -ne 1) { $problems.Add("plan.ps1 must define $o exactly once") } }
if (@($defined | Where-Object { $_.Name -eq 'ConvertTo-JsonArray' -and (Norm $_) -ne 'function ConvertTo-JsonArray($items) { ConvertTo-Json -InputObject @($items) -Compress }' }).Count) { $problems.Add('plan.ps1 changes ConvertTo-JsonArray, which builds the product-os output') }
if ($ast.UsingStatements.Count -or $ast.ScriptRequirements.RequiredModules.Count) { $problems.Add('plan.ps1 imports a module (using or #Requires -Modules)') }
foreach ($t in Find { param($n) $n -is [TypeExpressionAst] -or $n -is [ConvertExpressionAst] -or $n -is [TypeConstraintAst] }) {
    $type = if ($t -is [ConvertExpressionAst]) { $t.Type.TypeName.FullName } else { $t.TypeName.FullName }
    if ($type -notin 'int', 'ordered', 'string', 'string[]', 'StringComparison', 'switch', 'System.Collections.Generic.List[string]') { Add-Problem $t "[$type] isn't a type plan.ps1 uses" }
}
foreach ($v in Find { param($n) $n -is [VariableExpressionAst] }) {
    if ((Name $v) -in 'executioncontext', 'pscmdlet') { Add-Problem $v "`$$((Name $v)) can reach any variable" }
    if ($v.VariablePath.UserPath -match '^(?i)(variable|function):') { Add-Problem $v 'a variable: or function: drive path' }
    # A drive-qualified name (${alias:x}, ${c:/f}, ${/f}, env:) only as the pinned $env: reads; no default parameters, no host.
    if (($v.VariablePath.UserPath -replace '^(?i)(script|global|local|private|using):', '') -match '[:/\\]' -and -not ($v.VariablePath.UserPath -match '^(?i)env:' -and (In-Pinned $v))) { Add-Problem $v 'a drive-qualified variable outside the pinned $env: reads' }
    if ((Name $v) -in 'psdefaultparametervalues', 'host') { Add-Problem $v "`$$(Name $v) can redirect a command's output" }
}
foreach ($s in Find { param($n) $n -is [StringConstantExpressionAst] -or $n -is [ExpandableStringExpressionAst] }) {
    if ($s.Value -match '(?i)GITHUB_OUTPUT|set-output|save-state|variable:') { Add-Problem $s 'a string naming the output file, a workflow command or a variable drive' }
}
foreach ($m in Find { param($n) $n -is [InvokeMemberExpressionAst] }) {
    if ($m.Member -isnot [StringConstantExpressionAst]) { Add-Problem $m 'a method whose name is computed'; continue }
    if ($m.Member.Value -in 'ForEach', 'Where' -and $m.Arguments -and $m.Arguments[0] -is [StringConstantExpressionAst]) { Add-Problem $m ".$($m.Member.Value)() by a member name" }
    if ($m.Member.Value -match '^(?i)(Invoke|InvokeReturnAsIs|SetValue|set_Item|Create|InvokeScript|NewScriptBlock)$') { Add-Problem $m ".$($m.Member.Value)() can run or write anything" }
}
foreach ($m in Find { param($n) $n -is [MemberExpressionAst] }) { if ($m.Member -is [StringConstantExpressionAst] -and $m.Member.Value -in 'GetType', 'Assembly', 'GetMethod', 'GetMethods', 'CreateInstance', 'Module') { Add-Problem $m 'reflection' } }
foreach ($e in Find { param($n) $n -is [CommandParameterAst] -and $n.ParameterName -eq 'MemberName' }) { Add-Problem $e '-MemberName calls a member by name' }
# A bare expression whose value reaches the step's output (where ::set-output works) is refused; plan.ps1's own are $md.Add(...), which returns nothing.
foreach ($b in Find { param($n) $n -is [PipelineAst] -and $n.PipelineElements.Count -eq 1 -and $n.PipelineElements[0] -is [CommandExpressionAst] -and $n.Parent -is [StatementBlockAst] -or ($n -is [PipelineAst] -and $n.Parent -is [NamedBlockAst] -and $n.PipelineElements[0] -is [CommandExpressionAst]) }) {
    $p = $b.Parent; while ($p -and -not ($p -is [FunctionDefinitionAst] -or $p -is [ScriptBlockExpressionAst] -or $p -is [SubExpressionAst] -or $p -is [ArrayExpressionAst] -or $p -is [ParenExpressionAst] -or $p -is [AssignmentStatementAst])) { $p = $p.Parent }
    $x = $b.PipelineElements[0].Expression
    if (-not $p -and -not ($x -is [InvokeMemberExpressionAst] -and (Is-Var $x.Expression 'md') -and $x.Member.Value -eq 'Add')) { Add-Problem $b 'a bare expression whose value would reach the step output' }
}# --- $runners: one constant [ordered] map. ---
$runnerValues = @()
$assignments = Find { param($n) $n -is [AssignmentStatementAst] }
function Target([AssignmentStatementAst]$A) {
    $left = $A.Left
    while ($left -is [ConvertExpressionAst] -or $left -is [AttributedExpressionAst]) { $left = $left.Child }
    $left
}
# The variable an assignment target writes: $x, $x[..], $x.y, [type]$x.
function Root($Left) {
    while ($Left -is [IndexExpressionAst] -or $Left -is [MemberExpressionAst] -or $Left -is [ConvertExpressionAst] -or $Left -is [AttributedExpressionAst]) {
        $Left = if ($Left -is [IndexExpressionAst] -or $Left -is [MemberExpressionAst]) { $Left.Target } else { $Left.Child }
    }
    $Left
}
$watched = 'runners', 'productos', 'outputs', 'lines'
$allowedWrites = [Collections.Generic.HashSet[Ast]]::new()
$productOsStatement = $null
foreach ($a in $assignments) {
    $target = Target $a
    $root = Root $target
    if ($root -isnot [VariableExpressionAst] -or (Name $root) -notin $watched) { continue }
    $var = Name $root
    if ($a.Operator -ne 'Equals') { Add-Problem $a "a $($a.Operator) assignment to `$$var"; continue }
    switch ($var) {
        'runners' {
            $map = $a.Right.Expression
            $pairs = if ($target -is [VariableExpressionAst] -and $map -is [ConvertExpressionAst] -and $map.Type.TypeName.Name -eq 'ordered' -and $map.Child -is [HashtableAst]) { $map.Child.KeyValuePairs } else { $null }
            $constant = $pairs -and @($pairs | Where-Object { -not ($_.Item1 -is [StringConstantExpressionAst] -and $_.Item2 -is [PipelineAst] -and
                        $_.Item2.PipelineElements.Count -eq 1 -and $_.Item2.PipelineElements[0].Expression -is [StringConstantExpressionAst] -and
                        $_.Item2.PipelineElements[0].Expression.StringConstantType -eq 'SingleQuoted') }).Count -eq 0
            if (-not $constant -or $runnerValues) { Add-Problem $a '$runners must be assigned once, as [ordered]@{ quoted key = quoted value; ... }'; continue }
            $runnerValues = @($pairs | ForEach-Object { $_.Item2.PipelineElements[0].Expression.Value })
            [void]$allowedWrites.Add($a)
        }
        'productos' {
            # @($runners.Keys | Where-Object { <filter> } | ForEach-Object { $runners[$_] })
            $array = $a.Right.Expression
            $pipe = if ($target -is [VariableExpressionAst] -and $array -is [ArrayExpressionAst] -and $array.SubExpression.Statements.Count -eq 1) { $array.SubExpression.Statements[0] } else { $null }
            $ok = $pipe -is [PipelineAst] -and $pipe.PipelineElements.Count -eq 3
            if ($ok) {
                $first, $filter, $map = $pipe.PipelineElements
                $ok = $first -is [CommandExpressionAst] -and $first.Expression -is [MemberExpressionAst] -and $first.Expression -isnot [InvokeMemberExpressionAst] -and
                    (Is-Var $first.Expression.Expression 'runners') -and $first.Expression.Member.Value -eq 'Keys' -and
                    $filter -is [CommandAst] -and $filter.GetCommandName() -eq 'Where-Object' -and $filter.CommandElements.Count -eq 2 -and $filter.CommandElements[1] -is [ScriptBlockExpressionAst] -and
                    $map -is [CommandAst] -and $map.GetCommandName() -eq 'ForEach-Object' -and $map.CommandElements.Count -eq 2 -and (Norm $map.CommandElements[1]) -eq '{ $runners[$_] }'
                if ($ok) {
                    $body = $filter.CommandElements[1]
                    $ok = @($body.FindAll({ param($n) $n -is [AssignmentStatementAst] -or $n -is [CommandAst] -or $n -is [InvokeMemberExpressionAst] -or $n -is [SubExpressionAst] -or
                                ($n -is [VariableExpressionAst] -and (Name $n) -in $watched) }, $true)).Count -eq 0
                }
            }
            if (-not $ok) { Add-Problem $a '$productOs is written as something other than @($runners.Keys | Where-Object { ... } | ForEach-Object { $runners[$_] })'; continue }
            [void]$allowedWrites.Add($a)
        }
        'outputs' {
            if ($target -is [VariableExpressionAst]) {
                if ((Norm $a) -ne '$outputs = [ordered]@{}' -or @($allowedWrites | Where-Object { (Norm $_) -eq '$outputs = [ordered]@{}' }).Count -gt 0) { Add-Problem $a '$outputs must be assigned once, as [ordered]@{}' } else { [void]$allowedWrites.Add($a) }
                continue
            }
            if ($target -isnot [IndexExpressionAst] -or -not (Is-Var $target.Target 'outputs')) { Add-Problem $a 'a write into $outputs other than $outputs[<key>] ='; continue }
            $key = $target.Index
            if ($key -is [StringConstantExpressionAst] -and $key.StringConstantType -eq 'SingleQuoted' -and $key.Value -ceq 'product-os') {
                if ((Norm $a) -ne "`$outputs['product-os'] = ConvertTo-JsonArray `$productOs" -or $productOsStatement) { Add-Problem $a "`$outputs['product-os'] must be written once, as ConvertTo-JsonArray `$productOs"; continue }
                $productOsStatement = $a
            } elseif ($key -is [StringConstantExpressionAst] -and $key.Value -notmatch '(?i)product-?os') {
            } elseif (Is-Var $key 'job') {
                $loop = $a.Parent
                while ($loop -and $loop -isnot [ForEachStatementAst]) { $loop = $loop.Parent }
                if (-not $loop -or -not (Is-Var $loop.Variable 'job') -or -not (Is-Var $loop.Condition.PipelineElements[0].Expression 'Jobs')) { Add-Problem $a '$outputs[$job] outside foreach ($job in $Jobs)'; continue }
                # Both rules hold: the loop check bounds $job to $Jobs; the order check below stops a job named product-os overwriting it.
                $a | Add-Member -NotePropertyName ByJob -NotePropertyValue $true -Force
            } else { Add-Problem $a 'a computed or product-os-like key into $outputs'; continue }
            [void]$allowedWrites.Add($a)
        }
        'lines' { if (-not (In-Pinned $a)) { Add-Problem $a '$lines written outside the pinned statement' } else { [void]$allowedWrites.Add($a) } }
    }
}
if (-not $productOsStatement) { $problems.Add("plan.ps1 never writes `$outputs['product-os'] = ConvertTo-JsonArray `$productOs") }
elseif (@($allowedWrites | Where-Object { $_.PSObject.Properties['ByJob'] -and $_.Extent.StartOffset -gt $productOsStatement.Extent.StartOffset }).Count -gt 0) {
    $problems.Add("plan.ps1 writes `$outputs[`$job] after the product-os statement, which a job named product-os would overwrite")
}
if (-not $runnerValues) { $problems.Add('plan.ps1 has no $runners map') }
# --- Every other use of the watched variables is a known read. ---
foreach ($v in Find { param($n) $n -is [VariableExpressionAst] -and (Name $n) -in $watched }) {
    $p = $v.Parent
    $inAllowedWrite = $false; foreach ($w in $allowedWrites) { if (Inside $v $w) { $inAllowedWrite = $true; break } }
    $known = switch (Name $v) {
        'productos' { ($p -is [MemberExpressionAst] -and $p -isnot [InvokeMemberExpressionAst] -and $p.Member.Value -eq 'Count' -and $p.Expression -eq $v) -or
            ($inAllowedWrite) -or ($p -is [CommandExpressionAst] -and $p.Parent -is [PipelineAst] -and $p.Parent.PipelineElements.Count -eq 1 -and $p.Parent.Parent.Parent -is [ArrayExpressionAst] -and $p.Parent.Parent.Parent.Parent -is [BinaryExpressionAst] -and $p.Parent.Parent.Parent.Parent.Operator -eq 'Join') -or
            ($p -is [CommandAst] -and $p.GetCommandName() -eq 'ConvertTo-JsonArray' -and $productOsStatement -and (Inside $v $productOsStatement)) }
        'runners' { $inAllowedWrite -and ($p -is [MemberExpressionAst] -or $p -is [IndexExpressionAst] -or $p -is [AssignmentStatementAst]) }
        'outputs' { $inAllowedWrite -or ($p -is [IndexExpressionAst] -and $p.Target -eq $v -and -not ($p.Parent -is [AssignmentStatementAst] -and $p.Parent.Left -eq $p)) -or
            ($p -is [InvokeMemberExpressionAst] -and $p.Member.Value -eq 'GetEnumerator' -and $p.Expression -eq $v) }
        'lines' { In-Pinned $v }
    }
    if (-not $known) { Add-Problem $v "`$$((Name $v)) used in a shape the pin doesn't know" }
}
foreach ($s in Find { param($n) $n -is [StringConstantExpressionAst] -and $n.Value -match '(?i)product-?os' }) {
    if (-not ($productOsStatement -and (Inside $s $productOsStatement))) { Add-Problem $s 'product-os named outside its one output statement' }
}
# A double-quoted string's own text (its $(...) parts are checked as code above) must not name product-os.
foreach ($s in Find { param($n) $n -is [ExpandableStringExpressionAst] }) {
    $text = $s.Extent.Text
    foreach ($nested in @($s.NestedExpressions | Sort-Object { $_.Extent.StartOffset } -Descending)) { $text = $text.Remove($nested.Extent.StartOffset - $s.Extent.StartOffset, $nested.Extent.EndOffset - $nested.Extent.StartOffset) }
    if ($text -match '(?i)product-os') { Add-Problem $s 'product-os in a double-quoted string' }
}
[pscustomobject]@{ problems = @($problems | Sort-Object -Unique); runners = $runnerValues } | ConvertTo-Json -Compress
