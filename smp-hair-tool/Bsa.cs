using System.IO.Compression;
using System.Text;

namespace SmpHairTool;

/// <summary>Read-only reader for Skyrim BSA archives (v104 LE, v105 SE): lists files and extracts single files.</summary>
internal sealed class BsaArchive
{
    public sealed record Entry(string Path, uint Offset, uint Size, bool Compressed);

    public string File { get; }
    public int Version { get; }
    public List<Entry> Entries { get; } = [];
    private readonly bool _embedNames;

    public BsaArchive(string file)
    {
        File = file;
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new BinaryReader(fs);
        if (Encoding.ASCII.GetString(r.ReadBytes(4)) != "BSA\0") throw new InvalidDataException("not a BSA archive");
        Version = (int)r.ReadUInt32();
        if (Version != 104 && Version != 105) throw new InvalidDataException($"BSA version {Version} not supported");
        uint folderOffset = r.ReadUInt32();
        uint flags = r.ReadUInt32();
        int folderCount = (int)r.ReadUInt32();
        int fileCount = (int)r.ReadUInt32();
        r.ReadUInt32(); r.ReadUInt32(); r.ReadUInt16(); r.ReadUInt16();
        bool dirNames = (flags & 0x1) != 0, fileNames = (flags & 0x2) != 0, compressedDefault = (flags & 0x4) != 0;
        _embedNames = (flags & 0x100) != 0;
        if (!dirNames || !fileNames) throw new InvalidDataException("BSA without directory or file names");

        fs.Position = folderOffset;
        var counts = new int[folderCount];
        for (int i = 0; i < folderCount; i++)
        {
            r.ReadUInt64();
            counts[i] = (int)r.ReadUInt32();
            if (Version == 105) { r.ReadUInt32(); r.ReadUInt64(); } else r.ReadUInt32();
        }
        var files = new List<(string Folder, uint Size, uint Offset)>(fileCount);
        for (int i = 0; i < folderCount; i++)
        {
            int len = r.ReadByte();
            string folder = Encoding.Latin1.GetString(r.ReadBytes(len)).TrimEnd('\0');
            for (int j = 0; j < counts[i]; j++)
            {
                r.ReadUInt64();
                uint size = r.ReadUInt32();
                uint offset = r.ReadUInt32();
                files.Add((folder, size, offset));
            }
        }
        for (int i = 0; i < files.Count; i++)
        {
            var sb = new StringBuilder();
            for (byte b; (b = r.ReadByte()) != 0;) sb.Append((char)b);
            var (folder, size, offset) = files[i];
            bool toggled = (size & 0x40000000) != 0;
            Entries.Add(new Entry(folder + "\\" + sb, offset, size & 0x3FFFFFFF, compressedDefault ^ toggled));
        }
    }

    public byte[] Read(Entry e)
    {
        using var fs = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new BinaryReader(fs);
        fs.Position = e.Offset;
        uint size = e.Size;
        if (_embedNames) { int n = r.ReadByte(); r.ReadBytes(n); size -= (uint)(n + 1); }
        if (!e.Compressed) return r.ReadBytes((int)size);
        int original = (int)r.ReadUInt32();
        var data = r.ReadBytes((int)size - 4);
        if (Version == 104)
        {
            using var z = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
            var outBuf = new byte[original];
            int read = 0;
            while (read < original) { int k = z.Read(outBuf, read, original - read); if (k == 0) break; read += k; }
            return outBuf;
        }
        return Lz4Frame.Decode(data, original);
    }
}

/// <summary>LZ4 frame decoder (the format SSE BSAs use for compressed files).</summary>
internal static class Lz4Frame
{
    public static byte[] Decode(byte[] src, int expected)
    {
        int p = 0;
        if (BitConverter.ToUInt32(src, 0) != 0x184D2204) throw new InvalidDataException("not an LZ4 frame");
        p = 4;
        byte flg = src[p++]; p++; // BD
        bool blockChecksum = (flg & 0x10) != 0, contentSize = (flg & 0x08) != 0, contentChecksum = (flg & 0x04) != 0, dictId = (flg & 0x01) != 0;
        if (contentSize) p += 8;
        if (dictId) p += 4;
        p++; // header checksum
        var dst = new byte[expected];
        int o = 0;
        while (true)
        {
            uint bs = BitConverter.ToUInt32(src, p); p += 4;
            if (bs == 0) break;
            bool raw = (bs & 0x80000000) != 0;
            int len = (int)(bs & 0x7FFFFFFF);
            if (raw) { Buffer.BlockCopy(src, p, dst, o, len); o += len; }
            else o = Block(src, p, len, dst, o);
            p += len;
            if (blockChecksum) p += 4;
        }
        if (contentChecksum) p += 4;
        return o == dst.Length ? dst : dst[..o];
    }

