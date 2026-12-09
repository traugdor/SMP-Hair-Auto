using System.Text;
using Xunit;

namespace SmpHairTool.Tests;

/// <summary>Duplicate sources must never throw: the higher-priority copy wins and the others are marked overridden.</summary>
public class SourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "smpha-src-" + Guid.NewGuid().ToString("N")[..8]);
    private const string Mesh = @"meshes\actors\character\character assets\hair\testhair.nif";

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>Minimal uncompressed SSE (v105) BSA holding the given files.</summary>
    private static void WriteBsa(string path, Dictionary<string, byte[]> files)
    {
        var folders = files.GroupBy(f => SplitMesh(f.Key).Folder).ToList();
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int folderNames = folders.Sum(g => g.Key.Length + 1), fileNames = files.Sum(f => SplitMesh(f.Key).Name.Length + 1);
        w.Write(Encoding.ASCII.GetBytes("BSA\0")); w.Write(105u); w.Write(36u); w.Write(0x3u);
        w.Write((uint)folders.Count); w.Write((uint)files.Count); w.Write((uint)folderNames); w.Write((uint)fileNames); w.Write((ushort)1); w.Write((ushort)0);
        foreach (var g in folders) { w.Write(0UL); w.Write((uint)g.Count()); w.Write(0u); w.Write(0UL); }
        var offsetSlots = new List<(long Pos, byte[] Data)>();
        foreach (var g in folders)
        {
            w.Write((byte)(g.Key.Length + 1)); w.Write(Encoding.ASCII.GetBytes(g.Key)); w.Write((byte)0);
            foreach (var f in g) { w.Write(0UL); w.Write((uint)f.Value.Length); offsetSlots.Add((ms.Position, f.Value)); w.Write(0u); }
        }
        foreach (var g in folders) foreach (var f in g) { w.Write(Encoding.ASCII.GetBytes(SplitMesh(f.Key).Name)); w.Write((byte)0); }
        foreach (var (pos, data) in offsetSlots)
        {
            long at = ms.Position;
            w.Write(data);
            long end = ms.Position;
            ms.Position = pos; w.Write((uint)at); ms.Position = end;
        }
        File.WriteAllBytes(path, ms.ToArray());
    }

    /// <summary>
    /// Splits a BSA entry path into its folder and file name. This helper exists so the tests run on both Windows and
    /// non-Windows systems (for example Linux): BSA paths use backslashes, and <see cref="Path"/> only splits on those on Windows.
    /// </summary>
    private static (string Folder, string Name) SplitMesh(string key)
    {
        int i = key.LastIndexOfAny(['\\', '/']);
        return i < 0 ? ("", key.ToLowerInvariant()) : (key[..i].ToLowerInvariant(), key[(i + 1)..].ToLowerInvariant());
    }

    private string Mod(string name, bool withMeshesFolder = true)
    {
        string d = Path.Combine(_root, "mods", name);
        Directory.CreateDirectory(withMeshesFolder ? Path.Combine(d, "meshes") : d);
        return d;
    }

    [Fact]
    public void SameNamedArchivesAndALooseCopy_ResolveByPriority_WithoutThrowing()
    {
        string low = Mod("A Low"), high = Mod("B High"), loose = Mod("C Loose");
        WriteBsa(Path.Combine(low, "Vigilant.bsa"), new() { [Mesh] = [1, 2, 3] });
        WriteBsa(Path.Combine(high, "Vigilant.bsa"), new() { [Mesh] = [4, 5, 6] });
        string looseFile = Path.Combine(loose, Mesh);
        Directory.CreateDirectory(Path.GetDirectoryName(looseFile)!);
        File.WriteAllBytes(looseFile, [7, 8, 9]);
        // MO2 modlist: top line = highest priority.
        Directory.CreateDirectory(Path.Combine(_root, "profiles", "T"));
        File.WriteAllLines(Path.Combine(_root, "profiles", "T", "modlist.txt"), ["+C Loose", "+B High", "+A Low"]);
        File.WriteAllLines(Path.Combine(_root, "profiles", "T", "plugins.txt"), []);

        var src = ModSource.Open(Path.Combine(_root, "mods"), "T", enabledOnly: true);
        int added = BsaSources.Add(src, new HairMatcher([]), null, progress: false);
        Assert.Equal(2, added);
        Assert.Equal(src.Mods.Count, src.Mods.Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        // The archive from the higher-priority mod ranks above the lower one, and both below every loose mod.
        var bsas = src.Mods.Where(m => m.Name.StartsWith("[BSA]")).OrderBy(m => m.Priority).ToList();
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(bsas[0].Dir, Mesh)));
        Assert.Equal([4, 5, 6], File.ReadAllBytes(Path.Combine(bsas[1].Dir, Mesh)));
        Assert.All(bsas, b => Assert.True(b.Priority < src.Mods.Single(m => m.Name == "C Loose").Priority));
        var report = new HairScanner(new HairMatcher([])).Scan(src, progress: false);
        Cli.Flag(report, src, outMod: null);

        var copies = report.Nifs.Where(n => n.MeshPath.Equals(Mesh, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(3, copies.Count);
        var winner = Assert.Single(copies, n => !n.Overridden);
        Assert.Equal("C Loose", winner.Mod);
        Assert.Equal(looseFile, ColliderBuilder.Winning(src, Mesh[7..]));
    }

    [Fact]
    public void PlayableHairOutsideAHairFolder_IsExtractedFromTheArchive_WithItsExtraPart()
    {
        string mod = Mod("Odd Hair");
        WriteBsa(Path.Combine(mod, "Odd.bsa"), new()
        {
            [@"meshes\4uplod-m\lute.nif"] = [1, 2, 3],
            [@"meshes\4uplod-m\lutehl.nif"] = [4, 5, 6],
            [@"meshes\4uplod-m\notme.nif"] = [7, 8, 9],
        });
        EspWriter.Write(Path.Combine(mod, "Odd.esp"), [],
        [
            new EspRecord
            {
                Type = "HDPT", FormId = 0x801,
                Subs = [new("EDID", EspWriter.Z("Lute")), new("MODL", EspWriter.Z(@"4uplod-m\Lute.nif")), new("DATA", [1]), new("PNAM", BitConverter.GetBytes(3u)), new("HNAM", BitConverter.GetBytes(0x802u))],
            },
            new EspRecord
            {
                Type = "HDPT", FormId = 0x802,
                Subs = [new("EDID", EspWriter.Z("LuteHL")), new("MODL", EspWriter.Z(@"4uplod-m\LuteHL.nif")), new("DATA", [1]), new("PNAM", BitConverter.GetBytes(0u))],
            },
        ], light: false, "test", "test");
        string profiles = Path.Combine(_root, "profiles");
        Directory.CreateDirectory(Path.Combine(profiles, "T"));
        File.WriteAllLines(Path.Combine(profiles, "T", "plugins.txt"), ["*Odd.esp"]);
        // Built directly: ModSource.Open resolves MO2 through %LOCALAPPDATA%, which this machine has, and that is not the fixture.
        var src = new ModSource
        {
            Root = Path.Combine(_root, "mods"), Layout = "mo2", Profile = "T", ProfilesDir = profiles,
            Mods = [new ModSource.ModEntry("Odd Hair", mod, true, 0)],
        };
        var parts = HeadPartIndex.Build(src);
        var packed = HeadPartIndex.WithExtraParts(parts);
        Assert.Contains(@"4uplod-m\lute.nif", packed);
        Assert.Contains(@"4uplod-m\lutehl.nif", packed);
        Assert.Equal(1, BsaSources.Add(src, new HairMatcher([]), null, progress: false, packed));

        string cache = src.Mods.Single(m => m.Name.StartsWith("[BSA]")).Dir;
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(cache, @"meshes\4uplod-m\lute.nif")));
        Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(Path.Combine(cache, @"meshes\4uplod-m\lutehl.nif")));
        Assert.False(File.Exists(Path.Combine(cache, @"meshes\4uplod-m\notme.nif")));

        // The scanner walks a real meshes\ directory. Backslash paths only do that on Windows, which is where the tool runs.
        if (OperatingSystem.IsWindows())
        {
            var report = new HairScanner(new HairMatcher([]), HeadPartIndex.HairModels(parts)).Scan(src, progress: false);
            Assert.Contains(report.Nifs, n => n.MeshPath.Equals(@"meshes\4uplod-m\lute.nif", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(report.Nifs, n => n.MeshPath.EndsWith("notme.nif", StringComparison.OrdinalIgnoreCase));

            // The baked-hair scan only lists a hair whose mesh exists nowhere. It already finds this one without any hair-name match,
            // so finding it here as well cannot take a hair off that list.
            Assert.True(new MeshIndex(src, Path.Combine(_root, "out"), noBsa: false).Has(@"4uplod-m\lute.nif"));
        }
    }

    [Fact]
    public void PluginWithHeadPartsSharingLowFormIdBits_IsIndexedWithoutThrowing()
    {
        string mod = Mod("Overrides", withMeshesFolder: true);
        // Three records from three masters with the same low 24 bits, as an override plugin of several hair mods has.
        var records = new[] { 0x000012CDu, 0x010012CDu, 0x020012CDu }.Select((id, i) => new EspRecord
        {
            Type = "HDPT", FormId = id,
            Subs = [new("EDID", EspWriter.Z($"Hair{i}")), new("MODL", EspWriter.Z($@"Test\Hair{i}.nif"))],
        });
        EspWriter.Write(Path.Combine(mod, "Dup.esp"), ["A.esm", "B.esm"], records, light: true, "test", "test");
        Directory.CreateDirectory(Path.Combine(_root, "profiles", "T"));
        File.WriteAllLines(Path.Combine(_root, "profiles", "T", "modlist.txt"), ["+Overrides"]);
        File.WriteAllLines(Path.Combine(_root, "profiles", "T", "plugins.txt"), ["*Dup.esp"]);

        var src = ModSource.Open(Path.Combine(_root, "mods"), "T", enabledOnly: true);
        var parts = HeadPartIndex.Build(src);
        Assert.Equal(3, parts.Keys.Count(k => k.StartsWith(@"test\hair")));
    }

    [Fact]
    public void SecondRunIntoTheSameOutputMod_KeepsTheFirstRunsHairsInThePlugin()
    {
        string mod = Mod("Hairs");
        var records = new[] { ("HairA", @"Test\HairA.nif", 0x000801u), ("HairB", @"Test\HairB.nif", 0x000802u) }.Select(x => new EspRecord
        {
            Type = "HDPT", FormId = x.Item3,
            Subs = [new("EDID", EspWriter.Z(x.Item1)), new("MODL", EspWriter.Z(x.Item2)), new("DATA", [1]), new("PNAM", BitConverter.GetBytes(3u))],
        });
        EspWriter.Write(Path.Combine(mod, "Hairs.esp"), [], records, light: false, "test", "test");
        Directory.CreateDirectory(Path.Combine(_root, "profiles", "T"));
        File.WriteAllLines(Path.Combine(_root, "profiles", "T", "modlist.txt"), ["+Hairs"]);
        File.WriteAllLines(Path.Combine(_root, "profiles", "T", "plugins.txt"), ["*Hairs.esp"]);
        var src = ModSource.Open(Path.Combine(_root, "mods"), "T", enabledOnly: true);
        string outMod = Path.Combine(_root, "out");
        Directory.CreateDirectory(outMod);
        var head = new ColliderBuilder.ColliderNif(new EmbeddedCollider("SMPA_Head", "VirtualHeadHair", 0.02f, 0.01f), @"SMP Hair Auto\Colliders\Head.nif", true, [], 0);
        var body = new ColliderBuilder.ColliderNif(new EmbeddedCollider("SMPA_Body", "VirtualHairCollision", 0.5f, 0.01f), @"SMP Hair Auto\Collision\Body.nif", true, [], 2);

        var first = HairPlugin.Build(src, new Dictionary<string, List<ColliderBuilder.ColliderNif>> { [@"meshes\Test\HairA.nif"] = [head, body] }, outMod, [head, body]);
        Assert.Single(first.Overridden);
        var second = HairPlugin.Build(src, new Dictionary<string, List<ColliderBuilder.ColliderNif>> { [@"meshes\Test\HairB.nif"] = [head, body] }, outMod, [head, body]);

        Assert.Equal(2, second.Overridden.Count);
        var esp = EspFile.Read(Path.Combine(outMod, HairPlugin.PluginName), "HDPT");
        var overrides = esp.Records.Where(r => r.Model is { } m && m.StartsWith("Test", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(["HairA", "HairB"], overrides.Select(r => r.EditorId!).Order().ToArray());
        // Both keep both colliders as extra parts.
        Assert.All(overrides, r => Assert.Equal(2, r.Subs.Count(x => x.Type == "HNAM")));
    }
}
