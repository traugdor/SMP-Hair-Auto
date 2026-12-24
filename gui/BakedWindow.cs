using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace SmpHairAuto;

/// <summary>One hair baked into an NPC's face (no mesh of it exists anywhere), as a row of the Include / Exclude lists.</summary>
public sealed class BakedItem : INotifyPropertyChanged
{
    public string Key { get; init; } = "";
    public string Npc { get; init; } = "";
    public string Hair { get; init; } = "";
    public string Origin { get; init; } = "";
    public string Model { get; init; } = "";
    public string Status { get; init; } = "";
    public bool Locked { get; init; }
    public bool DefaultInclude { get; init; }

    private string _result = "";
    /// <summary>Outcome of the last run (converted / skipped / error ...).</summary>
    public string Result { get => _result; set { _result = value; PropertyChanged?.Invoke(this, new(nameof(Result))); } }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>One row of the engine's baked-scan report.</summary>
public sealed class BakedScanRow
{
    public string Key { get; set; } = "";
    public string Npc { get; set; } = "";
    public string Hair { get; set; } = "";
    public string Origin { get; set; } = "";
    public string Model { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Locked { get; set; }
    public bool DefaultInclude { get; set; }
}

/// <summary>
/// The window for hair that is baked into an NPC's face but exists as no mesh anywhere (the main scan cannot see it). Same Include / Exclude lists as
/// the main window: Scan finds the baked hairs, Convert cuts the included ones out of their NPCs' faces, converts them to SMP and bakes them back,
/// and writes SMPHairAutoBakedOverrides.esp into the output mod. Everything is done by smp-hair-tool.exe, as in the main window.
/// </summary>
public sealed class BakedWindow : Window
{
    private readonly Settings _settings;
    private readonly Func<List<string>> _sourceArgs;
    private readonly Func<List<string>> _convertArgs;
    private readonly string _engine;
    private readonly string _reports;
    private ObservableCollection<BakedItem> _include = [];
    private ObservableCollection<BakedItem> _exclude = [];
    private readonly DataGrid _includeGrid = NewGrid(), _excludeGrid = NewGrid();
    private readonly TextBox _search = new() { Width = 320 };
    private readonly TextBlock _counts = new() { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = App.Res("DimBrush") };
    private readonly CheckBox _short = new() { Content = "Convert short hairs", Margin = new Thickness(0, 0, 16, 0), ToolTip = "Off: short hair (under 30 units, rigged strand by strand) is skipped, except hairs you moved to Include by hand. Short-hair results may need the weights fine-tuned in Outfit Studio." };
    private readonly CheckBox _stress = new() { Content = "Run stress test (short hair)", Margin = new Thickness(0, 0, 16, 0) };
    private readonly CheckBox _cores = new() { Content = "Use all CPU cores (parallel)", Margin = new Thickness(0, 0, 16, 0), ToolTip = "Converts one hair per CPU core at the same time. The PC can become sluggish until it finishes." };
    private readonly Button _scanButton = new() { Content = "Scan for baked hairs", FontWeight = FontWeights.SemiBold };
    private readonly Button _convertButton = new() { Content = "Convert included", FontWeight = FontWeights.SemiBold, IsEnabled = false };
    private readonly Button _cancelButton = new() { Content = "Cancel", IsEnabled = false };
    private readonly ProgressBar _progress = new() { Height = 18, Minimum = 0, Maximum = 1 };
    private readonly TextBlock _progressText = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
    private readonly TextBox _log = new() { IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 11, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 6, 0, 0) };
    private readonly EngineRunner _runner;
    private readonly LogBox _logBox;
    private readonly System.Windows.Threading.DispatcherTimer _searchTimer;
    private Dictionary<string, BakedItem> _byKey = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A job of this window itself (reading the scan) is going.</summary>
    private bool _busy;
    private (int Converted, int Skipped, int Errors)? _done;

    private static DataGrid NewGrid() => new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, SelectionMode = DataGridSelectionMode.Extended, HeadersVisibility = DataGridHeadersVisibility.Column,
        GridLinesVisibility = DataGridGridLinesVisibility.None, 
    };

