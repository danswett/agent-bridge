using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

// #8854: Quit takes the tray's and the timings' handlers off the main view model before the tray goes, so a late
// update while quitting reaches neither a tray being disposed nor a report on its way out.
public sealed class QuitDetachTests
{
    static SyntaxNode App()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AgentBridge.slnx"))) { dir = dir.Parent; }
        Assert.NotNull(dir);
        return CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(dir.FullName, "src", "AgentBridge.App", "App.xaml.cs"))).GetRoot();
    }

    static AssignmentExpressionSyntax[] Handlers(SyntaxNode node, SyntaxKind kind, string evt) => node.DescendantNodes().OfType<AssignmentExpressionSyntax>()
        .Where(a => a.IsKind(kind) && a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name, Expression: IdentifierNameSyntax { Identifier.ValueText: "main" } } && name == evt)
        .ToArray();

    [Theory]
    [InlineData("TrayTipChanged")]
    [InlineData("TurnsSettled")]
    public void Quit_detaches_the_handler_it_attached_before_the_tray_is_disposed(string evt)
    {
        var app = App();
        var added = Assert.Single(Handlers(app, SyntaxKind.AddAssignmentExpression, evt));
        // Only a delegate kept in a field can be taken off again from Quit.
        var name = Assert.IsType<IdentifierNameSyntax>(added.Right).Identifier.ValueText;
        Assert.Contains(app.DescendantNodes().OfType<FieldDeclarationSyntax>(), f => f.Declaration.Variables.Any(v => v.Identifier.ValueText == name));
        var quit = app.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Quit");
        var removed = Assert.Single(Handlers(quit, SyntaxKind.SubtractAssignmentExpression, evt));
        Assert.Equal(name, removed.Right.ToString());
        var dispose = quit.DescendantNodes().OfType<ConditionalAccessExpressionSyntax>().Single(i => i.ToString() == "tray?.Dispose()");
        Assert.True(removed.SpanStart < dispose.SpanStart);
    }
}
