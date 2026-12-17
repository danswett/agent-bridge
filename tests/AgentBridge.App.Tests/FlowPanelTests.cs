using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class FlowPanelTests
{
    static readonly Lazy<Type> Probe = new(CompileProbe);

    [Theory, InlineData(100), InlineData(100.8), InlineData(280.8)]
    public void Arranging_a_wrapped_label_does_not_remeasure_it_at_the_panels_smaller_desired_width(double width)
    {
        var (before, after, widthBefore, widthAfter) =
            Run<(int, int, double, double)>("ArrangeWrapped", width);
        Assert.Equal(before, after);
        Assert.Equal(widthBefore, widthAfter);
    }

    [Theory, InlineData(100), InlineData(100.8), InlineData(280.8)]
    public void A_wrapped_flowing_line_settles_instead_of_alternating_measure_constraints(double width)
    {
        var (settled, passes) = Run<(bool, int)>("Settle", width);
        Assert.True(settled, $"The flowing line still invalidated measure after {passes} layout passes.");
    }

    [Theory, InlineData(100, 80), InlineData(100, 140)]
    public void A_real_width_change_remeasures_a_wrapped_label_without_restarting_layout_during_arrange(double from, double to)
    {
        var (before, measured, arranged, settled) = Run<(int, int, int, bool)>("Resize", from, to);
        Assert.True(measured > before);
        Assert.Equal(measured, arranged);
        Assert.True(settled);
    }

    static T Run<T>(string method, params object[] args) =>
        (T)Probe.Value.GetMethod(method)!.Invoke(null, args)!;

    static Type CompileProbe()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        var source = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "FlowPanel.cs"));
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Distinct().Select(path => MetadataReference.CreateFromFile(path));
        using var output = new MemoryStream();
        var result = CSharpCompilation.Create("FlowPanelProbe",
            [CSharpSyntaxTree.ParseText(source), CSharpSyntaxTree.ParseText(Harness)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable))
            .Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(output.ToArray()).GetType("AgentBridge.App.FlowProbe")!;
    }

    const string Harness = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        namespace Windows.Foundation
        {
            public readonly record struct Size(double Width, double Height);
            public readonly record struct Rect(double X, double Y, double Width, double Height);
        }
        namespace Microsoft.UI.Xaml
        {
            using Windows.Foundation;
            public enum Visibility { Visible, Collapsed }
            public class UIElement
            {
                Size? constraint;
                public UIElement? Parent;
                public Size DesiredSize { get; private set; }
                public Visibility Visibility { get; set; }
                public bool NeedsMeasure { get; private set; } = true;
                public void InvalidateMeasure() { NeedsMeasure = true; Parent?.InvalidateMeasure(); }
                public void Measure(Size available)
                {
                    if (!NeedsMeasure && constraint == available) { return; }
                    var before = DesiredSize;
                    constraint = available;
                    DesiredSize = MeasureOverride(available);
                    NeedsMeasure = false;
                    if (DesiredSize != before) { Parent?.InvalidateMeasure(); }
                }
                public void Arrange(Rect rect) => ArrangeOverride(new(rect.Width, rect.Height));
                protected virtual Size MeasureOverride(Size available) => default;
                protected virtual Size ArrangeOverride(Size final) => final;
            }
        }
        namespace Microsoft.UI.Xaml.Controls
        {
            public class Panel : UIElement
            {
                public sealed class ChildList(Panel parent) : List<UIElement>
                {
                    public new void Add(UIElement child) { child.Parent = parent; base.Add(child); }
                }
                public ChildList Children { get; }
                public Panel() { Children = new(this); }
            }
        }
        namespace AgentBridge.App
        {
            using Microsoft.UI.Xaml;
            using Windows.Foundation;
            public static class FlowProbe
            {
                // A wrapped line uses whole words, so its desired width can be smaller than its measure constraint.
                sealed class WrappedLabel : UIElement
                {
                    public int Measures;
                    protected override Size MeasureOverride(Size available)
                    {
                        Measures++;
                        if (double.IsPositiveInfinity(available.Width)) { return new(320, 14); }
                        var width = Math.Max(8, Math.Floor((available.Width - 0.25) / 8) * 8);
                        return new(width, 14 * Math.Ceiling(320 / width));
                    }
                }
                static (FlowPanel Panel, WrappedLabel Label) Create()
                {
                    var panel = new FlowPanel();
                    var label = new WrappedLabel();
                    panel.Children.Add(label);
                    return (panel, label);
                }
                static void Arrange(FlowPanel panel) =>
                    panel.Arrange(new(0, 0, panel.DesiredSize.Width, panel.DesiredSize.Height));
                public static (int, int, double, double) ArrangeWrapped(double width)
                {
                    var (panel, label) = Create();
                    panel.Measure(new(width, double.PositiveInfinity));
                    var before = label.Measures;
                    var measuredWidth = label.DesiredSize.Width;
                    Arrange(panel);
                    return (before, label.Measures, measuredWidth, label.DesiredSize.Width);
                }
                public static (bool, int) Settle(double width)
                {
                    var (panel, _) = Create();
                    var passes = 0;
                    while (panel.NeedsMeasure && passes < 4)
                    {
                        passes++;
                        panel.Measure(new(width, double.PositiveInfinity));
                        Arrange(panel);
                    }
                    return (!panel.NeedsMeasure, passes);
                }
                public static (int, int, int, bool) Resize(double from, double to)
                {
                    var (panel, label) = Create();
                    panel.Measure(new(from, double.PositiveInfinity));
                    Arrange(panel);
                    var before = label.Measures;
                    panel.Measure(new(to, double.PositiveInfinity));
                    var measured = label.Measures;
                    Arrange(panel);
                    return (before, measured, label.Measures, !panel.NeedsMeasure);
                }
            }
        }
        """;
}