    public BakedWindow(Settings settings, Func<List<string>> sourceArgs, Func<List<string>> convertArgs, string engine, string reportsDir)
    {
        _settings = settings; _sourceArgs = sourceArgs; _convertArgs = convertArgs; _engine = engine; _reports = reportsDir;
        Style = (Style)Application.Current.FindResource("AppWindow");
        Title = $"SMP Hair Auto {MainWindow.Version} - baked hairs";
        Width = 1200; Height = 820; MinWidth = 900; MinHeight = 560;
        _short.IsChecked = settings.BakedConvertShort; _stress.IsChecked = settings.BakedStress; _cores.IsChecked = settings.BakedParallel;

        var root = new DockPanel { Margin = new Thickness(10) };
        var head = new TextBlock
        {
            Text = "Some NPC hair is baked into the NPC's face file and has no hair mesh anywhere (the head part points at a NIF that is in no mod, no archive and no game folder), so " +
                   "the main scan never finds it. Scan finds those hairs through the NPCs' head parts and faces. Convert cuts each included hair out of its own NPC's face, " +
                   "converts it to SMP and bakes it back into that face (every NPC gets its own copy), and writes SMPHairAutoBakedOverrides.esp. " +
                   "Put the output mod BELOW your NPC and hair mods, and enable SMPHairAutoBakedOverrides.esp last in the load order.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
        };
        var warn = new TextBlock
        {
            Text = "WARNING: THIS FEATURE IS VERY EXPERIMENTAL AND MAY HAVE UNPREDICTABLE RESULTS.",
            FontWeight = FontWeights.Bold, Foreground = App.Res("BadBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6),
        };
        DockPanel.SetDock(warn, Dock.Top); root.Children.Add(warn);
        DockPanel.SetDock(head, Dock.Top); root.Children.Add(head);

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var b in new[] { _scanButton, _convertButton, _cancelButton }) { b.Padding = new Thickness(10, 3, 10, 3); b.Margin = new Thickness(4, 0, 0, 0); buttons.Children.Add(b); }
        DockPanel.SetDock(buttons, Dock.Right); bar.Children.Add(buttons);
        var options = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        options.Children.Add(_short); options.Children.Add(_stress); options.Children.Add(_cores);
        bar.Children.Add(options);
        DockPanel.SetDock(bar, Dock.Top); root.Children.Add(bar);

        var progress = new Grid { Height = 190 };
        progress.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        progress.RowDefinitions.Add(new RowDefinition());
        var pg = new Grid(); pg.Children.Add(_progress); pg.Children.Add(_progressText);
        progress.Children.Add(pg);
        Grid.SetRow(_log, 1); progress.Children.Add(_log);
        DockPanel.SetDock(progress, Dock.Bottom); root.Children.Add(progress);

        var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        searchRow.Children.Add(new TextBlock { Text = "Search", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        searchRow.Children.Add(_search); searchRow.Children.Add(_counts);
        DockPanel.SetDock(searchRow, Dock.Top); root.Children.Add(searchRow);

        var lists = new Grid();
        lists.ColumnDefinitions.Add(new ColumnDefinition()); lists.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); lists.ColumnDefinitions.Add(new ColumnDefinition());
        lists.Children.Add(ListPanel("Include (will be converted)", _includeGrid, "Status"));
        var mid = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        var toExclude = new Button { Content = "Exclude →", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 0, 8) };
        var toInclude = new Button { Content = "← Include", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 0, 24) };
        var reset = new Button { Content = "Reset to defaults", FontSize = 11, Padding = new Thickness(10, 3, 10, 3) };
        mid.Children.Add(toExclude); mid.Children.Add(toInclude); mid.Children.Add(reset);
        Grid.SetColumn(mid, 1); lists.Children.Add(mid);
        var right = ListPanel("Exclude (left alone)", _excludeGrid, "Why");
        Grid.SetColumn(right, 2); lists.Children.Add(right);
        root.Children.Add(lists);
        Content = root;

