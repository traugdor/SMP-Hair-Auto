using System.Text.Json;
using nifly;

namespace SmpHairTool;

/// <summary>One hair of one NPC whose hair mesh exists nowhere (the head part's NIF is in no mod, no archive, no game folder) but whose baked face carries it.</summary>
/// <param name="Key">"origin plugin|NPC form ID|hair editor ID": how the window and the engine name it.</param>
/// <param name="Locked">Cannot be converted (see <paramref name="Status"/>); always listed under Exclude.</param>
/// <param name="Main">The largest baked-in hair of the NPC: the one that gets the colliders (an NPC's face lists one set of colliders only).</param>
internal sealed record BakedEntry(string Key, string Npc, string NpcId, string Origin, string Hair, string Model, string? FaceMod,
                                  string Status, bool Locked, bool DefaultInclude, int Verts, bool Main);

/// <summary>What an earlier run wrote for one (NPC, hair): the converted hair, the patched face and the colliders the hair record lists.</summary>
internal sealed class BakedManifestEntry
{
    public string Origin { get; set; } = "";
    public string NpcId { get; set; } = "";
    public string Hair { get; set; } = "";
    public string HdptOrigin { get; set; } = "";
    public string HdptId { get; set; } = "";
    public string Nif { get; set; } = "";
    public string Xml { get; set; } = "";
    public string FaceNif { get; set; } = "";
    public string FaceXml { get; set; } = "";
    /// <summary>The hair's HL twin (a second shape of the same face, converted as a part of the hair): its head part and its NIF (relative to the output mod); empty: none.</summary>
    public string HlOrigin { get; set; } = "";
    public string HlId { get; set; } = "";
    public string HlEdid { get; set; } = "";
    public string HlNif { get; set; } = "";
    /// <summary>Collider NIFs (relative to meshes\) this NPC's face carries for this hair record; empty: none.</summary>
    public List<string> Colliders { get; set; } = [];
}

internal sealed class BakedManifest
{
    public List<BakedManifestEntry> Entries { get; set; } = [];
    public string Key(BakedManifestEntry e) => $"{e.Origin}|{e.NpcId}|{e.Hair}".ToLowerInvariant();
}

/// <summary>The winning head part and NPC records of the load order.</summary>
internal sealed class BakedWorld
{
    public sealed record Hd((string, uint) Key, string Edid, string Model, uint Type, byte Sex, string From, List<(string, uint)>? Extras = null);
    public sealed record Np((string, uint) Key, string Origin, string Edid, string Name, List<(string, uint)> Parts, bool Templ, string? Template, bool Female, (string, uint)? Race);

    public Dictionary<(string, uint), Hd> Hdpt { get; } = [];
    public Dictionary<(string, uint), Np> Npcs { get; } = [];
    public RaceHair RaceHair { get; } = new();

    /// <summary>Adds its race's default hair to the parts of every NPC that lists none.</summary>
    public void AddRaceHair(NpcFaces.FaceFinder faces)
    {
        foreach (var n in Npcs.Values.ToList())
        {
            var hair = RaceHair.Unlisted(n.Templ, n.Race, n.Female, n.Parts, n.Origin, n.Key.Item2, faces);
            if (hair.Count > 0) Npcs[n.Key] = n with { Parts = [.. n.Parts, .. hair] };
        }
    }

    public static string Label(Np n) => (n.Edid.Length > 0 ? n.Edid : n.Key.Item2.ToString("X6")) + (n.Name.Length > 0 && n.Name != n.Edid ? $" ({n.Name})" : "");

    public static BakedWorld Load(ModSource src, Action<string> log)
    {
        var w = new BakedWorld();
        if (src.PluginsTxt == null) { log("Baked hairs: " + ModSource.NoLoadOrder); return w; }
        var order = HairPlugin.LoadOrder(src); var files = HairPlugin.PluginFiles(src);
        foreach (var name in HairPlugin.Implicit.Concat(order).Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(n => !n.Equals(HairPlugin.PluginName, StringComparison.OrdinalIgnoreCase) && !n.Equals(BakedPlugin.Name, StringComparison.OrdinalIgnoreCase)))
        {
            if (!files.TryGetValue(name, out var path)) continue;
            EspFile f;
            try { f = EspFile.Read(path, "HDPT", "NPC_", "RACE"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException) { log($"could not read {name}: {ex.Message}"); continue; }
            foreach (var r in f.Records)
            {
                w.RaceHair.Read(f, r);
                if (r.Type == "RACE") continue;
                var key = (f.Owner(r.FormId).ToLowerInvariant(), r.FormId & 0xFFFFFF);
                if (r.Type == "HDPT")
                {
                    // A head part with no model is kept: some authors leave a hair head part model-less because the hair exists only baked into the NPC's face.
                    if (r.EditorId == null) { w.Hdpt.Remove(key); continue; }
                    var pn = r.Subs.FirstOrDefault(s => s.Type == "PNAM" && s.Data.Length == 4);
                    var dt = r.Subs.FirstOrDefault(s => s.Type == "DATA");
                    w.Hdpt[key] = new Hd(key, r.EditorId, r.Model ?? "", pn?.U32 ?? 0, dt is { Data.Length: > 0 } ? dt.Data[0] : (byte)0, name,
                        r.Subs.Where(s => s.Type == "HNAM" && s.Data.Length == 4).Select(s => (f.Owner(s.U32).ToLowerInvariant(), s.U32 & 0xFFFFFF)).ToList());
                }
                else
                {
                    var parts = r.Subs.Where(s => s.Type == "PNAM" && s.Data.Length == 4).Select(s => (f.Owner(s.U32).ToLowerInvariant(), s.U32 & 0xFFFFFF)).ToList();
                    var acbs = r.Subs.FirstOrDefault(s => s.Type == "ACBS"); var tplt = r.Subs.FirstOrDefault(s => s.Type == "TPLT");
                    bool traits = tplt is { Data.Length: >= 4 } && acbs is { Data.Length: >= 20 } && (BitConverter.ToUInt16(acbs.Data, 18) & 1) != 0 && tplt.U32 != 0;
                    var fn = r.Subs.FirstOrDefault(s => s.Type == "FULL");
                    string full = fn is { Data.Length: > 4 } && fn.Data.All(c => c is 0 or >= 32 and < 127) ? fn.Text : "";
                    w.Npcs[key] = new Np(key, f.Owner(r.FormId), r.EditorId ?? "", full, parts, traits, traits ? f.Owner(tplt!.U32) + ":" + (tplt.U32 & 0xFFFFFF).ToString("X6") : null,
                        acbs is { Data.Length: >= 4 } && (acbs.Data[0] & 1) != 0,
                        r.Subs.FirstOrDefault(s => s.Type == "RNAM" && s.Data.Length == 4) is { } race ? (f.Owner(race.U32).ToLowerInvariant(), race.U32 & 0xFFFFFF) : null);
                }
            }
        }
        return w;
    }
}

/// <summary>Whether a mesh exists anywhere: loose in an enabled mod or the game's Data folder, or packed in any archive of those.</summary>
internal sealed class MeshIndex
{
    private readonly List<string> _roots = [];
    private readonly HashSet<string> _packed = new(StringComparer.OrdinalIgnoreCase);

