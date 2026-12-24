using System.IO;
using System.Text.Json;

namespace SmpHairAuto;

/// <summary>
/// Where the app keeps its own files: the settings file, the BSA hair cache, the reports and the logs. The chosen folder is stored in
/// SMPHairAuto.config.json next to the exe (so the app never has to touch AppData to find it). Until a folder is chosen the old
/// default places are used (%APPDATA%\SMPHairAuto for the settings, %LOCALAPPDATA%\SMPHairAuto for the rest) and the window refuses to
/// run until the user confirms a location.
/// </summary>
public static class DataLocation
{
    private const string SubFolder = "SMPHairAuto";

    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "SMPHairAuto.config.json");

    /// <summary>Where the choice is kept when the exe's own folder cannot be written (Program Files, a read-only folder): the old settings folder in AppData.</summary>
    public static string FallbackConfigPath => Path.Combine(LegacySettingsRoot, "SMPHairAuto.config.json");

    private sealed class Config { public string? DataFolder { get; set; } }

    /// <summary>The chosen folder (the one that holds settings.json, bsa-cache, reports and logs), or null until the user confirms one.</summary>
    public static string? Root { get; private set; } = LoadRoot();

    public static bool Confirmed => Root != null;

    private static string LegacySettingsRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), SubFolder);
    private static string LegacyLocalRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), SubFolder);

    public static string SettingsFile => Path.Combine(Root ?? LegacySettingsRoot, "settings.json");
    public static string Reports => Path.Combine(Root ?? LegacyLocalRoot, "reports");
    public static string Logs => Path.Combine(Root ?? LegacyLocalRoot, "logs");
    public static string Cache => Path.Combine(Root ?? LegacyLocalRoot, "bsa-cache");

    /// <summary>The folder shown to the user: the chosen one, or the old default place while none is confirmed.</summary>
    public static string Display => Root ?? LegacyLocalRoot;

    private static string? LoadRoot()
    {
        try
        {
            // The AppData copy exists only when the exe's folder could not be written, so it is the more recent choice.
            foreach (string cfg in new[] { FallbackConfigPath, ConfigPath })
            {
                if (!File.Exists(cfg)) continue;
                if (JsonSerializer.Deserialize<Config>(File.ReadAllText(cfg))?.DataFolder is not { Length: > 0 } f) continue;
                // The chosen folder may be gone (a drive that is not connected, a deleted folder): it is made again, and when that is not
                // possible the app asks for a location again instead of failing on the first file it writes.
                string full = Path.GetFullPath(f);
                Directory.CreateDirectory(full);
                return full;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return null;
    }

    /// <summary>
    /// The data folder that picking <paramref name="picked"/> means: <c>&lt;picked&gt;\SMPHairAuto</c>, or the picked folder itself when
    /// it is already a data folder.
    /// </summary>
    public static string TargetFor(string picked)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        bool isDataFolder = Path.GetFileName(full).Equals(SubFolder, StringComparison.OrdinalIgnoreCase)
            && (File.Exists(Path.Combine(full, "settings.json")) || new[] { "reports", "logs", "bsa-cache" }.Any(n => Directory.Exists(Path.Combine(full, n))));
        return isDataFolder ? full : Path.Combine(full, SubFolder);
    }

    /// <summary>Where the last <see cref="MoveTo"/> put files that the chosen folder already had its own copy of, or null.</summary>
    public static string? SetAside { get; private set; }

    /// <summary>
    /// Moves everything the app keeps (settings, cache, reports, logs) from the current places into the data folder for
    /// <paramref name="parent"/> (see <see cref="TargetFor"/>), removes what is left behind in the old places, and remembers the new
    /// folder. A file the new folder already has is never overwritten: the incoming settings, report or log goes to
    /// <c>replaced\&lt;time&gt;</c> inside it (a duplicate in the hair cache is dropped, it can be extracted again). Returns null on
    /// success, otherwise why it failed (nothing is remembered then).
    /// </summary>
    public static string? MoveTo(string parent)
    {
        try
        {
            SetAside = null;
            string newRoot = TargetFor(parent);
            if (Root != null && Same(Root, newRoot)) return null;
            Directory.CreateDirectory(newRoot);
            // The config file first: when the exe's folder cannot be written, nothing is moved at all.
            string json = JsonSerializer.Serialize(new Config { DataFolder = newRoot }, new JsonSerializerOptions { WriteIndented = true });
            string used = ConfigPath;
            string? previous = null;
            try
            {
                previous = File.Exists(used) ? File.ReadAllText(used) : null;
                File.WriteAllText(used, json);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // The exe's folder cannot be written: the choice is kept in AppData instead, so the app is never stuck asking for a folder.
                used = FallbackConfigPath;
                Directory.CreateDirectory(Path.GetDirectoryName(used)!);
                previous = File.Exists(used) ? File.ReadAllText(used) : null;
                File.WriteAllText(used, json);
            }
            try
            {
            // Every place the app's files can be in: the folder chosen before, and the old default places (an earlier version, or a
            // run before a folder was confirmed, leaves files there).
            var places = new List<(string Dir, string Settings)>();
            if (Root != null) places.Add((Root, Root));
            places.Add((LegacyLocalRoot, LegacySettingsRoot));
            string aside = Path.Combine(newRoot, "replaced", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            foreach (var (dir, _) in places)
                foreach (var name in new[] { "reports", "logs", "bsa-cache", "replaced" })
                {
                    string src = Path.Combine(dir, name), dst = Path.Combine(newRoot, name);
                    if (Directory.Exists(src) && !Same(src, dst)) MoveDir(src, dst, name == "bsa-cache" ? null : Path.Combine(aside, name));
                }
            // The settings last: when something above fails, they are still where the app will look for them.
            foreach (var (_, settingsDir) in places)
            {
                string from = Path.Combine(settingsDir, "settings.json"), to = Path.Combine(newRoot, "settings.json");
                if (!File.Exists(from) || Same(from, to)) continue;
                // A settings file in the new folder that cannot be read gives way to the one in use.
                if (File.Exists(to) && Settings.Read(to) == null) MoveAside(to, aside);
                if (File.Exists(to)) MoveAside(from, aside);
                else File.Move(from, to);
            }
            if (Directory.Exists(aside)) SetAside = aside;
            // The AppData copy of the choice is no longer needed once the exe's own folder holds it.
            if (used == ConfigPath) try { File.Delete(FallbackConfigPath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            var oldRoots = places.SelectMany(p => new[] { p.Dir, p.Settings });
            // Leave nothing behind: the emptied old folders go too (only when they are empty, so unknown files are never deleted).
            foreach (var old in oldRoots.Where(o => !Same(o, newRoot)).Distinct(StringComparer.OrdinalIgnoreCase))
                RemoveIfEmpty(old);
            Root = newRoot;
            return null;
            }
            catch
            {
                if (previous != null) File.WriteAllText(used, previous); else File.Delete(used);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ex.Message;
        }
    }

    private static bool Same(string a, string b) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Moves a folder's content (across drives too), merging with what is already there, then removes the source folder. A file the
    /// destination already has stays; the incoming one goes to <paramref name="aside"/>, or is deleted when that is null.
    /// </summary>
    private static void MoveDir(string from, string to, string? aside)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from))
        {
            string dst = Path.Combine(to, Path.GetFileName(f));
            if (!File.Exists(dst)) File.Move(f, dst);
            else if (aside != null) MoveAside(f, aside);
            else File.Delete(f);
        }
        foreach (var d in Directory.GetDirectories(from))
        {
            string dst = Path.Combine(to, Path.GetFileName(d));
            MoveDir(d, dst, aside == null ? null : Path.Combine(aside, Path.GetFileName(d)));
        }
        if (!Directory.EnumerateFileSystemEntries(from).Any()) Directory.Delete(from);
    }

    private static void MoveAside(string file, string folder)
    {
        Directory.CreateDirectory(folder);
        string dst = Path.Combine(folder, Path.GetFileName(file));
        for (int i = 2; File.Exists(dst); i++) dst = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(file)}-{i}{Path.GetExtension(file)}");
        File.Move(file, dst);
    }

    private static void RemoveIfEmpty(string dir)
    {
        try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
