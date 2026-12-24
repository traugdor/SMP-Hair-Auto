using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmpHairAuto;

/// <summary>One hair in the Include / Exclude lists.</summary>
public sealed class HairItem : INotifyPropertyChanged
{
    public required string Mod { get; init; }
    public required string MeshPath { get; init; }
    public string Name => Path.GetFileNameWithoutExtension(MeshPath);
    /// <summary>"Mod|meshes\path": how the engine (smp-hair-tool) names a hair.</summary>
    public string Key => $"{Mod}|{MeshPath}";
    private string _status = "";
    public required string Status { get => _status; set { _status = value; PropertyChanged?.Invoke(this, new(nameof(Status))); } }
    /// <summary>Already SMP from another mod: never converted, cannot be moved to Include.</summary>
    public bool Locked { get; init; }
    public bool DefaultInclude { get; init; }

    private string _result = "";
    /// <summary>Outcome of the last conversion run (converted / skipped / error ...).</summary>
    public string Result { get => _result; set { _result = value; PropertyChanged?.Invoke(this, new(nameof(Result))); } }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Settings kept between runs in settings.json inside the data folder (see <see cref="DataLocation"/>).</summary>
public sealed class Settings
{
    public string SourceMode { get; set; } = "mods";
    public string? ModsDir { get; set; }
    public string? Profile { get; set; }
    public string? DataDir { get; set; }
    public string? OutputDir { get; set; }
    public bool Overwrite { get; set; } = true;
    public bool EnabledOnly { get; set; } = true;
    public bool ReadBsa { get; set; } = true;
    public bool StressTest { get; set; }
    public bool SkseXml { get; set; }
    public bool UseAllCores { get; set; }
    /// <summary>Patch the baked FaceGen files of NPCs that wear a converted hair (on by default).</summary>
    public bool NpcFaces { get; set; } = true;
    public bool NpcWigs { get; set; }
    /// <summary>Save the plugin along the way, every <see cref="CheckpointEvery"/> converted hairs (otherwise only at the end).</summary>
    public bool Checkpoint { get; set; } = true;
    public int CheckpointEvery { get; set; } = 25;
    /// <summary>Convert short hair (the per-strand rig) too; off by default because it may need hand-tuned weights.</summary>
    public bool ConvertShortHairs { get; set; }
    /// <summary>Hairs the user moved by hand: key -> true (include) / false (exclude). Re-applied after every scan.</summary>
    public Dictionary<string, bool> Manual { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Hairs reverted with "Revert Converted hair" (keys as <see cref="HairItem.Key"/>): shown as "Manually reverted" until converted again.</summary>
    public HashSet<string> Reverted { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Baked hairs the user moved by hand in the baked-hairs window: key -> true (include) / false (exclude).</summary>
    public Dictionary<string, bool> BakedManual { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool BakedConvertShort { get; set; }
    public bool BakedStress { get; set; }
    public bool BakedParallel { get; set; }

    public static string FilePath => DataLocation.SettingsFile;

    public static Settings Load() => Read(FilePath) ?? new();

    /// <summary>The settings in this file, or null when there is no file or it cannot be read.</summary>
    public static Settings? Read(string file)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(file)) is { } s)
            {
                // A settings file from an older version, or one edited by hand, may lack a field or hold null: every collection is rebuilt.
                s.Reverted = new(s.Reverted ?? [], StringComparer.OrdinalIgnoreCase);
                s.Manual = new(s.Manual ?? [], StringComparer.OrdinalIgnoreCase);
                s.BakedManual = new(s.BakedManual ?? [], StringComparer.OrdinalIgnoreCase);
                if (s.CheckpointEvery < 1) s.CheckpointEvery = 25;
                return s;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
        return null;
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        // Written to a temporary file first, so a crash or a full disk in the middle never leaves a half-written settings file.
        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <summary>The subset of the engine's scan report the GUI needs.</summary>
public sealed class ScanNif
{
    public string Mod { get; set; } = "";
    public bool? ModEnabled { get; set; }
    public string MeshPath { get; set; } = "";
    public bool IsSmp { get; set; }
    public bool IsHdtPe { get; set; }
    public bool IsHairline { get; set; }
    public string? Excluded { get; set; }
    public string? Error { get; set; }
    public bool? IsHeadPart { get; set; }
    public bool ConvertedByTool { get; set; }
    public bool Overridden { get; set; }
}

public sealed class ScanFile
{
    /// <summary>The mods (or Data) folder the scan was made of.</summary>
    public string? Root { get; set; }
    public List<ScanNif> Nifs { get; set; } = [];
}

/// <summary>Finds the MO2 instance the GUI was started from, and its folders.</summary>
public static class Mo2
{
    public sealed record Instance(string BaseDir, string ModsDir, string? SelectedProfile, string[] Profiles, string? Ini = null, string? ProfilesDir = null)
    {
        /// <summary>The MO2 profiles folder (profiles_directory in ModOrganizer.ini; profiles\ in the instance by default).</summary>
        public string ProfilesFolder => ProfilesDir ?? Path.Combine(BaseDir, "profiles");
        /// <summary>True when the window was started from MO2 (ModOrganizer.exe is a parent process).</summary>
        public bool FromMo2 { get; init; }
    }

    /// <summary>Why MO2 could not be detected (an unreadable ini, ...); null when detection worked or there is no MO2.</summary>
    public static string? DetectError { get; private set; }

    /// <summary>The MO2 instance, or null. Never throws: anything unexpected is kept in <see cref="DetectError"/>.</summary>
    public static Instance? Detect()
    {
        try { return DetectCore(); }
        catch (Exception ex)
        {
            DetectError = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    private static Instance? DetectCore()
    {
        string? exe = ParentModOrganizer();
        string? exeDir = exe != null ? Path.GetDirectoryName(exe) : null;
        string? ini = null;
        string? baseDir = exeDir;
        if (exeDir != null && File.Exists(Path.Combine(exeDir, "ModOrganizer.ini"))) ini = Path.Combine(exeDir, "ModOrganizer.ini");   // portable
        else
        {
            // Installed (global) instances keep their ini in %LOCALAPPDATA%\ModOrganizer\<instance>; the instance folder (base_directory)
            // can be anywhere, so it need not be the folder MO2's exe is in.
            ini = exe != null ? FindGlobalIni(exeDir!) : FirstGlobalIni();
        }
        if (ini != null) baseDir = (Value(ini, "base_directory")?.Replace('/', '\\') is { Length: > 0 } bd ? bd : Path.GetDirectoryName(ini)) ?? baseDir;
        if (baseDir == null) return null;
        string mods = Path.Combine(baseDir, "mods");
        string? modDir = ini != null ? Value(ini, "mod_directory")?.Replace('/', '\\') : null;
        if (modDir != null) mods = modDir.Replace("%BASE_DIR%", baseDir);
        if (!Directory.Exists(mods)) return null;
        // The profiles folder can live elsewhere (profiles_directory), for example when the mods folder moved to another drive.
        string profilesDir = (ini != null ? Value(ini, "profiles_directory")?.Replace('/', '\\') : null)?.Replace("%BASE_DIR%", baseDir) is { Length: > 0 } pd
            ? pd : Path.Combine(baseDir, "profiles");
        var profiles = Directory.Exists(profilesDir) ? Directory.GetDirectories(profilesDir).Select(Path.GetFileName).OfType<string>().ToArray() : [];
        return new Instance(baseDir, mods, ini != null ? Value(ini, "selected_profile") : null, profiles, ini, profilesDir) { FromMo2 = exe != null };
    }

    private static string GlobalRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModOrganizer");

    private static List<string> GlobalInis() =>
        Directory.Exists(GlobalRoot)
            ? Directory.EnumerateDirectories(GlobalRoot).Select(d => Path.Combine(d, "ModOrganizer.ini")).Where(File.Exists).ToList()
            : [];

    private static string? FirstGlobalIni() => GlobalInis().FirstOrDefault();

    /// <summary>
    /// The ini of the installed instance this window was started from, when MO2's exe folder has none. Tried in order, each
    /// only counting when it points at exactly one instance: base_directory equal to the exe's folder; the instance's name in
    /// MO2's registry settings; the one whose ini lists this program as one of its executables; the only instance there is.
    /// </summary>
    private static string? FindGlobalIni(string exeDir)
    {
        var inis = GlobalInis();
        if (inis.Count == 0) return null;
        static string Norm(string path) { try { return Path.GetFullPath(path.Replace('/', '\\')).TrimEnd('\\'); } catch (Exception) { return path; } }
        string? Pick(IEnumerable<string> found) { var l = found.ToList(); return l.Count == 1 ? l[0] : null; }

        if (Pick(inis.Where(i => Value(i, "base_directory") is { } b && Norm(b).Equals(Norm(exeDir), StringComparison.OrdinalIgnoreCase))) is { } byBase) return byBase;

        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Mod Organizer Team\Mod Organizer");
            if (k?.GetValue("CurrentInstance") is string cur && cur.Length > 0
                && Pick(inis.Where(i => string.Equals(new DirectoryInfo(Path.GetDirectoryName(i)!).Name, cur, StringComparison.OrdinalIgnoreCase))) is { } byReg) return byReg;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }

        string? self = Environment.ProcessPath;
        if (self != null)
        {
            // The ini writes this program's path in its customExecutables (slashes and backslashes both occur).
            string a = self.Replace('/', '\\'), b = self.Replace('\\', '/'), c = a.Replace(@"\", @"\\");
            try
            {
                if (Pick(inis.Where(i => { string t = File.ReadAllText(i); return t.Contains(a, StringComparison.OrdinalIgnoreCase) || t.Contains(b, StringComparison.OrdinalIgnoreCase) || t.Contains(c, StringComparison.OrdinalIgnoreCase); })) is { } byExe) return byExe;
            }
            catch (IOException) { }
        }
        if (inis.Count == 1) return inis[0];
        DetectError = "several MO2 instances are installed and none could be matched to this window";
        return null;
    }

    /// <summary>The game's Data folder from the Steam or GOG install (registry), for Vortex users; null if not found.</summary>
    public static string? GameDataDir()
    {
        try
        {
            foreach (var key in new[] { @"SOFTWARE\WOW6432Node\Bethesda Softworks\Skyrim Special Edition", @"SOFTWARE\WOW6432Node\GOG.com\Games\1711230643",
                                        @"SOFTWARE\WOW6432Node\GOG.com\Games\1162721350" })
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key);
                if ((k?.GetValue("installed path") ?? k?.GetValue("path")) is string p && Directory.Exists(Path.Combine(p, "Data")))
                    return Path.Combine(p, "Data");
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return null;
    }

    /// <summary>True when this process runs inside MO2's virtual file system (usvfs is loaded into it).</summary>
    public static bool Hooked()
    {
        try { return Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Any(m => m.ModuleName.StartsWith("usvfs", StringComparison.OrdinalIgnoreCase)); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    /// <summary>MO2's executables blacklist (Settings > Workarounds) from its ini; null when it cannot be read.</summary>
    public static string[]? Blacklist(string ini)
    {
        try { return (Value(ini, "executable_blacklist") ?? "").Trim('"').Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); }
        catch (IOException) { return null; }
    }

    /// <summary>The profile's plugins.txt lists the plugin as active ('*'); null when there is no plugins.txt.</summary>
    public static bool? PluginActive(string profilesDir, string profile, string plugin)
    {
        string pt = Path.Combine(profilesDir, profile, "plugins.txt");
        if (!File.Exists(pt)) return null;
        try { return File.ReadLines(pt).Any(l => l.Trim().Equals("*" + plugin, StringComparison.OrdinalIgnoreCase)); }
        catch (IOException) { return null; }
    }

    private static string? Value(string ini, string key)
    {
        foreach (var line in File.ReadLines(ini))
            if (line.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
            {
                string v = line[(key.Length + 1)..].Trim();
                if (v.StartsWith("@ByteArray(")) v = v["@ByteArray(".Length..].TrimEnd(')');
                return v.Replace(@"\\", @"\");
            }
        return null;
    }

    private static string? ParentModOrganizer()
    {
        try
        {
            var p = Process.GetCurrentProcess();
            for (int depth = 0; depth < 6; depth++)
            {
                var pbi = new Pbi();
                if (NtQueryInformationProcess(p.Handle, 0, ref pbi, Marshal.SizeOf(pbi), out _) != 0) return null;
                var parent = Process.GetProcessById(pbi.InheritedFromUniqueProcessId.ToInt32());
                string? exe = null;
                try { exe = parent.MainModule?.FileName; } catch { }
                if (exe != null && Path.GetFileName(exe).Equals("ModOrganizer.exe", StringComparison.OrdinalIgnoreCase)) return exe;
                p = parent;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Pbi { public IntPtr R1, Peb, R2a, R2b, Pid, InheritedFromUniqueProcessId; }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr handle, int cls, ref Pbi info, int len, out int retLen);
}
