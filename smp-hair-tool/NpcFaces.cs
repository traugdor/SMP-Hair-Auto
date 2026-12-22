using System.Text.Json;

namespace SmpHairTool;

/// <summary>One NPC in the face report.</summary>
internal sealed record NpcFaceEntry(string Npc, string Origin, string LocalId, string Status, string Detail, List<string> Hairs,
                                    string? SourceFace, string? SourceMod, string? Output, List<string> Shapes)
{
    /// <summary>Diagnostics: the plugin whose copy of the NPC record the pass used (the last in load order holding it).</summary>
    public string? Winner { get; init; }
    /// <summary>Diagnostics: every plugin holding a copy of the NPC record, in load order, with that copy's head parts.</summary>
    public List<NpcCopy> Copies { get; init; } = [];
}

/// <summary>One plugin's copy of an NPC record; head parts by editor ID, or "plugin:form ID" when the record was not read.</summary>
internal sealed record NpcCopy(string Plugin, List<string> HeadParts);

internal sealed record PluginStat(string Plugin, string State, int Masters, int Hdpt, int HairHdpt, int Npc, int NpcWon, string Path);

internal sealed class NpcFaceReport
{
    public List<NpcFaceEntry> Entries { get; } = [];
    public List<string> Notes { get; } = [];
    /// <summary>Diagnostics: what the pass read from every plugin of the load order (found, records read, NPC records it wins).</summary>
    public List<PluginStat> Plugins { get; } = [];
    /// <summary>Hair records worn only by NPCs whose faces were patched: the plugin gives them the colliders.</summary>
    public HashSet<(string, uint)> SafeHairs { get; } = [];
    public int Patched => Entries.Count(e => e.Status == "patched");
    public int Skipped => Entries.Count(e => e.Status == "skipped");
    public int Errors => Entries.Count(e => e.Status == "error");
}

/// <summary>
/// Patches the baked FaceGen face of every NPC that wears a converted hair, so the hair has physics on that NPC too (an NPC's face is
/// pre-built: head, hair and every extra part are baked into one NIF; adding physics means patching that file, not only the hair).
///
/// For each NPC (the winning record of every NPC_ in the load order) that wears a converted hair: find its baked face by origin plugin
/// and form ID (loose files by mod priority, then BSA archives), skip what cannot be patched safely, patch a copy with
/// <see cref="NpcFacePatcher"/>, check the copy offline, and write it into the output mod only (never into a source mod). A hair record
/// gets the colliders as extra parts only when EVERY NPC wearing it was patched (a baked face must list exactly the shapes of the head
/// parts the NPC wears; otherwise the game builds that head at runtime: dark face, hair textures lost), see <see cref="HairPlugin"/>.
/// </summary>
internal static class NpcFaces
{
    public const string ManifestName = "smp-hair-tool-npcfaces.json";
    private const string StagingDir = "smp-hair-tool-npc-staging";

    /// <summary>
    /// The meshes of a wig: the worn hair parts plus the extra parts those hair records list (the scalp or hairline layer under the
    /// strands), followed down the chain. Parts that are not in the load order (physics colliders from an earlier run) are skipped.
    /// </summary>
    private static List<string> WigMeshes(List<(string, uint)> parts, Dictionary<(string, uint), Hdpt> hdpt)
    {
        var meshes = new List<string>(); var seen = new HashSet<(string, uint)>();
        var todo = new Queue<(string, uint)>(parts);
        while (todo.Count > 0)
        {
            var k = todo.Dequeue();
            if (!seen.Add(k) || !hdpt.TryGetValue(k, out var h)) continue;
            if (h.Model.Length > 0)
            {
                string m = HeadPartIndex.Norm(h.Model);
                if (!meshes.Contains(m, StringComparer.OrdinalIgnoreCase)) meshes.Add(m);
            }
            foreach (var e in h.Extras) todo.Enqueue(e);
        }
        return meshes;
    }

    private sealed record Hdpt((string, uint) Key, string Edid, string Model, uint Type, byte Sex, string From, List<(string, uint)> Extras);
    private sealed record Npc((string, uint) Key, string Origin, string Edid, string Name, List<(string, uint)> Parts, bool TraitsFromTemplate, string? Template,
                             (string, uint)? Race, (string, uint)? TemplateKey, bool Female);
    private sealed record Stage(Npc Npc, string StagedNif, string StagedXml, string RelNif, string RelXml, List<(string, uint)> WornHairs, NpcFaceEntry Entry);

    public sealed record ManifestFace(string Origin, string Id, string Nif, string Xml, List<string> Hairs);
    public sealed class Manifest { public List<ManifestFace> Faces { get; set; } = []; }

    private static string HairKey((string, uint) k) => $"{k.Item1}|{k.Item2:X6}";
    private static (string, uint) ParseKey(string s) { var p = s.Split('|'); return (p[0], Convert.ToUInt32(p[1], 16)); }

    // ------------------------------------------------------------------ what earlier runs left in the output mod

