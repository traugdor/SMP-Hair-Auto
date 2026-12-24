using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace SmpHairAuto;

/// <summary>
/// Front end only: every scan and conversion is done by smp-hair-tool.exe (next to this exe), which this window starts and
/// reads (through <see cref="EngineRunner"/>). The window keeps the Include / Exclude lists and the settings.
/// Nothing slow runs on the user-interface thread: the engine's output is queued and handled in short slices, and reading the scan,
/// building the lists, checking folders and moving the data folder run on worker threads (the status bar says what is going on).
/// </summary>
public partial class MainWindow : Window
{
    private Settings _settings = Settings.Load();
    private ObservableCollection<HairItem> _include = [];
    private ObservableCollection<HairItem> _exclude = [];
    private Dictionary<string, HairItem> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Mo2.Instance? _mo2 = Mo2.Detect();
    private readonly EngineRunner _engine;
    private readonly LogBox _log;
    private readonly DispatcherTimer _searchTimer;
    /// <summary>A job of the window itself is going (loading the last scan, moving the data folder, checking the output): nothing else may start.</summary>
    private bool _busy;

    private static string Engine => Path.Combine(AppContext.BaseDirectory, "smp-hair-tool.exe");
    /// <summary>The app's version (1.0.0).</summary>
    public static string Version => (typeof(MainWindow).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "").Split('+')[0];

    private static string ReportsDir => DataLocation.Reports;

    private bool Busy => _busy || EngineRunner.AnyRunning;

