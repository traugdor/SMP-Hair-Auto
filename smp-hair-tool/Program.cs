using System.Diagnostics;
using System.Text.Json;
using SmpHairTool;

return Cli.Run(args);

namespace SmpHairTool
{
    internal static class Cli
    {
        /// <summary>Default home of reports and debug output: next to the executable.</summary>
        private static string ToolRoot => AppContext.BaseDirectory;
        private static string ReportsDir = Path.Combine(ToolRoot, "reports");

        private const string Usage = """
            smp-hair-tool <command> [options]          (SMP Hair Auto; "smp-hair-tool version" prints the version)

            Commands
              scan [modsDir]               Report SMP / non-SMP hair NIFs (default command).
              convert <nif|Mod|meshes\path>...
                                           Write SMP versions of non-SMP hair into the output mod.
              convert --all                Convert every candidate the scan finds.
              revert --out-mod <dir> <Mod|meshes\path>...
                                           Deletes what a conversion writes for these hairs (their NIFs and XMLs, parts included)
                                           from the output mod, without scanning it, and drops them from the hair list.
              baked-scan --out-mod <dir>   Lists hair that is baked into NPC faces but exists as no mesh anywhere (JSON, --out).
              baked-convert --out-mod <dir> --list <file>
                                           Converts the listed baked-in hairs ("origin plugin|NPC form ID|hair editor ID" per line) and
                                           bakes them back into each NPC's face; writes SMPHairAutoBakedOverrides.esp.
              diff <a.nif> <b.nif>         Structural diff of two NIFs and their SMP XMLs.
              restpose <nif>               Rest-pose check: skinned vertices vs authored positions.
              validate-xml <xml>           Validate an SMP XML against FSMP's hdtSMP64.xsd.
              inspect <nif>                SMP status of one NIF as JSON.
              inspect --out-mod <folder>   Read-only check of every converted hair in the output mod: what can make it fly
                                           off, tear or sag in game (Problem / Warning / Info), as a JSON report.
              explain <nif>...             Read-only: map pieces, cards, wisps, folded strips and centerlines; write
                                           debug NIFs, JSON and an HTML legend to <tool>\debug\<name> (or --out <dir>).
              dump <nif>                   Blocks, nodes, shapes, bones of one NIF.

            Common options
              --mods <dir>          MO2 'mods' folder, Vortex staging folder, or one mod folder.
                                    Default: the 'mods' folder of the MO2 instance this runs under.
              --data <dir>          Read the game's Data folder instead (Vortex deploys there; under MO2 it is the
                                    virtual Data folder with every enabled mod).
              --game-data <dir>     The game's real Data folder, for base game plugins and BSAs
                                    (default: from ModOrganizer.ini, else the Steam/GOG registry).
              --no-bsa              Do not read hair meshes from BSA archives.
              --no-plugin           With convert: only convert the hairs and update the hair list; no plugin, SPID file or wig list,
                                    no NPC face patching (Rewrite plugin and SPID does those).
              --rewrite-only        With convert: only rewrite the plugin and the SPID file from what the output mod holds.
              --reports <dir>       Reports folder (default: <tool>\reports).
              --cache-dir <dir>     Cache of hair extracted from BSAs (default: %LOCALAPPDATA%\SMPHairAuto\bsa-cache).
              --logs-dir <dir>      Crash logs folder (default: %LOCALAPPDATA%\SMPHairAuto\logs).
              --profile <name>      MO2 profile (default: ModOrganizer.ini selected_profile, else the only one).
              --enabled-only        Only mods enabled in the MO2 profile's modlist.txt.
              --hair-folder <s>     Extra path fragment that marks a hair NIF (repeatable).
              --out <file>          scan: JSON report path. Default: <reports>\smp-scan.json
              --verbose             scan: list every NIF.

            Convert options
              --out-mod <dir>       Output mod folder (required). It may sit directly in the MO2 mods folder.
              --list <file>         Convert the hairs listed in a file, one "Mod|meshes\path" per line.
              --progress            Also print one JSON line per event to stdout, prefixed "@@" (for the GUI).
              --stdin-cancel        Stop after the current hair when a line "cancel" arrives on stdin; the plugin
                                    is still written for the hairs already converted.
              --hair-timeout <sec>  Give up on a hair that is still being converted after this many seconds (it is reported as an error
                                    and the run goes on with the next hair). Default 600; 0 = no limit.
              --checkpoint-every <n> Save the plugin and hair list after every n converted hairs (default 25); 0 = only at the end.
              --use-templates       Old comparison mode: borrow the rig of the most similar SMP hair.
              --template <nif>      Borrow the rig of this SMP NIF (implies template mode).

            By default hair is rigged procedurally from its own mesh (no SMP hairs needed); its KS-style
            hairline companion (<name>Hl.nif) gets the same rig.
              --xml-style meshes|skse
                                    XML location: meshes\<dir>\XML\<name>.xml (default) or
                                    SKSE\Plugins\hdtSkinnedMeshConfigs\SMPHairAuto\...
              --no-colliders        Do not generate the body/head collider head parts or the plugin.
              --stress-test         Run the offline stress test on strand-rigged (short) hair: bends every chain, checks
                                    stretching, wisps, body penetration and roots trapped by the arms. Off by default.
            Hair hanging 30 units or more below the scalp is rigged by regions (front-left, front-right, back: one
            sheet each on one or two chains); shorter hair keeps one chain per strand.
              --length-cap          Short hair: keep the old length-based cap on physics weight instead of using where
                                    each strand lifts off the head.
              --no-skull-roots      Short hair: measure strands from the scalp line (height 4) instead of from where they
                                    lie on the skull (the default rigs hair volume above the ears too).
              --overwrite           Replace existing output files.
              --limit <n>           With --all, stop after n conversions.
              --parallel            Convert several hairs at once, one per CPU core (the PC may be sluggish until it
                                    finishes). The output is the same as without it.
              --workers <n>         With --parallel: use n hairs at once instead of one per core.
              --no-short-hair       Leave short hair (under 30 units, the per-strand rig) unconverted: its results may need
                                    the weights fine-tuned in Outfit Studio. Default: short hair is converted.
              --claim-output        If the output folder is "<mods>\\SMP Hair Auto" but holds another mod, rename that mod aside
                                    ("SMP Hair Auto (old <date>)") instead of refusing. Nothing is deleted.
              --allow-mo2-vfs       Run even inside MO2's virtual file system (advanced, not recommended: add smp-hair-tool.exe
                                    to MO2's Executables Blacklist instead).
              --always-convert <f>  With --no-short-hair: hairs listed in file f ("Mod|meshes\path", one per line) are
                                    converted anyway.

            Mod folders are only read. Output goes to the output mod and reports folder.
            """;

        public static int Run(string[] args)
        {
            // The window reads the output as UTF-8; the console's own code page would garble the degree sign and accented hair names.
            try { Console.OutputEncoding = new System.Text.UTF8Encoding(false); } catch (IOException) { }
            var a = args.ToList();
            string cmd = a.Count > 0 && !a[0].StartsWith("--") ? a[0].ToLowerInvariant() : "scan";
            if (a.Count > 0 && !a[0].StartsWith("--")) a.RemoveAt(0);
            if (cmd is "-h" or "help" || a.Contains("--help") || a.Contains("-h")) { Console.WriteLine(Usage); return 0; }

            var o = new Opts();
            // A bad option, a list file that is missing... is told to the window as an event (after the hello), never as a silent exit:
            // the window would otherwise only see an engine that "never identified itself".
            int ArgFail(string message)
            {
                Status.Start(a.Contains("--progress"), false, ProgressJson, cmd, args);
                Console.Error.WriteLine(message);
                Status.Event(new { Event = "error", Message = message });
                return 2;
            }
            try
            {
            for (int i = 0; i < a.Count; i++)
            {
                string s = a[i];
                string Next() => i + 1 < a.Count ? a[++i] : throw new ArgumentException($"{s} needs a value");
                switch (s)
                {
                    case "--mods": o.ModsDir = Next(); break;
                    case "--data": o.DataDir = Next(); break;
                    case "--game-data": o.GameData = Next(); break;
                    case "--no-bsa": o.NoBsa = true; break;
                    case "--reports": ReportsDir = Path.GetFullPath(Next()); break;
                    case "--cache-dir": BsaSources.CacheOverride = Path.GetFullPath(Next()); break;
                    case "--logs-dir": LogsOverride = Path.GetFullPath(Next()); break;
                    case "--list": o.Positional.AddRange(File.ReadAllLines(Next()).Select(l => l.Trim()).Where(l => l.Length > 0)); break;
                    case "--progress": o.Progress = true; break;
                    case "--stdin-cancel": o.StdinCancel = true; break;
                    case "--checkpoint-every": CheckpointEvery = Math.Max(0, int.Parse(Next())); break;
                    case "--hair-timeout": Status.HairTimeout = TimeSpan.FromSeconds(Math.Max(0, int.Parse(Next()))); break;
                    case "--profile": o.Profile = Next(); break;
                    case "--enabled-only": o.EnabledOnly = true; break;
                    case "--hair-folder": o.HairFolders.Add(Next()); break;
                    case "--out": o.Out = Next(); break;
                    case "--verbose": o.Verbose = true; break;
                    case "--out-mod": o.Convert.OutModDir = Path.GetFullPath(Next()); break;
                    case "--template": o.Template = Next(); break;
                    case "--use-templates": o.UseTemplates = true; break;
                    case "--no-colliders": o.NoColliders = true; break;
                    case "--npc-faces": o.NpcFaces = true; break;
                    case "--no-npc-faces": o.NpcFaces = false; break;
                    case "--npc-wigs": o.NpcWigs = true; break;
                    case "--rewrite-only": o.RewriteOnly = true; break;
                    case "--no-plugin": o.NoPlugin = true; break;
                    case "--skip-mod": o.SkipMods.Add(Next()); break;
                    case "--skip-stress-test": o.Convert.SkipStressTest = true; break;
                    case "--stress-test": o.Convert.SkipStressTest = false; break;
                    case "--length-cap": o.Convert.HeadAwareShortHair = false; break;
                    case "--skull-roots": o.Convert.SkullRoots = true; break;
                    case "--no-skull-roots": o.Convert.SkullRoots = false; break;
                    case "--scalp-only-distance": o.Convert.ScalpOnlyDistance = float.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--xml-style": o.Convert.XmlStyle = Next().ToLowerInvariant(); break;
                    case "--overwrite": o.Convert.Overwrite = true; break;
                    case "--claim-output": o.ClaimOutput = true; break;
                    case "--allow-mo2-vfs": o.AllowVfs = true; break;
                    case "--all": o.All = true; break;
                    case "--fix": o.Fix = true; break;
                    case "--scan-cache": o.ScanCache = Next(); break;
                    case "--limit": o.Limit = int.Parse(Next()); break;
                    case "--parallel": o.Parallel = true; break;
                    case "--no-short-hair": o.Convert.SkipShortHair = true; break;
                    case "--always-convert": foreach (var l in File.ReadAllLines(Next()).Select(l => l.Trim()).Where(l => l.Length > 0)) o.Convert.AlwaysConvert.Add(l); break;
                    case "--workers": o.Parallel = true; o.Workers = Math.Max(1, int.Parse(Next())); break;
                    default:
                        if (s.StartsWith("--")) return ArgFail($"Unknown option {s}: smp-hair-tool.exe and SMPHairAuto.exe are probably from different releases. Extract the whole archive over the old folder, replacing every file.");
                        o.Positional.Add(s);
                        break;
                }
            }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException or NotSupportedException)
            {
                return ArgFail(ex is FormatException or OverflowException ? $"An option has a value that is not a number: {ex.Message}" : ex.Message);
            }

            // Events, heartbeat and cancel for the window (only with --progress); the first event tells the window which engine this is.
            Status.Start(o.Progress, o.StdinCancel, ProgressJson, cmd, args);

            // Inside MO2's virtual file system long runs can crash and files can be redirected away from the output mod: the
            // converter must be on MO2's Executables Blacklist, so it refuses to run until it is.
            if (cmd is "scan" or "convert" or "revert" or "inspect" or "baked-scan" or "baked-convert" && !o.AllowVfs && UsvfsLoaded(ModuleSource()))
            {
                Console.Error.WriteLine(NotBlacklisted);
                Emit(o, new { Event = "blocked", Reason = "mo2-vfs" });
                return 4;
            }

            try
            {
                return cmd switch
                {
                    "scan" => Scan(o),
                    "version" => PrintVersion(),
                    "convert" => Convert(o),
                    "revert" => Revert(o),
                    "baked-scan" => BakedScan(o),
                    "baked-convert" => BakedConvert(o),
                    "diff" when o.Positional.Count == 2 => Validator.Diff(o.Positional[0], o.Positional[1]) == 0 ? 0 : 1,
                    "inspect" when o.Fix && o.Positional.Count == 0 && o.Convert.OutModDir != null => InspectAndFix(o),
                    "inspect" when o.Positional.Count == 0 && o.Convert.OutModDir != null => InspectOutput(o),
                    "inspect" when o.Positional.Count == 1 => Inspect(o.Positional[0]),
                    "explain" when o.Positional.Count >= 1 => Explainer.Run(o.Positional, Path.GetFullPath(o.Out ?? Path.Combine(ToolRoot, "debug")), Source(o, withBsa: false)),
                    "dump" when o.Positional.Count == 1 => Dump(o.Positional[0]),
                    "restpose" when o.Positional.Count == 1 => RestPose(o.Positional[0]),
                    "rigstats" when o.Positional.Count >= 1 => RigStats(o.Positional),
                    "esp-dump" when o.Positional.Count >= 2 => EspDump(o.Positional[0], o.Positional[1], o.Positional.ElementAtOrDefault(2)),
                    "validate-xml" when o.Positional.Count == 1 => ValidateXml(o, o.Positional[0]),
                    _ => Bad(),
                };
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException)
            {
                Console.Error.WriteLine(ex.Message);
                Status.Event(new { Event = "error", Message = ex.Message });
                return 2;
            }
            catch (Exception ex)
            {
                // Anything else: one plain line for the user, the details in a crash log, never a raw stack trace.
                string log = CrashLog(ex, args);
                Status.Event(new { Event = "error", Message = $"{ex.GetType().Name}: {ex.Message}", Log = log });
                Console.Error.WriteLine($"ERROR: {ex.GetType().Name}: {ex.Message}");
                Console.Error.WriteLine($"Details were written to {log}. Please include that file when reporting the problem.");
                return 3;
            }

            int Bad() { Console.Error.WriteLine(Usage); return 2; }
        }

