using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SmpHairTool;

/// <summary>Classifies mesh paths as hair, hairline, or excluded.</summary>
internal sealed partial class HairMatcher(IEnumerable<string> extraFragments)
{
    private readonly string[] _fragments = new[] { "hair", "apachii" }
        .Concat(extraFragments)
        .Select(f => f.ToLowerInvariant())
        .ToArray();

    /// <summary>Generated-output mods whose meshes are copies of other mods' files.</summary>
    public static readonly string[] ExcludedMods = ["PGPatcher Output"];

    // Headparts that live in hair folders but are not hair, or need no physics.
    [GeneratedRegex(@"horns|scalp|shaved|beard|brow(?!n)|mustache|moustache|sideburn|stubble|tusk", RegexOptions.IgnoreCase)]
    private static partial Regex NonHairPart();

    // Hair attached to helmets, hoods and armor pieces (armor addons, not headparts).
    [GeneratedRegex(@"hood|helmet|helm|circlet|mask", RegexOptions.IgnoreCase)]
    private static partial Regex ArmorPiece();

    [GeneratedRegex(@"(^|\\)(armor|clothes|clothing)\\|\\armor\\", RegexOptions.IgnoreCase)]
    private static partial Regex ArmorPath();

    [GeneratedRegex(@"^actors\\(?!character\\|dlc0\d\\character\\)", RegexOptions.IgnoreCase)]
    private static partial Regex CreaturePath();

    /// <param name="meshRelative">Path relative to the mod's meshes folder.</param>
    public bool IsHairPath(string meshRelative)
    {
        string p = meshRelative.ToLowerInvariant();
        if (p.Contains("facegendata")) return false; // baked per-NPC heads
        p = p.Replace("chair", "");                  // furniture/clutter false positive
        return _fragments.Any(p.Contains);
    }

    /// <summary>Why a hair-path NIF is not a conversion candidate, or null if it is one.</summary>
    public static string? ExcludeReason(string mod, string meshRelative)
    {
        if (ExcludedMods.Any(m => m.Equals(mod, StringComparison.OrdinalIgnoreCase))) return "generated-output mod";
        string file = Path.GetFileNameWithoutExtension(meshRelative);
        if (NonHairPart().IsMatch(file)) return "non-hair headpart";
        if (file.StartsWith("virtual", StringComparison.OrdinalIgnoreCase) || file.Contains("collision", StringComparison.OrdinalIgnoreCase))
            return "SMP collision helper";
        if (ArmorPiece().IsMatch(file) || ArmorPath().IsMatch(meshRelative)) return "armor piece";
        if (CreaturePath().IsMatch(meshRelative)) return "creature";
        return null;
    }

    /// <summary>Hairlines (KS "*HL.nif", vanilla "*hairline*.nif") are static companions, not physics candidates.</summary>
    public static bool IsHairline(string meshRelative)
    {
        string f = Path.GetFileNameWithoutExtension(meshRelative).ToLowerInvariant();
        return f.Contains("hairline") || f.EndsWith("hl");
    }
}

/// <summary>A mod-manager layout: MO2 'mods' folder, Vortex staging folder, or a single mod.</summary>
internal sealed class ModSource
{
    public required string Root { get; init; }
    public required string Layout { get; init; }
    public string? Profile { get; init; }
    /// <summary>The MO2 profiles folder (from ModOrganizer.ini; it need not sit next to the mods folder), or null.</summary>
    public string? ProfilesDir { get; init; }
    /// <summary>Mods in scan order; Priority is higher-wins (MO2 left pane order), null when unknown.</summary>
    public required List<ModEntry> Mods { get; init; }
    /// <summary>Mod folders without a meshes folder. Nothing to scan in them, but their plugins count.</summary>
    public List<ModEntry> PluginOnlyMods { get; init; } = [];
    /// <summary>MO2's overwrite folder, which wins over every mod, or null outside MO2. Not scanned for hair.</summary>
    public string? Overwrite { get; init; }

    /// <summary>Every folder the game gets files from besides its Data folder, lowest priority first: the enabled mods, then overwrite.</summary>
    public IEnumerable<(string Dir, string Name)> Content()
    {
        var mods = Mods.Concat(PluginOnlyMods).Where(m => m.Enabled != false)
            .OrderBy(m => m.Priority ?? -1).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Select(m => (m.Dir, m.Name));
        return Overwrite != null && Directory.Exists(Overwrite) ? mods.Append((Overwrite, OverwriteName)) : mods;
    }

