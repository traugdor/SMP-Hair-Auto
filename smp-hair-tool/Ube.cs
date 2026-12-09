namespace SmpHairTool;

/// <summary>
/// UBE races share the ordinary hair head parts but have their own body, so they get their own body colliders: the user's
/// BodySlide build of the hair colliders UBE ships (they build to KS Hairdos' folder). A race is a UBE race when its skin
/// uses a mesh under "!UBE\"; no plugin name is assumed.
/// </summary>
internal static class Ube
{
    /// <summary>Skyrim.esm "HeadPartsAllRacesMinusBeast".</summary>
    private static readonly (string, uint) AllRacesMinusBeast = ("skyrim.esm", 0x0A803F);

    public sealed record Races(HashSet<(string, uint)> Ube, List<(string Plugin, uint Id)> Others);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModSource, Races> Cache = new();

    public static Races Load(ModSource src) => Cache.GetValue(src, Read);

    private static Races Read(ModSource src)
    {
        var files = HairPlugin.PluginFiles(src);
        var winning = new Dictionary<(string, uint), (EspRecord Rec, EspFile File)>();
        foreach (var name in HairPlugin.Implicit.Concat(HairPlugin.LoadOrder(src)).Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(n => !n.Equals(HairPlugin.PluginName, StringComparison.OrdinalIgnoreCase) && !n.Equals(BakedPlugin.Name, StringComparison.OrdinalIgnoreCase)))
        {
            if (!files.TryGetValue(name, out var path)) continue;
            EspFile f;
            try { f = EspFile.Read(path, "RACE", "ARMO", "ARMA", "FLST"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException) { continue; }
            foreach (var r in f.Records) winning[Key(f, r.FormId)] = (r, f);
        }

        bool UbeAddon((string, uint) key) => winning.TryGetValue(key, out var a) && a.Rec.Type == "ARMA" &&
            a.Rec.Subs.Any(s => s.Type is "MOD2" or "MOD3" && s.Text.StartsWith(@"!UBE\", StringComparison.OrdinalIgnoreCase));
        bool UbeSkin((EspRecord Rec, EspFile File) race) =>
            race.Rec.Subs.FirstOrDefault(s => s.Type == "WNAM" && s.Data.Length == 4) is { } skin &&
            winning.TryGetValue(Key(race.File, skin.U32), out var armor) &&
            armor.Rec.Subs.Any(s => s.Type == "MODL" && s.Data.Length == 4 && UbeAddon(Key(armor.File, s.U32)));

        var ube = winning.Where(kv => kv.Value.Rec.Type == "RACE" && UbeSkin(kv.Value)).Select(kv => kv.Key).ToHashSet();
        var others = new List<(string, uint)>();
        if (winning.TryGetValue(AllRacesMinusBeast, out var list))
            others = list.Rec.Subs.Where(s => s.Type == "LNAM" && s.Data.Length == 4)
                .Select(s => (list.File.Owner(s.U32), s.U32 & 0xFFFFFF))
                .Where(r => !ube.Contains((r.Item1.ToLowerInvariant(), r.Item2))).ToList();
        return new Races(ube, others);
    }

    private static (string, uint) Key(EspFile f, uint id) => (f.Owner(id).ToLowerInvariant(), id & 0xFFFFFF);

    /// <summary>
    /// The built UBE collider of one level: a file at KS's collision path, from any enabled mod, with the same vertex count
    /// as an installed UBE hair collision shape (other bodies build to the same path). Null if there is none.
    /// </summary>
    public static string? Built(ModSource src, int level)
    {
        string shape = $"VirtualHairCollision_{level}";
        var mods = src.Mods.Where(m => m.Enabled != false).OrderByDescending(m => m.Priority ?? -1).ToList();
        var shapes = mods.Select(m => Path.Combine(m.Dir, @"CalienteTools\BodySlide\ShapeData")).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateDirectories(d, "*UBE*"))
            .SelectMany(d => Directory.EnumerateFiles(d, "*.nif"))
            .Select(f => Vertices(f, shape)).Where(n => n > 0).ToHashSet();
        if (shapes.Count == 0) return null;
        return mods.Select(m => Path.Combine(m.Dir, "meshes", "KS Hairdo's", "HDT", shape + ".nif"))
            .Where(File.Exists).FirstOrDefault(f => shapes.Contains(Vertices(f, shape)));
    }

    /// <summary>Vertex count of the named shape, 0 when the file has none.</summary>
    private static int Vertices(string file, string name)
    {
        try
        {
            using var nif = Nif.Load(file);
            using var shapes = nif.GetShapes();
            int n = 0;
            foreach (var s in shapes) using (s) if (s.name.get() == name) n = s.GetNumVertices();
            return n;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ApplicationException) { return 0; }
    }

    /// <summary>
    /// The colliders that go into one NPC's baked face: its sex's, and on a female body the UBE one for a UBE race
    /// (when there is one) or the ordinary one for any other race.
    /// </summary>
    public static IEnumerable<ColliderBuilder.ColliderNif> ForNpc(IEnumerable<ColliderBuilder.ColliderNif> colliders, bool female, bool ube)
    {
        var fit = colliders.Where(c => c.Fits(female)).ToList();
        bool useUbe = female && ube && fit.Any(c => c.Ube);
        return fit.Where(c => c.Level == 0 || c.MaleOnly || c.Ube == useUbe);
    }

    /// <summary>
    /// The race lists a plugin needs so each race gets only its own female body collider; null when it has no UBE collider.
    /// </summary>
    public static Lists? PluginLists(ModSource src, IEnumerable<ColliderBuilder.ColliderNif> colliders)
    {
        if (!colliders.Any(c => c.Ube)) return null;
        var races = Load(src);
        return new Lists(races.Ube.OrderBy(r => r.Item1).ThenBy(r => r.Item2).ToList(), races.Others);
    }

    public sealed class Lists(List<(string Plugin, uint Id)> ube, List<(string Plugin, uint Id)> others)
    {
        private uint _ube, _others;

        public IEnumerable<string> Masters => ube.Concat(others).Select(r => r.Plugin);

        /// <summary>The two form lists, with form IDs for a plugin with these masters.</summary>
        public IEnumerable<EspRecord> Records(IReadOnlyList<string> masters, uint self, IdMap ids, string keyPrefix)
        {
            EspRecord Make(uint id, string name, List<(string Plugin, uint Id)> races) => new()
            {
                Type = "FLST", FormId = id,
                Subs = new[] { new Subrecord("EDID", EspWriter.Z(name)) }.Concat(races.Select(r =>
                {
                    int i = masters.ToList().FindIndex(m => m.Equals(r.Plugin, StringComparison.OrdinalIgnoreCase));
                    return new Subrecord("LNAM", BitConverter.GetBytes((uint)i << 24 | r.Id));
                })).ToList(),
            };
            _ube = self | ids.Get($"{keyPrefix}FLST|ube");
            _others = self | ids.Get($"{keyPrefix}FLST|others");
            return [Make(_ube, "SMPA_UbeRaces", ube), Make(_others, "SMPA_NonUbeRaces", others)];
        }

        /// <summary>The valid-races list of a collider's head part; <paramref name="all"/> for the head and male colliders.</summary>
        public uint RacesOf(ColliderBuilder.ColliderNif c, uint all) => c.Ube ? _ube : c.Level > 0 && !c.MaleOnly ? _others : all;
    }
}