        private sealed class Opts
        {
            public string? ModsDir;
            public string? Profile;
            public bool EnabledOnly;
            public List<string> HairFolders = [];
            public string? Out;
            public bool Verbose;
            public string? Template;
            public bool UseTemplates;
            public bool NoColliders;
            /// <summary>Patch the baked faces of NPCs wearing a converted hair (see <see cref="NpcFaces"/>). On by default.</summary>
            public bool NpcFaces = true;
            /// <summary>Give wigs (through SPID) to the NPCs whose faces could not be patched. Off by default; needs <see cref="NpcFaces"/>.</summary>
            public bool NpcWigs;
            /// <summary>Convert only rewrites the plugin and the SPID file of the output mod from what is already there: no hair, wig list or face is regenerated.</summary>
            public bool RewriteOnly;
            /// <summary>Convert only the hairs (and save the hair list): no NPC face pass, wig list, plugin or SPID file (Rewrite plugin and SPID does those).</summary>
            public bool NoPlugin;
            /// <summary>Mods left out of everything (scan, NPC face sources, plugin list), by name (advanced: another tool's output, test mods).</summary>
            public List<string> SkipMods = [];
            public bool All;
            /// <summary>"Inspect and Fix": convert again the hairs Inspect flags for a far piece (see <see cref="InspectAndFix"/>).</summary>
            public bool Fix;
            /// <summary>A scan report saved by the Scan button: used instead of scanning the mods again when it still matches them.</summary>
            public string? ScanCache;
            public int? Limit;
            public bool Parallel;
            /// <summary>An existing "SMP Hair Auto" folder that is another mod is renamed aside instead of refused.</summary>
            public bool ClaimOutput;
            /// <summary>Run even inside MO2's virtual file system (advanced; not recommended).</summary>
            public bool AllowVfs;
            public int? Workers;
            public List<string> Positional = [];
            public ConvertOptions Convert = new();
            public string? DataDir;
            public string? GameData;
            public bool NoBsa;
            public bool Progress;
            public bool StdinCancel;
        }

        /// <summary>
        /// Where hair is read from: --data (a Data folder: Vortex, or MO2's virtual Data), else --mods, else the mods folder
        /// of the MO2 instance this process runs under. BSA archives (game Data and enabled mods) add their hair meshes at the
        /// lowest priority.
        /// </summary>
        private static ModSource Source(Opts o, bool withBsa = true)
        {
            string? mo2 = ModSource.DetectMo2();
            string? dir = o.DataDir ?? o.ModsDir ?? (o.Positional.Count == 1 && Directory.Exists(o.Positional[0]) ? o.Positional[0] : null)
                ?? (mo2 != null ? Path.Combine(mo2, "mods") : null);
            if (dir == null) throw new ArgumentException("No hair source: pass --mods <MO2 mods folder> or --data <Data folder> (or run under MO2).");
            dir = Path.GetFullPath(dir);
            if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"Folder not found: {dir}");
            Status.Phase("Reading the mod list and load order...");
            var src = ModSource.Open(dir, o.Profile, o.EnabledOnly, skipModNamed: o.Convert.OutModDir == null ? null : Path.GetFileName(o.Convert.OutModDir));
            foreach (var skip in o.SkipMods)
            {
                src.Mods.RemoveAll(m => m.Name.Equals(skip, StringComparison.OrdinalIgnoreCase));
                src.PluginOnlyMods.RemoveAll(m => m.Name.Equals(skip, StringComparison.OrdinalIgnoreCase));
            }
            string? instance = o.DataDir == null && File.Exists(Path.Combine(Path.GetDirectoryName(dir)!, "ModOrganizer.ini")) ? Path.GetDirectoryName(dir) : mo2;
            src.GameData = o.GameData != null ? Path.GetFullPath(o.GameData) : o.DataDir != null ? dir : ModSource.DetectGameData(instance);
            // Plugins are loose files, so the head-part index is known before any archive is opened. Hair whose folder
            // name says nothing about hair (HG's 4uplod-M, FreeCC's FreeCCHighPoly) is pulled out of its BSA here.
            Status.Phase("Reading the hair records of the plugins (head parts)...");
            src.HeadParts = HeadPartIndex.Build(src);
            if (withBsa && !o.NoBsa)
                BsaSources.Add(src, new HairMatcher(o.HairFolders), src.GameData != null && !src.GameData.Equals(dir, StringComparison.OrdinalIgnoreCase) || o.DataDir != null ? src.GameData : null, progress: true, HeadPartIndex.WithExtraParts(src.HeadParts));
            return src;
        }

