using System.Text.RegularExpressions;
using System.Xml.Linq;
using nifly;
using V = System.Numerics.Vector3;
using M = System.Numerics.Matrix4x4;

namespace SmpHairTool;

/// <summary>One thing found on a converted hair.</summary>
internal sealed class HairFinding
{
    public string Check { get; set; } = "";
    /// <summary>Problem (likely flies off or tears in game), Warning (may look wrong), Info.</summary>
    public string Severity { get; set; } = "";
    public double Value { get; set; }
    public string Detail { get; set; } = "";
    /// <summary>"8 embedded rope": the rig's bone-name prefix and the sheet chains (region names) whose rope lies in their own hair.</summary>
    public string? Prefix { get; set; }
    public List<string>? Stems { get; set; }
}

internal sealed class HairCheckResult
{
    /// <summary>The NIF, relative to the output mod's meshes folder.</summary>
    public string Nif { get; set; } = "";
    /// <summary>Worst severity: Problem, Warning, Info or OK.</summary>
    public string Severity { get; set; } = "OK";
    public List<HairFinding> Findings { get; set; } = [];
    public string? Error { get; set; }
    /// <summary>The hair's hairline copy (same rig), checked with it and not listed apart; null if none.</summary>
    public string? Hairline { get; set; }
}

/// <summary>
/// Read-only inspection of converted hair in an output mod, from its files alone (NIFs, XMLs, the head and neck collider NIF and
/// the plugin): flags what can make a hair fly off, tear or sag in game. Nothing is written into the output mod.
/// </summary>
internal static class HairCheck
{
    /// <summary>A rope whose first bone has at least this share of its moving hair inside the head collider is pushed out every frame.</summary>
    public const float RopeInsideShare = 0.10f;
    /// <summary>At least this share of all moving hair inside the head collider.</summary>
    public const float MovingInsideShare = 0.05f;
    /// <summary>Hair this close behind the collider's surface counts as inside (deeper lies past its open neck end).</summary>
    public const float InsideDepth = 1.0f;
    /// <summary>Head-rigid hair below the neck joint: at least this many vertices ...</summary>
    public const int RigidBelowNeck = 100;
    /// <summary>... moving at least this far (mean, units) when the head turns 30 degrees.</summary>
    public const float RigidTurnMove = 2f;
    /// <summary>
    /// A piece of hair whose centre lies this far from the chain it moves with (units): Problem when it hangs on the other side
    /// of the head (front vs back) from the chain, else Warning; <see cref="FarPieceWarn"/>: Warning.
    /// </summary>
    public const float FarPiece = 15f, FarPieceWarn = 12f;
    /// <summary>Short-hair chains without a spring: tip sag at the swing limit above this (units).</summary>
    public const float Sag = 3f;
    /// <summary>
    /// A rope chain whose hair lies this close (units) to its own sheet's hair is on the same cards, not a tail hanging below them:
    /// at least <see cref="EmbeddedShare"/> of the smaller chain's vertices, with the sheet running down as far as the rope's lowest
    /// point (<see cref="EmbeddedReach"/> units).
    /// </summary>
    public const float EmbeddedDist = 1.5f, EmbeddedShare = 0.9f, EmbeddedReach = 3f;
    public const int EmbeddedMinVerts = 50;
    /// <summary>
    /// "9 group rope": a free-hanging mass gathered to one point (a ponytail) is flagged when, over the whole mass below its gather point, at least this
    /// share of the vertices' weight is still on head/spine bones (mean), or at least <see cref="GroupHeldShare"/> of its
    /// vertices move on chains with the short-hair hold; masses with fewer than <see cref="GroupMinVerts"/> vertices there are ignored.
    /// </summary>
    public const float GroupHeadShare = 0.2f, GroupHeldShare = 0.5f;
    public const int GroupMinVerts = 20;
    /// <summary>Angular limits wider than this (radians) let tips swing through the colliders.</summary>
    public const float WideLimit = 0.5f;

    /// <summary>Judge far pieces chain by chain (set only while <see cref="Check"/> runs for Inspect and Fix's confirm step).</summary>
    [ThreadStatic] private static bool PerChain;

    private static readonly Regex StrandBone = new(@" L\d+-\d+$");
    private static readonly Regex Numbered = new(@"^(.*) (\d+)$");

    private sealed class Collider
    {
        public required V[] P { get; init; }
        public required int[] T { get; init; }
        public float Sign { get; init; }
        /// <summary>The neck joint in head space (null when the collider NIF has no neck node).</summary>
        public V? Neck { get; init; }
    }

