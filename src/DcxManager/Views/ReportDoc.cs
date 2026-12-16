using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using DcxManager.Services;

namespace DcxManager.Views;

/// <summary>
/// The document style the report screens share (0.6.55): Reports, Manage server → Health report and AI insights
/// (<see cref="ReportView"/>), and the findings of Mail server checks and the toolbox's mail tabs. A report reads like a
/// page: an eyebrow, a title and one meta line, then sections under a hairline rule; each finding is a severity word with a
/// dot, a title, plain paragraphs, and its commands in one quiet code block with text actions. No card boxes, no filled
/// pills: colour marks severity only (house theme: 1px lines, 2px corners, no shadows, accent for actions).
/// </summary>
internal static class ReportDoc
{
    /// <summary>A readable measure: past about 900 device-independent pixels a paragraph line gets hard to follow.</summary>
    public const double Measure = 900;

    private static Style S(string key) => (Style)Application.Current.Resources[key];

    /// <summary>The page: a stack with room at the bottom; put it in <see cref="Column"/>.</summary>
    public static StackPanel Page() => new() { Margin = new Thickness(2, 2, 20, 36) };

    /// <summary>Puts a page in a left-aligned column that fills the width up to <see cref="Measure"/>, so the hairlines run
    /// the same length on every page (a MaxWidth on a stretched element would centre it instead).</summary>
    public static Grid Column(FrameworkElement page)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = Measure });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.0001, GridUnitType.Star) });
        g.Children.Add(page);
        return g;
    }

    /// <summary>A small accent caps line above a title ("HEALTH &amp; LOG REPORT").</summary>
    public static TextBlock Eyebrow(string text)
    {
        var t = new TextBlock { Text = text.ToUpperInvariant(), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) }.Fs(FontStep.Caption);
        t.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        return t;
    }

    public static TextBlock Title(string text) => new() { Text = text, Style = S("H1"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };

    public static TextBlock Meta(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }.Fs(FontStep.Meta);
        t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return t;
    }

    /// <summary>A section heading over a hairline rule, with an optional muted count ("Findings  6").</summary>
    public static FrameworkElement Section(string title, string? count = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var h = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold }.Fs(FontStep.Title);
        h.SetResourceReference(TextBlock.ForegroundProperty, "FgStrong");
        row.Children.Add(h);
        if (count != null)
        {
            var c = new TextBlock { Text = count, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom }.Fs(FontStep.Meta).Mono();
            c.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            row.Children.Add(c);
        }
        var b = new Border { Child = row, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 6), Margin = new Thickness(0, 30, 0, 14) };
        b.SetResourceReference(Border.BorderBrushProperty, "Line");
        return b;
    }

    /// <summary>A selectable paragraph (read-only text box without chrome), so any sentence can be copied.</summary>
    public static TextBox Para(string text, FontStep size = FontStep.Base, string brush = "Fg")
    {
        var t = new TextBox
        {
            Text = text, Style = S("DocText"),   // frameless: the house TextBox template always draws a 1px box
            Margin = new Thickness(-2, 0, 0, 0),   // a text box insets its text by ~2px: line it up with the headings
        }.Fs(size);
        t.SetResourceReference(TextBox.ForegroundProperty, brush);
        return t;
    }

    /// <summary>A small muted caps label above a block ("RECOMMENDATION", "EVIDENCE").</summary>
    public static TextBlock Label(string text, double top = 12)
    {
        var t = new TextBlock { Text = text.ToUpperInvariant(), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, top, 0, 3) }.Fs(FontStep.Micro);
        t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return t;
    }

    /// <summary>Severity as a coloured dot and word ("● HIGH") rather than a filled pill.</summary>
    public static FrameworkElement Tag(string word, string brush)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        dot.SetResourceReference(Shape.FillProperty, brush);
        var t = new TextBlock { Text = word.ToUpperInvariant(), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }.Fs(FontStep.Caption).Mono();
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        p.Children.Add(dot); p.Children.Add(t);
        return p;
    }

    /// <summary>The brush of a report severity (critical / high / medium / low / info).</summary>
    public static string SeverityBrush(string severity) => severity switch
    {
        "critical" => "Critical", "high" => "Bad", "medium" => "Warn", "low" => "Info", _ => "Unknown",
    };

    /// <summary>The brush of a report's overall health (ok / degraded / critical).</summary>
    public static string HealthBrush(string health) => health switch { "critical" => "Critical", "degraded" => "Warn", "ok" => "Good", _ => "Unknown" };

    public static Button Link(string text, string? tip = null) => new() { Content = text, Style = S("LinkButton"), ToolTip = tip };

    /// <summary>Raw evidence (log lines, records): monospace, muted, set off by a thin rule on the left instead of a box.</summary>
    public static FrameworkElement Evidence(string text)
    {
        var t = Para(text, FontStep.Small, "Muted").Mono();
        t.Margin = new Thickness(0);
        var b = new Border { Child = t, BorderThickness = new Thickness(2, 0, 0, 0), Padding = new Thickness(12, 2, 0, 2), Margin = new Thickness(0, 10, 0, 0) };
        b.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        return b;
    }

    /// <summary>Commands in one quiet code block: a muted prompt (not part of the selection), the selectable command, and
    /// text actions at the end of each line. <paramref name="run"/> null = copy only (this PC's suggestions).</summary>
    public static FrameworkElement Commands(IEnumerable<string> commands, Func<string, Task>? run, string prompt = "$")
    {
        var lines = new StackPanel();
        foreach (var c in commands)
        {
            var cmd = c;
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, 0, 0) };
            var copy = Link("Copy", "Copy this command");
            copy.Click += (_, _) => Menus.Clip(cmd);
            actions.Children.Add(copy);
            if (run != null)
            {
                var r = Link("Run…", "Shows the exact command and runs it only if you approve");
                r.Click += async (_, _) => await run(cmd);
                actions.Children.Add(r);
            }
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
            var p = new TextBlock { Text = prompt, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Top }.Fs(FontStep.Meta).Mono();
            p.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            DockPanel.SetDock(p, Dock.Left);
            row.Children.Add(p);
            var t = Para(cmd, FontStep.Meta, "Accent").Mono();
            t.Margin = new Thickness(0);
            row.Children.Add(t);
            lines.Children.Add(row);
        }
        var box = new Border { Child = lines, Padding = new Thickness(12, 6, 6, 6), Margin = new Thickness(0, 10, 0, 0) };
        box.SetResourceReference(Border.BackgroundProperty, "Surface");
        box.SetResourceReference(Border.CornerRadiusProperty, "Radius");
        return box;
    }

    /// <summary>A numbered list with a hanging indent (the number column stays clear of the wrapped text).</summary>
    public static FrameworkElement Numbered(IReadOnlyList<string> items)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < items.Count; i++)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var n = new TextBlock { Text = $"{i + 1}.", Margin = new Thickness(0, 0, 12, 8), HorizontalAlignment = HorizontalAlignment.Right }.Fs(FontStep.Base).Mono();
            n.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var t = Para(items[i]);
            t.Margin = new Thickness(-2, 0, 0, 8);
            Grid.SetRow(n, i); Grid.SetRow(t, i); Grid.SetColumn(t, 1);
            g.Children.Add(n); g.Children.Add(t);
        }
        return g;
    }

    /// <summary>The hairline between two findings.</summary>
    public static FrameworkElement Rule(double above = 20, double below = 20)
    {
        var b = new Border { Height = 1, Margin = new Thickness(0, above, 0, below) };
        b.SetResourceReference(Border.BackgroundProperty, "Line");
        return b;
    }

    /// <summary>The head of one finding: severity on the left, where it came from on the right, the title under them.</summary>
    public static FrameworkElement FindingHead(string severityWord, string severityBrush, string title, string? source)
    {
        var p = new StackPanel();
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        if (!string.IsNullOrEmpty(source))
        {
            var s = Meta(source); s.TextWrapping = TextWrapping.NoWrap; s.TextTrimming = TextTrimming.CharacterEllipsis; s.VerticalAlignment = VerticalAlignment.Center; s.Margin = new Thickness(16, 0, 0, 0);
            DockPanel.SetDock(s, Dock.Right);
            top.Children.Add(s);
        }
        top.Children.Add(Tag(severityWord, severityBrush));
        p.Children.Add(top);
        var t = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) }.Fs(FontStep.Title);
        t.SetResourceReference(TextBlock.ForegroundProperty, "FgStrong");
        p.Children.Add(t);
        return p;
    }

    /// <summary>"2 high · 3 medium · 1 low" for a set of severities, most severe first; empty when there are none.</summary>
    public static string Counts(IEnumerable<string> severities, IReadOnlyList<string> order)
    {
        var l = severities.ToList();
        return string.Join("  ·  ", order.Select(s => (s, n: l.Count(x => x == s))).Where(x => x.n > 0).Select(x => $"{x.n} {x.s}"));
    }
}