        /// <summary>Scan flags for the GUI: head part or hair-like object, converted by this tool, overridden by another copy.</summary>
        internal static void Flag(ScanReport report, ModSource src, string? outMod)
        {
            var parts = src.HeadParts ?? HeadPartIndex.Build(src);
            var priority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in src.Mods) priority[m.Name] = Math.Max(priority.GetValueOrDefault(m.Name, int.MinValue), m.Priority ?? -1);
            foreach (var n in report.Nifs)
            {
                n.IsHeadPart = parts.ContainsKey(HeadPartIndex.Norm(n.MeshPath)) || parts.Values.Any(p => p.ExtraParts.Contains(HeadPartIndex.Norm(n.MeshPath)));
                if (outMod != null && File.Exists(Path.Combine(outMod, n.MeshPath))) n.ConvertedByTool = true;
            }
            int dupes = 0;
            foreach (var g in report.Nifs.Where(n => n.ModEnabled != false).GroupBy(n => n.MeshPath, StringComparer.OrdinalIgnoreCase))
            {
                var win = g.MaxBy(n => priority.GetValueOrDefault(n.Mod, -1));
                foreach (var n in g) { n.Overridden = !ReferenceEquals(n, win); if (n.Overridden) dupes++; }
            }
            if (dupes > 0) Console.Error.WriteLine($"{dupes} mesh(es) also found in a lower-priority mod or BSA: the winning copy is used, the others are marked overridden.");
        }

        /// <summary>The plugin (and the list of converted hairs) is saved after this many converted hairs, not only at the end.</summary>
        private static int CheckpointEvery = 25;

        /// <summary>The tool's version (1.0.0), as in the exe's file properties.</summary>
        public static string ToolVersion =>
            (System.Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "?").Split('+')[0];

        /// <summary>A report file: the tool and its version, then the results.</summary>
        private static object Report<T>(IEnumerable<T> results) =>
            new { Tool = "SMP Hair Auto", Version = ToolVersion, Results = results,
                  FixLog = FixLog.Count == 0 ? null : FixLog.ToList(), GroupLog = HairCheck.GroupLog.Count == 0 ? null : HairCheck.GroupLog.ToList() };

        /// <summary>What Inspect and Fix's group-rope pass did per hair (found / not found / replaced / reverted, and why), written to the inspect report.</summary>
        private static readonly List<string> FixLog = [];

        private static readonly JsonSerializerOptions ProgressJson = new(ReportJson.Options) { WriteIndented = false };

        private static void Emit(Opts o, object e)
        {
            if (o.Progress) Status.Event(e);
        }

        private static ScanReport RunScan(Opts o, ModSource src, bool progress)
        {
            var sw = Stopwatch.StartNew();
            if (o.ScanCache != null && File.Exists(o.ScanCache))
            {
                try
                {
                    Status.Phase("Checking the scan saved by the Scan button...");
                    var cached = JsonSerializer.Deserialize<ScanReport>(File.ReadAllText(o.ScanCache), ReportJson.Options);
                    // Used only when it is of these same mods and every file it lists (a sample) is still there.
                    if (cached != null && cached.Nifs.Count > 0 && string.Equals(cached.Root, src.Root, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(cached.Profile, src.Profile, StringComparison.OrdinalIgnoreCase)
                        && cached.Nifs.Where(n => n.FullPath.Length > 0 && Path.IsPathRooted(n.FullPath) && !n.FullPath.Contains('|')).Take(200).All(n => File.Exists(n.FullPath)))
                    {
                        Console.Error.WriteLine($"Using the scan from the Scan button ({cached.Nifs.Count} hair NIFs, scanned {cached.ScannedAtUtc.ToLocalTime():g}).");
                        return cached;
                    }
                    Console.Error.WriteLine("The saved scan no longer matches the mods: scanning again.");
                }
                catch (Exception ex) when (ex is JsonException or IOException) { Console.Error.WriteLine("The saved scan could not be read: scanning again."); }
            }
            Status.Phase($"Scanning {src.Mods.Count} mods for hair NIFs...");
            var hairModels = HeadPartIndex.HairModels(src.HeadParts ?? HeadPartIndex.Build(src));
            var report = new HairScanner(new HairMatcher(o.HairFolders), hairModels).Scan(src, progress);
            report.ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
            return report;
        }

        private static int Scan(Opts o)
        {
            var src = Source(o);
            string outPath = Path.GetFullPath(o.Out ?? Path.Combine(ReportsDir, "smp-scan.json"));
            GuardOutside(outPath, src.Root);
            var report = RunScan(o, src, progress: true);
            Status.Phase("Marking head parts, converted hairs and overridden copies...");
            Flag(report, src, o.Convert.OutModDir);
            ReportPrinter.Print(report, o.Verbose);
            Status.Phase("Writing the scan report...");
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllText(outPath, JsonSerializer.Serialize(report, ReportJson.Options));
            Console.WriteLine($"\nJSON report: {outPath}");
            Emit(o, new { Event = "scan-done", Hairs = report.Nifs.Count, Report = outPath });
            return 0;
        }

        /// <summary>
        /// Rewrites SMP Hair Auto.esp and the SPID file from what the output mod already holds (the hair list): no hair is converted
        /// and no mod is scanned. The NPC face pass runs again (baked faces, wig list) unless --no-npc-faces. Collider head parts are rebuilt as in a run.
        /// </summary>
        private static int RewriteFiles(Opts o, ModSource src)
        {
            string outMod = o.Convert.OutModDir!;
            Status.Phase("Reading the hair list of the output mod...");
            var hairs = HairManifest.Load(outMod);
            foreach (var key in hairs.Keys.ToList())
                if (!File.Exists(OutputPaths.For(o.Convert, key).Nif)) hairs.Remove(key);
            if (hairs.Count == 0) { Console.WriteLine("Nothing to rewrite: the output mod has no converted hairs yet. Run Convert first."); return 1; }
            Status.Phase("Building the collider head parts from the body meshes...");
            using var colliders = o.NoColliders ? null : new ColliderBuilder(src);
            var collision = colliders == null ? null : CollisionSetup.Create(src, outMod, colliders);
            if (collision == null) { Console.WriteLine("Cannot rewrite the plugin without colliders (--no-colliders)."); return 1; }
            bool wigsOn = o.NpcFaces && o.NpcWigs;
            if (!wigsOn) Wigs.Clear(outMod);     // as a Convert does: wigs of an earlier run go when the option is off
            if (o.NpcFaces)
            {
                // The NPC face pass on the hairs already converted (nothing is converted again): baked faces are patched, and the wig
                // list is rebuilt, from the current hair list and load order.
                var map = hairs.ToDictionary(kv => kv.Key, kv => collision.Colliders.Where(c => kv.Value.Contains(c.MeshRel, StringComparer.OrdinalIgnoreCase)).ToList(), StringComparer.OrdinalIgnoreCase);
                try
                {
                    var nr = NpcFaces.Run(src, outMod, map, e => Emit(o, e), wigs: wigsOn);
                    string npcReport = Path.Combine(ReportsDir, $"npc-faces-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                    Directory.CreateDirectory(Path.GetDirectoryName(npcReport)!);
                    File.WriteAllText(npcReport, JsonSerializer.Serialize(new { Tool = "SMP Hair Auto", Version = ToolVersion, nr.Patched, nr.Skipped, nr.Errors, nr.Notes, Plugins = nr.Plugins, Npcs = nr.Entries }, ReportJson.Options));
                    Console.WriteLine($"NPC face report: {npcReport}");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"NPC faces: not patched ({ex.Message}). Hairs worn by NPCs keep their baked faces.");
                }
            }
            Emit(o, new { Event = "phase", Text = "Writing the plugin and the SPID file..." });
            if (src.PluginsTxt == null) { Console.WriteLine(ModSource.NoLoadOrder); return 1; }
            var byMesh = collision.Colliders.GroupBy(c => c.MeshRel, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var converted = hairs.ToDictionary(kv => kv.Key, kv => kv.Value.Where(byMesh.ContainsKey).Select(m => byMesh[m]).ToList(), StringComparer.OrdinalIgnoreCase);
            var plugin = HairPlugin.Build(src, converted, outMod, collision.Colliders, NpcFaces.LoadSafeHairs(outMod));
            Console.WriteLine($"\nPlugin: {plugin.Path} (regular, not ESL-flagged), {plugin.Overridden.Count} head part override(s):");
            foreach (var line in plugin.Overridden) Console.WriteLine("    " + line);
            foreach (var n in plugin.Notes) Console.WriteLine("    note: " + n);
            string spid = Path.Combine(outMod, Wigs.SpidName);
            Console.WriteLine(File.Exists(spid) ? $"SPID file: {spid}" : "No wigs in the output mod: no SPID file.");
            Emit(o, new { Event = "written", OutMod = Path.GetFullPath(outMod), Plugin = plugin.Path, Hairs = hairs.Count });
            Emit(o, new { Event = "rewritten", Plugin = plugin.Path, Spid = File.Exists(spid) ? spid : null, Hairs = hairs.Count });
            return 0;
        }

        /// <summary>
        /// Takes the listed hairs ("Mod|meshes\path", positional or --list) out of the output mod without looking at it: from the source mods it works out
        /// the files a conversion would have written (the hair's NIF and XML, and those of every part it would convert with it) and deletes
        /// exactly those. A file that is not there is fine (the converter found nothing to change). The hairs also leave the hair list;
        /// the plugin, the SPID file, the wigs and the NPC faces are not touched (Rewrite plugin and SPID rebuilds them).
        /// </summary>
        private static int Revert(Opts o)
        {
            if (o.Convert.OutModDir == null) throw new ArgumentException("revert needs --out-mod <folder> (the output mod).");
            if (o.Positional.Count == 0) throw new ArgumentException("revert needs the hairs to revert (Mod|meshes\\path or --list <file>).");
            var src = Source(o);
            GuardOutside(o.Convert.OutModDir, src.Root, allowOwnMod: true);
            var report = RunScan(o, src, progress: false);
            Status.Phase("Reading the hair records to find each hair's parts...");
            var proc = new ProceduralConverter(o.Convert, new RigSettings(), src, HeadPartIndex.Build(src), null);
            Emit(o, new { Event = "start", Total = o.Positional.Count });
            Status.Phase($"Deleting the converted files of {o.Positional.Count} hair(s)...");
            var meshes = new List<string>();
            int index = 0, failed = 0;
            foreach (var spec in o.Positional)
            {
                var deleted = new List<string>();
                string? error = null;
                string mesh = spec.Contains('|') ? spec.Split('|', 2)[1] : spec;
                var rels = new List<string> { mesh };
                try
                {
                    var hair = report.Nifs.FirstOrDefault(n => spec.Contains('|')
                        ? n.Mod.Equals(spec.Split('|', 2)[0], StringComparison.OrdinalIgnoreCase) && n.MeshPath.Equals(mesh, StringComparison.OrdinalIgnoreCase)
                        : n.FullPath.Equals(Path.GetFullPath(spec), StringComparison.OrdinalIgnoreCase));
                    if (hair != null) { mesh = hair.MeshPath; rels = [mesh, .. proc.PartMeshes(hair)]; }
                    else Console.Error.WriteLine($"{spec}: not found by the scan; only the hair's own NIF and XML are removed (its parts could not be worked out).");
                    meshes.Add(mesh);
                    foreach (var rel in rels.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var p = OutputPaths.For(o.Convert, rel);
                        foreach (var f in new[] { p.Nif, p.Xml })
                            if (File.Exists(f)) { File.Delete(f); deleted.Add(Path.GetRelativePath(o.Convert.OutModDir, f)); }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; failed++; }
                Console.WriteLine($"{spec}  reverted: {deleted.Count} file(s) deleted" + (error != null ? $"; ERROR {error}" : ""));
                Emit(o, new { Event = "revert", Index = ++index, Total = o.Positional.Count, Hair = spec, Deleted = deleted, Error = error });
            }
            Status.Phase("Updating the hair list of the output mod...");
            var hairs = HairManifest.Load(o.Convert.OutModDir);
            if (meshes.Count(m => hairs.Remove(m)) > 0) HairManifest.Save(o.Convert.OutModDir, hairs);
            Emit(o, new { Event = "reverted-done", Hairs = index - failed, Failed = failed });
            return failed == 0 ? 0 : 1;
        }

        /// <summary>Lists the hairs that are baked into NPC faces but exist as no mesh anywhere (see <see cref="BakedHairs"/>); read-only.</summary>
        private static int BakedScan(Opts o)
        {
            if (o.Convert.OutModDir == null) throw new ArgumentException("baked-scan needs --out-mod <folder> (the output mod).");
            var src = Source(o);
            string outPath = Path.GetFullPath(o.Out ?? Path.Combine(ReportsDir, "baked-scan.json"));
            int code = BakedHairs.Scan(src, o.Convert.OutModDir, o.NoBsa, outPath, e => Emit(o, e), Console.WriteLine);
            Emit(o, new { Event = "baked-scan-done", Report = outPath, Code = code });
            return code;
        }

        /// <summary>
        /// Converts the listed baked-in hairs ("origin plugin|NPC form ID|hair editor ID", one per line in --list) and bakes them back into
        /// the NPCs' faces; writes SMPHairAutoBakedOverrides.esp (see <see cref="BakedHairs"/>).
        /// </summary>
        private static int BakedConvert(Opts o)
        {
            if (o.Convert.OutModDir == null) throw new ArgumentException("baked-convert needs --out-mod <folder> (the output mod).");
            var src = Source(o);
            GuardOutside(o.Convert.OutModDir, src.Root, allowOwnMod: true);
            if (src.GameData != null && IsInside(o.Convert.OutModDir, src.GameData))
                throw new ArgumentException($"The output folder {o.Convert.OutModDir} is inside the game's Data folder ({src.GameData}). Pick a folder outside Data.");
            if (o.Positional.Count == 0) throw new ArgumentException("baked-convert needs the hairs to convert (--list <file>).");
            // Cancel (a line on stdin, read by Status) is checked between hairs.
            Emit(o, new { Event = "start", Total = o.Positional.Count });
            return BakedHairs.Run(src, o.Convert.OutModDir, o.Convert, o.Positional, o.NoBsa, o.Parallel, o.Workers, ReportsDir, e => Emit(o, e), Console.WriteLine, () => Status.Cancelled);
        }

        private static int Convert(Opts o)
        {
            if (o.Convert.OutModDir == null) throw new ArgumentException("convert needs --out-mod <folder> (the output mod).");
            var src = Source(o);
            if (o.ClaimOutput && ClaimOutput(o.Convert.OutModDir, src.Root) is { } moved)
                Console.WriteLine($"The folder {o.Convert.OutModDir} belonged to another mod: renamed to {moved} (nothing was deleted). A new, empty output mod is used.");
            GuardOutside(o.Convert.OutModDir, src.Root, allowOwnMod: true);
            // Never into the game's Data folder: under MO2 that is the virtual folder (files written there land in MO2's
            // overwrite or a redirected mod, apart from each other), and Vortex owns it.
            if (src.GameData != null && IsInside(o.Convert.OutModDir, src.GameData))
                throw new ArgumentException($"The output folder {o.Convert.OutModDir} is inside the game's Data folder ({src.GameData}). " +
                                            "Pick a folder outside Data: with MO2 a new folder in the mods folder (for example <mods>\\SMP Hair Auto); " +
                                            "with Vortex any folder outside Data, installed afterwards as a mod.");
            if (o.RewriteOnly) return RewriteFiles(o, src);
            Console.Error.WriteLine($"Scanning {src.Mods.Count} mods for hair...");
            var report = RunScan(o, src, progress: false);

            Status.Phase("Matching the hair list against the scan...");
            List<HairNif> targets;
            if (o.All)
            {
                targets = report.Nifs.Where(n => n.IsCandidate && n.ModEnabled != false).ToList();
                if (o.Limit is int l) targets = targets.Take(l).ToList();
            }
            else
            {
                if (o.Positional.Count == 0) throw new ArgumentException("convert needs NIF paths or --all");
                targets = o.Positional.Select(p => Resolve(report, p)).ToList();
            }

            var picker = new TemplatePicker(report, src);
            RigTemplate? forced = null;
            if (o.Template != null)
            {
                var t = Resolve(report, o.Template);
                if (!t.IsSmp || t.SmpXml == null) throw new ArgumentException($"--template is not an SMP NIF: {t.FullPath}");
                var xml = SmpXmlResolver.Anywhere(src, t.Mod, t.SmpXml) ?? throw new ArgumentException($"template XML not found: {t.SmpXml}");
                forced = new RigTemplate(t, xml, "forced (--template)", 0);
            }

            bool templates = o.UseTemplates || o.Template != null;
            var conv = new Converter(o.Convert);
            if (!templates) Status.Phase("Reading the hair records of the plugins (head parts)...");
            var headParts = templates ? null : HeadPartIndex.Build(src);
            if (headParts != null) Console.Error.WriteLine($"Read {headParts.Count} head part records from active plugins.");
            if (!templates && !o.NoColliders) Status.Phase("Building the collider head parts from the body meshes...");
            using var colliders = templates || o.NoColliders ? null : new ColliderBuilder(src);
            var collision = colliders == null ? null : CollisionSetup.Create(src, o.Convert.OutModDir, colliders);
            if (collision != null)
            {
                Console.Error.WriteLine($"Collider head parts: {string.Join(", ", collision.Colliders.Select(c => c.MeshRel))}");
                foreach (var n in collision.Notes) Console.Error.WriteLine("  note: " + n);
            }
            if (colliders != null) Console.Error.WriteLine($"Colliders from body: {colliders.BodySource ?? "(none, default ellipsoid)"} ({colliders.BodyColliderVertices} verts); head: {colliders.HeadSource ?? "(none, default ellipsoid)"}");
            foreach (var n in colliders?.Notes ?? []) Console.Error.WriteLine("  note: " + n);
            var proc = new ProceduralConverter(o.Convert, new RigSettings(), src, headParts, collision);
            Status.Phase("Preparing the output mod...");
            string? xsd = FindXsd(src);
            WriteMarker(o.Convert.OutModDir);
            // Files a killed run left half-written (only this tool's own ".partial" files) are removed; their hairs convert again.
            foreach (var f in Directory.EnumerateFiles(o.Convert.OutModDir, "*" + ProceduralConverter.Partial, SearchOption.AllDirectories))
                try { File.Delete(f); } catch (IOException) { }
            var results = new List<ConvertResult>();
            // Cancel (a line "cancel" on stdin, read by Status) is checked before every hair; Status.Cancelled is the one flag for every command.
            Emit(o, new { Event = "start", Total = targets.Count });
            Status.Phase($"Converting {targets.Count} hair(s)...");

            // Results by target index; null = not converted (cancelled before it started).
            var slots = new ConvertResult?[targets.Count];
            // The plugin covers every hair converted into the output mod (this run and earlier ones, from the hair list kept
            // next to it), so a run that crashed or was cancelled loses no hair's colliders.
            Dictionary<string, List<ColliderBuilder.ColliderNif>> ConvertedMap(IEnumerable<int> doneIdx)
            {
                var hairs = HairManifest.Load(o.Convert.OutModDir!);
                foreach (var key in hairs.Keys.ToList())
                    if (!File.Exists(OutputPaths.For(o.Convert, key).Nif)) hairs.Remove(key);
                foreach (var i in doneIdx)
                    if (slots[i] is { Error: null, Skipped: null, Output: not null } r)
                        hairs[targets[i].MeshPath] = r.ColliderParts.Select(c => c.MeshRel).ToList();
                var byMesh = (collision?.Colliders ?? []).GroupBy(c => c.MeshRel, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                HairManifest.Save(o.Convert.OutModDir!, hairs);
                return hairs.ToDictionary(kv => kv.Key, kv => kv.Value.Where(byMesh.ContainsKey).Select(m => byMesh[m]).ToList(), StringComparer.OrdinalIgnoreCase);
            }
            HairPlugin.Result? WritePlugin(IEnumerable<int> doneIdx)
            {
                if (collision == null || src.PluginsTxt == null) return null;     // an override needs the winning record
                var converted = ConvertedMap(doneIdx);
                // Hairs worn by NPCs whose baked faces were patched (an earlier run's or this one's) get the colliders too.
                return converted.Count == 0 ? null : HairPlugin.Build(src, converted, o.Convert.OutModDir!, collision.Colliders, NpcFaces.LoadSafeHairs(o.Convert.OutModDir!));
            }
            // Saved along the way too (every CheckpointEvery hairs), not only at the end.
            int convertedSoFar = 0;
            void Checkpoint(ConvertResult r)
            {
                if (r.Error != null || r.Skipped != null || r.Output == null) return;
                if (++convertedSoFar % Math.Max(1, CheckpointEvery) == 0 && CheckpointEvery > 0 && !o.NoPlugin)
                {
                    Status.Phase($"Saving progress after {convertedSoFar} hairs (plugin and hair list)...");
                    WritePlugin(Enumerable.Range(0, targets.Count).Where(i => slots[i] != null));
                    Status.Phase($"Converting {targets.Count} hair(s)...");
                }
            }

            // One hair: convert, then validate its XMLs.
            ConvertResult ConvertOne(HairNif t)
            {
                ConvertResult r;
                try
                {
                    if (t.IsSmp) { r = new ConvertResult { Source = t.FullPath, Skipped = "already SMP" }; }
                    // Each hair runs under the watchdog (Status.RunHair): one that never finishes is given up on instead of hanging the run,
                    // and the heartbeat tells the window which hairs are in progress and for how long.
                    else if (!templates) r = Status.RunHair($"{t.Mod}|{t.MeshPath}", t.FullPath, () => proc.Convert(t));
                    else
                        r = Status.RunHair($"{t.Mod}|{t.MeshPath}", t.FullPath, () =>
                        {
                            var rig = picker.Rig(t) ?? throw new InvalidOperationException("could not read target mesh");
                            var tpl = forced ?? picker.Pick(t, rig) ?? throw new InvalidOperationException("no usable SMP template found");
                            return conv.Convert(t, tpl);
                        });
                }
                catch (Exception ex)
                {
                    r = new ConvertResult { Source = t.FullPath, Error = $"{ex.GetType().Name}: {ex.Message}" };
                }
                if (r.Xml != null && xsd != null && r.Error == null && r.Skipped == null)
                    r.XsdErrors = new[] { r.Xml }.Concat(r.PartXmls).SelectMany(x => Validator.ValidateXsd(x, xsd).Select(e => $"{Path.GetFileName(x)}: {e}")).ToList();
                return r;
            }

            // Stress report of one hair (reports folder).
            string? StressFile(HairNif t, ConvertResult r)
            {
                if (r.Stress.Count == 0) return null;
                string sp = Path.Combine(ReportsDir, $"stress-{Path.GetFileNameWithoutExtension(t.MeshPath)}.json");
                Directory.CreateDirectory(Path.GetDirectoryName(sp)!);
                File.WriteAllText(sp, JsonSerializer.Serialize(r.Stress, ReportJson.Options));
                return sp;
            }

            // Progress event and console lines of one finished hair.
            void Print(HairNif t, ConvertResult r, int index, string? sp)
            {
                Emit(o, new { Event = "result", Index = index, Hair = $"{t.Mod}|{t.MeshPath}",
                    Status = r.Error != null ? "error" : r.Skipped != null ? "skipped" : "converted", Detail = r.Error ?? r.Skipped ?? r.Output,
                    Chains = r.Chains?.Count, Bones = r.AddedBones.Count, XsdValid = r.XsdErrors == null ? (bool?)null : r.XsdErrors.Count == 0, r.RestPoseMaxError });
                foreach (var st in r.Stress)
                    Console.WriteLine($"    stress {st.Nif} / {st.Shape}: {st.Status} ({st.Chains} chains, {st.Bones} bones, {st.Rounds} round(s)" +
                                      (st.Fallbacks > 0 ? $", {st.Fallbacks} local fallback(s)" : "") + $", {st.RigidSharePct}% rigid)" + (sp != null ? $" -> {sp}" : ""));
                string status = r.Error != null ? $"ERROR {r.Error}" : r.Skipped != null ? $"skipped: {r.Skipped}" : $"-> {r.Output}";
                Console.WriteLine($"{t.Mod} | {t.MeshPath}  {status}");
                if (r.Template != null && r.Error == null && r.Skipped == null)
                    Console.WriteLine($"    template: {r.Template} ({r.TemplateReason}, mean dist {r.TemplateScore})\n    xml: {r.XmlRef}\n    added bones: {string.Join(", ", r.AddedBones)}");
                if (r.Chains != null && r.Error == null && r.Skipped == null)
                    Console.WriteLine($"    {r.Chains.Count} chains / {r.AddedBones.Count} bones (lengths {string.Join(", ", r.Chains.Select(c => c.LengthUnits))})" +
                                      (r.Parts is { Count: > 0 } ? $"\n    parts: {string.Join("\n           ", r.Parts)}" : "") +
                                      (r.Colliders is { Count: > 0 } ? $"\n    colliders: {string.Join(", ", r.Colliders)}" : "") +
                                      $"\n    xml: {r.XmlRef}\n    rest-pose max error: {r.RestPoseMaxError}" +
                                      (r.XsdErrors != null ? $"\n    XSD: {(r.XsdErrors.Count == 0 ? "valid" : string.Join(" | ", r.XsdErrors.Take(5)))}" : ""));
            }

            int workers = o.Parallel && !templates ? Math.Max(1, o.Workers ?? Environment.ProcessorCount) : 1;
            if (workers == 1)
            {
                int index = 0;
                foreach (var t in targets)
                {
                    if (Status.Cancelled) { Emit(o, new { Event = "cancelled", Done = index }); Console.WriteLine("Cancelled: stopping before the next hair."); break; }
                    index++;
                    Emit(o, new { Event = "hair", Index = index, Total = targets.Count, Hair = $"{t.Mod}|{t.MeshPath}" });
                    var r = ConvertOne(t);
                    slots[index - 1] = r;
                    Print(t, r, index, StressFile(t, r));
                    Checkpoint(r);
                }
            }
            else
            {
                // Several hairs at once. Everything shared is loaded before the workers start and only read after that; each
                // hair opens its own NIFs. Hairs that write the same output file (a shared hairline, the same mesh from two
                // mods) form one work item and run in list order, so the file ends up as a serial run leaves it.
                Status.Phase($"Preparing {workers} parallel workers (loading what every hair shares)...");
                collision?.Warm();
                Status.Phase($"Converting {targets.Count} hair(s) on {workers} workers...");
                var existed = Directory.Exists(o.Convert.OutModDir)
                    ? Directory.EnumerateDirectories(o.Convert.OutModDir, "*", SearchOption.AllDirectories).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var groups = OutputGroups(targets, t => t.IsSmp ? [] : proc.OutputKeys(t));
                Console.Error.WriteLine($"Converting {targets.Count} hairs on {workers} workers ({groups.Count} work items).");
                var io = new object();
                int started = 0, finished = 0;
                Parallel.ForEach(groups, new ParallelOptions { MaxDegreeOfParallelism = workers }, g =>
                {
                    foreach (int i in g)
                    {
                        if (Status.Cancelled) return;
                        var t = targets[i];
                        lock (io) Emit(o, new { Event = "hair", Index = ++started, Total = targets.Count, Hair = $"{t.Mod}|{t.MeshPath}" });
                        var r = ConvertOne(t);
                        slots[i] = r;
                        lock (io) { Print(t, r, ++finished, null); Checkpoint(r); }
                    }
                });
                if (Status.Cancelled) { Emit(o, new { Event = "cancelled", Done = finished }); Console.WriteLine("Cancelled: the hairs already started were finished."); }
                // A new folder is named the way the first hair to create it spells it; in a serial run that is the first hair in
                // list order, so give every folder this run created that spelling (Windows ignores case, but the output stays
                // the same as a serial run's).
                Status.Phase("Tidying the output folders...");
                FolderCasing(o.Convert.OutModDir, existed, Enumerable.Range(0, targets.Count).Where(i => slots[i] != null).SelectMany(i => slots[i]!.Written));
                // Stress reports are named by file name only: write them in list order, as a serial run does.
                for (int i = 0; i < targets.Count; i++)
                    if (slots[i] is { } r) StressFile(targets[i], r);
            }
            var done = Enumerable.Range(0, targets.Count).Where(i => slots[i] != null).ToList();
            results.AddRange(done.Select(i => slots[i]!));

            // NPC faces: every NPC wearing a converted hair gets its baked face patched (then the plugin may give those hairs the colliders).
            bool wigsOn = o.NpcFaces && o.NpcWigs;
            if (!wigsOn && !o.NoPlugin && !templates && !Status.Cancelled) Wigs.Clear(o.Convert.OutModDir!);     // wigs of an earlier run go when the option is off
            if (o.NpcFaces && !o.NoPlugin && !templates && !Status.Cancelled)
            {
                try
                {
                    Status.Phase("NPC faces: saving the hair list...");
                    var npcMap = ConvertedMap(done);
                    var npc = NpcFaces.Run(src, o.Convert.OutModDir, npcMap, e => Emit(o, e), wigs: wigsOn);
                    Status.Phase("NPC faces: writing the NPC face report...");
                    string npcReport = Path.Combine(ReportsDir, $"npc-faces-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                    Directory.CreateDirectory(Path.GetDirectoryName(npcReport)!);
                    File.WriteAllText(npcReport, JsonSerializer.Serialize(new { Tool = "SMP Hair Auto", Version = ToolVersion, npc.Patched, npc.Skipped, npc.Errors, npc.Notes, Plugins = npc.Plugins, Npcs = npc.Entries }, ReportJson.Options));
                    Console.WriteLine($"NPC face report: {npcReport}");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"NPC faces: not patched ({ex.Message}). Hairs worn by NPCs keep their baked faces.");
                }
            }

            // Plugin: collider head parts + overrides adding them to every converted hair's HDPT record.
            if (o.NoPlugin) ConvertedMap(done);     // only the hair list is updated, so a later Rewrite includes these hairs
            else if (collision != null)
            {
                Emit(o, new { Event = "phase", Text = "Writing the plugin and the SPID file..." });
                var plugin = WritePlugin(done);
                if (src.PluginsTxt == null)
                {
                    ConvertedMap(done);     // the hair list is still saved, for a later run with a load order
                    Console.WriteLine(ModSource.NoLoadOrder);
                }
                if (plugin != null)
                {
                    Console.WriteLine($"\nPlugin: {plugin.Path} (regular, not ESL-flagged), {plugin.Overridden.Count} head part override(s):");
                    foreach (var line in plugin.Overridden) Console.WriteLine("    " + line);
                    foreach (var n in plugin.Notes) Console.WriteLine("    note: " + n);
                    if (!HairPlugin.LoadOrder(src).Contains(HairPlugin.PluginName, StringComparer.OrdinalIgnoreCase))
                        Console.WriteLine($"    WARNING: {HairPlugin.PluginName} is not enabled in the MO2 profile; tick it in the Plugins tab or the colliders will not load.");
                }
            }

            // Where everything was written, so the window can check it sees the same files (MO2's "Create files in mod" or
            // "Start in" settings on the executable can send files elsewhere).
            string pluginPath = Path.Combine(o.Convert.OutModDir, HairPlugin.PluginName);
            Console.WriteLine($"Output written to {Path.GetFullPath(o.Convert.OutModDir)}" + (File.Exists(pluginPath) ? $" (plugin: {pluginPath})" : " (no plugin)"));
            Emit(o, new { Event = "written", OutMod = Path.GetFullPath(o.Convert.OutModDir), Plugin = File.Exists(pluginPath) ? pluginPath : null,
                Hairs = HairManifest.Load(o.Convert.OutModDir).Count });
            Status.Phase("Writing the conversion report...");
            string reportPath = Path.Combine(ReportsDir, $"convert-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            File.WriteAllText(reportPath, JsonSerializer.Serialize(Report(results), ReportJson.Options));
            Console.WriteLine($"\nConverted {results.Count(r => r.Output != null && r.Skipped == null && r.Error == null)}, " +
                              $"skipped {results.Count(r => r.Skipped != null)}, errors {results.Count(r => r.Error != null)}. Report: {reportPath}");
            Emit(o, new { Event = "done", Converted = results.Count(r => r.Output != null && r.Skipped == null && r.Error == null),
                Skipped = results.Count(r => r.Skipped != null), Errors = results.Count(r => r.Error != null), Report = reportPath });
            return results.Any(r => r.Error != null) ? 1 : 0;
        }

        /// <summary>
        /// Renames each folder under <paramref name="root"/> created by this run (not in <paramref name="existed"/>) to the
        /// spelling of the first written path that contains it.
        /// </summary>
        internal static void FolderCasing(string root, HashSet<string> existed, IEnumerable<string> written)
        {
            root = Path.GetFullPath(root);
            var first = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in written)
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(w));
                var chain = new List<string>();
                for (var d = dir; d != null && d.Length > root.Length && d.StartsWith(root, StringComparison.OrdinalIgnoreCase); d = Path.GetDirectoryName(d))
                    chain.Add(d);
                foreach (var d in chain) first.TryAdd(d, d);
            }
            // Parents first, so each child's path below is already spelt right.
            foreach (var want in first.Values.OrderBy(d => d.Length))
            {
                if (existed.Contains(want) || !Directory.Exists(want)) continue;
                var parent = Path.GetDirectoryName(want)!;
                var actual = Directory.EnumerateDirectories(parent).FirstOrDefault(d => Path.GetFileName(d).Equals(Path.GetFileName(want), StringComparison.OrdinalIgnoreCase));
                if (actual == null || Path.GetFileName(actual) == Path.GetFileName(want)) continue;
                string tmp = actual + ".casing-" + Guid.NewGuid().ToString("N");
                Directory.Move(actual, tmp);
                Directory.Move(tmp, Path.Combine(parent, Path.GetFileName(want)));
            }
        }

        /// <summary>
        /// Target indices grouped so that hairs writing a common output file (by key) share a group; each group lists its hairs
        /// in target order, and the groups are ordered by their first hair.
        /// </summary>
        internal static List<List<int>> OutputGroups(List<HairNif> targets, Func<HairNif, IEnumerable<string>> keys)
        {
            var parent = Enumerable.Range(0, targets.Count).ToArray();
            int Root(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
            var owner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < targets.Count; i++)
                foreach (var k in keys(targets[i]))
                {
                    if (owner.TryGetValue(k, out int j)) { int a = Root(i), b = Root(j); if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b); }
                    else owner[k] = i;
                }
            return Enumerable.Range(0, targets.Count).GroupBy(Root).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
        }

        /// <summary>Accepts a full NIF path or "Mod|meshes\path" as printed in reports.</summary>
        private static HairNif Resolve(ScanReport report, string spec)
        {
            HairNif? hit;
            if (spec.Contains('|'))
            {
                var parts = spec.Split('|', 2);
                hit = report.Nifs.FirstOrDefault(n => n.Mod.Equals(parts[0], StringComparison.OrdinalIgnoreCase)
                                                      && n.MeshPath.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                string full = Path.GetFullPath(spec);
                hit = report.Nifs.FirstOrDefault(n => n.FullPath.Equals(full, StringComparison.OrdinalIgnoreCase));
            }
            return hit ?? throw new ArgumentException($"Not a hair NIF found by the scan: {spec}");
        }

        /// <param name="allowOwnMod">The output mod may be its own folder directly inside the mods folder (it is marked and
        /// never read as a source), but nothing may be written inside another mod.</param>
        private static void GuardOutside(string path, string modsRoot, bool allowOwnMod = false)
        {
            if (OutputRefusal(path, modsRoot, allowOwnMod) is { } why) throw new ArgumentException(why);
        }

        /// <summary>
        /// Why the tool may not write to <paramref name="path"/> (null: it may). Inside the mods folder it writes only to a mod
        /// folder of its own: one that does not exist yet, is empty, holds only MO2's meta.ini (a mod created in MO2 for the
        /// output), or is marked as this tool's output. Every other mod is read-only.
        /// </summary>
        internal static string? OutputRefusal(string path, string modsRoot, bool allowOwnMod)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string d = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsRoot)) + Path.DirectorySeparatorChar;
            if (full.Equals(Path.TrimEndingDirectorySeparator(d), StringComparison.OrdinalIgnoreCase))
                return $"The output folder {path} is the mods folder itself: pick a folder inside it (for example <mods>\\SMP Hair Auto). Mods are only ever read.";
            if (!full.StartsWith(d, StringComparison.OrdinalIgnoreCase)) return null;
            bool direct = Path.GetDirectoryName(full)!.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsRoot)), StringComparison.OrdinalIgnoreCase);
            if (allowOwnMod && direct)
            {
                if (!Directory.Exists(full) || File.Exists(Path.Combine(full, ModSource.OutputMarker))) return null;
                var entries = Directory.EnumerateFileSystemEntries(full).Select(Path.GetFileName).ToList();
                if (entries.All(e => e != null && e.Equals("meta.ini", StringComparison.OrdinalIgnoreCase))) return null;
                return $"The output folder {path} is another mod (it holds {entries.Count} file(s) or folder(s) that are not this tool's): " +
                       "rename or remove that mod in MO2 first (the SMP Hair Auto window offers to rename it for you), or pick another output folder. " +
                       "Mods are only ever read.";
            }
            return $"The output folder {path} lies inside another mod or is the mods folder itself: pick a folder directly inside the " +
                   "mods folder (for example <mods>\\SMP Hair Auto) or outside it. Mods are only ever read.";
        }

        /// <summary>
        /// Inspect and Fix, a cleanup pass after the conversion: inspect everything, convert again (with the targeted fix) only the
        /// hairs flagged for a far piece, check only those hairs again, and put back the first conversion of every hair the fix did
        /// not clear. Needs the same source arguments as convert (the flagged hairs are read from the mods again).
        /// </summary>
        private static int InspectAndFix(Opts o)
        {
            string outMod = Path.GetFullPath(o.Convert.OutModDir!);
            string meshes = Path.Combine(outMod, "meshes");
            int workers = Math.Max(1, o.Workers ?? Environment.ProcessorCount);
            var sw = Stopwatch.StartNew();
            Emit(o, new { Event = "start", Total = 0 });
            Console.WriteLine("Inspect and Fix: inspecting all converted hairs...");
            LoadHairParts(o);
            Status.Phase("Inspecting the converted hairs in the output mod...");
            var results = HairCheck.Run(outMod, workers, (r, i, n) => Emit(o, new { Event = "inspected", Index = i, Total = n, Hair = r.Nif, r.Severity }));
            static bool FarPiece(HairCheckResult r) => r.Findings.Any(f => f.Check == "4 far piece" && f.Severity == "Problem");
            static bool Embedded(HairCheckResult r) => r.Findings.Any(f => f.Check == "8 embedded rope");
            // Each fix is confirmed only for what the hair was flagged for.
            static bool Cleared(HairCheckResult before, HairCheckResult now) => (!FarPiece(before) || !FarPiece(now)) && (!Embedded(before) || !Embedded(now));
            // Hairs a former run fixed and confirmed (and that have not been converted again since) are listed in the output mod. Inspect
            // flags a piece by the chain of its first vertex, so it can flag them again; they are judged chain by chain, as the fix
            // confirmed them, and are only fixed again if that fails.
            string fixedPath = Path.Combine(outMod, "smp-hair-tool-fixed.json");
            var fixedHairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try { if (File.Exists(fixedPath)) foreach (var kv in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(fixedPath)) ?? []) fixedHairs[kv.Key] = kv.Value; }
            catch (Exception ex) when (ex is JsonException or IOException) { }
            string Stamp(string rel) { var fi = new FileInfo(Path.Combine(meshes, rel)); return fi.Exists ? $"{fi.Length}-{fi.LastWriteTimeUtc.Ticks}" : ""; }
            bool listChanged = false;
            var trusted = results.Where(r => (FarPiece(r) || Embedded(r)) && fixedHairs.TryGetValue(r.Nif, out var st) && st == Stamp(r.Nif)).ToList();
            if (trusted.Count > 0)
            {
                Console.WriteLine($"Inspect and Fix: {trusted.Count} flagged hair(s) were fixed in an earlier run: judged chain by chain, converted again only if that fails.");
                foreach (var c in HairCheck.Check(outMod, trusted.Select(r => r.Nif), perChain: true))
                {
                    int idx = results.FindIndex(x => x.Nif.Equals(c.Nif, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0) results[idx] = c;
                }
            }
            var flagged = results.Where(r => FarPiece(r) || Embedded(r)).ToList();
            Console.WriteLine($"Inspect and Fix: {flagged.Count(FarPiece)} hair(s) flagged for a far piece, {flagged.Count(Embedded)} for a rope lying in its own sheet.");
            if (flagged.Count > 0 && !Status.Cancelled)
            {
                var src = Source(o);
                Console.Error.WriteLine($"Scanning {src.Mods.Count} mods for hair...");
                var report = RunScan(o, src, progress: false);
                static string Key(string meshPath) => (meshPath.StartsWith("meshes\\", StringComparison.OrdinalIgnoreCase) ? meshPath[7..] : meshPath).ToLowerInvariant();
                var byKey = flagged.ToDictionary(r => r.Nif.ToLowerInvariant());
                var targets = report.Nifs.Where(n => n.IsCandidate && n.ModEnabled != false && byKey.ContainsKey(Key(n.MeshPath))).ToList();
                var fixable = targets.Select(t => byKey[Key(t.MeshPath)]).DistinctBy(r => r.Nif.ToLowerInvariant()).ToList();
                Console.WriteLine($"Inspect and Fix: {fixable.Count} of them found in the mods; the others stay as they are.");
                if (fixable.Count > 0)
                {
                    // The first conversion of each hair (its NIF, XML and hairline files) is kept until the fix is confirmed.
                    string backup = Path.Combine(Path.GetTempPath(), "smp-hair-auto-fix-" + Guid.NewGuid().ToString("N"));
                    IEnumerable<string> Files(HairCheckResult r)
                    {
                        foreach (var rel in new[] { r.Nif, r.Hairline }.Where(x => x != null).Select(x => x!))
                        {
                            yield return rel;
                            yield return Path.Combine(Path.GetDirectoryName(rel) ?? "", "XML", Path.GetFileNameWithoutExtension(rel) + ".xml");
                        }
                    }
                    foreach (var r in fixable)
                        foreach (var rel in Files(r))
                            if (File.Exists(Path.Combine(meshes, rel)))
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(backup, rel))!);
                                File.Copy(Path.Combine(meshes, rel), Path.Combine(backup, rel), overwrite: true);
                            }
                    try
                    {
                        o.Positional.Clear();
                        o.Positional.AddRange(targets.Select(t => $"{t.Mod}|{t.MeshPath}"));
                        o.Convert.Overwrite = true;
                        RegionRigger.SplitFront = true;
                        RegionRigger.MergeRopes = fixable.SelectMany(r => r.Findings.Where(f => f.Check == "8 embedded rope" && f.Prefix != null))
                            .GroupBy(f => f.Prefix!).ToDictionary(g => g.Key, g => g.SelectMany(f => f.Stems ?? []).ToHashSet());
                        Status.Phase($"Inspect and Fix: converting {targets.Count} flagged hair(s) again...");
                        int code = Convert(o);
                        if (code != 0) return code;
                        // Only the fixed hairs are inspected again, each chain judged on the hair it drives; the fix is confirmed or reverted per hair.
                        Console.WriteLine("Inspect and Fix: checking the fixed hairs...");
                        Emit(o, new { Event = "phase", Text = "Checking the fixed hairs again..." });
                        var again = HairCheck.Check(outMod, fixable.Select(r => r.Nif), perChain: true).ToDictionary(r => r.Nif.ToLowerInvariant());
                        // The careful plan can put a hair's cards into different regions, so a rope lying in its sheet may turn up in a
                        // region the hair was not flagged for. Those regions get merged too, and only those hairs are converted again
                        // (at most twice more).
                        for (int round = 2; round <= 3 && !Status.Cancelled; round++)
                        {
                            var retry = new HashSet<string>();
                            foreach (var r in fixable)
                            {
                                if (!again.TryGetValue(r.Nif.ToLowerInvariant(), out var cur)) continue;
                                foreach (var f in cur.Findings.Where(f => f.Check == "8 embedded rope" && f.Prefix != null))
                                {
                                    if (!RegionRigger.MergeRopes.TryGetValue(f.Prefix!, out var set)) RegionRigger.MergeRopes[f.Prefix!] = set = [];
                                    if ((f.Stems ?? []).Aggregate(false, (a, st) => set.Add(st) | a)) retry.Add(r.Nif.ToLowerInvariant());
                                }
                            }
                            if (retry.Count == 0) break;
                            Console.WriteLine($"Inspect and Fix: round {round}: {retry.Count} hair(s) show a rope in its sheet in the new regions too: merged there as well.");
                            o.Positional.Clear();
                            o.Positional.AddRange(targets.Where(t => retry.Contains(Key(t.MeshPath))).Select(t => $"{t.Mod}|{t.MeshPath}"));
                            Status.Phase($"Inspect and Fix: round {round}: converting {retry.Count} hair(s) again...");
                            code = Convert(o);
                            if (code != 0) return code;
                            foreach (var c in HairCheck.Check(outMod, fixable.Where(r => retry.Contains(r.Nif.ToLowerInvariant())).Select(r => r.Nif), perChain: true))
                                again[c.Nif.ToLowerInvariant()] = c;
                        }
                        foreach (var r in fixable)
                        {
                            string name = Path.GetFileNameWithoutExtension(r.Nif);
                            if (again.TryGetValue(r.Nif.ToLowerInvariant(), out var now) && Cleared(r, now))
                            {
                                Console.WriteLine($"    fixed {name}");
                                fixedHairs[r.Nif] = Stamp(r.Nif); listChanged = true;
                                results[results.IndexOf(r)] = now;
                                continue;
                            }
                            Console.WriteLine($"    the fix did not clear {name}: its first conversion is put back");
                            foreach (var rel in Files(r))
                                if (File.Exists(Path.Combine(backup, rel))) File.Copy(Path.Combine(backup, rel), Path.Combine(meshes, rel), overwrite: true);
                        }
                    }
                    finally
                    {
                        RegionRigger.SplitFront = false; RegionRigger.MergeRopes = new();
                        try { Directory.Delete(backup, recursive: true); } catch (IOException) { }
                    }
                    results = results.OrderBy(r => HairCheck.Rank(r.Severity)).ThenBy(r => r.Nif, StringComparer.OrdinalIgnoreCase).ToList();
                }
            }
            // A mass hanging free from one gathered root (a ponytail) that still has head or spine weight, or the short-hair hold ("9 group
            // rope"): the hair is planned again with its overlapping parts of the same kind as ONE mesh (one rig, one XML), the gathered
            // mass becoming a free rope. Only the flagged hairs; each is checked again for that finding and put back if it is still flagged.
            static bool GroupRope(HairCheckResult r) => r.Findings.Any(f => f.Check == "9 group rope");
            var groupFlagged = results.Where(GroupRope).ToList();
            // NIFs of the hairs the group fix confirmed (the hair and all its parts): no later pass may change them.
            var confirmedNorm = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var refreshedNif = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var bandsBefore = groupFlagged.ToDictionary(r => r.Nif, r => HairCheck.GroupBands.GetValueOrDefault(Path.GetFileName(r.Nif)) ?? "(not measured)", StringComparer.OrdinalIgnoreCase);
            string BandsNow(HairCheckResult r) => HairCheck.GroupBands.GetValueOrDefault(Path.GetFileName(r.Nif)) ?? "(not measured)";
            Console.WriteLine($"Inspect and Fix: {groupFlagged.Count} hair(s) flagged for a free-hanging mass that kept head or spine weight.");
            if (groupFlagged.Count > 0 && !Status.Cancelled)
            {
                Emit(o, new { Event = "phase", Text = $"Free-hanging mass fix and re-check ({groupFlagged.Count} hairs)..." });
                var src = Source(o);
                Console.Error.WriteLine($"Scanning {src.Mods.Count} mods for hair...");
                var report = RunScan(o, src, progress: false);
                static string GKey(string meshPath) => (meshPath.StartsWith("meshes\\", StringComparison.OrdinalIgnoreCase) ? meshPath[7..] : meshPath).ToLowerInvariant();
                var byKey = groupFlagged.ToDictionary(r => r.Nif.ToLowerInvariant());
                // A flagged NIF is converted through the hair it belongs to: the hair itself, or the head part that lists it as an extra part
                // (Cinderace2 is a part of the Cinderace hair, not a hair of its own in the scan).
                var hps = src.HeadParts ?? HeadPartIndex.Build(src);
                static string NormOf(string nif) => HeadPartIndex.Norm(Path.Combine("meshes", nif));
                var flaggedNorm = byKey.ToDictionary(kv => NormOf(kv.Key), kv => kv.Value);
                var targetOf = new Dictionary<HairCheckResult, HairNif>();
                foreach (var n in report.Nifs.Where(n => n.IsCandidate && n.ModEnabled != false))
                {
                    if (byKey.TryGetValue(GKey(n.MeshPath), out var own)) targetOf[own] = n;
                    if (hps.TryGetValue(HeadPartIndex.Norm(n.MeshPath), out var hp))
                        foreach (var ex in hp.ExtraParts)
                            if (flaggedNorm.TryGetValue(ex, out var part) && !targetOf.ContainsKey(part)) targetOf[part] = n;
                }
                var targets = targetOf.Values.DistinctBy(t => t.FullPath, StringComparer.OrdinalIgnoreCase).ToList();
                var fixable = targetOf.Keys.ToList();
                foreach (var r in groupFlagged.Where(r => !targetOf.ContainsKey(r)))
                    FixLog.Add($"{r.Nif}: not fixed: no hair or head part in the mods lists it (hair not found in the scan, mod disabled, or not a candidate)");
                Console.WriteLine($"Inspect and Fix: {fixable.Count} of them found in the mods; the others stay as they are.");
                if (fixable.Count > 0)
                {
                    // Every file the conversion replaces (the hair's NIF and XML, its parts and hairline) is kept until the fix is confirmed;
                    // a file the conversion creates is removed if the fix is put back.
                    string backup = Path.Combine(Path.GetTempPath(), "smp-hair-auto-group-" + Guid.NewGuid().ToString("N"));
                    var io = new object();
                    var copies = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    var filesOf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        ProceduralConverter.BeforeCommit = (t, path) =>
                        {
                            lock (io)
                            {
                                if (!filesOf.TryGetValue(GKey(t.MeshPath), out var list)) filesOf[GKey(t.MeshPath)] = list = [];
                                list.Add(path);
                                if (copies.ContainsKey(path)) return;
                                string? copy = null;
                                if (File.Exists(path))
                                {
                                    copy = Path.Combine(backup, copies.Count.ToString());
                                    Directory.CreateDirectory(backup);
                                    File.Copy(path, copy, overwrite: true);
                                }
                                copies[path] = copy;
                            }
                        };
                        o.Positional.Clear();
                        o.Positional.AddRange(targets.Select(t => $"{t.Mod}|{t.MeshPath}"));
                        o.Convert.Overwrite = true;
                        ProceduralConverter.GroupPlan = true;
                        RegionRigger.GatherRopes = true;
                        int code = Convert(o);
                        if (code != 0) return code;
                        Console.WriteLine("Inspect and Fix: checking the fixed hairs...");
                        Emit(o, new { Event = "phase", Text = "Checking the fixed hairs again..." });
                        var again = HairCheck.Check(outMod, fixable.Select(r => r.Nif)).ToDictionary(r => r.Nif.ToLowerInvariant());
                        // The flagged NIFs of one target are one unit: the fix stays only if none of them is flagged again.
                        foreach (var grp in fixable.GroupBy(r => targetOf[r].FullPath, StringComparer.OrdinalIgnoreCase))
                        {
                            var tgt = targetOf[grp.First()];
                            string tname = Path.GetFileNameWithoutExtension(tgt.MeshPath);
                            var still = grp.Where(r => !again.TryGetValue(r.Nif.ToLowerInvariant(), out var now) || GroupRope(now)).ToList();
                            var files = filesOf.GetValueOrDefault(GKey(tgt.MeshPath)) ?? [];
                            if (still.Count == 0)
                            {
                                foreach (var r in grp)
                                {
                                    Console.WriteLine($"    fixed {Path.GetFileNameWithoutExtension(r.Nif)}"); results[results.IndexOf(r)] = again[r.Nif.ToLowerInvariant()];
                                    string hk = HeadPartIndex.Norm(r.Nif);
                                    confirmedNorm.Add(hk); refreshedNif.Add(r.Nif);
                                    if (HairCheck.HairParts?.GetValueOrDefault(hk) is { } ps) foreach (var pk in ps) confirmedNorm.Add(pk);
                                }
                                FixLog.Add($"{string.Join(", ", grp.Select(r => r.Nif))}: replaced through {tname} ({files.Count} file(s) written or removed); re-check clean over the whole mass (no head/spine weight and no short-hair hold left on it). " +
                                           "Mass by band (4 units below the gather point: vertices, head/spine, held) before: " + string.Join(" | ", grp.Select(r => bandsBefore.GetValueOrDefault(r.Nif, "?"))) + " after: " + string.Join(" | ", grp.Select(BandsNow)));
                                continue;
                            }
                            string why = string.Join("; ", still.Select(r => again.TryGetValue(r.Nif.ToLowerInvariant(), out var now)
                                ? $"{Path.GetFileNameWithoutExtension(r.Nif)}: " + string.Join(" ", now.Findings.Where(f => f.Check == "9 group rope").Select(f => f.Detail))
                                : $"{Path.GetFileNameWithoutExtension(r.Nif)}: could not be checked again"));
                            Console.WriteLine($"    the fix did not clear {tname}: its first conversion is put back");
                            foreach (var path in files)
                            {
                                if (copies.GetValueOrDefault(path) is { } copy) File.Copy(copy, path, overwrite: true);
                                else if (File.Exists(path)) File.Delete(path);
                            }
                            FixLog.Add($"{string.Join(", ", grp.Select(r => r.Nif))}: reverted ({tname}'s first conversion put back, {files.Count} file(s)); still flagged after the fix: {why}. Mass by band before: " + string.Join(" | ", grp.Select(r => bandsBefore.GetValueOrDefault(r.Nif, "?"))) + " after the fix: " + string.Join(" | ", grp.Select(BandsNow)));
                        }
                    }
                    finally
                    {
                        ProceduralConverter.GroupPlan = false; RegionRigger.GatherRopes = false; ProceduralConverter.BeforeCommit = null;
                        try { Directory.Delete(backup, recursive: true); } catch (IOException) { }
                    }
                    // The parts of a confirmed hair were rewritten with it: their entries (inspected before the fix) are measured again.
                    var stale = results.Where(r => confirmedNorm.Contains(HeadPartIndex.Norm(r.Nif)) && !refreshedNif.Contains(r.Nif)).ToList();
                    if (stale.Count > 0)
                        foreach (var c in HairCheck.Check(outMod, stale.Select(r => r.Nif)))
                        {
                            int idx = results.FindIndex(x => x.Nif.Equals(c.Nif, StringComparison.OrdinalIgnoreCase));
                            if (idx >= 0) results[idx] = c;
                        }
                    results = results.OrderBy(r => HairCheck.Rank(r.Severity)).ThenBy(r => r.Nif, StringComparer.OrdinalIgnoreCase).ToList();
                }
            }
            // The confirmed fixes are remembered (entries of hairs converted again since are dropped).
            foreach (var k in fixedHairs.Keys.Where(k => fixedHairs[k] != Stamp(k)).ToList()) { fixedHairs.Remove(k); listChanged = true; }
            if (listChanged)
                try { File.WriteAllText(fixedPath, JsonSerializer.Serialize(fixedHairs, ReportJson.Options)); } catch (IOException) { }
            // Short hair with no spring ("5 sag"): its XML links get the spring the converter gives short hair today. Only the
            // flagged hairs change, and each is checked again and put back if the sag is still flagged.
            // Hairs the group fix confirmed are left alone: the spring would give their free-hanging mass the short-hair hold again.
            var sagging = results.Where(r => r.Findings.Any(f => f.Check == "5 sag") && !confirmedNorm.Contains(HeadPartIndex.Norm(r.Nif))).ToList();
            foreach (var r in results.Where(r => r.Findings.Any(f => f.Check == "5 sag") && confirmedNorm.Contains(HeadPartIndex.Norm(r.Nif))))
                FixLog.Add($"{r.Nif}: sag fix not applied: the hair was confirmed by the free-hanging mass fix");
            Console.WriteLine($"Inspect and Fix: {sagging.Count} short hair(s) flagged for sag.");
            if (sagging.Count > 0) Emit(o, new { Event = "phase", Text = $"Short hair sag fix and re-check ({sagging.Count} hairs)..." });
            if (sagging.Count > 0 && !Status.Cancelled)
            {
                string backup = Path.Combine(Path.GetTempPath(), "smp-hair-auto-sag-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(backup);
                try
                {
                    var changed = new List<HairCheckResult>();
                    foreach (var r in sagging)
                    {
                        string xml = HairCheck.XmlOf(Path.Combine(meshes, r.Nif));
                        if (!File.Exists(xml)) continue;
                        File.Copy(xml, Path.Combine(backup, changed.Count + ".xml"), overwrite: true);
                        if (SagFix.Apply(xml)) changed.Add(r);
                        else File.Delete(Path.Combine(backup, changed.Count + ".xml"));
                    }
                    var after = HairCheck.Check(outMod, changed.Select(r => r.Nif)).ToDictionary(r => r.Nif.ToLowerInvariant());
                    for (int i = 0; i < changed.Count; i++)
                    {
                        var r = changed[i];
                        if (after.TryGetValue(r.Nif.ToLowerInvariant(), out var now) && !now.Findings.Any(f => f.Check == "5 sag") && !GroupRope(now))
                        {
                            Console.WriteLine($"    spring added to {Path.GetFileNameWithoutExtension(r.Nif)}");
                            results[results.IndexOf(r)] = now;
                        }
                        else
                        {
                            Console.WriteLine($"    the spring did not clear {Path.GetFileNameWithoutExtension(r.Nif)} (or made its free-hanging mass stiff): its XML is put back");
                            File.Copy(Path.Combine(backup, i + ".xml"), HairCheck.XmlOf(Path.Combine(meshes, r.Nif)), overwrite: true);
                        }
                    }
                    results = results.OrderBy(r => HairCheck.Rank(r.Severity)).ThenBy(r => r.Nif, StringComparer.OrdinalIgnoreCase).ToList();
                }
                finally { try { Directory.Delete(backup, recursive: true); } catch (IOException) { } }
            }
            Console.WriteLine();
            foreach (var r in results.Where(r => r.Severity is "Problem" or "Warning"))
                Console.WriteLine($"{r.Severity,-8} {r.Nif}: {string.Join("; ", r.Findings.Where(f => f.Severity != "Info").Select(f => f.Detail))}");
            return FinishInspect(o, results, sw);
        }

        /// <summary>
        /// Reads the head-part records (as the converter does) so Inspect judges a hair and its extra parts as one hair. Without the
        /// mods or the records, every NIF is judged on its own, as before.
        /// </summary>
        private static void LoadHairParts(Opts o)
        {
            HairCheck.HairParts = null; HairCheck.HairPartsError = null;
            try
            {
                var src = Source(o, withBsa: false);
                HairCheck.HairParts = HairCheck.PartsOf(src.HeadParts ?? HeadPartIndex.Build(src));
            }
            catch (Exception ex)
            {
                HairCheck.HairPartsError = $"{ex.GetType().Name}: {ex.Message}";
                Console.Error.WriteLine($"Inspect: head-part records not available ({ex.Message}); hairs are judged NIF by NIF.");
            }
        }

        /// <summary>Inspects every converted hair in the output mod (read-only), on all cores.</summary>
        private static int InspectOutput(Opts o)
        {
            string outMod = Path.GetFullPath(o.Convert.OutModDir!);
            int workers = Math.Max(1, o.Workers ?? Environment.ProcessorCount);
            var sw = Stopwatch.StartNew();
            Emit(o, new { Event = "start", Total = 0 });
            LoadHairParts(o);
            Status.Phase("Inspecting the converted hairs in the output mod...");
            var results = HairCheck.Run(outMod, workers, (r, i, n) =>
            {
                Emit(o, new { Event = "inspected", Index = i, Total = n, Hair = r.Nif, r.Severity });
                if (r.Severity is "Problem" or "Warning")
                    Console.WriteLine($"{r.Severity,-8} {r.Nif}: {string.Join("; ", r.Findings.Where(f => f.Severity != "Info").Select(f => f.Detail))}");
            });
            return FinishInspect(o, results, sw);
        }

        private static int FinishInspect(Opts o, List<HairCheckResult> results, Stopwatch sw)
        {
            string reportPath = Path.Combine(ReportsDir, $"inspect-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            Directory.CreateDirectory(ReportsDir);
            File.WriteAllText(reportPath, JsonSerializer.Serialize(Report(results), ReportJson.Options));
            int p = results.Count(r => r.Severity == "Problem"), w = results.Count(r => r.Severity == "Warning");
            Console.WriteLine();
            Console.WriteLine($"Inspected {results.Count} converted NIFs in {sw.Elapsed.TotalSeconds:0}s: {p} with problems, {w} with warnings. Report: {reportPath}");
            foreach (var g in results.SelectMany(r => r.Findings.Select(f => (f.Check, f.Severity))).GroupBy(x => x).OrderBy(g => g.Key.Check))
                Console.WriteLine($"    {g.Key.Check} ({g.Key.Severity}): {g.Count()}");
            Emit(o, new { Event = "done", Converted = results.Count, Skipped = w, Errors = p, Report = reportPath });
            return 0;
        }

        private static int Inspect(string nif)
        {
            var r = NifInspector.Inspect(nif);
            Console.WriteLine(JsonSerializer.Serialize(r, ReportJson.Options));
            return r.Error == null ? 0 : 1;
        }

        /// <summary>Set by --logs-dir (the window passes its data folder); null: %LOCALAPPDATA%\SMPHairAuto\logs.</summary>
        private static string? LogsOverride;

        /// <summary>Folder for crash logs (shared with the window).</summary>
        public static string LogsDir => LogsOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SMPHairAuto", "logs");

        /// <summary>Writes the error, the tool version and the command line to a crash log; returns its path.</summary>
        internal static string CrashLog(Exception ex, IEnumerable<string> args)
        {
            try
            {
                Directory.CreateDirectory(LogsDir);
                string p = Path.Combine(LogsDir, $"crash-smp-hair-tool-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                File.WriteAllText(p, $"SMP Hair Auto (smp-hair-tool) {ToolVersion}{Environment.NewLine}{DateTime.Now:O}{Environment.NewLine}" +
                                     $"smp-hair-tool {string.Join(" ", args)}{Environment.NewLine}{Environment.NewLine}{ex}");
                return p;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "(the log could not be written: " + e.Message + ")"; }
        }

        /// <summary>What to do when the converter runs inside MO2's virtual file system.</summary>
        public const string NotBlacklisted =
            "smp-hair-tool.exe is running inside Mod Organizer 2's virtual file system, which can crash long conversions and send " +
            "files to the wrong mod. It will not run until it is excluded:\n" +
            "  1. Close SMP Hair Auto.\n" +
            "  2. In MO2: Settings > Workarounds > Executables Blacklist, add  smp-hair-tool.exe  on a line of its own, OK.\n" +
            "  3. Start SMP Hair Auto from MO2 again (restart MO2 if it still appears).";

        /// <summary>MO2's virtual file system (usvfs) is loaded into this process: it was started under MO2 and not blacklisted.</summary>
        internal static bool UsvfsLoaded(IEnumerable<string> moduleNames) =>
            moduleNames.Any(m => Path.GetFileName(m).StartsWith("usvfs", StringComparison.OrdinalIgnoreCase));

        /// <summary>The modules loaded into this process (replaced in tests to simulate running inside MO2).</summary>
        internal static Func<IEnumerable<string>> ModuleSource = LoadedModules;

        private static IEnumerable<string> LoadedModules()
        {
            try { return System.Diagnostics.Process.GetCurrentProcess().Modules.Cast<System.Diagnostics.ProcessModule>().Select(m => m.ModuleName).ToList(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { return []; }
        }

        /// <summary>
        /// The output mod is always "SMP Hair Auto" under MO2. When a folder of that name directly in the mods folder is another
        /// mod, it is renamed aside ("SMP Hair Auto (old yyyy-MM-dd HH-mm)", never deleted or overwritten); returns the new
        /// name, or null when nothing had to move.
        /// </summary>
        internal static string? ClaimOutput(string outMod, string modsRoot, DateTime? now = null)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outMod));
            if (!Directory.Exists(full) || OutputRefusal(full, modsRoot, allowOwnMod: true) == null) return null;
            if (!Path.GetDirectoryName(full)!.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsRoot)), StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(full).Equals(ModSource.DefaultOutputModName, StringComparison.OrdinalIgnoreCase)) return null;
            string stamp = (now ?? DateTime.Now).ToString("yyyy-MM-dd HH-mm");
            string target = Path.Combine(Path.GetDirectoryName(full)!, $"{ModSource.DefaultOutputModName} (old {stamp})");
            for (int i = 2; Directory.Exists(target); i++) target = Path.Combine(Path.GetDirectoryName(full)!, $"{ModSource.DefaultOutputModName} (old {stamp}) {i}");
            Directory.Move(full, target);
            return target;
        }

        /// <summary>The path lies inside (or is) the folder.</summary>
        internal static bool IsInside(string path, string folder)
        {
            string p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), f = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            return p.Equals(f, StringComparison.OrdinalIgnoreCase) || p.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static int PrintVersion() { Console.WriteLine($"SMP Hair Auto (smp-hair-tool) {ToolVersion}"); return 0; }

        private static int Dump(string nif) { Nif.Dump(nif); return 0; }

        /// <summary>Prints records of one type (optionally filtered by EDID/model substring) with their subrecords.</summary>
        private static int EspDump(string plugin, string type, string? filter)
        {
            var f = EspFile.Read(plugin, type);
            Console.WriteLine($"{f.Name}: masters [{string.Join(", ", f.Masters)}], {f.Records.Count} {type} records");
            foreach (var r in f.Records)
            {
                if (filter != null && !(r.EditorId ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && !(r.Model ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                Console.WriteLine($"{r.Type} {r.FormId:X8} flags={r.Flags:X} {r.EditorId}");
                foreach (var s in r.Subs)
                {
                    bool text = s.Data.Length > 1 && s.Data[^1] == 0 && s.Data[..^1].All(b => b >= 32 && b < 127);
                    string val = text ? $"'{s.Text}'" : s.Data.Length == 4 ? $"{s.U32:X8} (owner {f.Owner(s.U32)})" : System.Convert.ToHexString(s.Data);
                    Console.WriteLine($"   {s.Type} [{s.Data.Length}] {val}");
                }
            }
            return 0;
        }

        /// <summary>Physics-rig statistics of SMP hair NIFs (head space): chains, spacing, how much of the mesh moves.</summary>
        private static int RigStats(List<string> nifs)
        {
            Console.WriteLine($"{"nif",-26} {"verts",6} {"hang",5} {"bones",5} {"chains",6} {"spacing",7} {"phys>5%",7} {"meanPhys",8} {"tipPhys",7} {"maxInfl",7}");
            foreach (var path in nifs)
            {
                using var nif = Nif.Load(path);
                using var shapes = nif.GetShapes();
                var s = shapes.OrderByDescending(x => x.GetNumVertices()).First();
                var names = Nif.BoneNames(nif, s);
                var hv = Nif.HeadSpaceVerts(nif, s);
                var w = Nif.Weights(nif, s);
                var phys = Enumerable.Range(0, names.Count).Where(b => !names[b].StartsWith("NPC ")).ToHashSet();
                var pw = w.Select(v => v.Where(x => phys.Contains(x.Bone)).Sum(x => x.W)).ToArray();
                float zmin = hv.Min(v => v.Z), zmax = hv.Max(v => v.Z);
                var tips = Enumerable.Range(0, hv.Length).Where(i => hv[i].Z < zmin + (zmax - zmin) * 0.15f).ToArray();
                // Bone positions (head space) from skin-to-bone, chains = bones whose parent is not another physics bone.
                using var head = Nif.HeadXf(nif, s);
                var nodes = Nif.Nodes(nif).ToDictionary(n => n.Name, n => n.Parent);
                var physNames = phys.Select(b => names[b]).ToList();
                var allPhysNodes = nodes.Keys.Where(n => !n.StartsWith("NPC ") && n != "Scene Root" && nodes[n] != null && (physNames.Contains(n) || nodes.Values.Contains(n) && !n.Contains("Root"))).ToHashSet();
                int chains = physNames.Count(n => nodes.TryGetValue(n, out var par) && (par == null || !physNames.Contains(par)));
                var pos = new Dictionary<string, System.Numerics.Vector3>();
                foreach (int b in phys)
                {
                    using var x = new nifly.MatTransform(); nif.GetShapeTransformSkinToBone(s, (uint)b, x);
                    using var inv = x.InverseTransform();
                    pos[names[b]] = Nif.Apply(head, Nif.Apply(inv, System.Numerics.Vector3.Zero));
                }
                var gaps = physNames.Where(n => nodes.TryGetValue(n, out var par) && par != null && pos.ContainsKey(par)).Select(n => System.Numerics.Vector3.Distance(pos[n], pos[nodes[n]!])).ToList();
                Console.WriteLine($"{Path.GetFileName(path),-26} {hv.Length,6} {zmax - zmin,5:0} {physNames.Count,5} {chains,6} {(gaps.Count > 0 ? gaps.Average() : 0),7:0.0} {pw.Count(x => x > 0.05) / (double)pw.Length,7:P0} {pw.Average(),8:0.00} {(tips.Length > 0 ? tips.Average(i => pw[i]) : 0),7:0.00} {w.Max(v => v.Count),7}");
                foreach (var x in shapes) x.Dispose();
            }
            return 0;
        }

        private static int RestPose(string nif)
        {
            var (max, mean) = Validator.RestPose(nif);
            Console.WriteLine($"rest-pose deviation: max {max:0.#####} units, mean {mean:0.#####}");
            return max < 1e-3 ? 0 : 1;
        }

        private static int ValidateXml(Opts o, string xml)
        {
            string xsd = FindXsd(Source(o)) ?? throw new InvalidOperationException("hdtSMP64.xsd not found in any mod");
            var errs = Validator.ValidateXsd(xml, xsd);
            Console.WriteLine(errs.Count == 0 ? $"valid against {xsd}" : string.Join("\n", errs));
            return errs.Count == 0 ? 0 : 1;
        }

        /// <summary>FSMP ships its schema as SKSE\Plugins\hdtSkinnedMeshConfigs\hdtSMP64.xsd.</summary>
        private static string? FindXsd(ModSource src) =>
            (src.Layout == "single-mod" ? [src.Root] : Directory.EnumerateDirectories(src.Root))
            .Select(d => Path.Combine(d, @"SKSE\Plugins\hdtSkinnedMeshConfigs\hdtSMP64.xsd"))
            .FirstOrDefault(File.Exists);

        /// <summary>Marks the output mod so scans skip it even if it is copied into the mods folder.</summary>
        private static void WriteMarker(string outMod)
        {
            Directory.CreateDirectory(outMod);
            File.WriteAllText(Path.Combine(outMod, ModSource.OutputMarker), "{ \"generator\": \"smp-hair-tool\" }");
        }
    }
}