    public static List<HairCheckResult> Run(string outMod, int workers, Action<HairCheckResult, int, int>? onEach = null)
    {
        string meshes = Path.Combine(outMod, "meshes");
        if (!Directory.Exists(meshes)) throw new DirectoryNotFoundException($"No meshes folder in {outMod}");
        var col = LoadCollider(Path.Combine(meshes, "SMP Hair Auto", "Colliders", ColliderBuilder.HeadShape + ".nif"));
        var edids = EditorIds(Path.Combine(outMod, HairPlugin.PluginName));
        var files = Directory.EnumerateFiles(meshes, "*.nif", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(meshes, f).StartsWith("SMP Hair Auto" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Where(f => File.Exists(XmlOf(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        // A hairline that is a copy of its hair (same physics bones in its XML, as the converter rigs KS-style "<name>Hl.nif"
        // companions) is reported with the hair, not on a line of its own.
        var byPath = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hairlineOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            string name = Path.GetFileNameWithoutExtension(f);
            if (!name.EndsWith("hl", StringComparison.OrdinalIgnoreCase) || name.Length <= 2) continue;
            string main = Path.Combine(Path.GetDirectoryName(f)!, name[..^2] + ".nif");
            if (byPath.Contains(main) && Bones(XmlOf(f)).SetEquals(Bones(XmlOf(main)))) hairlineOf[main] = f;
        }
        files = files.Where(f => !hairlineOf.ContainsValue(f)).ToList();
        var results = new HairCheckResult[files.Count];
        int done = 0;
        var io = new object();
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workers) }, i =>
        {
            var r = CheckOne(meshes, files[i], hairlineOf.TryGetValue(files[i], out var hl) ? hl : null, col, edids);
            results[i] = r;
            lock (io) onEach?.Invoke(r, ++done, files.Count);
        });
        ApplyGroupRope(outMod, results);
        return results.OrderBy(r => Rank(r.Severity)).ThenBy(r => r.Nif, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Inspects one converted NIF (and reports its hairline with it when it is a copy of the hair).</summary>
    private static HairCheckResult CheckOne(string meshes, string file, string? hairline, Collider? col, Dictionary<string, HashSet<string>> edids)
    {
        var r = new HairCheckResult
        {
            Nif = Path.GetRelativePath(meshes, file),
            Hairline = hairline != null ? Path.GetRelativePath(meshes, hairline) : null,
        };
        try
        {
            Inspect(file, r, col, edids);
            // A hairline with an XML of its own that declares the same bones as the hair's: two physics systems on one set of bones
            // (KS shares one XML between the hair and its hairline).
            if (r.Hairline != null)
                r.Findings.Add(new HairFinding { Check = "7 two xmls", Severity = "Problem", Value = 2,
                    Detail = $"{Path.GetFileName(r.Hairline)} has its own XML with the same physics bones as the hair's: two systems drive one set of bones (the hair and its hairline should share one XML)" });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Xml.XmlException or FormatException or ArgumentException or NullReferenceException)
        { r.Error = ex.Message; r.Findings.Add(new HairFinding { Check = "read", Severity = "Problem", Detail = $"could not be read: {ex.Message}" }); }
        r.Severity = r.Findings.Select(f => f.Severity).OrderBy(Rank).FirstOrDefault() ?? "OK";
        return r;
    }

    /// <summary>Inspects only the given converted NIFs (paths relative to the output mod's meshes folder), as <see cref="Run"/> would.</summary>
    public static List<HairCheckResult> Check(string outMod, IEnumerable<string> relNifs, bool perChain = false)
    {
        PerChain = perChain;
        try
        {
        string meshes = Path.Combine(outMod, "meshes");
        var col = LoadCollider(Path.Combine(meshes, "SMP Hair Auto", "Colliders", ColliderBuilder.HeadShape + ".nif"));
        var edids = EditorIds(Path.Combine(outMod, HairPlugin.PluginName));
        var list = new List<HairCheckResult>();
        foreach (var rel in relNifs)
        {
            string file = Path.Combine(meshes, rel);
            if (!File.Exists(file) || !File.Exists(XmlOf(file))) continue;
            string dir = Path.GetDirectoryName(file)!, name = Path.GetFileNameWithoutExtension(file);
            string? hl = Directory.EnumerateFiles(dir, name + "*.nif").FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(name + "hl", StringComparison.OrdinalIgnoreCase)
                && File.Exists(XmlOf(f)) && Bones(XmlOf(f)).SetEquals(Bones(XmlOf(file))));
            list.Add(CheckOne(meshes, file, hl, col, edids));
        }
        ApplyGroupRope(outMod, list);
        return list;
        }
        finally { PerChain = false; }
    }

    /// <summary>
    /// Set by Inspect from the head-part records: per hair (its model, lower-case, relative to meshes\), the models of its extra parts.
    /// A hair split over several NIFs is one hair: the group-rope check judges them together. Null: every NIF is its own hair.
    /// </summary>
    public static Dictionary<string, List<string>>? HairParts;

    /// <summary>Hair model to extra-part models, from the head-part index (only hairs that have extra parts).</summary>
    public static Dictionary<string, List<string>> PartsOf(Dictionary<string, HeadPart> headParts) =>
        headParts.Values.Where(h => h.ExtraParts.Count > 0).GroupBy(h => HeadPartIndex.Norm(h.Model), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.SelectMany(h => h.ExtraParts).Select(HeadPartIndex.Norm).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), StringComparer.OrdinalIgnoreCase);

    private sealed record Member(string Name, V[] Hv, float[] Npc, bool[] Held);

    /// <summary>What the group-rope check decided per hair (parts table, parts found, which NIF led, gather point, mass, shares, or why it stopped, and any error). Written to the inspect report as GroupLog.</summary>
    public static readonly List<string> GroupLog = [];
    /// <summary>Why the head-part records could not be loaded (null: they were).</summary>
    public static string? HairPartsError;

    private static void Log(string s) { lock (GroupLog) GroupLog.Add(s); }

    /// <summary>Per hair (NIF file name): the head/spine and hold shares of its gathered mass by band of height, as the group check last measured them.</summary>
    public static readonly Dictionary<string, string> GroupBands = new(StringComparer.OrdinalIgnoreCase);

    private static string Bands(int[] mass, V[] hv, float[] npc, bool[] held, float tieZ) =>
        string.Join("; ", mass.GroupBy(i => (int)MathF.Floor((tieZ - hv[i].Z) / 4)).OrderBy(g => g.Key)
            .Select(g => $"{tieZ - 4 * g.Key:0}..{tieZ - 4 * g.Key - 4:0}: {g.Count()}, {g.Average(i => npc[i]):0.00}, {g.Count(i => held[i]) / (float)g.Count():0.00}"));

    /// <summary>
    /// (9) "group rope": a mass that hangs free from one gathered root (a ponytail) must be a free rope: no head, back or spine weight
    /// past its root and no short-hair hold on its chains. Judged per hair: the hair's NIF and its extra parts (from the head-part
    /// records, see <see cref="HairParts"/>; a hairline copy is the same hair) are one mesh. The gather point is measured on the NIF that
    /// is a gathered mass (<see cref="RegionRigger.GatherTie"/>); the mass is what hangs from it in every NIF of the hair
    /// (<see cref="RegionRigger.GatheredMass"/>), the way the fix plans it. The finding goes on the hair's own entry, never on a part's.
    /// </summary>
    private static void ApplyGroupRope(string outMod, IList<HairCheckResult> results)
    {
        string meshes = Path.Combine(outMod, "meshes");
        var parts = HairParts ?? new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        Log(HairParts == null
            ? $"group check: no head-part table ({(HairPartsError ?? "not loaded")}): every NIF is judged on its own"
            : $"group check: head-part table with {HairParts.Count} hair(s) that have extra parts; {results.Count} NIF(s) checked");
        var asPart = parts.Values.SelectMany(p => p).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? byKey = null;
        string? Find(string key)
        {
            byKey ??= Directory.EnumerateFiles(meshes, "*.nif", SearchOption.AllDirectories)
                .Where(f => !Path.GetRelativePath(meshes, f).StartsWith("SMP Hair Auto" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .GroupBy(f => HeadPartIndex.Norm(Path.GetRelativePath(meshes, f)), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            return byKey.GetValueOrDefault(key);
        }
        var judged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);        // NIFs that took part in a group judgement
        void Judge(HairCheckResult r, List<string> keys, bool verbose)
        {
            string hair = Path.GetFileName(r.Nif);
            try
            {
                var set = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var members = new List<Member>();
                var copies = new List<(string Name, Member M)>();      // hairline copies of a member: judged with it
                var missing = new List<string>();
                foreach (var k in keys.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    bool copy = k.EndsWith("hl.nif", StringComparison.OrdinalIgnoreCase) && set.Contains(k[..^6] + ".nif");   // a hairline copy of a member
                    var file = Find(k);
                    var m = file == null ? null : LoadMember(outMod, file);
                    if (m == null) { missing.Add(Path.GetFileName(k)); if (copy) judged.Add(k); continue; }
                    judged.Add(k);
                    if (copy) copies.Add((Path.GetFileName(k[..^6] + ".nif"), m)); else members.Add(m);
                }
                string listed = $"{hair}: parts in the records [{string.Join(", ", keys.Skip(1).Select(Path.GetFileName))}], loaded [{string.Join(", ", members.Select(m => m.Name))}]" +
                                (missing.Count > 0 ? $", not in the output or without physics [{string.Join(", ", missing)}]" : "");
                int lead = members.FindIndex(m => RegionRigger.GatherTie(Enumerable.Range(0, m.Hv.Length).ToArray(), m.Hv) != null);
                if (lead < 0) { if (verbose) Log(listed + "; no member is a gathered mass: nothing to judge"); return; }
                var order = new[] { members[lead] }.Concat(members.Where((_, i) => i != lead)).ToList();
                var hv = order.SelectMany(m => m.Hv).ToArray();
                if (RegionRigger.GatheredMass(hv, order[0].Hv.Length) is not { } gm) { Log(listed + $"; {order[0].Name} led but no mass was found below its gather point"); return; }
                var npc = order.SelectMany(m => m.Npc).ToArray();
                var held = order.SelectMany(m => m.Held).ToArray();
                // A hairline copy of a member (same surface, same vertex order) counts with it: its weights and its hold are the hair's too.
                int off = 0;
                foreach (var m in order)
                {
                    foreach (var (name, c) in copies.Where(c => c.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (c.Hv.Length != m.Hv.Length) { Log($"{listed}: copy {c.Name} has {c.Hv.Length} vertices, its hair {m.Hv.Length}: not judged with it"); continue; }
                        for (int j = 0; j < c.Hv.Length; j++) { held[off + j] |= c.Held[j]; npc[off + j] = MathF.Max(npc[off + j], c.Npc[j]); }
                    }
                    off += m.Hv.Length;
                }
                var mass = Enumerable.Range(0, hv.Length).Where(i => gm.Mask[i]).ToArray();
                float bottom = mass.Min(i => hv[i].Z);
                // The whole mass below the gather point is judged, not only its lower part.
                var low = mass;
                string bandsText = Bands(mass, hv, npc, held, gm.TieZ);
                if (low.Length < GroupMinVerts) { Log(listed + $"; led by {order[0].Name}, gather {gm.TieZ:0.0}, mass {mass.Length}: only {low.Length} vertices (needs {GroupMinVerts})"); return; }
                float head = low.Average(i => npc[i]);
                float heldShare = low.Count(i => held[i]) / (float)low.Length;
                string stats = $"led by {order[0].Name}, gather {gm.TieZ:0.0}, mass {mass.Length} vertices: head/spine {head:0.00}, held {heldShare:0.00}; by band below the gather point (4 units, vertices, head/spine, held) {bandsText}";
                lock (GroupBands) GroupBands[hair] = bandsText;
                if (head < GroupHeadShare && heldShare < GroupHeldShare) { Log(listed + "; " + stats + ": clean"); return; }
                Log(listed + "; " + stats + ": FLAGGED");
                int at = 0;
                var inMass = new List<string>();
                foreach (var m in order) { if (Enumerable.Range(at, m.Hv.Length).Any(i => gm.Mask[i])) inMass.Add(m.Name); at += m.Hv.Length; }
                r.Findings.Add(new HairFinding
                {
                    Check = "9 group rope", Severity = "Problem", Value = Math.Round(Math.Max(head, heldShare), 2),
                    Detail = $"a mass hanging free from a gathered root (gathered at height {gm.TieZ:0.0}, {gm.TieZ - bottom:0} units long; in {string.Join(", ", inMass)}) " +
                             (head >= GroupHeadShare ? $"still has {head:P0} head/spine weight over the whole mass" : "") + (head >= GroupHeadShare && heldShare >= GroupHeldShare ? " and " : "") +
                             (heldShare >= GroupHeldShare ? $"{heldShare:P0} of it moves on chains with the short-hair hold (stiff spring)" : "") +
                             ": it should be one free-hanging rope with no head, back or spine weight past its root (parts of this hair: " + string.Join(", ", order.Select(m => m.Name)) + ")",
                });
                r.Severity = r.Findings.Select(f => f.Severity).OrderBy(Rank).FirstOrDefault() ?? "OK";
            }
            catch (Exception ex)
            {
                Log($"{hair}: group check failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        var skipped = new List<(HairCheckResult R, string Key)>();
        foreach (var r in results)
        {
            string key = HeadPartIndex.Norm(r.Nif);
            if (asPart.Contains(key) && !parts.ContainsKey(key)) { skipped.Add((r, key)); continue; }          // a part of another hair: judged with that hair
            var keys = new List<string> { key };
            if (parts.TryGetValue(key, out var extra)) keys.AddRange(extra.Where(k => !k.Equals(key, StringComparison.OrdinalIgnoreCase)));
            Judge(r, keys, verbose: keys.Count > 1);
        }
        // A part that did not take part in its hair's judgement (hair not among the results, member not loadable) is judged on its own, as a NIF was before.
        foreach (var (r, key) in skipped.Where(s => !judged.Contains(s.Key)))
        {
            Log($"{Path.GetFileName(r.Nif)}: a part of another hair that was not judged with it: judged on its own");
            Judge(r, [key], verbose: true);
        }
    }

    /// <summary>One NIF of a hair for the group check: the head-space position, non-physics weight and "dominant chain is held" of every vertex skinned to physics bones. Null without an XML or such shapes.</summary>
    private static Member? LoadMember(string outMod, string file)
    {
        using var nif = Nif.Load(file);
        string xml = XmlOf(file);
        if (Nif.SmpXmlPath(nif) is { } rf)
        {
            string rel = rf.Replace('/', '\\').TrimStart('\\');
            if (rel.StartsWith(@"Data\", StringComparison.OrdinalIgnoreCase)) rel = rel[5..];
            string p = Path.Combine(outMod, rel);
            if (File.Exists(p)) xml = p;
        }
        if (!File.Exists(xml)) return null;
        var held = new HashSet<string>();
        float curStiff = 0;
        foreach (var e in (XDocument.Load(xml).Root ?? throw new InvalidOperationException("empty XML")).Elements())
        {
            if (e.Name == "generic-constraint-default") curStiff = (float?)e.Element("angularStiffness")?.Attribute("x") ?? 0;
            else if (e.Name == "constraint-group" && curStiff > 0)
                foreach (var c in e.Elements("generic-constraint")) held.Add((string)c.Attribute("bodyA")!);
        }
        var hv = new List<V>(); var npc = new List<float>(); var isHeld = new List<bool>();
        using var shapes = nif.GetShapes();
        foreach (var s in shapes)
            using (s)
            {
                if (!s.IsSkinned()) continue;
                var names = Nif.BoneNames(nif, s);
                if (!names.Any(b => b.StartsWith("SMPA"))) continue;
                var v = Nif.HeadSpaceVerts(nif, s);
                var wl = Nif.Weights(nif, s);
                for (int i = 0; i < v.Length; i++)
                {
                    var ph = wl[i].Where(x => x.Bone < names.Count && names[x.Bone].StartsWith("SMPA")).ToList();
                    float phys = ph.Sum(x => x.W);
                    hv.Add(v[i]); npc.Add(1 - phys);
                    isHeld.Add(ph.Count > 0 && phys > 0 && held.Contains(names[ph.MaxBy(x => x.W).Bone]));
                }
            }
        return hv.Count == 0 ? null : new Member(Path.GetFileName(file), hv.ToArray(), npc.ToArray(), isHeld.ToArray());
    }

    /// <summary>Bones an SMP XML declares.</summary>
    private static HashSet<string> Bones(string xml)
    {
        try { return XDocument.Load(xml).Root?.Elements("bone").Select(b => (string?)b.Attribute("name") ?? "").ToHashSet() ?? []; }
        catch (System.Xml.XmlException) { return []; }
    }

    public static int Rank(string severity) => severity switch { "Problem" => 0, "Warning" => 1, "Info" => 2, _ => 3 };

    internal static string XmlOf(string nif) => Path.Combine(Path.GetDirectoryName(nif)!, "XML", Path.GetFileNameWithoutExtension(nif) + ".xml");

    private static Dictionary<string, HashSet<string>> EditorIds(string esp)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(esp)) return map;
        foreach (var r in EspFile.Read(esp, "HDPT").Records)
            if (r.Model != null && r.EditorId != null)
            {
                var k = HeadPartIndex.Norm(r.Model);
                if (!map.TryGetValue(k, out var s)) map[k] = s = new(StringComparer.OrdinalIgnoreCase);
                s.Add(r.EditorId);
            }
        return map;
    }

    private static Collider? LoadCollider(string path)
    {
        if (!File.Exists(path)) return null;
        using var nif = Nif.Load(path);
        using var shapes = nif.GetShapes();
        if (shapes.Count == 0) return null;
        var p = Nif.HeadSpaceVerts(nif, shapes[0]);
        using var tv = new vectorTriangle();
        shapes[0].GetTriangles(tv);
        var t = new int[tv.Count * 3];
        for (int i = 0; i < tv.Count; i++) using (var x = tv[i]) { t[3 * i] = x.p1; t[3 * i + 1] = x.p2; t[3 * i + 2] = x.p3; }
        foreach (var s in shapes) s.Dispose();
        var centre = p.Aggregate(V.Zero, (a, b) => a + b) / p.Length;
        int outward = 0;
        for (int k = 0; k + 2 < t.Length; k += 3)
            if (V.Dot(V.Cross(p[t[k + 1]] - p[t[k]], p[t[k + 2]] - p[t[k]]), p[t[k]] - centre) > 0) outward++;
        // The neck joint: the collider carries the skeleton chain from the load order (NPC .. Neck, Head).
        var nodes = Nif.Nodes(nif).ToDictionary(n => n.Name);
        M Global(string name)
        {
            var m = M.Identity;
            for (string? x = name; x != null && nodes.TryGetValue(x, out var nd); x = nd.Parent) m = m * StressTest.ToMatrix(nd.Local);
            return m;
        }
        V? neck = null;
        if (nodes.ContainsKey(ColliderBuilder.NeckBone) && nodes.ContainsKey(Nif.HeadBone) && M.Invert(Global(Nif.HeadBone), out var inv))
            neck = V.Transform(V.Zero, Global(ColliderBuilder.NeckBone) * inv);
        return new Collider { P = p, T = t, Sign = 2 * outward >= t.Length / 3 ? 1 : -1, Neck = neck };
    }

    private static void Inspect(string file, HairCheckResult res, Collider? col, Dictionary<string, HashSet<string>> edids)
    {
        void Add(string check, string sev, double value, string detail) =>
            res.Findings.Add(new HairFinding { Check = check, Severity = sev, Value = Math.Round(value, 2), Detail = detail });

        // XML: declared bones, kinematic ones (declared before bone-default), links, limits, springs, shape names.
        var xml = XDocument.Load(XmlOf(file)).Root ?? throw new InvalidOperationException("empty XML");
        var declared = new HashSet<string>();
        var kinematic = new HashSet<string>();
        bool defaults = false;
        foreach (var e in xml.Elements())
        {
            if (e.Name == "bone-default") defaults = true;
            else if (e.Name == "bone") { string b = (string)e.Attribute("name")!; declared.Add(b); if (!defaults) kinematic.Add(b); }
        }
        var links = xml.Descendants("generic-constraint").Select(c => ((string)c.Attribute("bodyA")!, (string)c.Attribute("bodyB")!)).ToList();
        var chainDefaults = xml.Elements("generic-constraint-default")
            .Select(d => (Swing: (float)d.Element("angularUpperLimit")!.Attribute("x")!, Stiff: (float)d.Element("angularStiffness")!.Attribute("x")!,
                          Lin: (float)d.Element("linearUpperLimit")!.Attribute("x")!))
            .Where(d => d.Lin == 0).ToList();
        float maxSwing = chainDefaults.Select(d => d.Swing).DefaultIfEmpty(0).Max();
        bool spring = chainDefaults.Any(d => d.Stiff > 0);
        var shapesInXml = xml.Elements("per-vertex-shape").Select(e => (string)e.Attribute("name")!).ToList();
        // Bones of links whose constraint default has a spring: the short-hair hold.
        var heldBones = new HashSet<string>();
        float curStiff = 0;
        foreach (var e in xml.Elements())
        {
            if (e.Name == "generic-constraint-default") curStiff = (float?)e.Element("angularStiffness")?.Attribute("x") ?? 0;
            else if (e.Name == "constraint-group" && curStiff > 0)
                foreach (var c in e.Elements("generic-constraint")) heldBones.Add((string)c.Attribute("bodyA")!);
        }

        // (2) every dynamic bone reaches a kinematic one through the constraints
        var adj = new Dictionary<string, List<string>>();
        foreach (var (a, b) in links)
        {
            (adj.TryGetValue(a, out var la) ? la : adj[a] = []).Add(b);
            (adj.TryGetValue(b, out var lb) ? lb : adj[b] = []).Add(a);
        }
        // (6) a chain's first bone must be kinematic: a dynamic bone tied by a constraint to the head, a skeleton bone or another chain
        // (not its own) is a dynamic chain root, and the strand flies off or stretches after a physics reset. Only a chain hung
        // from Spine2 keeps a dynamic root (it follows the body, not the head).
        static string ChainOf(string bone) => Numbered.Match(bone) is { Success: true } m ? m.Groups[1].Value : bone;
        var dynRoots = links.Where(l => l.Item1.StartsWith("SMPA ") && !kinematic.Contains(l.Item1) && !StrandBone.IsMatch(l.Item1) && l.Item1.EndsWith(" 1")
                                        && l.Item2 != RegionRigger.Spine2 && ChainOf(l.Item1) != ChainOf(l.Item2)).Select(l => l.Item1).Distinct().ToList();
        if (dynRoots.Count > 0)
            Add("6 dynamic root", "Problem", dynRoots.Count, $"{dynRoots.Count} chain(s) start with a dynamic bone ({dynRoots[0]}): the first bone of every chain must be kinematic, or the strand can fly off or stretch after a physics reset");

        var loose = declared.Where(b => !kinematic.Contains(b)).Where(b =>
        {
            var seen = new HashSet<string> { b };
            var st = new Stack<string>();
            st.Push(b);
            while (st.Count > 0)
            {
                var x = st.Pop();
                if (kinematic.Contains(x)) return false;
                foreach (var y in adj.GetValueOrDefault(x) ?? []) if (seen.Add(y)) st.Push(y);
            }
            return true;
        }).ToList();
        if (loose.Count > 0) Add("2 bones", "Problem", loose.Count, $"{loose.Count} physics bone(s) not linked to the head or body: {string.Join(", ", loose.Take(3))}");
        if (maxSwing > WideLimit) Add("6 XML", "Warning", maxSwing, $"links may swing {maxSwing:0.##} rad (over {WideLimit}): tips can pass through the colliders");

        using var nif = Nif.Load(file);
        using var shapes = nif.GetShapes();
        var nodes = Nif.Nodes(nif).ToDictionary(n => n.Name);
        V Joint(string bone)
        {
            var p = V.Zero;
            for (string? x = bone; x != null && x != Nif.HeadBone && nodes.TryGetValue(x, out var nd); x = nd.Parent)
                using (var tr = nd.Local.translation) p += new V(tr.x, tr.y, tr.z);
            return p;
        }
        var children = nodes.Values.Where(n => n.Parent != null).GroupBy(n => n.Parent!).ToDictionary(g => g.Key, g => g.First().Name);
        float neckZ = col?.Neck?.Z ?? float.NaN;
        var neckJ = col?.Neck ?? V.Zero;
        var turn = M.CreateTranslation(-neckJ) * M.CreateRotationZ(MathF.PI / 6) * M.CreateTranslation(neckJ);

        var skinBones = new HashSet<string>();
        int moving = 0, inside = 0, badSum = 0, influences = 0, badVerts = 0, rigid = 0;
        float rigidMove = 0, worstRope = 0, worstPiece = 0, worstCross = 0;
        string worstRopeName = "", worstPieceChain = "", crossChain = "";
        int farPieces = 0;
        bool anyStrand = false;
        var embedded = new List<(string Prefix, string Stem, float Share)>();
        // (9) per vertex of every physics-skinned shape: head-space position, share of its weight on non-physics (NPC) bones, dominant physics bone
        var allHv = new List<V>(); var allNpc = new List<float>(); var allDom = new List<string>();
        float sag = 0;
        foreach (var s in shapes)
            using (s)
            {
                if (!s.IsSkinned()) continue;
                var names = Nif.BoneNames(nif, s);
                foreach (var b in names) skinBones.Add(b);
                if (!names.Any(b => b.StartsWith("SMPA"))) continue;
                var hv = Nif.HeadSpaceVerts(nif, s);
                var wl = Nif.Weights(nif, s);
                bool Phys(int bone) => bone < names.Count && names[bone].StartsWith("SMPA");
                var phys = wl.Select(l => l.Where(x => Phys(x.Bone)).Sum(x => x.W)).ToArray();
                var head = wl.Select(l => l.Where(x => x.Bone < names.Count && names[x.Bone] == Nif.HeadBone).Sum(x => x.W)).ToArray();
                for (int i = 0; i < hv.Length; i++)
                {
                    if (!float.IsFinite(hv[i].X) || !float.IsFinite(hv[i].Y) || !float.IsFinite(hv[i].Z) || hv[i].Length() > 500) badVerts++;
                    if (wl[i].Count > 4) influences++;
                    if (MathF.Abs(wl[i].Sum(x => x.W) - 1) > 0.01f) badSum++;
                }
                string Dom(int i) => names[wl[i].Where(x => Phys(x.Bone)).MaxBy(x => x.W).Bone];
                var mv = Enumerable.Range(0, hv.Length).Where(i => phys[i] > 0.3f).ToArray();
                for (int i = 0; i < hv.Length; i++) { allHv.Add(hv[i]); allNpc.Add(1 - phys[i]); allDom.Add(phys[i] > 0 ? Dom(i) : ""); }

                // (1) moving hair inside the head collider
                if (col != null)
                {
                    var ins = new bool[hv.Length];
                    Parallel.ForEach(mv, i => ins[i] = Inside(col, hv[i]));
                    moving += mv.Length;
                    inside += mv.Count(i => ins[i]);
                    foreach (var g in mv.GroupBy(Dom).Where(g => g.Key.EndsWith(" Rope 1")))
                    {
                        float sh = g.Count(i => ins[i]) / (float)g.Count();
                        if (sh > worstRope) { worstRope = sh; worstRopeName = g.Key; }
                    }
                }

                // (3) hair held rigidly by the head below the neck joint: swings through the neck and shoulders as the head turns
                if (!float.IsNaN(neckZ))
                {
                    var st3 = Enumerable.Range(0, hv.Length).Where(i => phys[i] < 0.05f && head[i] > 0.5f && hv[i].Z < neckZ).ToArray();
                    if (st3.Length > 0)
                    {
                        rigid += st3.Length;
                        rigidMove = MathF.Max(rigidMove, st3.Average(i => (V.Transform(hv[i], turn) - hv[i]).Length() * head[i]));
                    }
                }

                // (4) a separate piece (long hair and rope rigs) whose centre is far from the chain it moves with
                using (var tv = new vectorTriangle())
                {
                    s.GetTriangles(tv);
                    var par = Enumerable.Range(0, hv.Length).ToArray();
                    int F(int x) { while (par[x] != x) x = par[x] = par[par[x]]; return x; }
                    foreach (var t in tv) using (t) { par[F(t.p2)] = F(t.p1); par[F(t.p3)] = F(t.p1); }
                    // PerChain (only when Inspect and Fix confirms a fix): a piece cut between several chains is judged chain by chain,
                    // each chain's share of it against that chain. Inspect itself judges a piece by the chain of its first vertex.
                    foreach (var pc in PerChain
                                 ? Enumerable.Range(0, hv.Length).Where(i => phys[i] > 0.5f).GroupBy(i => (F(i), Dom(i))).Where(g => g.Count() >= 20).Select(g => (Verts: g.AsEnumerable(), Bone: g.Key.Item2))
                                 : Enumerable.Range(0, hv.Length).Where(i => phys[i] > 0.5f).GroupBy(F).Where(g => g.Count() >= 20).Select(g => (Verts: g.AsEnumerable(), Bone: Dom(g.First()))))
                    {
                        string b = pc.Bone;
                        if (StrandBone.IsMatch(b) || Numbered.Match(b) is not { Success: true } m) continue;
                        string chain = m.Groups[1].Value;
                        var js = nodes.Keys.Select(k => Numbered.Match(k)).Where(x => x.Success && x.Groups[1].Value == chain)
                            .OrderBy(x => int.Parse(x.Groups[2].Value)).Select(x => Joint(x.Value)).ToList();
                        if (js.Count == 0) continue;
                        var c = pc.Verts.Aggregate(V.Zero, (a, i) => a + hv[i]) / pc.Verts.Count();
                        float d = js.Count == 1 ? V.Distance(c, js[0]) : Enumerable.Range(0, js.Count - 1).Min(k => SegDist(c, js[k], js[k + 1]));
                        if (d > worstPiece) { worstPiece = d; worstPieceChain = chain; }
                        if (d > FarPiece) farPieces++;
                        // On the other side of the head from its chain (a front lock on the back's chain): it can only follow
                        // that chain around the head.
                        float chainY = js.Average(j => j.Y);
                        if (d > FarPiece && (c.Y > RegionRigger.FrontY) != (chainY > RegionRigger.FrontY) && d > worstCross) { worstCross = d; crossChain = chain; }
                    }
                }

                // (8) a rope chain lying inside its own sheet's hair
                embedded.AddRange(EmbeddedRopes(hv, names, wl));

                // (5) short-hair chains (one per strand) with no spring: how far a tip sags when its first link rests at the limit
                foreach (var root in names.Where(b => b.EndsWith("-1") && StrandBone.IsMatch(b)))
                {
                    anyStrand = true;
                    if (spring) continue;
                    float len = 4f;
                    for (string? x = root; x != null && children.TryGetValue(x, out var ch); x = ch) len += V.Distance(Joint(x), Joint(ch));
                    sag = MathF.Max(sag, len * MathF.Sin(maxSwing));
                }
            }

        // (1)
        if (col == null) Add("1 collider", "Info", 0, "no head collider in the output mod: collider checks skipped");
        else
        {
            if (worstRope >= RopeInsideShare)
                Add("1 inside head", "Problem", worstRope, $"{worstRopeName}: {worstRope:P0} of its moving hair starts inside the head collider (pushed out every frame: the rope can fly up)");
            // Short hair lies on the scalp: some of it near the roots always starts inside the inflated head collider and is only
            // nudged outward (a slight puff), so for short hair this is Info.
            bool shortHair = anyStrand && !declared.Any(b => b.StartsWith("SMPA") && !StrandBone.IsMatch(b));
            if (moving > 0 && inside >= MovingInsideShare * moving)
                Add("1 inside head", shortHair ? "Info" : "Warning", inside / (double)moving,
                    $"{inside} of {moving} moving vertices ({inside / (double)moving:P1}) start inside the head collider" + (shortHair ? " (short hair near the roots: nudged outward)" : ""));
        }
        // (2)
        var undeclared = skinBones.Where(b => !declared.Contains(b)).ToList();
        if (undeclared.Count > 0)
        {
            // A part of a hairstyle (a band, a bow) skinned to the bones of the converted hair it belongs to: the bones are declared by that
            // hair's own XML, so it needs converting together with it (they are linked into one rig).
            string? owner = LinkedOwner(file, undeclared);
            if (owner != null)
                Add("2 bones", "Warning", undeclared.Count, $"skinned to {owner}'s physics bones (not declared in its own XML): it is a part of that hairstyle, and both parts may need to be converted for the hair to work properly");
            else
                Add("2 bones", "Problem", undeclared.Count, $"skinned to bones the XML does not declare: {string.Join(", ", undeclared.Take(3))}");
        }
        if (badSum > 0) Add("2 weights", "Problem", badSum, $"{badSum} vertices whose weights do not add up to 1");
        // (3)
        foreach (var (a, b) in links.Where(l => l.Item1.EndsWith(" Rope 1") && l.Item2 == Nif.HeadBone))
            if (!float.IsNaN(neckZ) && Joint(a).Z < neckZ)
                Add("3 below neck", "Problem", Joint(a).Z, $"{a} hangs from the head but starts {neckZ - Joint(a).Z:0.0} units below the neck joint: it swings through the neck and shoulders when the head turns");
        if (rigid >= RigidBelowNeck && rigidMove > RigidTurnMove)
            Add("3 below neck", "Warning", rigidMove, $"{rigid} vertices below the neck joint move rigidly with the head ({rigidMove:0.0} units on a 30° head turn)");
        // (4)
        if (worstCross > 0) Add("4 far piece", "Problem", worstCross, $"a piece of hair on the other side of the head from its chain '{crossChain}' ({worstCross:0.0} units away) can only follow that chain: it hangs stiffly or stretches");
        // On its own side of the head a wide sheet's outer pieces are far from the chain by design (one chain per region): Info.
        else if (worstPiece > FarPieceWarn) Add("4 far piece", "Info", worstPiece, $"{farPieces} piece(s) of hair move with the chain '{worstPieceChain}' up to {worstPiece:0.0} units away (a wide sheet on one chain)");
        // (5)
        if (anyStrand && !spring && sag > Sag)
            Add("5 sag", "Warning", sag, $"short-hair chains have no spring back to their shape: tips can sag up to {sag:0.0} units under gravity");
        // (8)
        foreach (var g in embedded.GroupBy(e => e.Prefix))
            res.Findings.Add(new HairFinding { Check = "8 embedded rope", Severity = "Problem", Value = Math.Round(g.Max(e => e.Share), 2), Prefix = g.Key, Stems = g.Select(e => e.Stem).Distinct().ToList(),
                Detail = $"the rope chain of {string.Join(", ", g.Select(e => e.Stem).Distinct())} lies in its own sheet's hair (cards that belong together on two chains): the sheet bends and the two chains pull against each other" });
        // (9) group rope: judged per hair (the hair and its parts as one mesh) after all NIFs are inspected, see ApplyGroupRope
        // (6) FSMP finds a head part's geometry by its editor ID
        string rel = HeadPartIndex.Norm(Path.Combine("meshes", res.Nif));
        if (edids.TryGetValue(rel, out var ed) && !ed.Any(shapesInXml.Contains))
            Add("6 XML", "Problem", 0, $"no physics shape is named after the head part ({string.Join(", ", ed)}): SMP will not move it");
        // (7)
        if (influences > 0) Add("7 NIF", "Problem", influences, $"{influences} vertices with more than 4 bone influences");
        if (badVerts > 0) Add("7 NIF", "Problem", badVerts, $"{badVerts} vertices with invalid or huge positions");
    }

    /// <summary>The converted hair (NIF name) whose XML declares all of these bones, when they all carry one hair's bone prefix and that hair is another NIF next to this one; else null.</summary>
    private static string? LinkedOwner(string file, List<string> bones)
    {
        var prefixes = bones.Select(b => Numbered.Match(b)).Where(m => m.Success).Select(m => RegionChain.Match(m.Groups[1].Value)).ToList();
        if (prefixes.Count != bones.Count || prefixes.Any(m => !m.Success)) return null;
        var owners = prefixes.Select(m => m.Groups["p"].Value["SMPA ".Length..]).Distinct().ToList();
        if (owners.Count != 1) return null;
        string own = Path.GetFileNameWithoutExtension(file), dir = Path.GetDirectoryName(file)!;
        if (owners[0].Equals(own, StringComparison.OrdinalIgnoreCase)) return null;
        string ownerNif = Path.Combine(dir, owners[0] + ".nif");
        if (!File.Exists(ownerNif) || !File.Exists(XmlOf(ownerNif))) return null;
        var declared = Bones(XmlOf(ownerNif));
        return bones.All(declared.Contains) ? owners[0] : null;
    }

    private static readonly Regex RegionChain = new(@"^(?<p>SMPA .+) (?<s>(?:Back[LR]?|FrontLeft|FrontRight))(?<r> Rope)?$");

    /// <summary>Region chains (by bone-name prefix and region) whose rope chain lies against the sheet chain's own hair.</summary>
    private static List<(string Prefix, string Stem, float Share)> EmbeddedRopes(V[] hv, List<string> names, List<(int Bone, float W)>[] wl)
    {
        var chains = new Dictionary<(string, string, bool), List<int>>();
        for (int i = 0; i < hv.Length; i++)
        {
            var top = wl[i].Where(x => x.Bone < names.Count && names[x.Bone].StartsWith("SMPA") && x.W > 0.5f).ToList();
            if (top.Count == 0) continue;
            var m = Numbered.Match(names[top[0].Bone]);
            if (!m.Success || StrandBone.IsMatch(names[top[0].Bone])) continue;
            var c = RegionChain.Match(m.Groups[1].Value);
            if (!c.Success) continue;
            var key = (c.Groups["p"].Value, c.Groups["s"].Value, c.Groups["r"].Success);
            if (!chains.TryGetValue(key, out var l)) chains[key] = l = [];
            l.Add(i);
        }
        var found = new List<(string, string, float)>();
        float cell = EmbeddedDist;
        (int, int, int) K(V p) => ((int)MathF.Floor(p.X / cell), (int)MathF.Floor(p.Y / cell), (int)MathF.Floor(p.Z / cell));
        foreach (var ((prefix, stem, isRope), rope) in chains.Where(kv => kv.Key.Item3))
        {
            if (!chains.TryGetValue((prefix, stem, false), out var sheet) || rope.Count < EmbeddedMinVerts || sheet.Count < EmbeddedMinVerts) continue;
            var small = rope.Count <= sheet.Count ? rope : sheet;
            var big = ReferenceEquals(small, rope) ? sheet : rope;
            var grid = big.Select(i => K(hv[i])).ToHashSet();
            float share = small.Count(i =>
            {
                var (x, y, z) = K(hv[i]);
                for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                    if (grid.Contains((x + dx, y + dy, z + dz))) return true;
                return false;
            }) / (float)small.Count;
            if (share >= EmbeddedShare && sheet.Min(i => hv[i].Z) <= rope.Min(i => hv[i].Z) + EmbeddedReach) found.Add((prefix, stem, share));
        }
        return found;
    }

    private static bool Inside(Collider c, V p)
    {
        float best = float.MaxValue;
        int bk = 0;
        V q = default;
        for (int k = 0; k + 2 < c.T.Length; k += 3)
        {
            var x = Closest(p, c.P[c.T[k]], c.P[c.T[k + 1]], c.P[c.T[k + 2]]);
            float d = V.DistanceSquared(p, x);
            if (d < best) { best = d; bk = k; q = x; }
        }
        var n = V.Cross(c.P[c.T[bk + 1]] - c.P[c.T[bk]], c.P[c.T[bk + 2]] - c.P[c.T[bk]]) * c.Sign;
        // Behind the collider's surface, within InsideDepth. (The converter also clears the physics weight of hair within the
        // margin ahead of the surface, so what it leaves moving is checked against the surface itself.)
        return MathF.Sqrt(best) < InsideDepth && V.Dot(p - q, n) < 0;
    }

    private static float SegDist(V p, V a, V b)
    {
        var ab = b - a;
        float t = ab.LengthSquared() < 1e-6f ? 0 : Math.Clamp(V.Dot(p - a, ab) / ab.LengthSquared(), 0, 1);
        return V.Distance(p, a + ab * t);
    }

    /// <summary>Closest point to p on triangle abc (Ericson, Real-Time Collision Detection 5.1.5).</summary>
    private static V Closest(V p, V a, V b, V c)
    {
        var ab = b - a; var ac = c - a; var ap = p - a;
        float d1 = V.Dot(ab, ap), d2 = V.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) return a;
        var bp = p - b; float d3 = V.Dot(ab, bp), d4 = V.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) return b;
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) return a + ab * (d1 / (d1 - d3));
        var cp = p - c; float d5 = V.Dot(ab, cp), d6 = V.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) return c;
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) return a + ac * (d2 / (d2 - d6));
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) return b + (c - b) * ((d4 - d3) / (d4 - d3 + (d5 - d6)));
        float den = 1 / (va + vb + vc);
        return a + ab * (vb * den) + ac * (vc * den);
    }
}