    public const string OverwriteName = "overwrite";
    /// <summary>The game's real Data folder (base game plugins and BSAs), when known.</summary>
    public string? GameData { get; set; }
    /// <summary>Head parts read once while opening the source, so BSA extraction and the scan share one pass over the plugins.</summary>
    public Dictionary<string, HeadPart>? HeadParts { get; set; }

    /// <summary>The active plugin list: the MO2 profile's plugins.txt, else the game's (in AppData, which MO2 also virtualizes).</summary>
    public string? PluginsTxt
    {
        get
        {
            if (Profile != null)
            {
                string pt = Path.Combine(ProfilesDir ?? Path.Combine(Path.GetDirectoryName(Root)!, "profiles"), Profile, "plugins.txt");
                if (File.Exists(pt)) return pt;
            }
            string app = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Skyrim Special Edition", "plugins.txt");
            return File.Exists(app) ? app : null;
        }
    }

    /// <summary>Vortex deploys each file conflict's winner into the Data folder, so Data wins over the staging folders.</summary>
    public bool DataWins => Layout == "vortex-staging" && GameData != null;

    public const string NoLoadOrder = "No plugins.txt was found (in the MO2 profile or %LOCALAPPDATA%\\Skyrim Special Edition), so the load order is unknown. " +
                                      "NPC faces are not patched and no plugin is written. Deploy your mods with MO2 or Vortex, then run again.";

    /// <summary>Base game masters, always active.</summary>
    public static readonly string[] BaseMasters = ["Skyrim.esm", "Update.esm", "Dawnguard.esm", "HearthFires.esm", "Dragonborn.esm"];