    public MainWindow()
    {
        InitializeComponent();
        _log = new LogBox(Log);
        _engine = new EngineRunner(Dispatcher, Engine, Version, Append, ApplyStatus);
        EngineRunner.AnyRunningChanged += UpdateButtons;
        Closed += (_, _) => EngineRunner.AnyRunningChanged -= UpdateButtons;
        // Typing in the search box filters after a short pause, not on every key (thousands of rows).
        _searchTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); CollectionViewSource.GetDefaultView(_include).Refresh(); CollectionViewSource.GetDefaultView(_exclude).Refresh(); };
        BindLists();

        foreach (var p in _mo2?.Profiles ?? []) Profile.Items.Add(p);
        ApplySettings();
        bool fromMo2 = _mo2?.FromMo2 == true;
        DetectedText.Text = _mo2 != null
            ? $"Started from Mod Organizer 2 ({_mo2.BaseDir}). Hair is read from the mods folder (enabled mods of the profile) plus the game's BSA archives; nothing in your mods is changed. Put the output mod folder inside the mods folder and enable it in MO2 (and SMP Hair Auto.esp) after converting."
            : "Not started from MO2: pick your MO2 mods folder, or a Data folder (Vortex deploys into the game's Data folder).";
        if (Mo2.DetectError != null) Append($"Note: MO2 could not be detected ({Mo2.DetectError}); pick the folders by hand.");
        if (fromMo2)
        {
            // Everything is detected: one line, and the fields only on "Change..."; the Vortex row does not apply.
            SummaryPanel.Visibility = Visibility.Visible;
            FieldsGrid.Visibility = Visibility.Collapsed;
            DataMode.Visibility = DataDir.Visibility = DataBrowse.Visibility = Visibility.Collapsed;
            OutputLabel.Visibility = OutputDir.Visibility = OutputBrowse.Visibility = OutputOpen.Visibility = Visibility.Collapsed;
        }
        if (!File.Exists(Engine)) Append($"ERROR: {Engine} not found. Keep SMPHairAuto.exe next to smp-hair-tool.exe.");
        Title = $"SMP Hair Auto {Version}";
        BannerSub.Text = $"PROCEDURAL SMP PHYSICS FOR SKYRIM HAIR  ·  {Version}";
        UpdateCounts();
        ShowDataLocation();
        Loaded += async (_, _) =>
        {
            CheckSetup(startup: true);
            if (await Task.Run(EngineProblem) is { } problem) { Append("ERROR: " + problem); MessageBox.Show(this, problem, "SMP Hair Auto", MessageBoxButton.OK, MessageBoxImage.Warning); }
            await LoadLastScanAsync();
        };
    }

    /// <summary>Puts the loaded settings into the window's fields.</summary>
    private void ApplySettings()
    {
        // Started from MO2, MO2's own folders and selected profile win (the mods folder may have moved since the last run);
        // otherwise the saved settings, then any MO2 instance found on this PC.
        bool fromMo2 = _mo2?.FromMo2 == true;
        ModsDir.Text = (fromMo2 ? _mo2!.ModsDir : _settings.ModsDir ?? _mo2?.ModsDir) ?? "";
        DataDir.Text = _settings.DataDir is { Length: > 0 } dd ? dd : Mo2.GameDataDir() ?? "";
        DataMode.IsChecked = !fromMo2 && _settings.SourceMode == "data";
        ModsMode.IsChecked = !DataMode.IsChecked == true;
        Profile.Text = (fromMo2 ? _mo2!.SelectedProfile ?? _settings.Profile : _settings.Profile ?? _mo2?.SelectedProfile) ?? "";
        // A saved output folder whose parent no longer exists (the mods folder moved) falls back to <mods>\SMP Hair Auto.
        string? savedOut = _settings.OutputDir is { Length: > 0 } so && Directory.Exists(Path.GetDirectoryName(so)) ? so : null;
        OutputDir.Text = savedOut ?? (ModsDir.Text.Length > 0 ? Path.Combine(ModsDir.Text, "SMP Hair Auto") : "");
        EnabledOnly.IsChecked = _settings.EnabledOnly;
        ReadBsa.IsChecked = _settings.ReadBsa;
        Overwrite.IsChecked = _settings.Overwrite;
        StressTest.IsChecked = _settings.StressTest;
        SkseXml.IsChecked = _settings.SkseXml;
        UseAllCores.IsChecked = _settings.UseAllCores;
        ConvertShort.IsChecked = _settings.ConvertShortHairs;
        NpcFaces.IsChecked = _settings.NpcFaces;
        NpcWigs.IsChecked = _settings.NpcWigs;
        CheckpointOn.IsChecked = _settings.Checkpoint;
        CheckpointN.Text = Math.Max(1, _settings.CheckpointEvery).ToString();
        if (fromMo2)
        {
            // Under MO2 the output is always <mods>\SMP Hair Auto.
            OutputDir.Text = Path.Combine(ModsDir.Text, "SMP Hair Auto");
            SummaryText.Text = $"Using MO2: {ModsDir.Text}, profile {(Profile.Text.Length > 0 ? Profile.Text : "(none)")}  →  output {OutputDir.Text}";
        }
    }

    // ---------------- status bar and buttons ----------------

    /// <summary>The status bar, as the runner builds it from the engine's events.</summary>
    private void ApplyStatus(StatusInfo s)
    {
        Progress.IsIndeterminate = s.Indeterminate;
        Progress.Maximum = Math.Max(1, s.Max);
        if (!s.Indeterminate) Progress.Value = Math.Min(s.Value, Progress.Maximum);
        ProgressText.Text = s.Text;
        ProgressText.ToolTip = s.Text;
        ProgressText.Foreground = s.Warn ? App.Res("WarnBrush") : App.Res("TextBrush");
    }

    /// <summary>The end of a job, in words: the bar is full when it went well, empty when it did not.</summary>
    private void ShowFinal(string text, bool ok)
    {
        Progress.IsIndeterminate = false;
        Progress.Maximum = 1;
        Progress.Value = ok ? 1 : 0;
        ProgressText.Text = text;
        ProgressText.ToolTip = text;
        ProgressText.Foreground = ok ? App.Res("TextBrush") : App.Res("BadBrush");
    }

    /// <summary>A job of the window itself (no engine): the bar moves without a count, the text says what it is doing.</summary>
    private void ShowWorking(string text)
    {
        Progress.IsIndeterminate = true;
        ProgressText.Text = text;
        ProgressText.ToolTip = text;
        ProgressText.Foreground = App.Res("TextBrush");
    }

    private void UpdateButtons()
    {
        bool idle = !Busy && !RunBlocked;
        ScanButton.IsEnabled = idle;
        RewriteButton.IsEnabled = idle;
        InspectButton.IsEnabled = idle;
        ConvertButton.IsEnabled = idle && _include.Count > 0;
        CancelButton.IsEnabled = _engine.IsRunning;
        if (!_engine.IsRunning) CancelButton.Content = "Cancel";
    }

    /// <summary>Checks that a job may start and takes the window for it (every handler that starts one ends with <see cref="EndJob"/>).</summary>
    private bool BeginJob()
    {
        if (RunBlocked) { MessageBox.Show(this, BlockedText, "SMP Hair Auto"); return false; }
        if (Busy) { MessageBox.Show(this, "Wait for the running job to finish first.", "SMP Hair Auto"); return false; }
        _busy = true;
        UpdateButtons();
        return true;
    }

    private void EndJob()
    {
        _busy = false;
        UpdateButtons();
    }

    private void BindLists()
    {
        IncludeGrid.ItemsSource = _include;
        ExcludeGrid.ItemsSource = _exclude;
        CollectionViewSource.GetDefaultView(_include).Filter = Matches;
        CollectionViewSource.GetDefaultView(_exclude).Filter = Matches;
    }

    /// <summary>Replaces both lists at once (one binding change, not thousands of add events).</summary>
    private void SetLists(List<HairItem> include, List<HairItem> exclude)
    {
        _include = new ObservableCollection<HairItem>(include);
        _exclude = new ObservableCollection<HairItem>(exclude);
        _byKey = new Dictionary<string, HairItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in include.Concat(exclude)) _byKey[h.Key] = h;
        BindLists();
        UpdateCounts();
    }

    /// <summary>The output mod: "SMP Hair Auto" inside the mods folder in mods mode, otherwise the output folder field.</summary>
    private string OutModDir() => ModsMode.IsChecked == true ? Path.Combine(ModsDir.Text, "SMP Hair Auto") : OutputDir.Text.Trim();

    // ---------------- the last scan ----------------

    private static readonly JsonSerializerOptions ScanJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Reads gui-scan.json (on a worker thread; it can be megabytes).</summary>
    private static ScanFile? ReadScan(string file)
    {
        using var fs = File.OpenRead(file);
        return JsonSerializer.Deserialize<ScanFile>(fs, ScanJson);
    }

    /// <summary>
    /// Fills the lists from the scan the Scan button saved last time (gui-scan.json in the reports folder), without scanning again.
    /// Only when nothing is blocked and that scan was made of the same mods/Data folder; otherwise the lists stay empty.
    /// Reading the file and checking which hairs are already converted happen on a worker thread.
    /// </summary>
    private async Task LoadLastScanAsync()
    {
        if (RunBlocked || Busy) return;
        string file = Path.Combine(ReportsDir, "gui-scan.json");
        string srcText = DataMode.IsChecked == true ? DataDir.Text : ModsDir.Text;
        string outMod = OutModDir();
        _busy = true;
        UpdateButtons();
        ShowWorking("Loading the last scan...");
        try
        {
            var scan = await Task.Run(() =>
            {
                try
                {
                    if (!File.Exists(file)) return null;
                    var s = ReadScan(file);
                    string src = Path.TrimEndingDirectorySeparator(Path.GetFullPath(srcText));
                    if (s == null || s.Root is not { Length: > 0 } scanned
                        || !Path.TrimEndingDirectorySeparator(Path.GetFullPath(scanned)).Equals(src, StringComparison.OrdinalIgnoreCase) || s.Nifs.Count == 0) return null;
                    // The output mod may have changed since the scan (converted, reverted): a hair is converted exactly when the output holds its mesh.
                    if (outMod.Length > 0)
                        foreach (var n in s.Nifs) n.ConvertedByTool = File.Exists(Path.Combine(outMod, n.MeshPath));
                    return s;
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
            });
            if (scan == null) return;
            await FillAsync(scan, quiet: true);
            Append($"Loaded the last scan ({File.GetLastWriteTime(file):yyyy-MM-dd HH:mm}, {_include.Count + _exclude.Count} hairs).");
        }
        finally
        {
            ProgressText.Text = "";
            Progress.IsIndeterminate = false;
            EndJob();
        }
    }

    /// <summary>The data folder (settings, cache, reports, logs) has not been confirmed yet: nothing runs until the user picks one.</summary>
    private bool _needLocation;

    /// <summary>Nothing may run: the converter is not blacklisted in MO2, or the data folder has not been confirmed.</summary>
    private bool RunBlocked => _blocked || _needLocation;

    private string BlockedText => _needLocation ? LocationMessage : BlacklistSteps;

    private const string LocationMessage =
        "The folder where SMP Hair Auto keeps its settings, cache, reports and logs has to be confirmed first. " +
        "Click Change..., then Change... next to \"Data folder\", pick a folder and the existing files are moved there.";

    private void ShowDataLocation()
    {
        AppDataDir.Text = DataLocation.Display;
        _needLocation = !DataLocation.Confirmed;
        LocationWarning.Visibility = _needLocation ? Visibility.Visible : Visibility.Collapsed;
        if (_needLocation)
        {
            LocationWarning.Text = "The location for this app's settings, cache, reports and logs needs to be confirmed. The app will not run until it is set: " +
                                   "click Change..., then Change... next to \"Data folder\" and pick the folder. Existing files are moved there.";
            // The Data folder row is in the fields: show them even when MO2 was detected.
            SummaryPanel.Visibility = Visibility.Collapsed;
            FieldsGrid.Visibility = Visibility.Visible;
        }
        UpdateButtons();
    }

    /// <summary>
    /// Moves everything the app keeps to the picked folder. The move can be gigabytes (the BSA hair cache), so it runs on a worker thread
    /// while the status bar says so; nothing else may start meanwhile.
    /// </summary>
    private async void BrowseAppData_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) { MessageBox.Show(this, "Wait for the running job to finish first.", "SMP Hair Auto"); return; }
        if (Pick(DataLocation.Confirmed ? Path.GetDirectoryName(DataLocation.Root!) ?? "" : "") is not { } parent) return;
        // The baked-hairs window holds the settings and the reports folder of the current place, and saves them when it closes.
        _baked?.Close();
        _busy = true;
        UpdateButtons();
        try
        {
            // Not before a folder is confirmed: the fields may still hold defaults, and the chosen folder may have settings of its own.
            if (DataLocation.Confirmed) SaveSettings();
            string target = DataLocation.TargetFor(parent);
            bool existing = !string.Equals(target, DataLocation.Root, StringComparison.OrdinalIgnoreCase)
                            && Settings.Read(Path.Combine(target, "settings.json")) != null;
            ShowWorking("Moving the data folder (settings, cache, reports and logs)...");
            string? error = await Task.Run(() => DataLocation.MoveTo(parent));
            if (error != null)
            {
                ShowFinal("The data folder was not changed.", false);
                MessageBox.Show(this, "The data folder was not changed: " + error, "SMP Hair Auto", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Append($"Data folder: {DataLocation.Root} (settings, cache, reports and logs were moved there; nothing is left in the old places).");
            if (existing)
            {
                _settings = Settings.Load();
                ApplySettings();
                SetLists([], []);
                Append("That folder already had settings: they are loaded and were not changed.");
            }
            else SaveSettings();
            if (DataLocation.SetAside is { } aside) Append($"Nothing was overwritten: where there were two copies of a file, the one not kept is in {aside}.");
            ShowDataLocation();
            if (_mo2?.FromMo2 == true && !_needLocation) { SummaryPanel.Visibility = Visibility.Visible; FieldsGrid.Visibility = Visibility.Collapsed; }
            ShowFinal("Data folder moved.", true);
        }
        finally { EndJob(); }
        // The last scan could not be loaded before a folder was confirmed, and a folder with its own settings has its own scan.
        if (_include.Count + _exclude.Count == 0) await LoadLastScanAsync();
    }

    private DateTime? _convertStarted;

    /// <summary>The folder exists and is another mod: not empty, not only MO2's meta.ini, and not this tool's output.</summary>
    private static bool ForeignOutput(string dir)
    {
        if (!Directory.Exists(dir) || File.Exists(Path.Combine(dir, "smp-hair-tool.json"))) return false;
        return Directory.EnumerateFileSystemEntries(dir).Any(e => !Path.GetFileName(e).Equals("meta.ini", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Where the converter says it wrote its output (from its "written" event), for <see cref="CheckOutputAsync"/>.</summary>
    private (string OutMod, string? Plugin)? _written;

    /// <summary>
    /// After converting: the window must see the plugin and the hair list in the output folder it chose. If MO2 sent files
    /// elsewhere ("Create files in mod instead of overwrite" or "Start in" set on this executable), say exactly what to change.
    /// The folder scans (MO2's overwrite folder, every mod) run on a worker thread.
    /// </summary>
    private async Task CheckOutputAsync()
    {
        string modsDir = ModsDir.Text, outputDir = OutputDir.Text;
        var mo2 = _mo2;
        var t0 = _convertStarted;
        var written = _written;
        // Files from this run that MO2 redirected: in MO2's Overwrite folder, or in another mod (its "Create files in mod" target).
        var strays = await Task.Run(() =>
        {
            var list = new List<string>();
            try
            {
                if (mo2 != null && t0 is { } start)
                {
                    string overwrite = Path.Combine(mo2.BaseDir, "overwrite");
                    if (Directory.Exists(overwrite))
                        list.AddRange(Directory.EnumerateFiles(overwrite, "*", SearchOption.AllDirectories)
                            .Where(f => File.GetLastWriteTime(f) >= start && (f.EndsWith(".nif", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                                                                              || f.EndsWith("SMP Hair Auto.esp", StringComparison.OrdinalIgnoreCase)))
                            .Take(5));
                    if (Directory.Exists(modsDir))
                        foreach (var mod in Directory.EnumerateDirectories(modsDir))
                        {
                            if (Path.GetFullPath(mod).Equals(Path.GetFullPath(outputDir), StringComparison.OrdinalIgnoreCase)) continue;
                            foreach (var name in new[] { "SMP Hair Auto.esp", "smp-hair-tool-hairs.json" })
                                if (File.Exists(Path.Combine(mod, name)) && File.GetLastWriteTime(Path.Combine(mod, name)) >= start) list.Add(Path.Combine(mod, name));
                        }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return list;
        });
        if (strays.Count > 0)
        {
            string strayMsg = "Some files of this conversion were written outside the output mod (MO2 redirected them):\n  " + string.Join("\n  ", strays.Take(6)) +
                         "\n\nIn MO2's executables list (gears icon), select SMP Hair Auto and untick \"Create files in mod instead of overwrite\" and empty " +
                         "\"Start in\"; check smp-hair-tool.exe is on the Executables Blacklist. Then delete those files and convert again.";
            Append("WARNING: " + strayMsg.Replace("\n", " "));
            MessageBox.Show(this, strayMsg, "SMP Hair Auto - output check", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (written is not { } w) return;
        string chosen = Path.GetFullPath(outputDir);
        bool samePlace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(w.OutMod)).Equals(Path.TrimEndingDirectorySeparator(chosen), StringComparison.OrdinalIgnoreCase);
        bool sees = await Task.Run(() => File.Exists(Path.Combine(chosen, "SMP Hair Auto.esp")) && Directory.Exists(Path.Combine(chosen, "meshes")));
        if (samePlace && (w.Plugin == null || sees)) return;
        const string fix = "In MO2, open the executables list (gears icon), select SMP Hair Auto and make sure \"Create files in mod instead of overwrite\" is unticked " +
                           "and \"Start in\" is empty; also add smp-hair-tool.exe to Settings > Workarounds > Executables Blacklist. Then convert again.";
        string msg = $"The converter wrote to {w.OutMod}, but this window does not find SMP Hair Auto.esp and the meshes together in {chosen}. " +
                     "MO2 has probably redirected some files to another mod or to Overwrite. " + fix;
        Append("WARNING: " + msg);
        MessageBox.Show(this, msg, "SMP Hair Auto - output check", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void Change_Click(object sender, RoutedEventArgs e)
    {
        SummaryPanel.Visibility = Visibility.Collapsed;
        FieldsGrid.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Setup checks that only speak up when something is wrong: started from MO2 without smp-hair-tool.exe on MO2's executables
    /// blacklist (MO2's virtual file system can crash long conversions), and SMP Hair Auto.esp not active in the profile.
    /// </summary>
    private void CheckSetup(bool startup)
    {
        // Started inside MO2's virtual file system without smp-hair-tool.exe on MO2's Executables Blacklist: nothing may run
        // until it is fixed (the converter would run inside it too, where long runs crash and files can land in the wrong mod).
        if (startup && Mo2.Hooked() && (_mo2?.Ini is not { } ini || Mo2.Blacklist(ini) is not { } bl
                                         || !bl.Contains("smp-hair-tool.exe", StringComparer.OrdinalIgnoreCase)))
            Block();
        if (!startup && _mo2 != null && Profile.Text.Trim().Length > 0
            && Mo2.PluginActive(_mo2.ProfilesFolder, Profile.Text.Trim(), "SMP Hair Auto.esp") == false)
            Append("SETUP: SMP Hair Auto.esp is not ticked in the profile yet. In MO2 press F5, then tick SMP Hair Auto.esp in the Plugins tab, or the colliders will not load.");
    }

    /// <summary>The converter is not on MO2's Executables Blacklist: Scan, Convert and Inspect stay disabled until it is.</summary>
    private bool _blocked;

    private const string BlacklistSteps =
        "SMP Hair Auto cannot run until smp-hair-tool.exe is on Mod Organizer 2's Executables Blacklist (inside MO2's virtual " +
        "file system long conversions can crash and files can land in the wrong mod):\n\n" +
        "  1. Close SMP Hair Auto.\n" +
        "  2. In MO2: Settings > Workarounds > Executables Blacklist, add  smp-hair-tool.exe  on a line of its own, then OK.\n" +
        "  3. Start SMP Hair Auto from MO2 again (restart MO2 if this message comes back).";

    private void Block()
    {
        if (_blocked) return;
        _blocked = true;
        UpdateButtons();
        string line = "BLOCKED: add smp-hair-tool.exe to MO2's Executables Blacklist (Settings > Workarounds), then start SMP Hair Auto again.";
        SummaryText.Text = line;
        SummaryText.Foreground = App.Res("BadBrush");
        SummaryPanel.Visibility = Visibility.Visible;
        DetectedText.Text = line;
        Append(BlacklistSteps.Replace("\n\n", " ").Replace("\n", " "));
        MessageBox.Show(this, BlacklistSteps, "SMP Hair Auto - one setup step first", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ---------------- lists ----------------

    private bool Matches(object o)
    {
        string q = Search.Text.Trim();
        return q.Length == 0 || o is HairItem h && (h.MeshPath.Contains(q, StringComparison.OrdinalIgnoreCase) || h.Mod.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                                     h.Status.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void UpdateCounts()
    {
        Counts.Text = $"{_include.Count} included, {_exclude.Count} excluded";
        UpdateButtons();
    }

    /// <summary>More than this many hairs at once are moved by rebuilding both lists (one change) instead of item by item.</summary>
    private const int BulkMove = 100;

    private void Move(IEnumerable<HairItem> items, bool include)
    {
        var list = items.ToList();
        int locked = 0;
        var moving = new List<HairItem>();
        foreach (var h in list)
        {
            if (include && h.Locked) { locked++; continue; }
            moving.Add(h);
            if (include == h.DefaultInclude) _settings.Manual.Remove(h.Key); else _settings.Manual[h.Key] = include;
        }
        if (moving.Count > 0)
        {
            var from = include ? _exclude : _include;
            var to = include ? _include : _exclude;
            if (moving.Count <= BulkMove)
                foreach (var h in moving) { from.Remove(h); to.Add(h); }
            else
            {
                // Thousands of Remove / Add calls each re-lay the grid: rebuild the two lists once instead.
                var set = new HashSet<HairItem>(moving);
                var rest = from.Where(h => !set.Contains(h)).ToList();
                var grown = to.Concat(moving).ToList();
                if (include) SetLists(grown, rest); else SetLists(rest, grown);
            }
        }
        if (locked > 0) MessageBox.Show(this, $"{locked} hair(s) already have SMP physics from their own mod and stay excluded.", "SMP Hair Auto");
        UpdateCounts();
    }

    private void ToExclude_Click(object sender, RoutedEventArgs e) => Move(IncludeGrid.SelectedItems.Cast<HairItem>(), include: false);
    private void ToInclude_Click(object sender, RoutedEventArgs e) => Move(ExcludeGrid.SelectedItems.Cast<HairItem>(), include: true);
    private void IncludeGrid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => ToExclude_Click(sender, e);
    private void ExcludeGrid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => ToInclude_Click(sender, e);

    private void ExcludeMod_Click(object sender, RoutedEventArgs e)
    {
        var mods = IncludeGrid.SelectedItems.Cast<HairItem>().Select(h => h.Mod).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Move(_include.Where(h => mods.Contains(h.Mod)).ToList(), include: false);
    }

    private HairItem? Find(string? key) => key != null && _byKey.TryGetValue(key, out var h) ? h : null;

    /// <summary>The hairs chosen in the list the right-click came from (the Exclude list only when it alone has a selection).</summary>
    private List<HairItem> PickedHairs()
    {
        var grid = ExcludeGrid.SelectedItems.Count > 0 && IncludeGrid.SelectedItems.Count == 0 ? ExcludeGrid : IncludeGrid;
        return grid.SelectedItems.Cast<HairItem>().ToList();
    }

    /// <summary>
    /// Right-click "Revert Converted hair": the engine's revert command works out, from the source mods, the files a conversion writes for each
    /// selected hair (its NIF and XML, and those of its parts: hairline, braid...) and deletes them from the output mod without searching it;
    /// files that are not there are fine. The hairs also leave the hair list there. Then the hairs are marked "Manually reverted".
    /// The plugin, the SPID file and the patched NPC faces are rebuilt only by "Rewrite plugin and SPID", so the user is told to run it.
    /// A hair counts as reverted exactly when the engine reported it (its "revert" event comes after the files are deleted), so a run that
    /// was stopped half-way still marks the hairs it did revert.
    /// </summary>
    private async void Revert_Click(object sender, RoutedEventArgs e)
    {
        if (!BeginJob()) return;
        try
        {
            var picked = PickedHairs();
            if (picked.Count == 0) { MessageBox.Show(this, "Select a converted hair first.", "SMP Hair Auto"); return; }
            if (!await ValidateAsync()) return;
            if (ModsMode.IsChecked == true) OutputDir.Text = Path.Combine(ModsDir.Text, "SMP Hair Auto");
            string outMod = OutputDir.Text.Trim();
            Directory.CreateDirectory(ReportsDir);
            string list = ListFiles.PathFor("gui-revert-list.txt");
            File.WriteAllLines(list, picked.Select(h => h.Key));
            var args = new List<string> { "revert", "--list", list, "--progress" };
            args.AddRange(SourceArgs());
            if (SkseXml.IsChecked == true) { args.Add("--xml-style"); args.Add("skse"); }
            // The hairs the Scan button found are reused (the engine scans again if the mods changed since).
            string cache = Path.Combine(ReportsDir, "gui-scan.json");
            if (File.Exists(cache)) { args.Add("--scan-cache"); args.Add(cache); }
            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var res = await RunEngine(args, graceful: false, (kind, ev) =>
            {
                if (kind == "blocked") Dispatcher.BeginInvoke(Block);
                else if (kind == "revert")
                {
                    string hair = EngineRunner.Str(ev, "Hair") ?? "";
                    reported.Add(hair);
                    if (EngineRunner.Str(ev, "Error") is { } err) { failed.Add(hair); Append($"Revert failed for {hair}: {err}"); }
                }
            });
            if (!res.Started) { ShowFinal("Could not start smp-hair-tool.exe.", false); return; }
            var done = picked.Where(h => reported.Contains(h.Key) && !failed.Contains(h.Key)).ToList();
            foreach (var h in done)
            {
                h.Status = "Manually reverted";
                h.Result = "reverted";
                _settings.Reverted.Add(h.Key);
            }
            string final = res.Killed ? $"Stopped: {done.Count} of {picked.Count} hair(s) were reverted before the engine was ended."
                : res.ExitCode == 0 && res.Finished ? $"Reverted {done.Count} hair(s)."
                : res.ExitCode == 0 ? $"Reverted {done.Count} of {picked.Count} hair(s) (the engine ended without a final report)."
                : $"Revert finished with errors (exit code {res.ExitCode}): {done.Count} of {picked.Count} hair(s) reverted{(res.Error != null ? " - " + res.Error : "")}.";
            ShowFinal(final, res.ExitCode == 0 && res.Finished && done.Count == picked.Count);
            Append(final);
            if (done.Count == 0) return;
            Append($"Reverted {done.Count} hair(s): their converted NIFs and XMLs were deleted from the output mod (a file that was not there needed no change).");
            // A reverted hair that was in the Include list goes to Exclude.
            Move(done.Where(_include.Contains).ToList(), include: false);
            CollectionViewSource.GetDefaultView(_include).Refresh();
            CollectionViewSource.GetDefaultView(_exclude).Refresh();
            SaveSettings();
            if (File.Exists(Path.Combine(outMod, "SMP Hair Auto.esp")))
                MessageBox.Show(this, $"{done.Count} converted hair(s) reverted.\n\nSMP Hair Auto.esp and the SPID file still list them, and patched NPC faces still use them. " +
                                      "Click \"Rewrite plugin and SPID\" to rebuild the plugin and the SPID file without them.", "SMP Hair Auto", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Fail(ex); }
        finally { EndJob(); }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) { MessageBox.Show(this, "Wait for the running job to finish first.", "SMP Hair Auto"); return; }
        _settings.Manual.Clear();
        var all = _include.Concat(_exclude).OrderBy(h => h.Mod).ThenBy(h => h.MeshPath).ToList();
        SetLists(all.Where(h => h.DefaultInclude).ToList(), all.Where(h => !h.DefaultInclude).ToList());
    }

    // ---------------- browse ----------------

    private void BrowseMods_Click(object sender, RoutedEventArgs e) { if (Pick(ModsDir.Text) is { } d) { ModsDir.Text = d; ModsMode.IsChecked = true; } }
    private void BrowseData_Click(object sender, RoutedEventArgs e) { if (Pick(DataDir.Text) is { } d) { DataDir.Text = d; DataMode.IsChecked = true; } }
    private void BrowseOutput_Click(object sender, RoutedEventArgs e) { if (Pick(OutputDir.Text) is { } d) OutputDir.Text = d; }

    private void OpenOutput_Click(object sender, RoutedEventArgs e)
    {
        string dir = OutputDir.Text;
        Task.Run(() => Directory.Exists(dir)).ContinueWith(t =>
        {
            if (t.Status == TaskStatus.RanToCompletion && t.Result)
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private string? Pick(string start)
    {
        var dlg = new OpenFolderDialog { InitialDirectory = Directory.Exists(start) ? start : "" };
        return dlg.ShowDialog(this) == true ? dlg.FolderName : null;
    }

    // ---------------- engine ----------------

    private List<string> SourceArgs()
    {
        var a = new List<string>();
        if (DataMode.IsChecked == true) { a.Add("--data"); a.Add(DataDir.Text); }
        else
        {
            a.Add("--mods"); a.Add(ModsDir.Text);
            if (Profile.Text.Trim().Length > 0) { a.Add("--profile"); a.Add(Profile.Text.Trim()); }
            if (EnabledOnly.IsChecked == true) a.Add("--enabled-only");
        }
        if (ReadBsa.IsChecked != true) a.Add("--no-bsa");
        a.Add("--out-mod"); a.Add(OutputDir.Text);
        a.Add("--reports"); a.Add(ReportsDir);
        a.Add("--cache-dir"); a.Add(DataLocation.Cache);
        a.Add("--logs-dir"); a.Add(DataLocation.Logs);
        return a;
    }

    /// <summary>
    /// The files smp-hair-tool.exe needs are next to this exe and are of this release (an archive extracted over an older copy, or only partly,
    /// leaves the old engine behind and its options no longer match). Reads the files only; the engine is not started. Null when all is well.
    /// </summary>
    private static string? EngineProblem()
    {
        try
        {
            const string fix = " Extract the whole archive again into one folder, replacing every file (not only SMPHairAuto.exe).";
            string dir = AppContext.BaseDirectory;
            foreach (var name in new[] { "smp-hair-tool.exe", "smp-hair-tool.dll", "nifly.dll", "niflycpp.dll" })
                if (!File.Exists(Path.Combine(dir, name))) return $"{name} is missing next to SMPHairAuto.exe.{fix}";
            string? engine = FileVersionInfo.GetVersionInfo(Path.Combine(dir, "smp-hair-tool.dll")).ProductVersion?.Split('+')[0];
            if (!string.IsNullOrEmpty(engine) && !engine.Equals(Version, StringComparison.OrdinalIgnoreCase))
                return $"smp-hair-tool.exe is version {engine} but this window is {Version}; they must be from the same release.{fix}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Checks the folders (on a worker thread: a folder on a disconnected network drive would freeze the window) and saves the settings.</summary>
    private async Task<bool> ValidateAsync()
    {
        string src = DataMode.IsChecked == true ? DataDir.Text : ModsDir.Text;
        var (srcOk, engineProblem) = await Task.Run(() => (Directory.Exists(src), EngineProblem()));
        if (!srcOk) { MessageBox.Show(this, $"Folder not found: {src}", "SMP Hair Auto"); return false; }
        if (string.IsNullOrWhiteSpace(OutputDir.Text)) { MessageBox.Show(this, "Pick an output mod folder.", "SMP Hair Auto"); return false; }
        if (engineProblem != null) { Append("ERROR: " + engineProblem); MessageBox.Show(this, engineProblem, "SMP Hair Auto", MessageBoxButton.OK, MessageBoxImage.Warning); return false; }
        SaveSettings();
        return true;
    }

    /// <summary>Runs the engine through the runner, and says so if the engine and this window are not the same release.</summary>
    private async Task<EngineResult> RunEngine(List<string> args, bool graceful, Action<string, JsonElement>? onEvent)
    {
        UpdateButtons();
        var res = await _engine.RunAsync(args, graceful, onEvent);
        if (res.Started && res.Problem != null) Append("WARNING: " + res.Problem);
        return res;
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (!BeginJob()) return;
        try
        {
            if (!await ValidateAsync()) return;
            Directory.CreateDirectory(ReportsDir);
            string json = Path.Combine(ReportsDir, "gui-scan.json");
            var args = new List<string> { "scan", "--progress" };
            args.AddRange(SourceArgs());
            args.Add("--out"); args.Add(json);
            var t0 = DateTime.UtcNow.AddSeconds(-2);
            var res = await RunEngine(args, graceful: false, (kind, _) => { if (kind == "blocked") Dispatcher.BeginInvoke(Block); });
            if (!res.Started) { ShowFinal("Could not start smp-hair-tool.exe.", false); return; }
            string failure = res.Killed ? "Scan stopped: smp-hair-tool.exe was ended before it finished."
                : res.ExitCode != 0 ? $"Scan failed (exit code {res.ExitCode}){(res.Error != null ? ": " + res.Error : "")}."
                : !res.Finished ? "Scan failed: smp-hair-tool.exe ended without reporting that the scan was complete."
                : !File.Exists(json) || File.GetLastWriteTimeUtc(json) < t0 ? "Scan failed: the scan report was not written."
                : "";
            if (failure.Length > 0) { Append(failure); ShowFinal(failure, false); return; }
            ShowWorking("Reading the scan report...");
            ScanFile? scan;
            try { scan = await Task.Run(() => ReadScan(json)); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                Append($"The scan report could not be read: {ex.Message}");
                ShowFinal("The scan report could not be read.", false);
                return;
            }
            await FillAsync(scan ?? new(), quiet: false);
            ShowFinal($"Scan done: {_include.Count + _exclude.Count} hairs ({_include.Count} to convert, {_exclude.Count} left alone).", true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Fail(ex); }
        finally { EndJob(); }
    }

    /// <summary>
    /// Lists every hair that could be converted (the winning copy of each mesh; hairlines are converted with their hair).
    /// Include by default, except: already SMP (locked in Exclude), already converted by this tool, and hair-like objects
    /// that are no head part (armor hair). The lists are built on a worker thread and put in place in one step.
    /// </summary>
    private async Task FillAsync(ScanFile scan, bool quiet)
    {
        string outMod = OutModDir();
        var manual = new Dictionary<string, bool>(_settings.Manual, StringComparer.OrdinalIgnoreCase);
        var reverted = new HashSet<string>(_settings.Reverted, StringComparer.OrdinalIgnoreCase);
        var (include, exclude, forget) = await Task.Run(() => BuildLists(scan, outMod, manual, reverted));
        foreach (var key in forget) _settings.Reverted.Remove(key);
        SetLists(include, exclude);
        if (!quiet) Append($"Scan: {_include.Count} hairs to convert, {_exclude.Count} left alone.");
    }

    private static (List<HairItem> Include, List<HairItem> Exclude, List<string> Forget) BuildLists(
        ScanFile scan, string outMod, IReadOnlyDictionary<string, bool> manual, IReadOnlySet<string> reverted)
    {
        var include = new List<HairItem>();
        var exclude = new List<HairItem>();
        var forget = new List<string>();
        var shown = scan.Nifs.Where(n => n.ModEnabled != false && !n.Overridden && !n.IsHairline && n.Error == null && n.Excluded == null)
            .OrderBy(n => n.Mod, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.MeshPath, StringComparer.OrdinalIgnoreCase);
        foreach (var n in shown)
        {
            (string status, bool defaultInclude, bool locked) = n.IsSmp ? ("Already SMP", false, true)
                : n.ConvertedByTool ? ("Converted by SMP Hair Auto", false, false)
                : n.IsHeadPart == false ? ("Hair-like object (not a head part)", false, false)
                : (n.IsHdtPe ? "Ready (old HDT-PE)" : "Ready", true, false);
            // A hair reverted by hand stays "Manually reverted" until its converted NIF exists again (then it is forgotten).
            string key = $"{n.Mod}|{n.MeshPath}";
            if (!locked && reverted.Contains(key))
            {
                if (outMod.Length > 0 && File.Exists(Path.Combine(outMod, n.MeshPath))) forget.Add(key);
                else (status, defaultInclude) = ("Manually reverted", false);
            }
            var item = new HairItem { Mod = n.Mod, MeshPath = n.MeshPath, Status = status, Locked = locked, DefaultInclude = defaultInclude };
            bool inc = !locked && manual.TryGetValue(item.Key, out var m) ? m : defaultInclude;
            (inc ? include : exclude).Add(item);
        }
        return (include, exclude, forget);
    }

    /// <summary>The engine's events for a convert run (Convert included, Convert this hair): the lists and the log; the status bar is the runner's.</summary>
    private void OnConvertEvent(string kind, JsonElement ev)
    {
        switch (kind)
        {
            case "hair":
                Find(EngineRunner.Str(ev, "Hair"))?.SetResult("converting...");
                break;
            case "result":
            {
                string status = EngineRunner.Str(ev, "Status") ?? "";
                string detail = EngineRunner.Str(ev, "Detail") ?? "";
                string bones = ev.TryGetProperty("Bones", out var b) && b.ValueKind == JsonValueKind.Number ? $", {b.GetInt32()} bones" : "";
                string xsd = ev.TryGetProperty("XsdValid", out var x) && x.ValueKind == JsonValueKind.False ? ", XML INVALID" : "";
                Find(EngineRunner.Str(ev, "Hair"))?.SetResult(status == "converted" ? $"converted{bones}{xsd}" : $"{status}: {detail}");
                break;
            }
            case "npc-start":
                Append($"Patching NPC faces: {EngineRunner.Int(ev, "Total")} NPCs wear a converted hair.");
                break;
            case "npc-done":
                Append($"NPC faces: {EngineRunner.Int(ev, "Patched")} patched, {EngineRunner.Int(ev, "Skipped")} skipped, {EngineRunner.Int(ev, "Errors")} errors (details in the npc-faces report). Put the output mod BELOW your NPC/hair mods.");
                break;
            case "cancelled":
                Append("Cancelled: the hairs converted so far are kept" + (_runWritesPlugin ? ", and the plugin was written for them." : "."));
                break;
            case "blocked":
                Dispatcher.BeginInvoke(Block);
                break;
            case "written":
                _written = (EngineRunner.Str(ev, "OutMod") ?? "", EngineRunner.Str(ev, "Plugin"));
                break;
            case "done":
                _doneCounts = (EngineRunner.Int(ev, "Converted"), EngineRunner.Int(ev, "Skipped"), EngineRunner.Int(ev, "Errors"));
                Append($"Done: {_doneCounts.Value.Converted} converted, {_doneCounts.Value.Skipped} skipped, {_doneCounts.Value.Errors} errors. Report: {EngineRunner.Str(ev, "Report")}");
                break;
        }
    }

    /// <summary>The counts of the engine's final "done" event for the run in progress (null until it arrives).</summary>
    private (int Converted, int Skipped, int Errors)? _doneCounts;
    private bool _runWritesPlugin;

    /// <summary>
    /// After a convert run, brings the lists in step with what really happened: a hair the engine never reported on (it was stopped, or ended early) does not
    /// keep saying "converting..."; a hair reported converted is checked against the output mod (its NIF must be there, or MO2 sent it elsewhere);
    /// converted hairs show "Converted by SMP Hair Auto". Returns how many hairs ended without a result.
    /// </summary>
    private async Task<int> ReconcileAsync(List<HairItem> items, EngineResult res, string outMod)
    {
        int unresolved = 0;
        foreach (var h in items)
            if (h.Result is "queued" or "converting...")
            {
                unresolved++;
                h.Result = res.Cancelled ? "not converted (stopped before it was reached)" : "no result (the engine ended before reaching it)";
            }
        var converted = items.Where(h => h.Result.StartsWith("converted", StringComparison.OrdinalIgnoreCase)).ToList();
        if (outMod.Length > 0 && converted.Count > 0)
        {
            var paths = converted.Select(h => (h, Path.Combine(outMod, h.MeshPath))).ToList();
            var missing = await Task.Run(() => paths.Where(p => !File.Exists(p.Item2)).Select(p => p.h).ToList());
            if (missing.Count > 0)
            {
                foreach (var h in missing) h.Result = "reported converted, but its NIF is not in the output mod";
                Append($"WARNING: the engine reported {missing.Count} hair(s) converted, but their NIFs are not in {outMod}. MO2 may have sent them elsewhere (see the output check), or the output mod was changed during the run.");
                converted = converted.Except(missing).ToList();
            }
        }
        foreach (var h in converted) { h.Status = "Converted by SMP Hair Auto"; _settings.Reverted.Remove(h.Key); }
        if (unresolved > 0) Append($"{unresolved} hair(s) got no result from the engine (stopped or ended early); they are marked in the Last run column.");
        return unresolved;
    }

    private string ConvertFinalText(EngineResult res, int unresolved, int total)
    {
        if (res.Killed) return "Stopped: smp-hair-tool.exe was ended before it finished. The hairs converted so far are in the output mod; hairs converted since the last save are not in the plugin yet - run Convert again to finish.";
        if (_doneCounts is not { } c)
            return res.ExitCode == 0 ? "smp-hair-tool.exe ended without reporting a result: check the log."
                : $"smp-hair-tool.exe stopped (exit code {res.ExitCode}){(res.Error != null ? ": " + res.Error : "")}.";
        string text = $"Done: {c.Converted} converted, {c.Skipped} skipped, {c.Errors} errors";
        if (res.Cancelled) text += $" - stopped early, {total - c.Converted - c.Skipped - c.Errors} hair(s) not started";
        else if (unresolved > 0) text += $" - {unresolved} without a result";
        return text + (res.ExitCode > 1 ? $" (exit code {res.ExitCode})" : "");
    }

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        if (!BeginJob()) return;
        try
        {
            if (_include.Count == 0 || !await ValidateAsync()) return;
            bool claim = false;
            if (ModsMode.IsChecked == true)
            {
                // Under MO2 the output is always <mods>\SMP Hair Auto. A folder of that name that is another mod is renamed aside
                // (never deleted or overwritten), after asking.
                OutputDir.Text = Path.Combine(ModsDir.Text, "SMP Hair Auto");
                string outDir = OutputDir.Text;
                if (await Task.Run(() => ForeignOutput(outDir)))
                {
                    string aside = $"SMP Hair Auto (old {DateTime.Now:yyyy-MM-dd HH-mm})";
                    if (MessageBox.Show(this, $"The mod folder {OutputDir.Text} already holds another mod.\n\nRename it to \"{aside}\" (nothing is deleted) " +
                                              "and convert into a new SMP Hair Auto mod?", "SMP Hair Auto", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                        return;
                    claim = true;
                }
            }
            Directory.CreateDirectory(ReportsDir);
            string list = ListFiles.PathFor("gui-convert-list.txt");
            var items = _include.ToList();
            File.WriteAllLines(list, items.Select(h => h.Key));
            foreach (var h in items) h.Result = "queued";
            var args = new List<string> { "convert", "--list", list, "--progress", "--stdin-cancel" };
            args.AddRange(SourceArgs());
            if (Overwrite.IsChecked == true) args.Add("--overwrite");
            args.Add("--checkpoint-every"); args.Add(CheckpointOn.IsChecked == true ? CheckpointCount().ToString() : "0");
            if (claim) args.Add("--claim-output");
            if (SkseXml.IsChecked == true) { args.Add("--xml-style"); args.Add("skse"); }
            if (StressTest.IsChecked == true) args.Add("--stress-test");
            if (ConvertShort.IsChecked != true)
            {
                // Short hair is skipped, except hairs moved to Include by hand.
                string always = ListFiles.PathFor("gui-always-convert.txt");
                File.WriteAllLines(always, _settings.Manual.Where(kv => kv.Value).Select(kv => kv.Key));
                args.Add("--no-short-hair"); args.Add("--always-convert"); args.Add(always);
                Append("Short hairs are skipped (tick \"Convert short hairs\" to convert them); hairs you moved to Include by hand are converted.");
            }
            if (NpcFaces.IsChecked != true) args.Add("--no-npc-faces");
            else if (NpcWigs.IsChecked == true) args.Add("--npc-wigs");
            if (UseAllCores.IsChecked == true)
            {
                args.Add("--parallel");
                Append($"Converting on all {Environment.ProcessorCount} CPU cores: the PC may be sluggish or unusable until the conversion finishes.");
            }
            string outMod = OutputDir.Text.Trim();
            _written = null;
            _doneCounts = null;
            _runWritesPlugin = true;
            _convertStarted = DateTime.Now;
            var res = await RunEngine(args, graceful: true, OnConvertEvent);
            if (!res.Started) { ShowFinal("Could not start smp-hair-tool.exe.", false); return; }
            ShowWorking("Checking the result against the output mod...");
            int unresolved = await ReconcileAsync(items, res, outMod);
            SaveSettings();
            string final = ConvertFinalText(res, unresolved, items.Count);
            bool ok = res.ExitCode == 0 && res.Finished && !res.Cancelled && unresolved == 0;
            ShowFinal(final, ok);
            Append(final);
            Append("Enable the output mod and SMP Hair Auto.esp in MO2 (or install the output folder as a mod in Vortex).");
            CheckSetup(startup: false);
            await CheckOutputAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Fail(ex); }
        finally { EndJob(); }
    }

    private async void Rewrite_Click(object sender, RoutedEventArgs e)
    {
        if (!BeginJob()) return;
        try
        {
            if (!await ValidateAsync()) return;
            if (ModsMode.IsChecked == true) OutputDir.Text = Path.Combine(ModsDir.Text, "SMP Hair Auto");
            string hairList = Path.Combine(OutputDir.Text, "smp-hair-tool-hairs.json");
            if (!await Task.Run(() => File.Exists(hairList))) { MessageBox.Show(this, "The output mod has no converted hairs yet. Run Convert first.", "SMP Hair Auto"); return; }
            var args = new List<string> { "convert", "--rewrite-only", "--progress" };
            args.AddRange(SourceArgs());
            if (SkseXml.IsChecked == true) { args.Add("--xml-style"); args.Add("skse"); }
            if (NpcFaces.IsChecked != true) args.Add("--no-npc-faces");
            else if (NpcWigs.IsChecked == true) args.Add("--npc-wigs");     // the wig list is rebuilt too (no hair is converted, no face patched)
            _written = null;
            var res = await RunEngine(args, graceful: false, (kind, ev) =>
            {
                if (kind == "written") _written = (EngineRunner.Str(ev, "OutMod") ?? "", EngineRunner.Str(ev, "Plugin"));
                else if (kind == "blocked") Dispatcher.BeginInvoke(Block);
                else if (kind == "npc-done") Append($"NPC faces: {EngineRunner.Int(ev, "Patched")} patched, {EngineRunner.Int(ev, "Skipped")} skipped, {EngineRunner.Int(ev, "Errors")} errors (details in the npc-faces report).");
            });
            if (!res.Started) { ShowFinal("Could not start smp-hair-tool.exe.", false); return; }
            string final = res.Killed ? "Stopped: smp-hair-tool.exe was ended; the plugin and SPID file may be incomplete - run Rewrite again."
                : res.ExitCode == 0 && res.Finished ? "Plugin and SPID file rewritten."
                : res.ExitCode == 0 ? "smp-hair-tool.exe ended without reporting that the plugin was written: check the log."
                : $"Nothing was rewritten (exit code {res.ExitCode}){(res.Error != null ? ": " + res.Error : "")}.";
            ShowFinal(final, res.ExitCode == 0 && res.Finished);
            Append(final);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Fail(ex); }
        finally { EndJob(); }
    }

    /// <summary>
    /// Right-click "Convert this hair" (either list): converts just the selected hairs, whatever list they are in, with the Convert button's settings.
    /// Existing output is replaced, and short hair is converted because it was asked for by hand. The plugin, the SPID file and the NPC faces are
    /// left alone (--no-plugin); the user is told to click "Rewrite plugin and SPID".
    /// </summary>
    private async void ConvertThis_Click(object sender, RoutedEventArgs e)
    {
        if (!BeginJob()) return;
        try
        {
            var picked = PickedHairs();
            if (picked.Count == 0) { MessageBox.Show(this, "Select a hair first.", "SMP Hair Auto"); return; }
            int locked = picked.RemoveAll(h => h.Locked);
            if (locked > 0) MessageBox.Show(this, $"{locked} hair(s) already have SMP physics from their own mod and are not converted.", "SMP Hair Auto");
            if (picked.Count == 0) return;
            if (!await ValidateAsync()) return;
            if (ModsMode.IsChecked == true)
            {
                OutputDir.Text = Path.Combine(ModsDir.Text, "SMP Hair Auto");
                string outDir = OutputDir.Text;
                if (await Task.Run(() => ForeignOutput(outDir))) { MessageBox.Show(this, $"The mod folder {OutputDir.Text} holds another mod. Use Convert included first (it offers to rename that mod aside).", "SMP Hair Auto"); return; }
            }
            Directory.CreateDirectory(ReportsDir);
            string list = ListFiles.PathFor("gui-convert-this-list.txt");
            File.WriteAllLines(list, picked.Select(h => h.Key));
            foreach (var h in picked) h.Result = "queued";
            var args = new List<string> { "convert", "--list", list, "--progress", "--stdin-cancel", "--overwrite", "--no-plugin" };
            args.AddRange(SourceArgs());
            string cache = Path.Combine(ReportsDir, "gui-scan.json");
            if (File.Exists(cache)) { args.Add("--scan-cache"); args.Add(cache); }
            if (SkseXml.IsChecked == true) { args.Add("--xml-style"); args.Add("skse"); }
            if (StressTest.IsChecked == true) args.Add("--stress-test");
            if (ConvertShort.IsChecked != true)
            {
                // Short hair is skipped in a normal run; these hairs were asked for by hand, so they convert like the ones moved to Include.
                string always = ListFiles.PathFor("gui-always-convert.txt");
                File.WriteAllLines(always, _settings.Manual.Where(kv => kv.Value).Select(kv => kv.Key).Concat(picked.Select(h => h.Key)));
                args.Add("--no-short-hair"); args.Add("--always-convert"); args.Add(always);
            }
            string outMod = OutputDir.Text.Trim();
            _written = null;
            _doneCounts = null;
            _runWritesPlugin = false;
            _convertStarted = DateTime.Now;
            var res = await RunEngine(args, graceful: true, OnConvertEvent);
            if (!res.Started) { ShowFinal("Could not start smp-hair-tool.exe.", false); return; }
            ShowWorking("Checking the result against the output mod...");
            int unresolved = await ReconcileAsync(picked, res, outMod);
            var done = picked.Where(h => h.Status == "Converted by SMP Hair Auto").ToList();
            SaveSettings();
            string final = ConvertFinalText(res, unresolved, picked.Count);
            ShowFinal(final, res.ExitCode == 0 && res.Finished && !res.Cancelled && unresolved == 0);
            Append(final);
            if (done.Count == 0) return;
            await CheckOutputAsync();
            MessageBox.Show(this, $"{done.Count} hair(s) converted.\n\nSMP Hair Auto.esp and the SPID file have not been rebuilt: click \"Rewrite plugin and SPID\" to rebuild them.",
                "SMP Hair Auto", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Fail(ex); }
        finally { EndJob(); }
    }

    private BakedWindow? _baked;

    /// <summary>Opens the window for hair baked into NPC faces (see <see cref="BakedWindow"/>); it reads the same source and output settings as this window.</summary>
    private async void Baked_Click(object sender, RoutedEventArgs e)
    {
        if (RunBlocked) { MessageBox.Show(this, BlockedText, "SMP Hair Auto"); return; }
        if (_baked is { IsLoaded: true }) { _baked.Activate(); return; }
        if (_busy) { MessageBox.Show(this, "Wait for the running job to finish first.", "SMP Hair Auto"); return; }
        _busy = true;
        try
        {
            if (!await ValidateAsync()) return;
            // Under MO2 the output is always <mods>\SMP Hair Auto.
            if (ModsMode.IsChecked == true) OutputDir.Text = Path.Combine(ModsDir.Text, "SMP Hair Auto");
            Directory.CreateDirectory(ReportsDir);
            _baked = new BakedWindow(_settings, SourceArgs, () =>
            {
                var extra = new List<string>();
                if (SkseXml.IsChecked == true) { extra.Add("--xml-style"); extra.Add("skse"); }
                return extra;
            }, Engine, ReportsDir) { Owner = this };
            _baked.Show();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Fail(ex); }
        finally { _busy = false; }
    }

    private async void Inspect_Click(object sender, RoutedEventArgs e)
    {
        if (!BeginJob()) return;
        try
        {
            string meshes = Path.Combine(OutputDir.Text, "meshes");
            if (!await Task.Run(() => Directory.Exists(meshes))) { MessageBox.Show(this, "The output mod has no converted hair yet.", "SMP Hair Auto"); return; }
            if (!await ValidateAsync()) return;
            var args = new List<string> { "inspect", "--fix", "--progress", "--stdin-cancel" };
            args.AddRange(SourceArgs());
            // The hairs the Scan button found are reused (the engine falls back to scanning if the mods changed since).
            string cache = Path.Combine(ReportsDir, "gui-scan.json");
            if (File.Exists(cache)) { args.Add("--scan-cache"); args.Add(cache); }
            if (SkseXml.IsChecked == true) { args.Add("--xml-style"); args.Add("skse"); }
            if (NpcFaces.IsChecked != true) args.Add("--no-npc-faces");
            else if (NpcWigs.IsChecked == true) args.Add("--npc-wigs");
            string? report = null;
            var t0 = DateTime.UtcNow.AddSeconds(-2);
            var res = await RunEngine(args, graceful: true, (kind, ev) =>
            {
                if (kind == "blocked") Dispatcher.BeginInvoke(Block);
                else if (kind == "cancelled") Append("Cancelled: the hair being converted again is finished, every unfinished fix is put back, and the report covers what was checked.");
                else if (kind == "done" && EngineRunner.Str(ev, "Report") is { } rp && Path.GetFileName(rp).StartsWith("inspect-", StringComparison.OrdinalIgnoreCase)) report = rp;
            });
            if (!res.Started) { ShowFinal("Could not start smp-hair-tool.exe.", false); return; }
            string final = res.Killed ? "Stopped: smp-hair-tool.exe was ended; a hair being fixed at that moment may need Inspect and Fix again."
                : res.ExitCode != 0 ? $"Inspect and Fix failed (exit code {res.ExitCode}){(res.Error != null ? ": " + res.Error : "")}."
                : report == null ? "Inspect and Fix ended without a report: check the log."
                : res.Cancelled ? "Inspect and Fix stopped early." : "Inspect and Fix done.";
            ShowFinal(final, res.ExitCode == 0 && report != null && !res.Cancelled);
            Append(final);
            Append(InspectWindow.Advice);
            if (report != null && File.Exists(report) && File.GetLastWriteTimeUtc(report) >= t0)
            {
                ShowWorking("Reading the inspect report...");
                try
                {
                    var data = await Task.Run(() => InspectWindow.Load(report));
                    new InspectWindow(report, data) { Owner = this }.Show();
                    ShowFinal(final, res.ExitCode == 0 && !res.Cancelled);
                }
                catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
                {
                    Append($"The inspect report could not be shown ({ex.Message}); it is saved at {report}.");
                    ShowFinal("Inspect and Fix done, but its report could not be shown.", false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Fail(ex); }
        finally { EndJob(); }
    }

    private void ConvertShort_Click(object sender, RoutedEventArgs e)
    {
        if (ConvertShort.IsChecked != true) return;
        var answer = MessageBox.Show(this,
            "Short hairs (under 30 units, rigged strand by strand) will be converted too.\n\n" +
            "Short hairs are a known weak spot: their results may need the weights fine-tuned by hand in Outfit Studio (bobs can droop or move patchily).\n\n" +
            "Convert short hairs?",
            "SMP Hair Auto", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) ConvertShort.IsChecked = false;
    }

    private void UseAllCores_Click(object sender, RoutedEventArgs e)
    {
        if (UseAllCores.IsChecked != true) return;
        var answer = MessageBox.Show(this,
            $"Parallel conversion uses all {Environment.ProcessorCount} CPU cores, one hair per core.\n\n" +
            "WARNING: your PC can become sluggish or unusable (games, browser, video) until the conversion finishes.\n" +
            "The output is the same as converting one hair at a time.\n\nUse all CPU cores?",
            "SMP Hair Auto", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) UseAllCores.IsChecked = false;
    }

    /// <summary>
    /// First click: asks the engine to stop after the hair in progress (what is converted is kept and the plugin is written for it); the button then
    /// says "Stop now", which ends the process at once. Commands that cannot stop politely (scan, rewrite, revert) are ended at once.
    /// </summary>
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        switch (_engine.RequestCancel())
        {
            case CancelOutcome.Requested:
                CancelButton.Content = "Stop now";
                Append("Cancel requested: the hair in progress is finished, what is converted is kept and the plugin is written for it. Press \"Stop now\" to end smp-hair-tool.exe immediately (the hair in progress is lost).");
                break;
            case CancelOutcome.Stopped:
                Append("Stopped: smp-hair-tool.exe was ended.");
                break;
        }
    }

    /// <summary>The number typed next to "Save plugin every ... hairs" (25 when it is empty or not a positive whole number).</summary>
    private int CheckpointCount() => int.TryParse(CheckpointN.Text.Trim(), out int n) && n > 0 ? n : 25;

    /// <summary>A file or folder the job needed could not be written or read (the data folder is read-only, a drive is gone...): said plainly instead of an error dialog.</summary>
    private void Fail(Exception ex)
    {
        string msg = $"A file or folder could not be used: {ex.Message}. If it is in the data folder ({DataLocation.Display}), pick another with Change... then Change... next to \"Data folder\".";
        Append("ERROR: " + msg);
        ShowFinal(msg, false);
        MessageBox.Show(this, msg, "SMP Hair Auto", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void Append(string line) => _log.Append(line);

    private void SaveSettings()
    {
        _settings.SourceMode = DataMode.IsChecked == true ? "data" : "mods";
        _settings.ModsDir = ModsDir.Text;
        _settings.DataDir = DataDir.Text;
        _settings.Profile = Profile.Text;
        _settings.OutputDir = OutputDir.Text;
        _settings.EnabledOnly = EnabledOnly.IsChecked == true;
        _settings.ReadBsa = ReadBsa.IsChecked == true;
        _settings.Overwrite = Overwrite.IsChecked == true;
        _settings.StressTest = StressTest.IsChecked == true;
        _settings.SkseXml = SkseXml.IsChecked == true;
        _settings.UseAllCores = UseAllCores.IsChecked == true;
        _settings.ConvertShortHairs = ConvertShort.IsChecked == true;
        _settings.NpcFaces = NpcFaces.IsChecked == true;
        _settings.NpcWigs = NpcWigs.IsChecked == true;
        _settings.Checkpoint = CheckpointOn.IsChecked == true;
        _settings.CheckpointEvery = CheckpointCount();
        try { _settings.Save(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Append($"Could not save settings: {ex.Message}"); }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_engine.IsRunning && MessageBox.Show(this, "A job is running. Stop it and close?", "SMP Hair Auto", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
        { e.Cancel = true; return; }
        if (!_engine.IsRunning && _busy)
        {
            // Moving the data folder or reading files: closing now could leave them half done.
            MessageBox.Show(this, "SMP Hair Auto is still working (the status bar says what). Close it when that has finished.", "SMP Hair Auto");
            e.Cancel = true;
            return;
        }
        _engine.Kill();
        SaveSettings();
    }
}

internal static class HairItemExtensions
{
    public static void SetResult(this HairItem h, string r) => h.Result = r;
}

/// <summary>
/// The lists of hairs the window hands to smp-hair-tool.exe. They are kept in the Windows temporary folder, not in the data folder: the engine
/// runs outside Mod Organizer 2's virtual file system (it is on the executables blacklist), and a file this window writes inside a folder
/// that MO2 makes virtual would be redirected where the engine cannot see it. The temporary folder is never virtual. If it cannot be used
/// the reports folder is the fallback.
/// </summary>
internal static class ListFiles
{
    public static string PathFor(string name)
    {
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "SMPHairAuto");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, $"{Environment.ProcessId}-{name}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Path.Combine(DataLocation.Reports, name);
        }
    }
}
