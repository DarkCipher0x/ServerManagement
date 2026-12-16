using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using DcxManager.Mail;
using DcxManager.Services;

namespace DcxManager.Views.Toolbox;

/// <summary>Pieces the toolbox tabs share: inputs, the "from this PC / from a saved server" picker, the findings list,
/// the output box, running a test with one button, and recording a run in the encrypted history.</summary>
internal static class ToolboxUi
{
    public static WrapPanel Bar(params UIElement[] items)
    {
        var w = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        foreach (var i in items) { if (i is FrameworkElement f) { f.Margin = new Thickness(0, 0, 8, 4); f.VerticalAlignment = VerticalAlignment.Center; } w.Children.Add(i); }
        return w;
    }

    public static TextBlock Label(string t) => new() { Text = t, Style = (Style)Application.Current.Resources["Label"], VerticalAlignment = VerticalAlignment.Center };
    public static TextBlock Hint(string t) => new() { Text = t, Style = (Style)Application.Current.Resources["Hint"], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    public static TextBox Input(double width, string text = "", string? tip = null) => new() { Width = width, Padding = new Thickness(5, 4, 5, 4), Text = text, ToolTip = tip };

    public static Button Button(string t, bool primary = false)
    {
        var b = new Button { Content = t, Margin = new Thickness(0, 0, 6, 4) };
        if (primary) b.Style = (Style)Application.Current.Resources["PrimaryButton"];
        return b;
    }

    /// <summary>A button that runs one async action, disabled while it runs; errors go to the status line.</summary>
    public static Button Run(string t, Func<Task> a, TextBlock status, bool primary = false)
    {
        var b = Button(t, primary);
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try { await a(); }
            catch (OfflineBlockedException ex) { status.Text = "✕ " + ex.Message; }
            catch (OperationCanceledException) { status.Text = "Stopped."; }
            catch (Exception ex) { status.Text = "✕ " + ex.Message; }
            finally { b.IsEnabled = true; }
        };
        return b;
    }