    /// <summary>
    /// The game's Data folder: from the MO2 instance's ModOrganizer.ini (gamePath), else the Steam/GOG registry keys.
    /// </summary>
    public static string? DetectGameData(string? mo2Root)
    {
        if (mo2Root != null)
        {
            string ini = Path.Combine(mo2Root, "ModOrganizer.ini");
            if (File.Exists(ini))
                foreach (var line in File.ReadLines(ini))
                    if (line.StartsWith("gamePath=", StringComparison.OrdinalIgnoreCase))
                    {
                        string v = line["gamePath=".Length..].Trim();
                        if (v.StartsWith("@ByteArray(")) v = v["@ByteArray(".Length..].TrimEnd(')');
                        v = v.Replace(@"\\", @"\").Replace('/', '\\');
                        string data = Path.Combine(v, "Data");
                        if (Directory.Exists(data)) return data;
                    }
        }
        if (OperatingSystem.IsWindows())
            foreach (var key in new[] { @"SOFTWARE\WOW6432Node\Bethesda Softworks\Skyrim Special Edition", @"SOFTWARE\WOW6432Node\GOG.com\Games\1711230643" })
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key);
                if (k?.GetValue("installed path") is string p || k?.GetValue("path") is string p2 && (p = p2) != null)
                {
                    string data = Path.Combine(p, "Data");
                    if (Directory.Exists(data)) return data;
                }
            }
        return null;
    }

    /// <summary>The MO2 instance this process runs under (ModOrganizer.exe among its ancestors), if any.</summary>
    public static string? DetectMo2()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var p = System.Diagnostics.Process.GetCurrentProcess();
            for (int depth = 0; depth < 6 && p != null; depth++)
            {
                var parent = ParentOf(p);
                if (parent == null) break;
                string? exe = null;
                try { exe = parent.MainModule?.FileName; } catch { }
                if (exe != null && Path.GetFileName(exe).Equals("ModOrganizer.exe", StringComparison.OrdinalIgnoreCase)) return Path.GetDirectoryName(exe);
                p = parent;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException) { }
        return null;
    }

    private static System.Diagnostics.Process? ParentOf(System.Diagnostics.Process p)
    {
        var pbi = new ProcessBasicInformation();
        if (NtQueryInformationProcess(p.Handle, 0, ref pbi, System.Runtime.InteropServices.Marshal.SizeOf(pbi), out _) != 0) return null;
        try { return System.Diagnostics.Process.GetProcessById(pbi.InheritedFromUniqueProcessId.ToInt32()); }
        catch (ArgumentException) { return null; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr Reserved1, PebBaseAddress, Reserved2_0, Reserved2_1, UniqueProcessId, InheritedFromUniqueProcessId;
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr handle, int cls, ref ProcessBasicInformation info, int len, out int retLen);

    public sealed record ModEntry(string Name, string Dir, bool? Enabled, int? Priority);

    /// <summary>Marker file in the tool's output mod; mods containing it are never scanned.</summary>
    public const string OutputMarker = "smp-hair-tool.json";
    public const string DefaultOutputModName = "SMP Hair Auto";

    public static ModSource Open(string root, string? profile, bool enabledOnly, string? skipModNamed = null)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (HasMeshes(root))
            return new ModSource { Root = root, Layout = "single-mod", Mods = [new(Path.GetFileName(root), root, null, null)] };

        bool vortex = File.Exists(Path.Combine(root, "__vortex_staging_folder"));
        var all = Directory.EnumerateDirectories(root)
            .Where(d => !File.Exists(Path.Combine(d, OutputMarker))
                        && !Path.GetFileName(d).Equals(skipModNamed, StringComparison.OrdinalIgnoreCase)
                        && !Path.GetFileName(d).Equals(DefaultOutputModName, StringComparison.OrdinalIgnoreCase))
            .ToLookup(HasMeshes);
        var dirs = all[true].ToList();

        if (vortex)
        {
            if (enabledOnly)
                Console.Error.WriteLine("Note: Vortex staging has no modlist; --enabled-only is ignored (all staged mods are scanned).");
            return new ModSource
            {
                Root = root, Layout = "vortex-staging",
                Mods = dirs.Select(d => new ModEntry(Path.GetFileName(d), d, null, null)).ToList(),
                PluginOnlyMods = all[false].Select(d => new ModEntry(Path.GetFileName(d), d, null, null)).ToList(),
            };
        }

        var inst = Mo2Instance.Resolve(root);
        var (profName, modlist) = Mo2ModList.Find(inst, profile);
        if (modlist == null && enabledOnly)
            throw new InvalidOperationException(
                $"--enabled-only needs the MO2 profile's modlist.txt, but none was found for the mods folder {root}. Looked for profile " +
                $"'{profile ?? inst.SelectedProfile ?? "(none selected)"}' in {inst.ProfilesDir}" + (inst.Ini != null ? $" (from {inst.Ini})" : " (no ModOrganizer.ini matched this mods folder)") +
                ". Start the tool from MO2, or pass --profile <name>.");

        List<ModEntry> Entries(IEnumerable<string> folders)
        {
            var list = new List<ModEntry>();
            foreach (var d in folders)
            {
                string name = Path.GetFileName(d);
                bool? enabled = null; int? prio = null;
                if (modlist != null && modlist.TryGetValue(name, out var e)) { enabled = e.Enabled; prio = e.Priority; }
                else if (modlist != null) enabled = false; // present on disk but not in the profile
                if (enabledOnly && enabled != true) continue;
                list.Add(new ModEntry(name, d, enabled, prio));
            }
            return list;
        }
        return new ModSource
        {
            Root = root, Layout = modlist != null ? "mo2" : "mod-folders", Profile = profName, ProfilesDir = inst.ProfilesDir,
            Mods = Entries(dirs), PluginOnlyMods = Entries(all[false]),
            Overwrite = inst.Ini != null || modlist != null ? inst.OverwriteDir : null,
        };
    }

    public static bool HasMeshes(string d) => Directory.EnumerateDirectories(d)
        .Any(s => Path.GetFileName(s).Equals("meshes", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The MO2 instance a mods folder belongs to, from ModOrganizer.ini (the portable one next to the instance, or a global one under
/// %LOCALAPPDATA%\ModOrganizer): its profiles folder and selected profile. The mods and profiles folders can live anywhere
/// (mod_directory, profiles_directory, base_directory with %BASE_DIR%); without a matching ini, profiles\ next to mods\.
/// </summary>
internal sealed record Mo2Instance(string? Ini, string ProfilesDir, string? SelectedProfile, string? OverwriteDir = null)
{
    public static Mo2Instance Resolve(string modsDir, string? localAppData = null)
    {
        modsDir = Norm(modsDir);
        string parent = Path.GetDirectoryName(modsDir)!;
        var inis = new List<string> { Path.Combine(parent, "ModOrganizer.ini") };
        string local = Path.Combine(localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModOrganizer");
        if (Directory.Exists(local))
            foreach (var d in Directory.EnumerateDirectories(local).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                inis.Add(Path.Combine(d, "ModOrganizer.ini"));
        foreach (var ini in inis.Where(File.Exists))
        {
            Dictionary<string, string> v;
            try { v = Read(ini); } catch (IOException) { continue; }
            string baseDir = v.TryGetValue("base_directory", out var b) && b.Length > 0 ? b : Path.GetDirectoryName(ini)!;
            string Dir(string key, string dflt) => Norm((v.TryGetValue(key, out var x) && x.Length > 0 ? x : dflt).Replace("%BASE_DIR%", baseDir, StringComparison.OrdinalIgnoreCase));
            if (!Dir("mod_directory", Path.Combine(baseDir, "mods")).Equals(modsDir, StringComparison.OrdinalIgnoreCase)) continue;
            return new Mo2Instance(ini, Dir("profiles_directory", Path.Combine(baseDir, "profiles")), v.GetValueOrDefault("selected_profile"),
                Dir("overwrite_directory", Path.Combine(baseDir, "overwrite")));
        }
        return new Mo2Instance(null, Path.Combine(parent, "profiles"), null, Path.Combine(parent, "overwrite"));
    }

    private static string Norm(string p)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.Replace('/', '\\'))); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return p; }
    }

    /// <summary>Key=value lines of an MO2 ini ([General] and [Settings]); @ByteArray(...) and doubled backslashes undone.</summary>
    public static Dictionary<string, string> Read(string ini)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(ini))
        {
            int eq = line.IndexOf('=');
            if (eq <= 0 || line.StartsWith('[')) continue;
            string k = line[..eq].Trim(), val = line[(eq + 1)..].Trim();
            if (val.StartsWith("@ByteArray(") && val.EndsWith(')')) val = val["@ByteArray(".Length..^1];
            val = val.Trim('"').Replace(@"\\", @"\");
            map.TryAdd(k, val);
        }
        return map;
    }
}