        _logBox = new LogBox(_log);
        _runner = new EngineRunner(Dispatcher, engine, MainWindow.Version, Append, ApplyStatus);
        EngineRunner.AnyRunningChanged += UpdateCounts;
        Closed += (_, _) => EngineRunner.AnyRunningChanged -= UpdateCounts;
        _searchTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); CollectionViewSource.GetDefaultView(_include).Refresh(); CollectionViewSource.GetDefaultView(_exclude).Refresh(); };
        BindLists();
        _search.TextChanged += (_, _) => { _searchTimer.Stop(); _searchTimer.Start(); };
        toExclude.Click += (_, _) => Move(_includeGrid.SelectedItems.Cast<BakedItem>(), include: false);
        toInclude.Click += (_, _) => Move(_excludeGrid.SelectedItems.Cast<BakedItem>(), include: true);
        _includeGrid.MouseDoubleClick += (_, _) => Move(_includeGrid.SelectedItems.Cast<BakedItem>(), include: false);
        _excludeGrid.MouseDoubleClick += (_, _) => Move(_excludeGrid.SelectedItems.Cast<BakedItem>(), include: true);
        reset.Click += (_, _) => Reset();
        _scanButton.Click += async (_, _) => await Scan();
        _convertButton.Click += async (_, _) => await ConvertIncluded();
        _cancelButton.Click += (_, _) =>
        {
            switch (_runner.RequestCancel())
            {
                case CancelOutcome.Requested:
                    _cancelButton.Content = "Stop now";
                    Append("Cancel requested: the hair in progress is finished, what is converted is baked and the plugin is written for it. Press \"Stop now\" to end smp-hair-tool.exe immediately.");
                    break;
                case CancelOutcome.Stopped:
                    Append("Stopped: smp-hair-tool.exe was ended.");
                    break;
            }
        };
        _short.Click += (_, _) =>
        {
            if (_short.IsChecked != true) return;
            if (MessageBox.Show(this, "Short hairs (under 30 units, rigged strand by strand) will be converted too.\n\nShort hairs are a known weak spot: their results may need the weights fine-tuned by hand in Outfit Studio.\n\nConvert short hairs?",
                    "SMP Hair Auto", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) _short.IsChecked = false;
        };
        _cores.Click += (_, _) =>
        {
            if (_cores.IsChecked != true) return;
            if (MessageBox.Show(this, $"Parallel conversion uses all {Environment.ProcessorCount} CPU cores, one hair per core.\n\nWARNING: your PC can become sluggish or unusable until the conversion finishes.\n\nUse all CPU cores?",
                    "SMP Hair Auto", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) _cores.IsChecked = false;
        };
        Closing += Window_Closing;
        UpdateCounts();
    }

    private static DockPanel ListPanel(string title, DataGrid grid, string statusHeader)
    {
        var p = new DockPanel();
        var t = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(t, Dock.Top); p.Children.Add(t);
        grid.Columns.Add(new DataGridTextColumn { Header = "NPC", Binding = new Binding(nameof(BakedItem.Npc)), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Hair", Binding = new Binding(nameof(BakedItem.Hair)), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Mod / plugin", Binding = new Binding(nameof(BakedItem.Origin)), Width = new DataGridLength(1.5, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = statusHeader, Binding = new Binding(nameof(BakedItem.Status)), Width = new DataGridLength(2.5, DataGridLengthUnitType.Star) });
        if (statusHeader == "Status") grid.Columns.Add(new DataGridTextColumn { Header = "Last run", Binding = new Binding(nameof(BakedItem.Result)), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        p.Children.Add(grid);
        return p;
    }

    private bool Matches(object o)
    {
        string q = _search.Text.Trim();
        return q.Length == 0 || o is BakedItem h && (h.Npc.Contains(q, StringComparison.OrdinalIgnoreCase) || h.Hair.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                                      h.Origin.Contains(q, StringComparison.OrdinalIgnoreCase) || h.Status.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private bool Busy => _busy || EngineRunner.AnyRunning;

    private void UpdateCounts()
    {
        _counts.Text = $"{_include.Count} included, {_exclude.Count} excluded";
        bool idle = !Busy;
        _scanButton.IsEnabled = idle;
        _convertButton.IsEnabled = idle && _include.Count > 0;
        _cancelButton.IsEnabled = _runner.IsRunning;
        if (!_runner.IsRunning) _cancelButton.Content = "Cancel";
    }

    private void BindLists()
    {
        _includeGrid.ItemsSource = _include; _excludeGrid.ItemsSource = _exclude;
        CollectionViewSource.GetDefaultView(_include).Filter = Matches;
        CollectionViewSource.GetDefaultView(_exclude).Filter = Matches;
    }

    /// <summary>Replaces both lists at once (one binding change, not thousands of add events).</summary>
    private void SetLists(List<BakedItem> include, List<BakedItem> exclude)
    {
        _include = new ObservableCollection<BakedItem>(include);
        _exclude = new ObservableCollection<BakedItem>(exclude);
        _byKey = new Dictionary<string, BakedItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in include.Concat(exclude)) _byKey[h.Key] = h;
        BindLists();
        UpdateCounts();
    }

    private void Move(IEnumerable<BakedItem> items, bool include)
    {
        if (Busy) return;
        int locked = 0;
        var moving = new List<BakedItem>();
        foreach (var h in items.ToList())
        {
            if (include && h.Locked) { locked++; continue; }
            moving.Add(h);
            if (include == h.DefaultInclude) _settings.BakedManual.Remove(h.Key); else _settings.BakedManual[h.Key] = include;
        }
        if (moving.Count > 0)
        {
            var set = new HashSet<BakedItem>(moving);
            var from = (include ? _exclude : _include).Where(h => !set.Contains(h)).ToList();
            var to = (include ? _include : _exclude).Concat(moving).ToList();
            if (include) SetLists(to, from); else SetLists(from, to);
        }
        if (locked > 0) MessageBox.Show(this, $"{locked} hair(s) cannot be converted (see the reason in the Exclude list) and stay excluded.", "SMP Hair Auto");
        UpdateCounts();
    }

    private void Reset()
    {
        if (Busy) return;
        _settings.BakedManual.Clear();
        var all = _include.Concat(_exclude).OrderBy(h => h.Npc, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.Hair, StringComparer.OrdinalIgnoreCase).ToList();
        SetLists(all.Where(h => h.DefaultInclude).ToList(), all.Where(h => !h.DefaultInclude).ToList());
    }

    private void ApplyStatus(StatusInfo s)
    {
        _progress.IsIndeterminate = s.Indeterminate;
        _progress.Maximum = Math.Max(1, s.Max);
        if (!s.Indeterminate) _progress.Value = Math.Min(s.Value, _progress.Maximum);
        _progressText.Text = s.Text;
        _progressText.ToolTip = s.Text;
        _progressText.Foreground = s.Warn ? App.Res("WarnBrush") : App.Res("TextBrush");
    }

    private void ShowFinal(string text, bool ok)
    {
        _progress.IsIndeterminate = false;
        _progress.Maximum = 1;
        _progress.Value = ok ? 1 : 0;
        _progressText.Text = text;
        _progressText.ToolTip = text;
        _progressText.Foreground = ok ? App.Res("TextBrush") : App.Res("BadBrush");
    }

    private async Task Scan()
    {
        if (Busy) return;
        _busy = true;
        UpdateCounts();
        try
        {
            Directory.CreateDirectory(_reports);
            string json = Path.Combine(_reports, "gui-baked-scan.json");
            var args = new List<string> { "baked-scan", "--progress" };
            args.AddRange(_sourceArgs());
            args.Add("--out"); args.Add(json);
            var t0 = DateTime.UtcNow.AddSeconds(-2);
            var res = await _runner.RunAsync(args, gracefulCancel: false);
            if (!res.Started) { ShowFinal(res.Problem ?? "Could not start smp-hair-tool.exe.", false); return; }
            if (res.Problem != null) Append("WARNING: " + res.Problem);
            string failure = res.Killed ? "Scan stopped: smp-hair-tool.exe was ended before it finished."
                : res.ExitCode != 0 ? $"Scan failed (exit code {res.ExitCode}){(res.Error != null ? ": " + res.Error : "")}."
                : !res.Finished ? "Scan failed: smp-hair-tool.exe ended without reporting that the scan was complete."
                : !File.Exists(json) || File.GetLastWriteTimeUtc(json) < t0 ? "Scan failed: the scan report was not written."
                : "";
            if (failure.Length > 0) { Append(failure); ShowFinal(failure, false); return; }
            _progress.IsIndeterminate = true;
            _progressText.Text = "Reading the scan report...";
            var manual = new Dictionary<string, bool>(_settings.BakedManual, StringComparer.OrdinalIgnoreCase);
            (List<BakedItem> Inc, List<BakedItem> Exc) lists;
            try
            {
                lists = await Task.Run(() =>
                {
                    List<BakedScanRow> rows;
                    using (var fs = File.OpenRead(json))
                        rows = JsonSerializer.Deserialize<List<BakedScanRow>>(fs, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
                    var inc = new List<BakedItem>(); var exc = new List<BakedItem>();
                    foreach (var r in rows.OrderBy(r => r.Npc, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Hair, StringComparer.OrdinalIgnoreCase))
                    {
                        var item = new BakedItem { Key = r.Key, Npc = r.Npc, Hair = r.Hair, Origin = r.Origin, Model = r.Model, Status = r.Status, Locked = r.Locked, DefaultInclude = r.DefaultInclude };
                        bool include = !r.Locked && manual.TryGetValue(r.Key, out var m) ? m : r.DefaultInclude;
                        (include ? inc : exc).Add(item);
                    }
                    return (inc, exc);
                });
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                Append($"The scan report could not be read: {ex.Message}");
                ShowFinal("The scan report could not be read.", false);
                return;
            }
            SetLists(lists.Inc, lists.Exc);
            string done = $"Scan done: {_include.Count} baked hairs to convert, {_exclude.Count} left alone.";
            Append(done);
            ShowFinal(done, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string msg = $"A file or folder could not be used: {ex.Message}. If it is in the data folder, pick another one in the main window (Change..., then Change... next to Data folder).";
            Append("ERROR: " + msg);
            ShowFinal(msg, false);
        }
        finally { _busy = false; UpdateCounts(); }
    }

    private async Task ConvertIncluded()
    {
        if (Busy || _include.Count == 0) return;
        _busy = true;
        UpdateCounts();
        try
        {
            Directory.CreateDirectory(_reports);
            string list = ListFiles.PathFor("gui-baked-list.txt");
            var items = _include.ToList();
            File.WriteAllLines(list, items.Select(h => h.Key));
            foreach (var h in items) h.Result = "queued";
            var args = new List<string> { "baked-convert", "--list", list, "--progress", "--stdin-cancel" };
            args.AddRange(_sourceArgs());
            args.AddRange(_convertArgs());
            if (_short.IsChecked != true)
            {
                string always = ListFiles.PathFor("gui-baked-always-convert.txt");
                File.WriteAllLines(always, _settings.BakedManual.Where(kv => kv.Value).Select(kv => kv.Key));
                args.Add("--no-short-hair"); args.Add("--always-convert"); args.Add(always);
                Append("Short hairs are skipped (tick \"Convert short hairs\" to convert them); hairs you moved to Include by hand are converted.");
            }
            if (_stress.IsChecked == true) args.Add("--stress-test");
            if (_cores.IsChecked == true) { args.Add("--parallel"); Append($"Converting on all {Environment.ProcessorCount} CPU cores: the PC may be sluggish or unusable until the conversion finishes."); }
            _done = null;
            var res = await _runner.RunAsync(args, gracefulCancel: true, OnEvent);
            if (!res.Started) { ShowFinal(res.Problem ?? "Could not start smp-hair-tool.exe.", false); foreach (var h in items) h.Result = ""; return; }
            if (res.Problem != null) Append("WARNING: " + res.Problem);
            // A hair the engine never reported on does not keep saying "queued" / "converting...".
            int unresolved = 0;
            foreach (var h in items)
                if (h.Result is "queued" or "converting...")
                {
                    unresolved++;
                    h.Result = res.Cancelled ? "not converted (stopped before it was reached)" : "no result (the engine ended before reaching it)";
                }
            foreach (var h in items) if (h.Result == "converted, baking...") h.Result = res.Finished && !res.Killed ? "converted and baked" : "converted (the run was stopped before baking finished)";
            string final = res.Killed ? "Stopped: smp-hair-tool.exe was ended before it finished; run Convert again to finish."
                : _done is not { } c ? (res.ExitCode == 0 ? "smp-hair-tool.exe ended without reporting a result: check the log." : $"smp-hair-tool.exe stopped (exit code {res.ExitCode}){(res.Error != null ? ": " + res.Error : "")}.")
                : $"Done: {c.Converted} converted, {c.Skipped} skipped, {c.Errors} errors" + (res.Cancelled ? " - stopped early" : unresolved > 0 ? $" - {unresolved} without a result" : "") + (res.ExitCode > 1 ? $" (exit code {res.ExitCode})" : "");
            ShowFinal(final, res.ExitCode == 0 && res.Finished && !res.Cancelled && unresolved == 0);
            Append(final);
            Append("Enable the output mod and SMPHairAutoBakedOverrides.esp in MO2 (the plugin last, the output mod BELOW your NPC and hair mods), or install the output folder as a mod in Vortex.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string msg = $"A file or folder could not be used: {ex.Message}. If it is in the data folder, pick another one in the main window (Change..., then Change... next to Data folder).";
            Append("ERROR: " + msg);
            ShowFinal(msg, false);
        }
        finally { _busy = false; UpdateCounts(); }
    }

    private BakedItem? Find(string? key) => key != null && _byKey.TryGetValue(key, out var h) ? h : null;

    /// <summary>The engine's events: the lists and the log (the status bar is the runner's).</summary>
    private void OnEvent(string kind, JsonElement ev)
    {
        switch (kind)
        {
            case "baked-hair":
                if (Find(EngineRunner.Str(ev, "Hair")) is { } h) h.Result = "converting...";
                break;
            case "baked-result":
                if (Find(EngineRunner.Str(ev, "Hair")) is { } r)
                {
                    string status = EngineRunner.Str(ev, "Status") ?? "", detail = EngineRunner.Str(ev, "Detail") ?? "";
                    r.Result = status == "converted" ? "converted, baking..." : $"{status}: {detail}";
                }
                break;
            case "npc-start": Append($"Baking into {EngineRunner.Int(ev, "Total")} NPC face(s)."); break;
            case "cancelled": Append("Cancelled: the hairs converted so far are baked into their faces; the plugin was written for them."); break;
            case "baked-done":
                _done = (EngineRunner.Int(ev, "Converted"), EngineRunner.Int(ev, "Skipped"), EngineRunner.Int(ev, "Errors"));
                Append($"Done: {_done.Value.Converted} converted, {_done.Value.Skipped} skipped, {_done.Value.Errors} errors." +
                       (EngineRunner.Str(ev, "Report") is { } rp ? $" Report: {rp}" : ""));
                break;
        }
    }

    private void Append(string line) => _logBox.Append(line);

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_runner.IsRunning && MessageBox.Show(this, "A job is running. Stop it and close?", "SMP Hair Auto", MessageBoxButton.YesNo) != MessageBoxResult.Yes) { e.Cancel = true; return; }
        if (!_runner.IsRunning && _busy) { MessageBox.Show(this, "Still reading the scan; close when it has finished.", "SMP Hair Auto"); e.Cancel = true; return; }
        _runner.Kill();
        _settings.BakedConvertShort = _short.IsChecked == true; _settings.BakedStress = _stress.IsChecked == true; _settings.BakedParallel = _cores.IsChecked == true;
        try { _settings.Save(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