    public static TextBlock Status() { var s = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6) }; s.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); return s; }

    public static TextBox Output()
    {
        var t = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        t.Mono();
        return t;
    }

    /// <summary>"This PC" or a saved server (the test then runs over SSH with the server's own tools).</summary>
    public static ComboBox FromPicker()
    {
        var c = new ComboBox { Width = 220, ToolTip = "Run the test from this PC, or from a saved server over SSH (dig, nc, mtr, curl, openssl on that server)" };
        void Fill()
        {
            var was = From(c)?.Id;
            c.Items.Clear();
            c.Items.Add(new ComboBoxItem { Content = "from this PC", Tag = null });
            foreach (var h in AppData.Current.Hosts.Where(h => h.Address.Length > 0 && !h.IsAdHoc).OrderBy(h => h.Group).ThenBy(h => h.Display, StringComparer.OrdinalIgnoreCase))
                c.Items.Add(new ComboBoxItem { Content = "from " + h.Display, Tag = h });
            c.SelectedItem = c.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is HostEntry h && h.Id == was) ?? c.Items[0];
        }
        Fill();
        Live.While(c, h => AppData.Changed += h, h => AppData.Changed -= h, Fill);   // 0.5.0: new hosts show at once
        return c;
    }

    public static HostEntry? From(ComboBox picker) => (picker.SelectedItem as ComboBoxItem)?.Tag as HostEntry;

    /// <summary>Runs a toolbox command on a saved server and returns its (masked) output.</summary>
    public static async Task<string> RemoteAsync(HostEntry host, string command, CancellationToken ct)
    {
        var r = await Ssh.SshPool.RunAsync(host, command, false, ct, TimeSpan.FromSeconds(90));
        return Redaction.Mask((r.Output + (r.Error.Length > 0 ? "\n" + r.Error : "")).Trim());
    }

    /// <summary>The findings of a check as a document (0.6.55, the report style in <see cref="ReportDoc"/>): problems and
    /// warnings first as full entries (status word, area, what was found, what to do with Copy), then the passed checks as
    /// compact lines. Rebuilt whenever the collection changes; right-click copies one finding, its fix, or all of them.</summary>
    public static FrameworkElement Findings(ObservableCollection<MailFinding> src, FrameworkElement scope)
    {
        var page = ReportDoc.Page();
        page.Margin = new Thickness(2, 6, 20, 24);
        var scroll = new ScrollViewer { Content = ReportDoc.Column(page), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        IEnumerable<object?> All() => new object?[] { Menus.Item("Copy all findings", () => Menus.Clip(string.Join("\n", src.Select(Line))), enabled: src.Count > 0) };
        Menus.Attach(scroll, All);
        void Build()
        {
            page.Children.Clear();
            if (src.Count == 0) { page.Children.Add(ReportDoc.Para("No findings yet. Run a check above.", FontStep.Base, "Muted")); return; }
            var issues = src.Where(f => f.Level is "bad" or "warn").OrderBy(f => f.Level == "bad" ? 0 : 1).ToList();
            var rest = src.Where(f => f.Level is not ("bad" or "warn")).ToList();
            var glance = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
            glance.Children.Add(ReportDoc.Tag(issues.Count == 0 ? "all good" : issues.Any(f => f.Level == "bad") ? "problems" : "warnings", issues.Count == 0 ? "Good" : issues.Any(f => f.Level == "bad") ? "Bad" : "Warn"));
            var v = ReportDoc.Meta(Verdict(src)); v.Margin = new Thickness(16, 0, 0, 0); v.VerticalAlignment = VerticalAlignment.Center;
            glance.Children.Add(v);
            page.Children.Add(glance);
            if (issues.Count > 0)
            {
                page.Children.Add(ReportDoc.Section("Needs attention", issues.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                for (int i = 0; i < issues.Count; i++)
                {
                    var f = issues[i];
                    if (i > 0) page.Children.Add(ReportDoc.Rule(16, 16));
                    var p = new StackPanel { Background = System.Windows.Media.Brushes.Transparent };
                    p.Children.Add(ReportDoc.FindingHead(f.Level == "bad" ? "problem" : "warning", f.Level == "bad" ? "Bad" : "Warn", f.Area, null));
                    p.Children.Add(ReportDoc.Para(f.Text));
                    if (f.Fix != null)
                    {
                        p.Children.Add(ReportDoc.Label("What to do", 12));
                        p.Children.Add(ReportDoc.Para(f.Fix));
                        var copy = ReportDoc.Link("Copy the fix"); copy.HorizontalAlignment = HorizontalAlignment.Left; copy.Margin = new Thickness(-6, 4, 0, 0);
                        var fix = f.Fix; copy.Click += (_, _) => Menus.Clip(fix);
                        p.Children.Add(copy);
                    }
                    Menus.Attach(p, () => Items(f).Concat(All()));
                    page.Children.Add(p);
                }
            }
            if (rest.Count > 0)
            {
                page.Children.Add(ReportDoc.Section(issues.Count > 0 ? "Passed and informational" : "Checks", rest.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (int i = 0; i < rest.Count; i++)
                {
                    var f = rest[i];
                    g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var tag = ReportDoc.Tag(f.Level == "good" ? "ok" : "info", f.Level == "good" ? "Good" : "Unknown"); tag.VerticalAlignment = VerticalAlignment.Top; tag.Margin = new Thickness(0, 2, 16, 8);
                    var area = new TextBlock { Text = f.Area, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 16, 8) }.Fs(FontStep.Base);
                    area.SetResourceReference(TextBlock.ForegroundProperty, "FgStrong");
                    var text = ReportDoc.Para(f.Text + (f.Fix != null ? "\n" + f.Fix : "")); text.Margin = new Thickness(-2, 0, 0, 8);
                    Grid.SetRow(tag, i); Grid.SetRow(area, i); Grid.SetColumn(area, 1); Grid.SetRow(text, i); Grid.SetColumn(text, 2);
                    var item = f;
                    Menus.Attach(text, () => Items(item).Concat(All()));
                    g.Children.Add(tag); g.Children.Add(area); g.Children.Add(text);
                }
                page.Children.Add(g);
            }
        }
        static IEnumerable<object?> Items(MailFinding f) => new object?[]
        {
            Menus.Item("Copy", () => Menus.Clip(Line(f))),
            f.Fix != null ? Menus.Item("Copy the fix", () => Menus.Clip(f.Fix!)) : null,
            Menus.Sep(),
        };
        Build();
        // A check adds its findings one at a time: rebuild once per burst, not once per finding. The collection belongs to
        // the same view (scope), so the handler never outlives this panel.
        bool pending = false;
        src.CollectionChanged += (_, _) =>
        {
            if (pending) return;
            pending = true;
            scope.Dispatcher.BeginInvoke(() => { pending = false; Build(); }, System.Windows.Threading.DispatcherPriority.Background);
        };
        return scroll;
    }

    public static string Line(MailFinding f) => $"{f.Glyph} {f.Area}: {f.Text}" + (f.Fix != null ? $" — {f.Fix}" : "");
    public static string Report(IEnumerable<MailFinding> f) => string.Join("\n", f.Select(Line));

    /// <summary>A one-line verdict for a set of findings ("2 problems, 1 warning" / "all good").</summary>
    public static string Verdict(IEnumerable<MailFinding> f)
    {
        var l = f.ToList();
        int bad = l.Count(x => x.Level == "bad"), warn = l.Count(x => x.Level == "warn");
        return bad + warn == 0 ? $"all good ({l.Count} checks)" : string.Join(", ", new[] { bad > 0 ? $"{bad} problem{(bad == 1 ? "" : "s")}" : null, warn > 0 ? $"{warn} warning{(warn == 1 ? "" : "s")}" : null }.Where(s => s != null));
    }

    public static void Record(string tool, string target, string summary, string report)
    {
        ToolboxRun.Record(tool, target, summary, report);
        AuditLog.Write("you", "toolbox", tool, target);
    }
}
