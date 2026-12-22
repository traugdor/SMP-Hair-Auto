using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace SmpHairAuto;

/// <summary>One finding of "Inspect converted hairs", as a row of the results list.</summary>
public sealed class InspectRow
{
    public string Severity { get; init; } = "";
    public string Hair { get; init; } = "";
    public string Check { get; init; } = "";
    public string Detail { get; init; } = "";
}

/// <summary>Results of "Inspect converted hairs", worst first, with what to do about them.</summary>
public sealed class InspectWindow : Window
{
    public const string Advice =
        "If a hair looks wrong in game, open its NIF from the output mod in Outfit Studio, select the flagged bones, and repaint " +
        "the weights (head or spine for hair that should stay still). Save, then press Inspect again.";

    /// <summary>The parsed report (done on a worker thread before the window is made).</summary>
    public sealed record Data(List<InspectRow> Rows, int Hairs, int Problems, int Warnings);

    public static Data Load(string reportPath)
    {
        var rows = new List<InspectRow>();
        int hairs = 0, problems = 0, warnings = 0;
        using (var doc = JsonDocument.Parse(File.ReadAllText(reportPath)))
            foreach (var r in (doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.GetProperty("Results") : doc.RootElement).EnumerateArray())
            {
                string hair = r.GetProperty("Nif").GetString() ?? "";
                if (r.TryGetProperty("Hairline", out var hl) && hl.ValueKind == JsonValueKind.String) hair += " (+ hairline)";
                hairs++;
                string sev = r.GetProperty("Severity").GetString() ?? "";
                if (sev == "Problem") problems++; else if (sev == "Warning") warnings++;
                foreach (var f in r.GetProperty("Findings").EnumerateArray())
                    rows.Add(new InspectRow
                    {
                        Severity = f.GetProperty("Severity").GetString() ?? "",
                        Hair = hair,
                        Check = f.GetProperty("Check").GetString() ?? "",
                        Detail = f.GetProperty("Detail").GetString() ?? "",
                    });
            }
        static int Rank(string s) => s switch { "Problem" => 0, "Warning" => 1, _ => 2 };
        rows = rows.OrderBy(r => Rank(r.Severity)).ThenBy(r => r.Hair, StringComparer.OrdinalIgnoreCase).ToList();
        return new Data(rows, hairs, problems, warnings);
    }

    public InspectWindow(string reportPath, Data data)
    {
        Style = (Style)Application.Current.FindResource("AppWindow");
        Title = $"SMP Hair Auto {MainWindow.Version} - inspected hairs";
        Width = 1100; Height = 650;
        var (rows, hairs, problems, warnings) = (data.Rows, data.Hairs, data.Problems, data.Warnings);

        var panel = new DockPanel { Margin = new Thickness(10) };
        var head = new StackPanel();
        head.Children.Add(new TextBlock
        {
            Text = $"{hairs} converted NIFs inspected: {problems} with problems (likely to fly off, tear or hang wrong in game), " +
                   $"{warnings} with warnings. Hairs with nothing found are not listed.",
            FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6),
        });
        head.Children.Add(new TextBlock { Text = Advice, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
        head.Children.Add(new TextBlock
        {
            Text = "Short hairs are a known weak spot: they may need their weights fine-tuned in Outfit Studio. Report: " + reportPath,
            TextWrapping = TextWrapping.Wrap, Foreground = App.Res("DimBrush"), Margin = new Thickness(0, 0, 0, 8),
        });
        DockPanel.SetDock(head, Dock.Top);
        panel.Children.Add(head);
        var grid = new DataGrid
        {
            ItemsSource = rows, IsReadOnly = true, AutoGenerateColumns = false, CanUserSortColumns = true,
            HeadersVisibility = DataGridHeadersVisibility.Column,
        };
        grid.Columns.Add(new DataGridTextColumn { Header = "Severity", Binding = new System.Windows.Data.Binding(nameof(InspectRow.Severity)) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Hair (meshes\\...)", Binding = new System.Windows.Data.Binding(nameof(InspectRow.Hair)) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Check", Binding = new System.Windows.Data.Binding(nameof(InspectRow.Check)) });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "What was found", Binding = new System.Windows.Data.Binding(nameof(InspectRow.Detail)), Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            ElementStyle = new Style(typeof(TextBlock)) { Setters = { new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap) } },
        });
        panel.Children.Add(grid);
        Content = panel;
    }
}