internal static class Mo2ModList
{
    public sealed record Entry(bool Enabled, int Priority);

    /// <summary>
    /// Finds profiles\&lt;profile&gt;\modlist.txt beside the mods folder. The profile is the one given, else
    /// ModOrganizer.ini's selected_profile, else the only profile present.
    /// </summary>
    public static (string? Profile, Dictionary<string, Entry>? Mods) Find(string modsDir, string? profile) => Find(Mo2Instance.Resolve(modsDir), profile);

    public static (string? Profile, Dictionary<string, Entry>? Mods) Find(Mo2Instance inst, string? profile)
    {
        string profilesDir = inst.ProfilesDir;
        if (!Directory.Exists(profilesDir)) return (null, null);

        profile ??= inst.SelectedProfile;
        if (profile == null)
        {
            var all = Directory.GetDirectories(profilesDir);
            if (all.Length == 1) profile = Path.GetFileName(all[0]);
        }
        if (profile == null) return (null, null);
        string file = Path.Combine(profilesDir, profile, "modlist.txt");
        return File.Exists(file) ? (profile, Parse(file)) : (profile, null);
    }

    /// <summary>modlist.txt lists highest priority first: '+' enabled, '-' disabled, '*' unmanaged.</summary>
    public static Dictionary<string, Entry> Parse(string file)
    {
        var lines = File.ReadAllLines(file)
            .Where(l => l.Length > 1 && l[0] is '+' or '-')
            .ToList();
        var map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lines.Count; i++)
            map[lines[i][1..]] = new Entry(lines[i][0] == '+', lines.Count - 1 - i);
        return map;
    }

}