    public static Manifest LoadManifest(string outMod)
    {
        string p = Path.Combine(outMod, ManifestName);
        if (!File.Exists(p)) return new();
        try { return JsonSerializer.Deserialize<Manifest>(File.ReadAllText(p)) ?? new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>
    /// Hair records the plugin may give colliders: every one whose patched NPC faces are still in the output mod. Used for every plugin
    /// write, so a plugin written after a cancelled or crashed run still matches the face files that are there.
    /// </summary>
    public static HashSet<(string, uint)> LoadSafeHairs(string outMod)
    {
        var m = LoadManifest(outMod);
        var safe = new HashSet<(string, uint)>();
        var broken = new HashSet<(string, uint)>();
        foreach (var f in m.Faces)
        {
            bool there = File.Exists(Path.Combine(outMod, f.Nif)) && File.Exists(Path.Combine(outMod, f.Xml));
            foreach (var h in f.Hairs.Select(ParseKey)) { if (there) safe.Add(h); else broken.Add(h); }
        }
        safe.ExceptWith(broken);
        return safe;
    }

    // ------------------------------------------------------------------ the pass

    /// <param name="converted">Converted hair mesh (lower-case, relative to meshes\) -> the collider head parts it gets.</param>
    /// <param name="wigsOnly">Only rebuild the wig list: no face is patched or written; the faces an earlier run patched (the manifest) count as patched.</param>
    public static NpcFaceReport Run(ModSource src, string outMod, IReadOnlyDictionary<string, List<ColliderBuilder.ColliderNif>> converted,
                                    Action<object>? emit = null, Action<string>? log = null, bool wigs = false, bool wigsOnly = false)
    {
        log ??= Console.WriteLine;
        var report = new NpcFaceReport();
        if (src.PluginsTxt == null)
        {
            report.Notes.Add(ModSource.NoLoadOrder);
            log("NPC faces: " + ModSource.NoLoadOrder);
            return report;
        }
        var wanted = converted.ToDictionary(kv => HeadPartIndex.Norm(kv.Key), kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        string stage = Path.Combine(outMod, StagingDir);
        if (Directory.Exists(stage)) Directory.Delete(stage, true);

        emit?.Invoke(new { Event = "phase", Text = "NPC faces: reading the plugins..." });
        // ---- 1. the winning HDPT and NPC_ records
        var order = HairPlugin.LoadOrder(src); var files = HairPlugin.PluginFiles(src);
        var hdpt = new Dictionary<(string, uint), Hdpt>();
        var npcs = new Dictionary<(string, uint), Npc>();
        var npcWinner = new Dictionary<(string, uint), string>();     // diagnostics: NPC record -> the plugin whose copy the pass kept
        var npcCopies = new Dictionary<(string, uint), List<(string Plugin, List<(string, uint)> Parts)>>();     // diagnostics: every copy, in load order
        var allWorn = new HashSet<(string, uint)>();     // head parts ANY NPC_ record lists or takes from its race
        var raceHair = new RaceHair();
        int pluginNo = 0;
        var pluginNames = HairPlugin.Implicit.Concat(order).Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !n.Equals(HairPlugin.PluginName, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var name in pluginNames)
        {
            Status.Phase($"NPC faces: reading the plugins: {++pluginNo} / {pluginNames.Count}  {name}");
            if (!files.TryGetValue(name, out var path)) { report.Plugins.Add(new PluginStat(name, "not found in the game Data folder or any enabled mod", 0, 0, 0, 0, 0, "")); continue; }
            EspFile f;
            try { f = EspFile.Read(path, "HDPT", "NPC_", "RACE"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException) { report.Notes.Add($"could not read {name}: {ex.Message}"); report.Plugins.Add(new PluginStat(name, "read failed: " + ex.Message, 0, 0, 0, 0, 0, path)); continue; }
            report.Plugins.Add(new PluginStat(name, "read", f.Masters.Count, f.Records.Count(x => x.Type == "HDPT"), f.Records.Count(x => x.Type == "HDPT" && x.Subs.Any(q => q.Type == "PNAM" && q.Data.Length == 1 && q.Data[0] == 3)), f.Records.Count(x => x.Type == "NPC_"), 0, path));
            foreach (var r0 in f.Records.Where(x => x.Type == "NPC_")) npcWinner[(f.Owner(r0.FormId).ToLowerInvariant(), r0.FormId & 0xFFFFFF)] = name;
            foreach (var r in f.Records)
            {
                raceHair.Read(f, r);
                if (r.Type == "RACE") continue;
                var key = (f.Owner(r.FormId).ToLowerInvariant(), r.FormId & 0xFFFFFF);
                if (r.Type == "HDPT")
                {
                    if (r.EditorId == null || r.Model == null) { hdpt.Remove(key); continue; }
                    var pn = r.Subs.FirstOrDefault(s => s.Type == "PNAM" && s.Data.Length == 4);
                    var dt = r.Subs.FirstOrDefault(s => s.Type == "DATA");
                    var extras = r.Subs.Where(s => s.Type == "HNAM" && s.Data.Length == 4).Select(s => (f.Owner(s.U32).ToLowerInvariant(), s.U32 & 0xFFFFFF)).ToList();
                    hdpt[key] = new Hdpt(key, r.EditorId, r.Model, pn?.U32 ?? 0, dt is { Data.Length: > 0 } ? dt.Data[0] : (byte)0, name, extras);
                }
                else
                {
                    var parts = r.Subs.Where(s => s.Type == "PNAM" && s.Data.Length == 4).Select(s => (f.Owner(s.U32).ToLowerInvariant(), s.U32 & 0xFFFFFF)).ToList();
                    allWorn.UnionWith(parts);
                    if (!npcCopies.TryGetValue(key, out var copies)) npcCopies[key] = copies = [];
                    copies.Add((name, parts));
                    var acbs = r.Subs.FirstOrDefault(s => s.Type == "ACBS"); var tplt = r.Subs.FirstOrDefault(s => s.Type == "TPLT");
                    bool traits = tplt is { Data.Length: >= 4 } && acbs is { Data.Length: >= 20 } && (BitConverter.ToUInt16(acbs.Data, 18) & 1) != 0 && tplt.U32 != 0;
                    // A localized plugin keeps a 4-byte string ID here instead of the name.
                    var fn = r.Subs.FirstOrDefault(s => s.Type == "FULL");
                    string full = fn is { Data.Length: > 4 } && fn.Data.All(c => c is 0 or >= 32 and < 127) ? fn.Text : "";
                    var rnam = r.Subs.FirstOrDefault(s => s.Type == "RNAM" && s.Data.Length == 4);
                    npcs[key] = new Npc(key, f.Owner(r.FormId), r.EditorId ?? "", full, parts, traits, traits ? f.Owner(tplt!.U32) + ":" + (tplt.U32 & 0xFFFFFF).ToString("X6") : null,
                        rnam == null ? null : (f.Owner(rnam.U32), rnam.U32 & 0xFFFFFF),
                        traits ? (f.Owner(tplt!.U32).ToLowerInvariant(), tplt.U32 & 0xFFFFFF) : null,
                        acbs is { Data.Length: >= 4 } && (acbs.Data[0] & 1) != 0);
                }
            }
        }
        foreach (var g in npcWinner.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase))
        {
            int i = report.Plugins.FindIndex(p => p.Plugin.Equals(g.Key, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) report.Plugins[i] = report.Plugins[i] with { NpcWon = g.Count() };
        }
        Status.Phase("NPC faces: working out the NPCs that wear their race's default hair...");
        // NPCs that list no hair wear their race's default one.
        var faceFinder = new FaceFinder(src, outMod);
        foreach (var n in npcs.Values.ToList())
        {
            var hair = raceHair.Unlisted(n.TraitsFromTemplate, n.Race, n.Female, n.Parts, n.Origin, n.Key.Item2, faceFinder);
            if (hair.Count == 0) continue;
            npcs[n.Key] = n with { Parts = [.. n.Parts, .. hair] };
            allWorn.UnionWith(hair);
        }
        // Extra parts of a worn head part (a hairline): the plugin never adds colliders to them, so their faces carry physics only.
        var wornExtras = allWorn.Where(hdpt.ContainsKey).SelectMany(k => hdpt[k].Extras).ToHashSet();
        var hdptModel = hdpt.Values.GroupBy(h => h.Edid, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().Model, StringComparer.OrdinalIgnoreCase);
        var hdptType = hdpt.Values.GroupBy(h => h.Edid, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().Type, StringComparer.OrdinalIgnoreCase);
        var ctx = new NpcFacePatcher.Context
        {
            Conv = outMod, HdptModel = hdptModel, HdptType = hdptType,
            FindMesh = rel => faceFinder.FindMesh(rel, stage),
            FindFile = rel => faceFinder.FindFile(rel, stage),
        };

        List<ColliderBuilder.ColliderNif> Wanted((string, uint) k) => hdpt.TryGetValue(k, out var hh) && wanted.TryGetValue(HeadPartIndex.Norm(hh.Model), out var l) ? l : [];
        Status.Phase("NPC faces: finding the NPCs that wear a converted hair...");
        // ---- 2. NPCs wearing a converted hair
        string Label(Npc n) => (n.Edid.Length > 0 ? n.Edid : n.Key.Item2.ToString("X6")) + (n.Name.Length > 0 && n.Name != n.Edid ? $" ({n.Name})" : "");
        var candidates = new List<(Npc Npc, List<(string, uint)> Worn)>();
        foreach (var n in npcs.Values.OrderBy(n => n.Origin, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Key.Item2))
        {
            var worn = n.Parts.Where(k => hdpt.TryGetValue(k, out var h) && wanted.ContainsKey(HeadPartIndex.Norm(h.Model))).Distinct().ToList();
            if (worn.Count > 0) candidates.Add((n, worn));
        }
        log($"\nNPC faces: {candidates.Count} NPC(s) wear a converted hair.");

        // Wig-only candidates: NPCs wearing a hair that is ALREADY SMP (nothing to convert, so the face patch never looks at them) while
        // their baked face carries none. They are checked when the wigs are built.
        var smpOnly = new List<(Npc Npc, List<(string, uint)> Worn)>();
        if (wigs || !wigsOnly) Status.Phase("NPC faces: checking the already-SMP hairs and their baked faces...");
        if (wigs || !wigsOnly)    // already-SMP hairs (e.g. Vanilla Hair Remake) get their baked faces patched whenever NPC faces is on, not only with wigs
        {
            var smpMesh = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            bool IsSmpHair(Hdpt h)
            {
                string m = HeadPartIndex.Norm(h.Model);
                if (smpMesh.TryGetValue(m, out var v)) return v;
                v = false;
                var found = faceFinder.FindMesh(m, stage);
                if (found != null)
                    try { using var nif = Nif.Load(found); v = Nif.SmpXmlPath(nif) != null; }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException) { }
                return smpMesh[m] = v;
            }
            var candKeys = candidates.Select(c => c.Npc.Key).ToHashSet();
            foreach (var n in npcs.Values.OrderBy(n => n.Origin, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Key.Item2))
            {
                if (candKeys.Contains(n.Key)) continue;
                var w = n.Parts.Where(k => hdpt.TryGetValue(k, out var h) && h.Type == 3 && h.Model.Length > 0 && IsSmpHair(h)).Distinct().ToList();
                if (w.Count > 0) smpOnly.Add((n, w));
            }
        }
        var smpOnlyKeys = smpOnly.Select(c => c.Npc.Key).ToHashSet();
        var smpFaces = new HashSet<(string, uint)>();     // NPCs whose face already carries SMP physics: they get no wig
        // NPCs with an already-SMP hair and their own baked face without SMP (Maven-type) get that face patched like the converted-hair
        // NPCs, with the hair's own SMP mesh and XML as the rig. The face keeps its fitted hair shape; no wig is needed for them.
        var patchList = new List<(Npc Npc, List<(string, uint)> Worn)>(candidates);
        if (!wigsOnly)
            foreach (var (n, w) in smpOnly)
            {
                if (n.TraitsFromTemplate) continue;
                var face = faceFinder.Find(n.Origin, $"00{n.Key.Item2:X6}.nif", stage);
                if (face == null) continue;
                if (NpcFacePatcher.HasSmp(face.Value.Path)) { smpFaces.Add(n.Key); continue; }
                patchList.Add((n, w));
            }
        if (smpOnly.Count > 0) log($"NPC faces: {patchList.Count - candidates.Count} more NPC(s) wear an already-SMP hair and have a baked face without SMP.");
        if (!wigsOnly) emit?.Invoke(new { Event = "npc-start", Total = patchList.Count });
        var staged = new List<Stage>();
        var wearers = new Dictionary<(string, uint), List<Npc>>();     // hair record -> the NPCs whose own head parts list it
        int index = 0;
        var earlier = new HashSet<(string, uint)>();     // wigs only: NPCs whose faces an earlier run patched
        if (wigsOnly)
        {
            foreach (var f in LoadManifest(outMod).Faces)
                if (uint.TryParse(f.Id, System.Globalization.NumberStyles.HexNumber, null, out var id)) earlier.Add((f.Origin.ToLowerInvariant(), id));
            foreach (var (npc, _) in candidates)
                if (!earlier.Contains(npc.Key) && !npc.TraitsFromTemplate && faceFinder.Find(npc.Origin, $"00{npc.Key.Item2:X6}.nif", stage) is { } fc && NpcFacePatcher.HasSmp(fc.Path))
                    smpFaces.Add(npc.Key);
        }
        foreach (var (npc, worn) in wigsOnly ? [] : patchList)
        {
            index++;
            emit?.Invoke(new { Event = "npc", Index = index, Total = patchList.Count, Npc = Label(npc) });
            using var working = Status.Working("NPC " + Label(npc));     // the heartbeat tells the window how long this NPC has been taking
            var hairNames = worn.Select(k => hdpt[k].Edid).ToList();
            NpcFaceEntry Fail(string status, string detail, string? srcFace = null, string? srcMod = null) =>
                new(Label(npc), npc.Origin, npc.Key.Item2.ToString("X6"), status, detail, hairNames, srcFace, srcMod, null, []);
            if (npc.TraitsFromTemplate)
            {
                report.Entries.Add(Fail("skipped", $"its face comes from the template NPC {npc.Template} (the template's own face is patched when it wears a converted hair)"));
                continue;
            }
            if (!smpOnlyKeys.Contains(npc.Key)) foreach (var k in worn) { if (!wearers.TryGetValue(k, out var l)) wearers[k] = l = []; l.Add(npc); }
            try
            {
                // Which collider head parts the hair records list for this NPC.
                var asExtra = worn.Where(k => Wanted(k).Count > 0 && wornExtras.Contains(k)).ToList();
                if (asExtra.Count > 0)
                { report.Entries.Add(Fail("skipped", $"{string.Join(", ", asExtra.Select(k => hdpt[k].Edid))} is also an extra part of another head part NPCs wear, which cannot get colliders; the hair's physics needs them")); continue; }
                var withCollider = worn.Where(k => Wanted(k).Count > 0).ToList();
                if (withCollider.Count > 1)
                { report.Entries.Add(Fail("skipped", $"wears {withCollider.Count} converted head parts that all get colliders ({string.Join(", ", withCollider.Select(k => hdpt[k].Edid))}); not supported")); continue; }
                var colliders = new List<FaceCollider>();
                if (withCollider.Count == 1)
                {
                    var h = hdpt[withCollider[0]];
                    foreach (var (c, male) in HairPlugin.ExtrasFor(h.Sex, Ube.ForNpc(Wanted(withCollider[0]), npc.Female, npc.Race is { } nr && Ube.Load(src).Ube.Contains((nr.Item1.ToLowerInvariant(), nr.Item2)))))
                    {
                        string shape = male ? ColliderBuilder.MaleShape(c.Declaration.Shape) : c.Declaration.Shape;
                        bool isHead = c.Declaration.Tag == CollisionSetup.HeadTag || c.Declaration.Shape.Contains("HeadCollider", StringComparison.Ordinal);
                        string? body = null;
                        if (!isHead)
                        {
                            body = c.File ?? Path.Combine(outMod, "meshes", c.MeshRel);
                            if (!File.Exists(body)) throw new InvalidDataException($"collider file missing: {body}");
                        }
                        colliders.Add(new FaceCollider(shape, isHead, body));
                    }
                }
                string fileName = $"00{npc.Key.Item2:X6}.nif";
                string relNif = Path.Combine("meshes", "actors", "character", "facegendata", "facegeom", npc.Origin, fileName);
                string relXml = Path.Combine("meshes", "SMP Hair Auto", "FaceGen", npc.Origin, $"00{npc.Key.Item2:X6}.xml");
                var found = faceFinder.Find(npc.Origin, fileName, stage);
                if (found == null) { report.Entries.Add(Fail("skipped", "no baked face file (not in any enabled mod or game archive): the head is built at runtime")); continue; }
                var (srcPath, srcMod) = found.Value;
                if (NpcFacePatcher.HasSmp(srcPath)) { smpFaces.Add(npc.Key); report.Entries.Add(Fail("skipped", "its face already carries SMP physics", srcPath, srcMod)); continue; }
                uint bsver = NpcFacePatcher.BsVersion(srcPath);
                if (bsver is not (83 or 100)) { report.Entries.Add(Fail("skipped", $"unknown NIF format (bsver {bsver})", srcPath, srcMod)); continue; }

                string sNif = Path.Combine(stage, "out", relNif), sXml = Path.Combine(stage, "out", relXml);
                string xmlRef = @"Data\" + relXml;
                var pr = NpcFacePatcher.Patch(srcPath, sNif, sXml, xmlRef, ctx, colliders);
                if (pr.Skipped != null) { report.Entries.Add(Fail("skipped", pr.Skipped, srcPath, srcMod)); continue; }

                // Byte-level steps and the offline checks (the same ones that cleared the hand-built Mjoll, Ogur and Sapphire faces).
                NpcFaceNif.RestoreTextureSets(srcPath, sNif);
                foreach (var c in colliders.Where(c => !c.IsHead)) NpcFaceNif.SetBodyPart(sNif, c.Shape, NpcFacePatcher.ColliderBodyPart);
                var problems = FaceProblems(srcPath, sNif, pr, colliders);
                if (problems.Count > 0)
                {
                    report.Entries.Add(Fail("error", "failed the offline check, not written: " + string.Join("; ", problems.Take(5)), srcPath, srcMod));
                    continue;
                }
                foreach (var line in pr.Log) log("    " + line);
                string fmt = bsver == 83 ? "old (LE) format" : "SE format";
                var entry = new NpcFaceEntry(Label(npc), npc.Origin, npc.Key.Item2.ToString("X6"), "patched",
                    $"{fmt}; hair {string.Join(", ", pr.HairShapes)}" + (pr.ColliderShapes.Count > 0 ? $"; colliders {string.Join(", ", pr.ColliderShapes)}" : "; no colliders"),
                    hairNames, srcPath, srcMod, relNif, pr.HairShapes.Concat(pr.ColliderShapes).ToList());
                staged.Add(new Stage(npc, sNif, sXml, relNif, relXml, worn, entry));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                report.Entries.Add(Fail("error", $"{ex.GetType().Name}: {ex.Message}"));
            }
        }

        Status.Phase("NPC faces: checking which hair records can get colliders...");
        // ---- 3. a hair record may only get colliders when every NPC wearing it was patched; drop the rest until that holds
        var droppedWhy = new Dictionary<Npc, string>();
        bool changed = true;
        while (changed)
        {
            changed = false;
            var ok = staged.Where(s => !droppedWhy.ContainsKey(s.Npc)).Select(s => s.Npc).ToHashSet();
            foreach (var (hair, list) in wearers)
            {
                var bad = list.Where(n => !ok.Contains(n)).ToList();
                if (bad.Count == 0) continue;
                foreach (var s in staged.Where(s => s.WornHairs.Contains(hair) && !droppedWhy.ContainsKey(s.Npc)))
                {
                    droppedWhy[s.Npc] = $"the hair {hdpt[hair].Edid} is also worn by {string.Join(", ", bad.Take(3).Select(Label))}{(bad.Count > 3 ? ", ..." : "")} whose face could not be patched; a shared hair record cannot get colliders for only some of its wearers";
                    changed = true;
                }
            }
        }
        var committed = staged.Where(s => !droppedWhy.ContainsKey(s.Npc)).ToList();
        foreach (var s in staged.Where(s => droppedWhy.ContainsKey(s.Npc)))
            report.Entries.Add(s.Entry with { Status = "skipped", Detail = droppedWhy[s.Npc], Output = null });
        foreach (var s in committed) report.Entries.Add(s.Entry);
        string PartName((string, uint) k) => hdpt.TryGetValue(k, out var h) ? h.Edid : $"{k.Item1}:{k.Item2:X6}";
        for (int i = 0; i < report.Entries.Count; i++)
        {
            var e = report.Entries[i];
            var key = (e.Origin.ToLowerInvariant(), Convert.ToUInt32(e.LocalId, 16));
            report.Entries[i] = e with
            {
                Winner = npcWinner.GetValueOrDefault(key),
                Copies = npcCopies.TryGetValue(key, out var c) ? c.Select(x => new NpcCopy(x.Plugin, x.Parts.Select(PartName).ToList())).ToList() : [],
            };
        }

        // ---- 3b. wigs: every NPC whose face was NOT patched (templated, shared hair record, no baked face, ...) gets its own record's
        // converted hair as a wig, except the ones whose face already has SMP.
        if (wigs) Status.Phase("NPC faces: building the wig list...");
        if (wigs)
        {
            var patched = wigsOnly ? earlier : committed.Select(s => s.Npc.Key).ToHashSet();
            var made = new Dictionary<string, Wig>(StringComparer.Ordinal);
            var racesOf = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var (npc, worn) in candidates.Concat(smpOnly))
            {
                if (patched.Contains(npc.Key) || smpFaces.Contains(npc.Key)) continue;
                // An NPC with an already-SMP hair only needs a wig when its baked face has no SMP (a templated NPC takes its face from
                // the template, so it gets one too). No baked face: the head is built at runtime from the hair, which already has SMP.
                if (smpOnlyKeys.Contains(npc.Key) && !npc.TraitsFromTemplate)
                {
                    var face = faceFinder.Find(npc.Origin, $"00{npc.Key.Item2:X6}.nif", stage);
                    if (face == null || NpcFacePatcher.HasSmp(face.Value.Path)) continue;
                }
                // The NPC's own race, and the races of the templates it inherits its traits from (that is the race it has in game).
                var races = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var chain = npc; var seen = new HashSet<(string, uint)>();
                while (chain != null && seen.Add(chain.Key))
                {
                    if (chain.Race is { } rc) races.Add(Wigs.Key(rc.Item1, rc.Item2));
                    chain = chain.TemplateKey is { } tk && npcs.TryGetValue(tk, out var tn) ? tn : null;
                }
                // One wig per combination of worn converted head parts (a hair and its converted hairline).
                var parts = worn.Where(k => hdpt[k].Model.Length > 0).OrderBy(k => k.Item1).ThenBy(k => k.Item2).ToList();
                string id = string.Join("+", parts.Select(HairKey));
                if (!made.TryGetValue(id, out var wig))
                {
                    string edid = string.Join("_", parts.Select(k => hdpt[k].Edid));
                    wig = new Wig
                    {
                        Name = "SMPWig_" + Wigs.Safe(edid),
                        Display = string.Join(" + ", parts.Select(k => hdpt[k].Edid)) + " (wig)",
                        Meshes = WigMeshes(parts, hdpt),
                    };
                    made[id] = wig; racesOf[id] = [];
                }
                wig.Npcs.Add(Wigs.Key(npc.Origin, npc.Key.Item2));
                racesOf[id].UnionWith(races);
            }
            foreach (var (id, wig) in made) wig.Races = racesOf[id].OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();
            var list = made.Values.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToList();
            // Two combinations can share a name after sanitizing; keep names unique.
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in list) { string n = w.Name; for (int i = 2; !used.Add(w.Name); i++) w.Name = n + i; }
            Wigs.Save(outMod, list);
            report.Notes.Add($"{list.Sum(w => w.Npcs.Count)} NPC(s) whose faces could not be patched get {list.Count} wig(s) through SPID ({Wigs.SpidName}).");
        }

        if (wigsOnly)
        {
            if (Directory.Exists(stage)) try { Directory.Delete(stage, true); } catch (IOException) { }
            foreach (var n in report.Notes) log("  note: " + n);
            return report;
        }

        Status.Phase("NPC faces: writing the patched faces into the output mod...");
        // ---- 4. commit: only into the output mod; faces an earlier run wrote and this one did not are removed (they are ours)
        var old = LoadManifest(outMod);
        var keep = committed.Select(s => s.RelNif).Concat(committed.Select(s => s.RelXml)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in old.Faces.SelectMany(f => new[] { f.Nif, f.Xml }).Where(p => !keep.Contains(p)))
            try { string p = Path.Combine(outMod, f); if (File.Exists(p)) File.Delete(p); } catch (IOException) { }
        var manifest = new Manifest();
        foreach (var s in committed)
        {
            foreach (var rel in new[] { s.RelNif, s.RelXml })
            {
                string dest = Path.Combine(outMod, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(rel == s.RelNif ? s.StagedNif : s.StagedXml, dest, overwrite: true);
            }
            manifest.Faces.Add(new ManifestFace(s.Npc.Origin, s.Npc.Key.Item2.ToString("X6"), s.RelNif, s.RelXml, s.WornHairs.Select(HairKey).ToList()));
        }
        var tmp = Path.Combine(outMod, ManifestName + ".partial");
        File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, Path.Combine(outMod, ManifestName), overwrite: true);
        if (Directory.Exists(stage)) try { Directory.Delete(stage, true); } catch (IOException) { }
        report.SafeHairs.UnionWith(LoadSafeHairs(outMod));

        // ---- 5. notes
        var mods = report.Entries.Where(e => e.Status == "patched" && e.SourceMod != null).Select(e => e.SourceMod!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
        // A loose face in overwrite beats every mod, the output mod included.
        var shadowed = report.Entries.Where(e => e.Status == "patched" && e.SourceFace != null && src.Overwrite != null
            && e.SourceFace.StartsWith(src.Overwrite + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).Select(e => e.Npc).ToList();
        if (shadowed.Count > 0)
            report.Notes.Add($"{shadowed.Count} patched face(s) will NOT load while the originals stay in MO2's overwrite folder (it wins over every mod): move those face files into a mod. NPCs: {string.Join(", ", shadowed)}.");
        mods.Remove(ModSource.OverwriteName);
        if (src.DataWins && report.Patched > 0)
            report.Notes.Add($"In Vortex, let \"{Path.GetFileName(outMod)}\" win its file conflicts and deploy, or the patched faces will not load.");
        else if (mods.Count > 0)
            report.Notes.Add($"The patched faces replace the originals only when the output mod \"{Path.GetFileName(outMod)}\" is BELOW (higher priority than) the mods they come from: {string.Join(", ", mods)}.");

        foreach (var e in report.Entries)
            log($"  {e.Status.ToUpperInvariant(),-7} {e.Npc} [{e.Origin} {e.LocalId}]: {e.Detail}");
        foreach (var n in report.Notes) log("  note: " + n);
        log($"NPC faces: patched {report.Patched}, skipped {report.Skipped}, errors {report.Errors}.");
        emit?.Invoke(new { Event = "npc-done", Patched = report.Patched, Skipped = report.Skipped, Errors = report.Errors });
        return report;
    }

    /// <summary>The checks of a staged face: the offline structural check, only the hair rig's bone nodes added, exactly the expected shapes.</summary>
    internal static List<string> FaceProblems(string srcPath, string patched, FacePatchResult pr, IReadOnlyList<FaceCollider> colliders)
    {
        var problems = new List<string>();
        var chk = NpcFaceNif.Check(srcPath, patched);
        // flaws the source face already has are not the patch's doing
        List<string> existing; try { existing = NpcFaceNif.Check(srcPath, srcPath).Problems; } catch { existing = []; }
        problems.AddRange(chk.Problems.Where(p => !existing.Contains(p)));
        var before = NifBlocks.Read(srcPath); var after = NifBlocks.Read(patched);
        var oldNodes = Enumerable.Range(0, before.Blocks.Count).Where(i => before.TypeOf(i) is "NiNode" or "BSFadeNode" or "BSFaceGenNiNodeSkinned").Select(before.NameOf).ToHashSet();
        var newNodes = Enumerable.Range(0, after.Blocks.Count).Where(i => after.TypeOf(i) is "NiNode" or "BSFadeNode" or "BSFaceGenNiNodeSkinned").Select(after.NameOf).Where(n => !oldNodes.Contains(n)).ToList();
        var stray = newNodes.Where(n => !pr.AddedNodes.Contains(n)).ToList();
        if (stray.Count > 0) problems.Add("bone nodes that are not part of the hair rig: " + string.Join(", ", stray.Take(5)));
        var shapes = Enumerable.Range(0, after.Blocks.Count).Where(i => after.TypeOf(i) is "NiTriShape" or "BSTriShape" or "BSDynamicTriShape").Select(after.NameOf).ToList();
        foreach (var c in colliders)
            if (shapes.Count(s => s == c.Shape) != 1) problems.Add($"collider shape {c.Shape} found {shapes.Count(s => s == c.Shape)} time(s)");
        var smpShapes = shapes.Where(s => s.StartsWith("SMPA_", StringComparison.Ordinal)).Except(colliders.Select(c => c.Shape)).ToList();
        if (smpShapes.Count > 0) problems.Add("unexpected shapes: " + string.Join(", ", smpShapes));
        foreach (var h in pr.HairShapes) if (!shapes.Contains(h)) problems.Add($"hair shape {h} missing");
        return problems;
    }

    /// <summary>
    /// Finds the file the game would load, for an NPC's baked face and the meshes and XMLs its patch needs: loose files (overwrite, then the
    /// enabled mods by priority, then the Data folder) beat archives, and among archives the one the game loads last wins. The output mod
    /// is never a source (the mod folders the scan skips include it).
    /// </summary>
    internal sealed class FaceFinder
    {
        private readonly ModSource _src;
        private Dictionary<string, (BsaArchive Bsa, BsaArchive.Entry Entry, string Where)>? _bsa;
        private readonly string _out;
        public FaceFinder(ModSource src, string outMod) { _src = src; _out = Path.GetFullPath(outMod); }

        public (string Path, string Mod)? Find(string origin, string fileName, string stage)
        {
            string rel = Path.Combine("meshes", "actors", "character", "facegendata", "facegeom", origin, fileName);
            if (Loose(rel) is { } loose) return loose;
            _bsa ??= IndexArchives();
            if (!_bsa.TryGetValue(rel, out var hit)) return null;
            return (Extract(hit, Path.Combine(stage, "src", origin, fileName)), hit.Where);
        }

        /// <summary>Whether an NPC has a baked face at all, without extracting it from an archive.</summary>
        public bool Has(string origin, string fileName)
        {
            string rel = Path.Combine("meshes", "actors", "character", "facegendata", "facegeom", origin, fileName);
            if (Loose(rel) != null) return true;
            _bsa ??= IndexArchives();
            return _bsa.ContainsKey(rel);
        }

        /// <summary>A mesh by its path relative to meshes\. Archive files are extracted into the staging folder.</summary>
        public string? FindMesh(string relFromMeshes, string stage) => FindFile(Path.Combine("meshes", relFromMeshes), stage);

        /// <summary>A file by its path relative to the game's Data folder (a mesh, an SMP XML).</summary>
        public string? FindFile(string relFromData, string stage)
        {
            if (Loose(relFromData) is { } loose) return loose.Path;
            _bsa ??= IndexArchives();
            return _bsa.TryGetValue(relFromData, out var hit) ? Extract(hit, Path.Combine(stage, "src", relFromData)) : null;
        }

        private static string Extract((BsaArchive Bsa, BsaArchive.Entry Entry, string Where) hit, string dest)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, hit.Bsa.Read(hit.Entry));
            return dest;
        }

        private IEnumerable<(string Dir, string Name)> Folders() =>
            _src.Content().Where(c => !Path.GetFullPath(c.Dir).Equals(_out, StringComparison.OrdinalIgnoreCase));

        private (string Path, string Mod)? Loose(string rel)
        {
            if (_src.DataWins && InData(rel) is { } deployed) return deployed;
            foreach (var (dir, name) in Folders().Reverse())
            {
                string p = Path.Combine(dir, rel);
                if (File.Exists(p)) return (p, name);
            }
            return _src.DataWins ? null : InData(rel);
        }

        private (string Path, string Mod)? InData(string rel)
        {
            if (_src.GameData == null) return null;
            string data = Path.Combine(_src.GameData, rel);
            // The Data folder also shows the deployed output mod: a file identical to ours is our own, not a source.
            if (!File.Exists(data) || SameFile(data, Path.Combine(_out, rel))) return null;
            // In Vortex, Data can still hold an earlier deployment of our output, which no longer matches the output folder.
            return _src.DataWins && IsOurs(data) ? null : (data, "game Data folder");
        }

        private static bool IsOurs(string path)
        {
            if (!path.EndsWith(".nif", StringComparison.OrdinalIgnoreCase)) return false;
            var info = NifInspector.Inspect(path);
            return info.OurRig || info.SmpXml?.Contains(@"SMP Hair Auto\", StringComparison.OrdinalIgnoreCase) == true;
        }

        private static bool SameFile(string a, string b) =>
            File.Exists(b) && new FileInfo(a).Length == new FileInfo(b).Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));

        private Dictionary<string, (BsaArchive, BsaArchive.Entry, string)> IndexArchives()
        {
            var map = new Dictionary<string, (BsaArchive, BsaArchive.Entry, string)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (file, where) in LoadedArchives().AsEnumerable().Reverse())
            {
                BsaArchive bsa;
                try { bsa = new BsaArchive(file); } catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException) { continue; }
                foreach (var e in bsa.Entries)
                    if (e.Path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                        || e.Path.StartsWith(@"meshes\", StringComparison.OrdinalIgnoreCase) && e.Path.EndsWith(".nif", StringComparison.OrdinalIgnoreCase))
                        map.TryAdd(e.Path, (bsa, e, where));
            }
            return map;
        }

        /// <summary>
        /// The archives the game loads, first loaded first: the ones its INI files list (and the base game's "Skyrim - " ones), then
        /// each active plugin's "Name.bsa" and "Name - Textures.bsa" in plugin load order. Any other archive is not loaded.
        /// </summary>
        private List<(string File, string Where)> LoadedArchives()
        {
            // By file name, as the game sees them: a higher-priority folder's archive replaces a lower one of the same name.
            var present = new Dictionary<string, (string File, string Where)>(StringComparer.OrdinalIgnoreCase);
            void AddData()
            {
                if (_src.GameData != null && Directory.Exists(_src.GameData))
                    foreach (var b in Directory.EnumerateFiles(_src.GameData, "*.bsa")) present[Path.GetFileName(b)] = (b, "game archive " + Path.GetFileName(b));
            }
            if (!_src.DataWins) AddData();
            foreach (var (dir, name) in Folders())
                foreach (var b in Directory.EnumerateFiles(dir, "*.bsa")) present[Path.GetFileName(b)] = (b, name);
            if (_src.DataWins) AddData();

            var names = IniArchives().Concat(present.Keys.Where(n => n.StartsWith("Skyrim - ", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (var plugin in HairPlugin.Implicit.Concat(CreationClub()).Concat(HairPlugin.LoadOrder(_src)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(plugin);
                names.Add(stem + ".bsa");
                names.Add(stem + " - Textures.bsa");
            }
            var loaded = new List<(string, string)>();
            foreach (var n in names.Distinct(StringComparer.OrdinalIgnoreCase))
                if (present.TryGetValue(n, out var a)) loaded.Add(a);
            return loaded;
        }

        /// <summary>Plugins the game always loads that plugins.txt leaves out (Skyrim.ccc, next to the Data folder).</summary>
        private IEnumerable<string> CreationClub()
        {
            if (_src.GameData == null || Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_src.GameData)) is not { } game) return [];
            string ccc = Path.Combine(game, "Skyrim.ccc");
            return File.Exists(ccc) ? File.ReadAllLines(ccc).Select(l => l.Trim()).Where(l => l.Length > 0) : [];
        }

        /// <summary>sResourceArchiveList and sResourceArchiveList2, from the MO2 profile's INIs, else the game's in My Games.</summary>
        private List<string> IniArchives()
        {
            string[] files = ["Skyrim.ini", "SkyrimCustom.ini"];
            var dirs = new List<string>();
            if (_src.Profile != null) dirs.Add(Path.Combine(_src.ProfilesDir ?? Path.Combine(Path.GetDirectoryName(_src.Root)!, "profiles"), _src.Profile));
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Skyrim Special Edition"));
            var dir = dirs.FirstOrDefault(d => files.Any(f => File.Exists(Path.Combine(d, f))));
            var lists = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (dir != null)
                foreach (var f in files.Select(f => Path.Combine(dir, f)).Where(File.Exists))
                    foreach (var line in File.ReadLines(f))
                        if (line.Split('=', 2) is [var k, var v] && k.Trim().StartsWith("sResourceArchiveList", StringComparison.OrdinalIgnoreCase))
                            lists[k.Trim()] = v;
            return lists.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .SelectMany(kv => kv.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        }
    }
}
