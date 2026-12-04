using System.IO.Compression;
using System.Text;

namespace SmpHairTool;

/// <summary>A head part record (HDPT): its model and the models of its extra parts.</summary>
/// <param name="Flags">The record's DATA flags (0x01 playable, 0x02 male, 0x04 female).</param>
/// <param name="Type">The record's PNAM type (3 hair, 0 misc, ...); 0xFF when the record has none.</param>
internal sealed record HeadPart(string EditorId, string Plugin, uint FormId, string Model, List<string> ExtraParts, byte Flags = 0, byte Type = 0xFF);

/// <summary>
/// Reads HDPT records from the active plugins (read-only) so a hair's extra parts (hairline, braid, ...) can be
/// converted together with it. Models are stored lower-case and relative to "meshes\".
/// </summary>
internal static class HeadPartIndex
{
    /// <summary>
    /// Model (lower-case, relative to meshes\) -> editor IDs of every head part using it. In game, FSMP sees a head
    /// part's geometry under the head part's editor ID, not the NIF shape name, so XML shape names must use these.
    /// </summary>
    public static Dictionary<string, List<string>> EditorIds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Model (as in <see cref="EditorIds"/>) -> the sexes (DATA 0x02 male, 0x04 female) of the head parts using it.</summary>
    public static Dictionary<string, byte> Sexes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static Dictionary<string, HeadPart> Build(ModSource src)
    {
        var byModel = new Dictionary<string, HeadPart>(StringComparer.OrdinalIgnoreCase);
        EditorIds.Clear();
        Sexes.Clear();
        foreach (var plugin in ActivePlugins(src))
        {
            try
            {
                var parts = ReadHeadParts(plugin);
                // A plugin can hold records from several masters whose low 24 bits match (an override of Skyrim.esm 0x0012CD
                // next to Dawnguard's 0x020012CD), so look up by the full form ID first and only then by the low bits.
                var byFull = new Dictionary<uint, HeadPart>();
                var byLow = new Dictionary<uint, HeadPart>();
                foreach (var p in parts) { byFull[p.FormId] = p; byLow.TryAdd(p.FormId & 0xFFFFFF, p); }
                HeadPart? Lookup(uint id) => byFull.TryGetValue(id, out var e) ? e : byLow.GetValueOrDefault(id & 0xFFFFFF);
                foreach (var p in parts)
                {
                    // Resolve extra-part form IDs within the same plugin (KS and most hair mods keep them local).
                    var extras = p.ExtraParts.Select(id => Lookup(uint.Parse(id))?.Model)
                        .Where(m => !string.IsNullOrEmpty(m)).Select(m => m!).ToList();
                    if (!string.IsNullOrEmpty(p.Model))
                    {
                        byModel[Norm(p.Model)] = p with { Model = Norm(p.Model), ExtraParts = extras.Select(Norm).ToList() };
                        var ids = EditorIds.TryGetValue(Norm(p.Model), out var l) ? l : EditorIds[Norm(p.Model)] = [];
                        if (!string.IsNullOrEmpty(p.EditorId) && !ids.Contains(p.EditorId)) ids.Add(p.EditorId);
                        Sexes[Norm(p.Model)] = (byte)(Sexes.GetValueOrDefault(Norm(p.Model)) | (p.Flags & 0x06));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException)
            {
                Console.Error.WriteLine($"Note: could not read {Path.GetFileName(plugin)}: {ex.Message}");
            }
        }
        return byModel;
    }

    public const byte HairType = 3;

    /// <summary>
    /// Models (as in <see cref="Build"/>'s keys) of playable hair head parts, so hair in folders without "hair" in their
    /// path (HG Hairdos' "4uplod-M", FreeCC's "FreeCCHighPoly") is scanned too. Their extra parts follow via the record.
    /// </summary>
    public static HashSet<string> HairModels(Dictionary<string, HeadPart> parts) =>
        parts.Values.Where(p => p.Type == HairType && (p.Flags & 0x01) != 0).Select(p => p.Model)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <see cref="HairModels"/> plus the extra parts of those hairs (hairlines and the like). BSA extraction needs both:
    /// the extra part's own path often has no "hair" in it either, and the converter reads it from the extracted mesh.
    /// </summary>
    public static HashSet<string> WithExtraParts(Dictionary<string, HeadPart> parts)
    {
        var models = HairModels(parts);
        foreach (var p in parts.Values)
            if (p.Type == HairType && (p.Flags & 0x01) != 0)
                foreach (var extra in p.ExtraParts)
                    if (extra.Length > 0) models.Add(extra);
        return models;
    }

    public static string Norm(string model)
    {
        string m = model.Replace('/', '\\').TrimStart('\\');
        if (m.StartsWith(@"meshes\", StringComparison.OrdinalIgnoreCase)) m = m[7..];
        return m.ToLowerInvariant();
    }

    /// <summary>Plugins listed as active ('*') in the MO2 profile's plugins.txt, found in enabled mods.</summary>
    private static IEnumerable<string> ActivePlugins(ModSource src)
    {
        static bool IsPlugin(string f) => f.EndsWith(".esp", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".esm", StringComparison.OrdinalIgnoreCase) ||
                                          f.EndsWith(".esl", StringComparison.OrdinalIgnoreCase);
        // The game's own Data folder first (base game masters), then the mods; a later copy wins.
        var dirs = (src.GameData != null && Directory.Exists(src.GameData) ? [src.GameData] : Array.Empty<string>()).Concat(src.Mods.Select(m => m.Dir));
        var files = dirs.SelectMany(d => Directory.EnumerateFiles(d).Where(IsPlugin))
            .GroupBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        HashSet<string>? active = null;
        if (src.PluginsTxt is { } pt)
            active = File.ReadAllLines(pt).Where(l => l.StartsWith('*')).Select(l => l[1..].Trim())
                .Concat(ModSource.BaseMasters).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Base masters load first.
        // Never read our own plugin back (under MO2 it shows up in the virtual Data folder once installed).
        return files.Where(kv => (active == null || active.Contains(kv.Key)) && !kv.Key.Equals(HairPlugin.PluginName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(kv => Array.FindIndex(ModSource.BaseMasters, b => b.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)) is int i && i >= 0 ? i : 99)
            .Select(kv => kv.Value);
    }

    /// <summary>Parses the HDPT top-level group of one plugin (TES5 SE format).</summary>
    public static List<HeadPart> ReadHeadParts(string path)
    {
        var result = new List<HeadPart>();
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        // TES4 header record.
        SkipRecord(br);
        while (fs.Position < fs.Length)
        {
            string type = Encoding.ASCII.GetString(br.ReadBytes(4));
            uint size = br.ReadUInt32();
            if (type != "GRUP") throw new InvalidDataException($"expected GRUP at {fs.Position - 8}");
            string label = Encoding.ASCII.GetString(br.ReadBytes(4));
            br.ReadBytes(12); // group type, stamp, version
            long end = fs.Position - 24 + size;
            if (label != "HDPT") { fs.Position = end; continue; }
            while (fs.Position < end)
            {
                string rtype = Encoding.ASCII.GetString(br.ReadBytes(4));
                uint dsize = br.ReadUInt32();
                uint flags = br.ReadUInt32();
                uint formId = br.ReadUInt32();
                br.ReadBytes(8);
                byte[] data = br.ReadBytes((int)dsize);
                if (rtype != "HDPT") continue;
                if ((flags & 0x00040000) != 0) data = Inflate(data);
                result.Add(ParseHdpt(data, formId, Path.GetFileName(path)));
            }
            break;
        }
        return result;
    }

    private static void SkipRecord(BinaryReader br)
    {
        br.ReadBytes(4);
        uint size = br.ReadUInt32();
        br.ReadBytes(16);
        br.BaseStream.Position += size;
    }

    private static byte[] Inflate(byte[] data)
    {
        int len = BitConverter.ToInt32(data, 0);
        using var ms = new MemoryStream(data, 4, data.Length - 4);
        using var z = new ZLibStream(ms, CompressionMode.Decompress);
        var outBuf = new byte[len];
        int read = 0;
        while (read < len) { int n = z.Read(outBuf, read, len - read); if (n == 0) break; read += n; }
        return outBuf;
    }

    private static HeadPart ParseHdpt(byte[] d, uint formId, string plugin)
    {
        string edid = "", model = "";
        byte flags = 0, type = 0xFF;
        var extras = new List<string>();
        int i = 0;
        uint bigSize = 0;
        while (i + 6 <= d.Length)
        {
            string st = Encoding.ASCII.GetString(d, i, 4);
            int sz = BitConverter.ToUInt16(d, i + 4);
            i += 6;
            if (st == "XXXX") { bigSize = BitConverter.ToUInt32(d, i); i += sz; continue; }
            if (bigSize != 0) { sz = (int)bigSize; bigSize = 0; }
            switch (st)
            {
                case "EDID": edid = ZString(d, i, sz); break;
                case "MODL": model = ZString(d, i, sz); break;
                case "DATA": if (sz > 0) flags = d[i]; break;
                case "PNAM": if (sz > 0) type = d[i]; break;
                case "HNAM": extras.Add(BitConverter.ToUInt32(d, i).ToString()); break;
            }
            i += sz;
        }
        return new HeadPart(edid, plugin, formId, model, extras, flags, type);
    }

    private static string ZString(byte[] d, int i, int sz) =>
        Encoding.Latin1.GetString(d, i, sz).TrimEnd('\0');
}