/// <param name="headPartHair">Models (lower-case, relative to meshes\) of hair head parts, scanned whatever their path.</param>
internal sealed class HairScanner(HairMatcher matcher, IReadOnlySet<string>? headPartHair = null)
{
    public ScanReport Scan(ModSource src, bool progress = true)
    {
        var report = new ScanReport { Root = src.Root, Layout = src.Layout, Profile = src.Profile, ModsScanned = src.Mods.Count };

        var work = new List<(ModSource.ModEntry Mod, string File, string MeshRel)>();
        Status.Phase($"Listing the hair NIFs of {src.Mods.Count} mods...");
        foreach (var mod in src.Mods)
            foreach (var meshesDir in Directory.EnumerateDirectories(mod.Dir)
                         .Where(d => Path.GetFileName(d).Equals("meshes", StringComparison.OrdinalIgnoreCase)))
                foreach (var nif in Directory.EnumerateFiles(meshesDir, "*.nif", new EnumerationOptions
                         { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive }))
                {
                    string rel = Path.GetRelativePath(meshesDir, nif);
                    // A head-part hit skips the folder-name match, but still refuses baked NPC faces, same as IsHairPath.
                    bool byHeadPart = headPartHair?.Contains(HeadPartIndex.Norm(rel)) == true
                        && !rel.Contains("facegendata", StringComparison.OrdinalIgnoreCase);
                    if (matcher.IsHairPath(rel) || byHeadPart) work.Add((mod, nif, rel));
                }

        var results = new HairNif[work.Count];
        int done = 0;
        Status.Phase($"Reading {work.Count} hair NIFs...");
        Status.Scan(0, work.Count);
        Parallel.For(0, work.Count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
        {
            var w = work[i];
            var info = NifInspector.Inspect(w.File);
            results[i] = new HairNif
            {
                Mod = w.Mod.Name,
                ModEnabled = w.Mod.Enabled,
                ModPriority = w.Mod.Priority,
                MeshPath = Path.Combine("meshes", w.MeshRel),
                FullPath = w.File,
                IsSmp = info.IsSmp,
                IsHdtPe = info.IsHdtPe,
                IsHairline = HairMatcher.IsHairline(w.MeshRel),
                Excluded = HairMatcher.ExcludeReason(w.Mod.Name, w.MeshRel) ?? (info.Error == null && !info.HeadAttached ? "not skinned to NPC Head" : null),
                SmpXml = info.SmpXml,
                SmpXmlFound = info.SmpXml != null ? SmpXmlResolver.InMod(w.Mod.Dir, info.SmpXml) != null : null,
                ShapeCount = info.ShapeCount,
                VertexCount = info.VertexCount,
                Error = info.Error,
                ConvertedByTool = info.OurRig,
            };
            int n = Interlocked.Increment(ref done);
            if (n % 100 == 0) Status.Scan(n, work.Count);
            if (progress && n % 250 == 0) Console.Error.Write($"\r  {n}/{work.Count} NIFs...");
        });
        Status.Scan(work.Count, work.Count);
        if (progress && work.Count >= 250) Console.Error.WriteLine();
        Status.Phase("Sorting the scan results...");

        report.Nifs = results.OrderBy(r => r.Mod, StringComparer.OrdinalIgnoreCase)
                             .ThenBy(r => r.MeshPath, StringComparer.OrdinalIgnoreCase).ToList();

        var smpByFile = report.Nifs.Where(n => n.IsSmp)
            .ToLookup(n => Path.GetFileName(n.MeshPath), StringComparer.OrdinalIgnoreCase);
        foreach (var n in report.Nifs.Where(n => n.IsCandidate))
        {
            var twins = smpByFile[Path.GetFileName(n.MeshPath)].Select(c => $"{c.Mod}|{c.MeshPath}").ToList();
            if (twins.Count > 0) n.SmpCounterparts = twins;
        }

        report.Mods = report.Nifs.GroupBy(n => n.Mod, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ModSummary
            {
                Mod = g.Key,
                Enabled = g.First().ModEnabled,
                HairNifs = g.Count(),
                Smp = g.Count(n => n.IsSmp),
                Candidates = g.Count(n => n.IsCandidate),
                Hairlines = g.Count(n => !n.IsSmp && n.IsHairline && n.Error == null),
                Excluded = g.Count(n => !n.IsSmp && n.Excluded != null),
                Errors = g.Count(n => n.Error != null),
            })
            .OrderBy(m => m.Mod, StringComparer.OrdinalIgnoreCase).ToList();
        return report;
    }
}