    public MeshIndex(ModSource src, string outMod, bool noBsa)
    {
        string outFull = Path.GetFullPath(outMod);
        _roots.AddRange(src.Content().Reverse().Select(c => c.Dir).Where(d => !Path.GetFullPath(d).Equals(outFull, StringComparison.OrdinalIgnoreCase)));
        if (src.GameData != null && Directory.Exists(src.GameData)) _roots.Add(src.GameData);
        if (noBsa) return;
        var archives = new List<string>();
        foreach (var r in _roots) if (Directory.Exists(r)) archives.AddRange(Directory.EnumerateFiles(r, "*.bsa"));
        foreach (var file in archives.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetFileNameWithoutExtension(file).Contains("Textures", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var arc = new BsaArchive(file);
                foreach (var e in arc.Entries)
                    if (e.Path.StartsWith(@"meshes\", StringComparison.OrdinalIgnoreCase) && e.Path.EndsWith(".nif", StringComparison.OrdinalIgnoreCase)) _packed.Add(e.Path);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or IndexOutOfRangeException or ArgumentException)
            {
                Console.Error.WriteLine($"Note: could not read {Path.GetFileName(file)}: {ex.Message}");
            }
        }
    }

    /// <param name="modelNorm">A head part model as <see cref="HeadPartIndex.Norm"/> writes it (relative to meshes\).</param>
    public bool Has(string modelNorm)
    {
        string rel = Path.Combine("meshes", modelNorm);
        if (_packed.Contains(rel)) return true;
        foreach (var r in _roots) if (File.Exists(Path.Combine(r, rel))) return true;
        return false;
    }
}

/// <summary>
/// Hair that is baked into an NPC's FaceGen file but exists nowhere as a mesh (the head part record points at a NIF that is in no mod, no
/// archive and no game folder; Serana's Evigheden hair is one): the main scan cannot see it, so it is never converted and the NPC's hair has no
/// physics. For each such (NPC, hair): the hair shape is cut out of the NPC's own face into a dummy hair NIF, the dummy is converted like any
/// hair, and the converted hair is baked back into that NPC's face (the face patcher of the NPC face pass). Every NPC gets its own copy.
/// Everything is written into the output mod; the plugin <see cref="BakedPlugin.Name"/> adds the colliders to the head part records.
/// </summary>
internal static class BakedHairs
{
    public const string ManifestName = "smp-hair-tool-baked.json";
    private const string StagingDir = "smp-hair-tool-baked-staging";
    /// <summary>Where the dummy hairs (and so their converted copies and XMLs) go, relative to meshes\.</summary>
    public const string HairDir = @"SMP Hair Auto\Baked Hair";
    private const string FaceXmlDir = @"SMP Hair Auto\Baked Faces";
    private const string FakeMod = "SMP Hair Auto (baked hairs)";

    public sealed record Detail(BakedWorld.Np Npc, BakedWorld.Hd Hair, string? FacePath, string? FaceMod, BakedEntry Entry);

    private static string Safe(string s) => new(s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
    private static string FaceFile(BakedWorld.Np n) => $"00{n.Key.Item2:X6}.nif";
    private static string HairKey((string, uint) k) => $"{k.Item1}|{k.Item2:X6}";
    private static (string, uint) ParseHairKey(string s) { var p = s.Split('|'); return (p[0], Convert.ToUInt32(p[1], 16)); }
    private static string ManifestKey(BakedWorld.Np n, BakedWorld.Hd h) => $"{n.Origin}|{n.Key.Item2:X6}|{h.Edid}".ToLowerInvariant();

    public static BakedManifest LoadManifest(string outMod)
    {
        string p = Path.Combine(outMod, ManifestName);
        if (!File.Exists(p)) return new();
        try { return JsonSerializer.Deserialize<BakedManifest>(File.ReadAllText(p)) ?? new(); }
        catch (JsonException) { return new(); }
    }

    private static void SaveManifest(string outMod, BakedManifest m)
    {
        string p = Path.Combine(outMod, ManifestName);
        File.WriteAllText(p + ".partial", JsonSerializer.Serialize(m, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(p + ".partial", p, overwrite: true);
    }

    // ------------------------------------------------------------------ scan

    /// <summary>Every baked-in hair of every NPC, with whether it can be converted and why not.</summary>
    public static (BakedWorld World, Dictionary<string, Detail> Details, NpcFaces.FaceFinder Faces) Analyze(ModSource src, string outMod, bool noBsa, Action<string> log, Action<object>? emit = null)
    {
        emit?.Invoke(new { Event = "phase", Text = "Baked hairs: reading the plugins..." });
        var w = BakedWorld.Load(src, log);
        emit?.Invoke(new { Event = "phase", Text = "Baked hairs: indexing meshes and archives..." });
        var mesh = new MeshIndex(src, outMod, noBsa);
        string stage = Path.Combine(outMod, StagingDir);
        var faces = new NpcFaces.FaceFinder(src, outMod);
        w.AddRaceHair(faces);
        var mine = LoadManifest(outMod);
        var mineKeys = mine.Entries.Select(mine.Key).ToHashSet();
        var mainPatched = NpcFaces.LoadManifest(outMod).Faces.Select(f => (f.Origin.ToLowerInvariant(), f.Id.ToUpperInvariant())).ToHashSet();

        var exists = new Dictionary<(string, uint), bool>();
        bool Baked(BakedWorld.Hd h)
        {
            if (h.Type != 3) return false;
            if (h.Model.Length == 0) return true;     // no model at all: the hair can only exist in the face file
            if (!exists.TryGetValue(h.Key, out var e)) exists[h.Key] = e = mesh.Has(HeadPartIndex.Norm(h.Model));
            return !e;
        }

        emit?.Invoke(new { Event = "phase", Text = "Baked hairs: checking the NPC faces..." });
        var details = new Dictionary<string, Detail>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in w.Npcs.Values.OrderBy(n => n.Origin, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Key.Item2))
        {
            var bakedHairs = n.Parts.Where(k => w.Hdpt.TryGetValue(k, out var h) && Baked(h)).Select(k => w.Hdpt[k]).DistinctBy(h => h.Key).ToList();
            if (bakedHairs.Count == 0) continue;
            string npcId = n.Key.Item2.ToString("X6");
            BakedEntry Make(BakedWorld.Hd h, string status, bool locked, bool include, int verts, string? faceMod) =>
                new($"{n.Origin}|{npcId}|{h.Edid}", BakedWorld.Label(n), npcId, n.Origin, h.Edid, HeadPartIndex.Norm(h.Model), faceMod, status, locked, include, verts, false);
            void Add(BakedEntry e, BakedWorld.Hd h, string? facePath, string? faceMod) => details[e.Key] = new Detail(n, h, facePath, faceMod, e);

            if (n.Templ)
            {
                foreach (var h in bakedHairs) Add(Make(h, $"Its face comes from the template NPC {n.Template}", true, false, 0, null), h, null, null);
                continue;
            }
            var found = faces.Find(n.Origin, FaceFile(n), stage);
            if (found == null)
            {
                foreach (var h in bakedHairs) Add(Make(h, "No baked face file: the head is built at runtime", true, false, 0, null), h, null, null);
                continue;
            }
            var (facePath, faceMod) = found.Value;
            if (mainPatched.Contains((n.Origin.ToLowerInvariant(), npcId)))
            {
                foreach (var h in bakedHairs) Add(Make(h, "Its face was already patched by the main conversion", true, false, 0, faceMod), h, facePath, faceMod);
                continue;
            }
            var shapes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool hasSmp;
            try
            {
                hasSmp = NpcFacePatcher.HasSmp(facePath);
                using var nif = Nif.Load(facePath);
                using var all = nif.GetShapes();
                foreach (var s in all) using (s) shapes[s.name.get()] = s.GetNumVertices();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException)
            {
                foreach (var h in bakedHairs) Add(Make(h, $"Its face could not be read ({ex.Message})", true, false, 0, faceMod), h, facePath, faceMod);
                continue;
            }
            var entries = new List<(BakedWorld.Hd Hd, BakedEntry E)>();
            foreach (var h in bakedHairs)
            {
                string key = ManifestKey(n, h);
                if (!shapes.TryGetValue(h.Edid, out int verts))
                {
                    if (h.Model.Length == 0) continue;     // a model-less hair the face does not carry: there is no baked hair to list
                    Add(Make(h, $"No shape named {h.Edid} in its face (shapes: {string.Join(", ", shapes.Keys.Take(6))}{(shapes.Count > 6 ? ", ..." : "")})", true, false, 0, faceMod), h, facePath, faceMod);
                    continue;
                }
                if (mineKeys.Contains(key)) entries.Add((h, Make(h, "Converted by SMP Hair Auto (baked hair)", false, false, verts, faceMod)));
                else if (hasSmp) entries.Add((h, Make(h, "Its face already carries SMP physics", true, false, verts, faceMod)));
                else entries.Add((h, Make(h, "Ready", false, true, verts, faceMod)));
            }
            var mainHair = entries.OrderByDescending(x => x.E.Verts).FirstOrDefault();
            foreach (var (h, e) in entries) Add(e with { Main = ReferenceEquals(h, mainHair.Hd) }, h, facePath, faceMod);
        }
        return (w, details, faces);
    }

    public static int Scan(ModSource src, string outMod, bool noBsa, string outPath, Action<object>? emit, Action<string> log)
    {
        var (_, details, _) = Analyze(src, outMod, noBsa, log, emit);
        var list = details.Values.Select(d => d.Entry).OrderBy(e => e.Npc, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Hair, StringComparer.OrdinalIgnoreCase).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, JsonSerializer.Serialize(list, ReportJson.Options));
        log($"Baked hairs: {list.Count(e => !e.Locked)} can be converted, {list.Count(e => e.Locked)} cannot (see the status). Report: {outPath}");
        return 0;
    }

    // ------------------------------------------------------------------ convert

    private static string Marker(string outMod) => Path.Combine(outMod, ModSource.OutputMarker);

    private static Dictionary<string, int> FaceShapes(string facePath)
    {
        var shapes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var nif = Nif.Load(facePath);
        using var all = nif.GetShapes();
        foreach (var s in all) using (s) shapes[s.name.get()] = s.GetNumVertices();
        return shapes;
    }

    /// <summary>
    /// The hair's HL twin: a head part of the hair's own plugin that the hair record lists as an extra part (or is named like the hair plus "HL")
    /// and whose shape in the face has exactly the hair's vertex count (a full copy of the hair). A small scalp hairline has fewer vertices, so it is left alone.
    /// </summary>
    private static BakedWorld.Hd? HairlineTwin(BakedWorld w, BakedWorld.Hd hair, Dictionary<string, int> shapes)
    {
        if (!shapes.TryGetValue(hair.Edid, out int verts)) return null;
        var cands = new List<BakedWorld.Hd>();
        foreach (var k in hair.Extras ?? []) if (w.Hdpt.TryGetValue(k, out var x)) cands.Add(x);
        cands.AddRange(w.Hdpt.Values.Where(h => h.Key.Item1 == hair.Key.Item1 && h.Edid.Equals(hair.Edid + "HL", StringComparison.OrdinalIgnoreCase)));
        return cands.FirstOrDefault(x => x.Key != hair.Key && !x.Edid.Equals(hair.Edid, StringComparison.OrdinalIgnoreCase)
                                         && shapes.TryGetValue(x.Edid, out int v) && v == verts);
    }

    /// <summary>A copy of the face NIF with every shape but the hair removed: a hair NIF the converter reads like any other.</summary>
    private static void MakeDummy(string facePath, string keepShape, string dest)
    {
        using var nif = Nif.Load(facePath);
        foreach (var name in Nif.ShapeNames(nif).Where(n => !n.Equals(keepShape, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            using var all = nif.GetShapes();
            var sh = all.FirstOrDefault(x => x.name.get() == name);
            if (sh != null) nif.DeleteShape(sh);
            foreach (var x in all) x.Dispose();
        }
        Nif.Save(nif, dest);
    }

    public static int Run(ModSource src, string outMod, ConvertOptions copt, IReadOnlyCollection<string> keys, bool noBsa, bool parallel, int? workers,
                          string reportsDir, Action<object>? emit, Action<string> log, Func<bool> cancelled)
    {
        outMod = Path.GetFullPath(outMod);
        var (w, details, faces) = Analyze(src, outMod, noBsa, log, emit);
        string stage = Path.Combine(outMod, StagingDir);
        var wanted = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // An NPC's face is patched as a whole from its original file, so the hairs of that NPC converted by an earlier run are converted again with it.
        var chosenNpcs = details.Values.Where(d => wanted.Contains(d.Entry.Key) && !d.Entry.Locked).Select(d => d.Npc.Key).ToHashSet();
        var selected = details.Values.Where(d => !d.Entry.Locked && d.FacePath != null
                                                 && (wanted.Contains(d.Entry.Key) || chosenNpcs.Contains(d.Npc.Key) && d.Entry.Status.StartsWith("Converted by", StringComparison.Ordinal)))
            .OrderBy(d => d.Entry.Key, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var k in wanted.Where(k => !details.TryGetValue(k, out var d) || d.Entry.Locked))
            log($"  skipped {k}: " + (details.TryGetValue(k, out var d2) ? d2.Entry.Status : "no longer a baked-in hair"));
        if (selected.Count == 0) { log("Baked hairs: nothing to convert."); emit?.Invoke(new { Event = "baked-done", Converted = 0, Skipped = 0, Errors = 0, Report = (string?)null, Plugin = (string?)null }); return 0; }

        // The faces Analyze unpacked from archives sit in stage\src: only the output of an earlier run is cleared.
        foreach (var sub in new[] { "dummy", "out" })
            if (Directory.Exists(Path.Combine(stage, sub))) Directory.Delete(Path.Combine(stage, sub), true);
        Directory.CreateDirectory(stage);
        Directory.CreateDirectory(outMod);
        File.WriteAllText(Marker(outMod), "{ \"generator\": \"smp-hair-tool\" }");
        copt.OutModDir = outMod;
        copt.Overwrite = true;          // the baked copies are always regenerated from the NPC's own face

        using var colliders = new ColliderBuilder(src);
        var collision = CollisionSetup.Create(src, outMod, colliders) ?? throw new InvalidOperationException("The colliders could not be set up (they are needed to bake hair back into a face).");
        var proc = new ProceduralConverter(copt, new RigSettings(), src, null, collision);
        string? xsd = null;

        // ---- 1. one dummy hair NIF per (NPC, hair), cut out of the NPC's own baked face
        var targets = new List<(Detail D, HairNif Nif, string MeshRel)>();
        var hlOf = new Dictionary<string, (BakedWorld.Hd Hl, string HlRel)>(StringComparer.OrdinalIgnoreCase);
        var faceShapes = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        // The dummies are found like any mod's files, so the converter finds a hair's HL twin next to it.
        var dummyMod = new ModSource.ModEntry(FakeMod, Path.Combine(stage, "dummy"), true, int.MaxValue - 1);
        Directory.CreateDirectory(dummyMod.Dir);
        src.Mods.Add(dummyMod);
        var result = new Dictionary<string, (string Status, string Detail)>(StringComparer.OrdinalIgnoreCase);
        var converted = new Dictionary<string, ConvertResult>(StringComparer.OrdinalIgnoreCase);
        emit?.Invoke(new { Event = "phase", Text = "Baked hairs: cutting the hairs out of the faces..." });
        foreach (var d in selected)
        {
            string name = $"{Safe(d.Npc.Origin)}_{d.Npc.Key.Item2:X6}_{Safe(d.Hair.Edid)}.nif";
            string meshRel = Path.Combine(HairDir, name);
            string dest = Path.Combine(stage, "dummy", "meshes", HairDir, name);
            try { MakeDummy(d.FacePath!, d.Hair.Edid, dest); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or NullReferenceException)
            { result[d.Entry.Key] = ("error", $"could not cut the hair out of its face: {ex.Message}"); continue; }
            var nif = new HairNif { Mod = FakeMod, ModEnabled = true, MeshPath = Path.Combine("meshes", meshRel), FullPath = dest };
            // The hair's own sex picks which collider head part the XML declares (see HairPlugin.ExtrasFor).
            HeadPartIndex.Sexes[HeadPartIndex.Norm(nif.MeshPath)] = d.Hair.Sex;
            HeadPartIndex.EditorIds[HeadPartIndex.Norm(nif.MeshPath)] = [d.Hair.Edid];
            // The HL twin becomes "<hair>Hl.nif" next to the hair NIF: the converter takes it as the hair's part and shares the hair's XML.
            string hlDest = Path.Combine(stage, "dummy", "meshes", HairDir, Path.GetFileNameWithoutExtension(name) + "Hl.nif");
            try
            {
                if (!faceShapes.TryGetValue(d.FacePath!, out var shapes)) faceShapes[d.FacePath!] = shapes = FaceShapes(d.FacePath!);
                if (HairlineTwin(w, d.Hair, shapes) is { } hl)
                {
                    MakeDummy(d.FacePath!, hl.Edid, hlDest);
                    string hlRel = Path.Combine(HairDir, Path.GetFileName(hlDest));
                    HeadPartIndex.Sexes[HeadPartIndex.Norm(Path.Combine("meshes", hlRel))] = hl.Sex;
                    HeadPartIndex.EditorIds[HeadPartIndex.Norm(Path.Combine("meshes", hlRel))] = [hl.Edid];
                    hlOf[d.Entry.Key] = (hl, hlRel);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or NullReferenceException)
            {
                try { if (File.Exists(hlDest)) File.Delete(hlDest); } catch (IOException) { }
                log($"  {d.Entry.Key}: no HL twin cut out ({ex.Message})");
            }
            targets.Add((d, nif, meshRel));
        }

        // ---- 2. convert the dummies like any hair
        Status.Phase($"Baked hairs: converting {targets.Count} hair(s)...");
        emit?.Invoke(new { Event = "baked-start", Total = targets.Count });
        ConvertResult ConvertOne(HairNif t, string key)
        {
            try
            {
                // Under the watchdog (Status.RunHair): a hair that never finishes is given up on instead of hanging the run.
                var r = Status.RunHair(key, t.FullPath, () => proc.Convert(t));
                return r;
            }
            catch (Exception ex) { return new ConvertResult { Source = t.FullPath, Error = $"{ex.GetType().Name}: {ex.Message}" }; }
        }
        int started = 0, finished = 0;
        var io = new object();
        void Done(int i, ConvertResult r)
        {
            var (d, _, _) = targets[i];
            lock (io)
            {
                converted[d.Entry.Key] = r;
                bool ok = r.Error == null && r.Skipped == null && r.Output != null;
                result[d.Entry.Key] = r.Error != null ? ("error", r.Error) : r.Skipped != null ? ("skipped", r.Skipped) : ok ? ("converted", $"{r.Chains?.Count ?? 0} chains, {r.AddedBones.Count} bones") : ("skipped", "nothing converted");
                Console.WriteLine($"{d.Entry.Npc} | {d.Hair.Edid}  " + (r.Error != null ? $"ERROR {r.Error}" : r.Skipped != null ? $"skipped: {r.Skipped}" : $"-> {r.Output}"));
                emit?.Invoke(new { Event = "baked-result", Index = ++finished, Hair = d.Entry.Key, Status = result[d.Entry.Key].Status, Detail = result[d.Entry.Key].Detail });
            }
        }
        if (parallel && targets.Count > 1)
        {
            collision.Warm();
            Parallel.For(0, targets.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workers ?? Environment.ProcessorCount) }, i =>
            {
                if (cancelled()) return;
                lock (io) emit?.Invoke(new { Event = "baked-hair", Index = ++started, Total = targets.Count, Hair = targets[i].D.Entry.Key });
                Done(i, ConvertOne(targets[i].Nif, targets[i].D.Entry.Key));
            });
        }
        else
            for (int i = 0; i < targets.Count; i++)
            {
                if (cancelled()) break;
                emit?.Invoke(new { Event = "baked-hair", Index = ++started, Total = targets.Count, Hair = targets[i].D.Entry.Key });
                Done(i, ConvertOne(targets[i].Nif, targets[i].D.Entry.Key));
            }
        src.Mods.Remove(dummyMod);
        if (cancelled()) { emit?.Invoke(new { Event = "cancelled", Done = finished }); log("Cancelled: the hairs converted so far are baked into their faces; the rest were not started."); }
        _ = xsd;

        Status.Phase("Baked hairs: preparing to bake the hairs back into the faces...");
        // ---- 3. bake each NPC's converted hairs back into its face
        var manifest = LoadManifest(outMod);
        var runKeys = targets.Select(t => ManifestKey(t.D.Npc, t.D.Hair)).ToHashSet();
        // What an earlier run left for the (NPC, hair) pairs of this run is replaced (or removed, when the new try fails).
        var replaced = manifest.Entries.Where(e => runKeys.Contains(manifest.Key(e))).ToList();
        var earlier = manifest.Entries.Except(replaced).ToList();
        var okNow = new HashSet<string>(targets.Where(t => converted.TryGetValue(t.D.Entry.Key, out var r) && r.Error == null && r.Skipped == null && r.Output != null).Select(t => ManifestKey(t.D.Npc, t.D.Hair)));

        // A hair record may list colliders only when EVERY NPC wearing it has a face with exactly those colliders: the record's set is
        // the one an earlier run fixed, else the first conversion of this run; wearers that are not (or cannot be) patched, or for which
        // the hair is not the NPC's main hair, leave the record without colliders (the faces of this run then carry none for it).
        var colliderSet = new Dictionary<(string, uint), List<string>>();
        var byMesh = collision.Colliders.GroupBy(c => c.MeshRel, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var hairKey in targets.Select(t => t.D.Hair.Key).Distinct())
        {
            var wearers = w.Npcs.Values.Where(n => !n.Templ && n.Parts.Contains(hairKey)).ToList();
            bool eligible = true;
            foreach (var n in wearers)
            {
                string k = ManifestKey(n, w.Hdpt[hairKey]);
                bool ranNow = runKeys.Contains(k);
                bool ok = ranNow ? okNow.Contains(k) : earlier.Any(e => manifest.Key(e) == k);
                string entryKey = $"{n.Origin}|{n.Key.Item2:X6}|{w.Hdpt[hairKey].Edid}";
                bool main = details.TryGetValue(entryKey, out var dd) && dd.Entry.Main;
                if (!ok || !main) { eligible = false; break; }
            }
            if (!eligible) continue;
            var earlierWearers = earlier.Where(e => e.HdptOrigin.Equals(hairKey.Item1, StringComparison.OrdinalIgnoreCase) && Convert.ToUInt32(e.HdptId, 16) == hairKey.Item2).ToList();
            if (earlierWearers.Any(e => e.Colliders.Count == 0)) continue;
            var set = earlierWearers.FirstOrDefault()?.Colliders
                      ?? targets.Where(t => t.D.Hair.Key == hairKey && converted.TryGetValue(t.D.Entry.Key, out var r) && r.Error == null && r.Skipped == null && r.Output != null)
                          .Select(t => converted[t.D.Entry.Key].ColliderParts.Select(c => c.MeshRel).ToList()).FirstOrDefault(l => l.Count > 0);
            if (set is { Count: > 0 } && set.All(byMesh.ContainsKey)) colliderSet[hairKey] = set;
        }

        var hdptModel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hdptType = w.Hdpt.Values.GroupBy(h => h.Edid, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().Type, StringComparer.OrdinalIgnoreCase);
        var newEntries = new List<BakedManifestEntry>();
        var staged = new List<(string StagedNif, string StagedXml, string RelNif, string RelXml, List<BakedManifestEntry> Entries)>();
        int npcIndex = 0;
        var groups = targets.Where(t => okNow.Contains(ManifestKey(t.D.Npc, t.D.Hair))).GroupBy(t => t.D.Npc.Key).ToList();
        emit?.Invoke(new { Event = "npc-start", Total = groups.Count });
        foreach (var g in groups)
        {
            var npc = g.First().D.Npc;
            npcIndex++;
            emit?.Invoke(new { Event = "npc", Index = npcIndex, Total = groups.Count, Npc = BakedWorld.Label(npc) });
            using var working = Status.Working("NPC " + BakedWorld.Label(npc));
            void FailAll(string why, string status = "skipped")
            {
                foreach (var t in g) result[t.D.Entry.Key] = (status, why);
                okNow.ExceptWith(g.Select(t => ManifestKey(t.D.Npc, t.D.Hair)));
            }
            try
            {
                string facePath = g.First().D.FacePath!;
                uint bsver = NpcFacePatcher.BsVersion(facePath);
                if (bsver is not (83 or 100)) { FailAll($"unknown NIF format (bsver {bsver})"); continue; }
                string fileName = FaceFile(npc);
                string relNif = Path.Combine("meshes", "actors", "character", "facegendata", "facegeom", npc.Origin, fileName);
                string relXml = Path.Combine("meshes", FaceXmlDir, npc.Origin, $"00{npc.Key.Item2:X6}.xml");
                string sNif = Path.Combine(stage, "out", relNif), sXml = Path.Combine(stage, "out", relXml);

                hdptModel.Clear();
                foreach (var t in g)
                {
                    hdptModel[t.D.Hair.Edid] = HeadPartIndex.Norm(t.Nif.MeshPath);
                    if (hlOf.TryGetValue(t.D.Entry.Key, out var hh) && File.Exists(Path.Combine(outMod, "meshes", hh.HlRel)))
                        hdptModel[hh.Hl.Edid] = HeadPartIndex.Norm(Path.Combine("meshes", hh.HlRel));
                }
                // The colliders: the NPC's main hair, when its record lists them.
                var colliderList = new List<FaceCollider>();
                var mainT = g.FirstOrDefault(t => t.D.Entry.Main && colliderSet.ContainsKey(t.D.Hair.Key));
                var mainColliders = new List<string>();
                if (mainT.D != null)
                {
                    mainColliders = colliderSet[mainT.D.Hair.Key];
                    foreach (var (c, male) in HairPlugin.ExtrasFor(mainT.D.Hair.Sex, Ube.ForNpc(mainColliders.Select(m => byMesh[m]), npc.Female, npc.Race is { } nr && Ube.Load(src).Ube.Contains(nr))))
                    {
                        string shape = male ? ColliderBuilder.MaleShape(c.Declaration.Shape) : c.Declaration.Shape;
                        bool isHead = c.Declaration.Tag == CollisionSetup.HeadTag || c.Declaration.Shape.Contains("HeadCollider", StringComparison.Ordinal);
                        string? body = null;
                        if (!isHead)
                        {
                            body = c.File ?? Path.Combine(outMod, "meshes", c.MeshRel);
                            if (!File.Exists(body)) throw new InvalidDataException($"collider file missing: {body}");
                        }
                        colliderList.Add(new FaceCollider(shape, isHead, body));
                    }
                }
                var ctx = new NpcFacePatcher.Context { Conv = outMod, HdptModel = hdptModel, HdptType = hdptType };
                var pr = NpcFacePatcher.Patch(facePath, sNif, sXml, @"Data\" + relXml, ctx, colliderList);
                if (pr.Skipped != null) { FailAll(pr.Skipped); continue; }
                NpcFaceNif.RestoreTextureSets(facePath, sNif);
                // nifly renumbers the header strings in block order; a face made by the Creation Kit keeps another order: put the source's order back.
                if (NpcFaceNif.RestoreStringOrder(facePath, sNif) is > 0 and var movedStrings) log($"    string table: {movedStrings} string number(s) restored to the source's order");
                if (NpcFaceNif.TrimDismemberParts(sNif) is > 0 and var trimmed) log($"    {trimmed} dismember part list(s) cut to the partition count");
                foreach (var c in colliderList.Where(c => !c.IsHead)) NpcFaceNif.SetBodyPart(sNif, c.Shape, NpcFacePatcher.ColliderBodyPart);
                var problems = NpcFaces.FaceProblems(facePath, sNif, pr, colliderList);
                if (problems.Count > 0) { FailAll("failed the offline check, not written: " + string.Join("; ", problems.Take(5)), "error"); continue; }
                foreach (var line in pr.Log) log("    " + line);
                var entries = new List<BakedManifestEntry>();
                foreach (var t in g)
                {
                    var r = converted[t.D.Entry.Key];
                    entries.Add(new BakedManifestEntry
                    {
                        Origin = npc.Origin, NpcId = npc.Key.Item2.ToString("X6"), Hair = t.D.Hair.Edid,
                        HdptOrigin = t.D.Hair.Key.Item1, HdptId = t.D.Hair.Key.Item2.ToString("X6"),
                        Nif = Path.GetRelativePath(outMod, r.Output!), Xml = r.Xml == null ? "" : Path.GetRelativePath(outMod, r.Xml),
                        FaceNif = relNif, FaceXml = relXml,
                        HlOrigin = hlOf.TryGetValue(t.D.Entry.Key, out var hl) && hdptModel.ContainsKey(hl.Hl.Edid) ? hl.Hl.Key.Item1 : "",
                        HlId = hlOf.TryGetValue(t.D.Entry.Key, out var hl2) && hdptModel.ContainsKey(hl2.Hl.Edid) ? hl2.Hl.Key.Item2.ToString("X6") : "",
                        HlEdid = hlOf.TryGetValue(t.D.Entry.Key, out var hl3) && hdptModel.ContainsKey(hl3.Hl.Edid) ? hl3.Hl.Edid : "",
                        HlNif = hlOf.TryGetValue(t.D.Entry.Key, out var hl4) && hdptModel.ContainsKey(hl4.Hl.Edid) ? Path.Combine("meshes", hl4.HlRel) : "",
                        Colliders = ReferenceEquals(t.D, mainT.D) ? mainColliders : [],
                    });
                    result[t.D.Entry.Key] = ("converted", $"{(bsver == 83 ? "old (LE) format" : "SE format")}; hair {t.D.Hair.Edid}" + (colliderList.Count > 0 && ReferenceEquals(t.D, mainT.D) ? $"; colliders {string.Join(", ", pr.ColliderShapes)}" : "; no colliders"));
                }
                staged.Add((sNif, sXml, relNif, relXml, entries));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                FailAll($"{ex.GetType().Name}: {ex.Message}", "error");
            }
        }

        // ---- 4. commit into the output mod only; what an earlier run left for the pairs that failed this time goes
        foreach (var e in replaced)
        {
            if (okNow.Contains(manifest.Key(e)) && staged.Any(s => s.Entries.Any(x => manifest.Key(x) == manifest.Key(e)))) continue;
            foreach (var rel in new[] { e.FaceNif, e.FaceXml, e.Nif, e.Xml, e.HlNif })
                try { string p = Path.Combine(outMod, rel); if (rel.Length > 0 && File.Exists(p)) File.Delete(p); } catch (IOException) { }
        }
        foreach (var s in staged)
        {
            foreach (var (from, rel) in new[] { (s.StagedNif, s.RelNif), (s.StagedXml, s.RelXml) })
            {
                string dest = Path.Combine(outMod, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(from, dest, overwrite: true);
            }
            newEntries.AddRange(s.Entries);
        }
        manifest.Entries = earlier.Concat(newEntries).OrderBy(e => e.Origin, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.NpcId).ThenBy(e => e.Hair, StringComparer.OrdinalIgnoreCase).ToList();
        SaveManifest(outMod, manifest);
        try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch (IOException) { }

        // ---- 5. the plugin
        emit?.Invoke(new { Event = "phase", Text = "Writing " + BakedPlugin.Name + "..." });
        var plugin = BakedPlugin.Build(src, outMod, manifest, collision.Colliders);
        if (plugin != null)
        {
            log($"\nPlugin: {plugin.Path} (regular, not ESL-flagged), {plugin.Overridden.Count} head part override(s):");
            foreach (var line in plugin.Overridden) log("    " + line);
            foreach (var n in plugin.Notes) log("    note: " + n);
            if (!HairPlugin.LoadOrder(src).Contains(BakedPlugin.Name, StringComparer.OrdinalIgnoreCase))
                log($"    WARNING: {BakedPlugin.Name} is not enabled in the MO2 profile; tick it in the Plugins tab or the colliders will not load.");
        }
        else log($"No {BakedPlugin.Name} written: no baked hair was converted.");

        // ---- 6. report
        foreach (var t in selected) if (!result.ContainsKey(t.Entry.Key)) result[t.Entry.Key] = ("skipped", "not started (cancelled)");
        var rows = selected.Select(t => new { t.Entry.Key, t.Entry.Npc, t.Entry.Hair, Status = result[t.Entry.Key].Status, Detail = result[t.Entry.Key].Detail }).ToList();
        foreach (var r in rows) log($"  {r.Status.ToUpperInvariant(),-9} {r.Npc} / {r.Hair}: {r.Detail}");
        string report = Path.Combine(reportsDir, $"baked-hairs-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        Directory.CreateDirectory(reportsDir);
        File.WriteAllText(report, JsonSerializer.Serialize(new { Tool = "SMP Hair Auto", Version = Cli.ToolVersion, Results = rows }, ReportJson.Options));
        int ok2 = rows.Count(r => r.Status == "converted"), bad = rows.Count(r => r.Status == "error");
        log($"\nBaked hairs: converted {ok2}, skipped {rows.Count(r => r.Status == "skipped")}, errors {bad}. Report: {report}");
        if (bad > 0) log("Note: an error means that hair's converted face was rejected by the offline check and was not written. The NPC keeps its original face, nothing is broken.");
        emit?.Invoke(new { Event = "baked-done", Converted = ok2, Skipped = rows.Count(r => r.Status == "skipped"), Errors = bad, Report = report, Plugin = plugin?.Path });
        return bad > 0 ? 1 : 0;
    }
}

/// <summary>
/// SMPHairAutoBakedOverrides.esp: the collider head parts (the same generated NIFs the main plugin uses) and an override of every baked-in
/// hair's head part record that lists them as extra parts, so the head parts list exactly the collider shapes the patched baked faces carry.
/// Built from the baked-hair list of the output mod, so every run keeps the hairs of the earlier ones.
/// </summary>
internal static class BakedPlugin
{
    public const string Name = "SMPHairAutoBakedOverrides.esp";
    private static readonly HashSet<string> FormIdSubs = ["HNAM", "TNAM", "CNAM", "RNAM"];
    private const uint AllRacesMinusBeast = 0x0A803F;
    private const byte Playable = 0x01, Male = 0x02, Female = 0x04, ExtraPart = 0x08;

    public static HairPlugin.Result? Build(ModSource src, string outMod, BakedManifest manifest, IReadOnlyList<ColliderBuilder.ColliderNif> available)
    {
        string path = Path.Combine(outMod, Name);
        var notes = new List<string>();
        var byMesh = available.GroupBy(c => c.MeshRel, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var want = new Dictionary<(string, uint), List<ColliderBuilder.ColliderNif>>();
        // The model each rebuilt head part gets: the first wearer's converted NIF (every face carries its own rig; the record's model is the hair that was missing).
        var models = new Dictionary<(string, uint), string>();
        static string ModelOf(string nif) => nif.StartsWith("meshes\\", StringComparison.OrdinalIgnoreCase) ? nif[7..] : nif;
        foreach (var e in manifest.Entries.Where(e => e.HdptId.Length > 0).OrderBy(e => e.Origin, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.NpcId))
        {
            var key = (e.HdptOrigin.ToLowerInvariant(), Convert.ToUInt32(e.HdptId, 16));
            if (e.Nif.Length > 0 && !models.ContainsKey(key)) models[key] = ModelOf(e.Nif);
            if (e.HlId.Length > 0)
            {
                var hk = (e.HlOrigin.ToLowerInvariant(), Convert.ToUInt32(e.HlId, 16));
                if (e.HlNif.Length > 0 && !models.ContainsKey(hk)) models[hk] = ModelOf(e.HlNif);
                if (!want.ContainsKey(hk)) want[hk] = [];
            }
            if (want.TryGetValue(key, out var have) && have.Count > 0) continue;
            var list = e.Colliders.Where(byMesh.ContainsKey).Select(m => byMesh[m]).ToList();
            if (list.Count != e.Colliders.Count) notes.Add($"{e.Hair}: a collider NIF of an earlier run is no longer available");
            want[key] = list;
        }
        if (want.Count == 0) { if (File.Exists(path)) File.Delete(path); return null; }

        var order = HairPlugin.LoadOrder(src); var files = HairPlugin.PluginFiles(src);
        var winning = new Dictionary<(string, uint), (EspRecord Rec, EspFile File)>();
        foreach (var name in HairPlugin.Implicit.Concat(order).Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(n => !n.Equals(HairPlugin.PluginName, StringComparison.OrdinalIgnoreCase) && !n.Equals(Name, StringComparison.OrdinalIgnoreCase)))
        {
            if (!files.TryGetValue(name, out var pluginPath)) continue;
            EspFile f;
            try { f = EspFile.Read(pluginPath, "HDPT"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException) { notes.Add($"could not read {name}: {ex.Message}"); continue; }
            foreach (var r in f.Records) winning[(f.Owner(r.FormId).ToLowerInvariant(), r.FormId & 0xFFFFFF)] = (r, f);
        }
        var targets = want.Where(kv => winning.ContainsKey(kv.Key)).OrderBy(kv => kv.Key.Item1).ThenBy(kv => kv.Key.Item2).ToList();
        foreach (var kv in want.Where(kv => !winning.ContainsKey(kv.Key))) notes.Add($"head part {kv.Key.Item1} {kv.Key.Item2:X6} is not in the active plugins any more: no override for it");
        if (targets.Count == 0) { if (File.Exists(path)) File.Delete(path); return null; }

        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Skyrim.esm" };
        foreach (var kv in targets)
        {
            var (rec, file) = winning[kv.Key];
            needed.Add(file.Owner(rec.FormId));
            foreach (var s in rec.Subs.Where(s => FormIdSubs.Contains(s.Type) && s.Data.Length == 4)) needed.Add(file.Owner(s.U32));
        }
        var colliders = targets.SelectMany(kv => kv.Value).DistinctBy(c => c.MeshRel).OrderBy(c => c.Level).ThenBy(c => c.MeshRel).ToList();
        var ube = colliders.Count > 0 ? Ube.PluginLists(src, colliders) : null;
        if (ube != null) needed.UnionWith(ube.Masters);
        var loadIndex = HairPlugin.Implicit.Concat(order).Select((n, i) => (n, i)).GroupBy(x => x.n, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().i, StringComparer.OrdinalIgnoreCase);
        var masters = needed.OrderBy(m => loadIndex.GetValueOrDefault(m, int.MaxValue)).ThenBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        uint Remap(EspFile file, uint id) => ((uint)masters.FindIndex(m => m.Equals(file.Owner(id), StringComparison.OrdinalIgnoreCase)) << 24) | (id & 0xFFFFFF);
        uint self = (uint)masters.Count << 24;
        uint skyrim = (uint)masters.FindIndex(m => m.Equals("Skyrim.esm", StringComparison.OrdinalIgnoreCase)) << 24;

        var ids = IdMap.Load(outMod);
        var records = new List<EspRecord>();
        var colliderIds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        var maleIds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        if (ube != null) records.AddRange(ube.Records(masters, self, ids, "BAKED|"));
        EspRecord Collider(uint id, string name, string mesh, byte flags, uint? races = null) => new()
        {
            Type = "HDPT", FormId = id,
            Subs =
            [
                new("EDID", EspWriter.Z(name)), new("FULL", EspWriter.Z(name)), new("MODL", EspWriter.Z(mesh)), new("DATA", [flags]),
                new("PNAM", BitConverter.GetBytes(0u)), new("RNAM", BitConverter.GetBytes(races ?? skyrim | AllRacesMinusBeast)),
            ],
        };
        foreach (var c in colliders.Where(c => !c.MaleOnly))
        {
            uint id = self | ids.Get($"BAKED|HDPT|female|{c.MeshRel}");
            colliderIds[c.MeshRel] = id;
            records.Add(Collider(id, c.Declaration.Shape, c.MeshRel, Playable | Female | ExtraPart, ube?.RacesOf(c, skyrim | AllRacesMinusBeast)));
        }
        foreach (var c in colliders.Where(c => !c.FemaleOnly))
        {
            uint id = self | ids.Get($"BAKED|HDPT|male|{c.MeshRel}");
            maleIds[c.MeshRel] = id;
            if (c.MaleOnly) colliderIds[c.MeshRel] = id; // its only head part, under its own name
            records.Add(Collider(id, c.MaleOnly ? c.Declaration.Shape : ColliderBuilder.MaleShape(c.Declaration.Shape), c.MeshRel, Playable | Male | ExtraPart));
        }

        var overridden = new List<string>();
        foreach (var kv in targets)
        {
            var (rec, file) = winning[kv.Key];
            var subs = rec.Subs.Select(s => FormIdSubs.Contains(s.Type) && s.Data.Length == 4 ? new Subrecord(s.Type, BitConverter.GetBytes(Remap(file, s.U32))) : s).ToList();
            if (models.TryGetValue(kv.Key, out var model))
            {
                subs.RemoveAll(s => s.Type is "MODT" or "MODC" or "MODS" or "MODF");
                var modl = new Subrecord("MODL", EspWriter.Z(model));
                int m = subs.FindIndex(s => s.Type == "MODL");
                if (m >= 0) subs[m] = modl;
                else
                {
                    int after = subs.FindIndex(s => s.Type == "FULL");
                    if (after < 0) after = subs.FindIndex(s => s.Type == "EDID");
                    subs.Insert(after + 1, modl);
                }
            }
            int at = subs.FindLastIndex(s => s.Type == "HNAM");
            if (at < 0) at = subs.FindIndex(s => s.Type == "PNAM");
            at = at < 0 ? subs.Count : at + 1;
            var existing = subs.Where(s => s.Type == "HNAM").Select(s => s.U32).ToHashSet();
            var data = rec.Subs.FirstOrDefault(s => s.Type == "DATA");
            byte sex = data is { Data.Length: > 0 } ? data.Data[0] : (byte)0;
            var mine = HairPlugin.ExtrasFor(sex, kv.Value).Select(e => e.Male ? maleIds[e.Collider.MeshRel] : colliderIds[e.Collider.MeshRel]).Distinct();
            subs.InsertRange(at, mine.Where(id => !existing.Contains(id)).Select(id => new Subrecord("HNAM", BitConverter.GetBytes(id))));
            records.Add(new EspRecord { Type = "HDPT", FormId = Remap(file, rec.FormId), Flags = rec.Flags, VersionControl = 0, FormVersion = rec.FormVersion, VersionControl2 = 0, Subs = subs });
            overridden.Add($"{rec.EditorId} [{file.Owner(rec.FormId)} {rec.FormId & 0xFFFFFF:X6}] from {file.Name}");
        }
        EspWriter.Write(path, masters, records, light: false, "smp-hair-tool", "SMP physics for hair baked into NPC faces: gives the model-less hair head parts the generated hair NIFs and adds the colliders as extra head parts.");
        ids.Save(outMod);
        return new HairPlugin.Result(path, overridden, notes);
    }
}