    /// <summary>Decodes one LZ4 block into dst at o (matches may reach into earlier blocks); returns the new end.</summary>
    private static int Block(byte[] s, int p, int len, byte[] d, int o)
    {
        int end = p + len;
        while (p < end)
        {
            int token = s[p++];
            int lit = token >> 4;
            if (lit == 15) { int b; do { b = s[p++]; lit += b; } while (b == 255); }
            Buffer.BlockCopy(s, p, d, o, lit); p += lit; o += lit;
            if (p >= end) break;
            int offset = s[p] | (s[p + 1] << 8); p += 2;
            int ml = token & 15;
            if (ml == 15) { int b; do { b = s[p++]; ml += b; } while (b == 255); }
            ml += 4;
            int from = o - offset;
            for (int i = 0; i < ml; i++) d[o++] = d[from + i];
        }
        return o;
    }
}

/// <summary>
/// Hair meshes packed in BSA archives (vanilla hair in "Skyrim - Meshes0/1.bsa", BSA-packed mods): the hair NIFs are
/// extracted once to a cache folder laid out like a mod, and added to the source at the lowest priority, so loose files
/// still win and everything else (scan, convert, extra parts) works unchanged.
/// </summary>
internal static class BsaSources
{
    /// <summary>Set by --cache-dir (the window passes its data folder); null: %LOCALAPPDATA%\SMPHairAutosa-cache.</summary>
    public static string? CacheOverride { get; set; }

    public static string CacheRoot => CacheOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SMPHairAuto", "bsa-cache");

    /// <summary>FNV-1a of the lower-case folder path: the same cache folder on every run.</summary>
    private static string StableHash(string s)
    {
        uint h = 2166136261;
        foreach (char c in s.ToLowerInvariant()) { h ^= c; h *= 16777619; }
        return (h % 1000000).ToString("D6");
    }

    /// <param name="also">Extra meshes (lower-case, relative to meshes\) to extract even when the path matches no hair fragment.</param>
    public static int Add(ModSource src, HairMatcher matcher, string? gameData, bool progress, IReadOnlySet<string>? also = null)
    {
        var bsas = new List<string>();
        // Under MO2 the game's Data folder is virtual and also shows every enabled mod's archives: those are taken from
        // their mod (with its priority), not from Data.
        var mods = src.Mods.Concat(src.PluginOnlyMods).Where(m => m.Enabled != false).ToList();
        var inMods = mods.SelectMany(m => Directory.EnumerateFiles(m.Dir, "*.bsa")).Select(Path.GetFileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (gameData != null && Directory.Exists(gameData))
            bsas.AddRange(Directory.EnumerateFiles(gameData, "*.bsa").Where(f => !inMods.Contains(Path.GetFileName(f))).Order(StringComparer.OrdinalIgnoreCase));
        // In MO2 priority order, lowest first: a BSA from a higher-priority mod wins over the same mesh in a lower one,
        // and every BSA stays below every loose file.
        foreach (var m in mods.OrderBy(m => m.Priority ?? -1).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
            bsas.AddRange(Directory.EnumerateFiles(m.Dir, "*.bsa").Order(StringComparer.OrdinalIgnoreCase));
        bsas = bsas.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int added = 0;
        for (int i = 0; i < bsas.Count; i++)
        {
            string bsa = bsas[i];
            if (Path.GetFileNameWithoutExtension(bsa).Contains("Textures", StringComparison.OrdinalIgnoreCase)) continue;
            Status.Phase($"Reading BSA archives for hair: {i + 1} / {bsas.Count}  {Path.GetFileName(bsa)}");
            try
            {
                var arc = new BsaArchive(bsa);
                var hair = arc.Entries.Where(e => e.Path.StartsWith(@"meshes\", StringComparison.OrdinalIgnoreCase)
                    && e.Path.EndsWith(".nif", StringComparison.OrdinalIgnoreCase)
                    && (matcher.IsHairPath(e.Path[7..]) || also?.Contains(HeadPartIndex.Norm(e.Path[7..])) == true)).ToList();
                if (hair.Count == 0) continue;
                string dir = Path.Combine(CacheRoot, Path.GetFileNameWithoutExtension(bsa) + "-" + new FileInfo(bsa).Length + "-" + StableHash(Path.GetDirectoryName(bsa)!));
                foreach (var e in hair)
                {
                    string dest = Path.Combine(dir, e.Path);
                    if (File.Exists(dest)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.WriteAllBytes(dest, arc.Read(e));
                }
                // Two mods can ship an archive with the same name: the entry name says which mod it came from.
                string name = $"[BSA] {Path.GetFileName(bsa)}";
                if (src.Mods.Any(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    name = $"[BSA] {Path.GetFileName(bsa)} ({Path.GetFileName(Path.GetDirectoryName(bsa))})";
                src.Mods.Insert(added, new ModSource.ModEntry(name, dir, true, -1000 + i));
                added++;
                if (progress) Console.Error.WriteLine($"BSA {Path.GetFileName(bsa)}: {hair.Count} hair meshes");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or IndexOutOfRangeException or ArgumentException)
            {
                Console.Error.WriteLine($"Note: could not read {Path.GetFileName(bsa)}: {ex.Message}");
            }
        }
        return added;
    }
}