internal static class SmpXmlResolver
{
    /// <summary>
    /// SMP XML paths are Data-relative and may carry a leading "Data\" (KS Hairdos uses
    /// "Data\meshes\KS Hairdo's\HDT\XML\Amor.xml").
    /// </summary>
    public static string Normalize(string xmlRel)
    {
        string rel = xmlRel.Replace('/', '\\').TrimStart('\\');
        return rel.StartsWith(@"Data\", StringComparison.OrdinalIgnoreCase) ? rel[5..] : rel;
    }

    public static string? InMod(string modDir, string xmlRel)
    {
        string rel = Normalize(xmlRel);
        foreach (var p in new[] { Path.Combine(modDir, rel), Path.Combine(modDir, "meshes", rel) })
            if (File.Exists(p)) return p;
        return null;
    }

    /// <summary>Looks in the NIF's own mod first, then every other mod (highest priority first).</summary>
    public static string? Anywhere(ModSource src, string ownMod, string xmlRel)
    {
        var own = src.Mods.FirstOrDefault(m => m.Name.Equals(ownMod, StringComparison.OrdinalIgnoreCase));
        if (own != null && InMod(own.Dir, xmlRel) is { } hit) return hit;
        foreach (var m in src.Mods.OrderByDescending(m => m.Priority ?? -1))
            if (InMod(m.Dir, xmlRel) is { } p) return p;
        return null;
    }
}

internal sealed record NifInfo(bool IsSmp, bool IsHdtPe, string? SmpXml, int ShapeCount, int VertexCount, string? Error, bool HeadAttached = true, bool OurRig = false);

internal static class NifInspector
{
    public static NifInfo Inspect(string path)
    {
        try
        {
            using var nif = Nif.Load(path);
            if (!nif.IsValid()) return new NifInfo(false, false, null, 0, 0, "NIF failed to load (invalid)");
            using var root = nif.GetRootNode();
            if (root == null) return new NifInfo(false, false, null, 0, 0, "NIF has no root node");

            string? xml = null; bool pe = false;
            using (var extras = nif.StringExtraDataChildren(root, true))
                foreach (var sed in extras)
                    using (sed)
                    {
                        string name = sed.name.get();
                        if (name.Equals(Nif.SmpExtraDataName, StringComparison.OrdinalIgnoreCase)) xml = sed.stringData.get();
                        else if (name.Equals("HDT Havok Path", StringComparison.OrdinalIgnoreCase)) pe = true;
                    }

            int shapes = 0, verts = 0; bool head = false, ours = false;
            using (var s = nif.GetShapes())
                foreach (var sh in s) using (sh)
                {
                    shapes++; verts += sh.GetNumVertices();
                    var bones = Nif.BoneNames(nif, sh);
                    head |= bones.Contains(Nif.HeadBone);
                    ours |= bones.Any(b => b.StartsWith("SMPA ", StringComparison.Ordinal));
                }
            return new NifInfo(xml != null, pe, xml, shapes, verts, null, head, ours);
        }
        catch (Exception ex)
        {
            return new NifInfo(false, false, null, 0, 0, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}

internal sealed class ScanReport
{
    public string Root { get; set; } = "";
    public string Layout { get; set; } = "";
    public string? Profile { get; set; }
    public DateTime ScannedAtUtc { get; set; } = DateTime.UtcNow;
    public double ElapsedSeconds { get; set; }
    public int ModsScanned { get; set; }
    public int HairNifCount => Nifs.Count;
    public int SmpCount => Nifs.Count(n => n.IsSmp);
    public int NonSmpCount => Nifs.Count(n => !n.IsSmp && n.Error == null);
    public int HairlineCount => Nifs.Count(n => !n.IsSmp && n.IsHairline && n.Error == null);
    public int ExcludedCount => Nifs.Count(n => !n.IsSmp && n.Excluded != null && n.Error == null);
    /// <summary>Non-SMP hair that is neither a hairline nor excluded: the conversion candidates.</summary>
    public int CandidateCount => Nifs.Count(n => n.IsCandidate);
    public int ErrorCount => Nifs.Count(n => n.Error != null);
    public int SmpXmlMissingCount => Nifs.Count(n => n.SmpXmlFound == false);
    public List<ModSummary> Mods { get; set; } = [];
    public List<HairNif> Nifs { get; set; } = [];
}

internal sealed class ModSummary
{
    public string Mod { get; set; } = "";
    public bool? Enabled { get; set; }
    public int HairNifs { get; set; }
    public int Smp { get; set; }
    public int Candidates { get; set; }
    public int Hairlines { get; set; }
    public int Excluded { get; set; }
    public int Errors { get; set; }
}

internal sealed class HairNif
{
    public string Mod { get; set; } = "";
    public bool? ModEnabled { get; set; }
    public int? ModPriority { get; set; }
    public string MeshPath { get; set; } = "";
    public string FullPath { get; set; } = "";
    public bool IsSmp { get; set; }
    /// <summary>Has the old HDT-PE marker ("HDT Havok Path"), which SSE does not run.</summary>
    public bool IsHdtPe { get; set; }
    public bool IsHairline { get; set; }
    /// <summary>Why this hair-path NIF is not a candidate (non-hair headpart, armor piece, ...).</summary>
    public string? Excluded { get; set; }
    public string? SmpXml { get; set; }
    /// <summary>Whether the referenced XML exists in the same mod; null when not SMP.</summary>
    public bool? SmpXmlFound { get; set; }
    public int ShapeCount { get; set; }
    public int VertexCount { get; set; }
    /// <summary>SMP NIFs anywhere with the same file name ("Mod|meshes\path").</summary>
    public List<string>? SmpCounterparts { get; set; }
    public string? Error { get; set; }
    /// <summary>Used by a head part record (HDPT) in the active plugins: real hair, not armor hair or a hair-like object.</summary>
    public bool? IsHeadPart { get; set; }
    /// <summary>Already converted by this tool (in the output mod, or rigged with SMPA bones).</summary>
    public bool ConvertedByTool { get; set; }
    /// <summary>A higher-priority copy of the same mesh path exists (loose file over a BSA, a later mod over an earlier one).</summary>
    public bool Overridden { get; set; }

    [JsonIgnore]
    public bool IsCandidate => !IsSmp && !IsHairline && Excluded == null && Error == null;
}

internal static class ReportJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

internal static class ReportPrinter
{
    public static void Print(ScanReport r, bool verbose)
    {
        Console.WriteLine($"Scanned {r.ModsScanned} mods ({r.Layout}{(r.Profile != null ? $", profile '{r.Profile}'" : "")}) under {r.Root} in {r.ElapsedSeconds}s");
        Console.WriteLine($"Hair NIFs: {r.HairNifCount}   SMP: {r.SmpCount}   non-SMP: {r.NonSmpCount} " +
                          $"(hairlines {r.HairlineCount}, excluded {r.ExcludedCount})   errors: {r.ErrorCount}");
        Console.WriteLine($"Conversion candidates: {r.CandidateCount}   SMP NIFs whose XML is not in the same mod: {r.SmpXmlMissingCount}\n");

        int w = Math.Min(56, r.Mods.Select(m => m.Mod.Length).DefaultIfEmpty(10).Max());
        Console.WriteLine($"{"Mod".PadRight(w)}  {"on",3} {"hair",5} {"SMP",5} {"cand",5} {"HL",5} {"excl",5} {"err",4}");
        foreach (var m in r.Mods)
        {
            string name = m.Mod.Length > w ? m.Mod[..(w - 1)] + "~" : m.Mod.PadRight(w);
            string on = m.Enabled switch { true => "+", false => "-", null => "?" };
            Console.WriteLine($"{name}  {on,3} {m.HairNifs,5} {m.Smp,5} {m.Candidates,5} {m.Hairlines,5} {m.Excluded,5} {m.Errors,4}");
        }

        if (verbose)
        {
            Console.WriteLine();
            foreach (var n in r.Nifs)
            {
                string tag = n.Error != null ? "ERR " : n.IsSmp ? "SMP " : n.Excluded != null ? "excl" : n.IsHairline ? "HL  " : "cand";
                Console.WriteLine($"{tag} {n.Mod} | {n.MeshPath}" +
                                  (n.SmpXml != null ? $"  -> {n.SmpXml}{(n.SmpXmlFound == false ? " (xml not in mod)" : "")}" : "") +
                                  (n.Excluded != null ? $"  ({n.Excluded})" : "") +
                                  (n.Error != null ? $"  !! {n.Error}" : ""));
            }
        }
        else if (r.ErrorCount > 0)
        {
            Console.WriteLine("\nErrors:");
            foreach (var n in r.Nifs.Where(n => n.Error != null).Take(20))
                Console.WriteLine($"  {n.Mod} | {n.MeshPath}: {n.Error}");
        }
    }
}
