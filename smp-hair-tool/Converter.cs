using System.Numerics;
using System.Xml.Linq;
using nifly;
using Vector3 = System.Numerics.Vector3;

namespace SmpHairTool;

/// <summary>An SMP hair NIF used as the rig source, with the XML it references.</summary>
internal sealed record RigTemplate(HairNif Entry, string XmlFile, string Reason, double Score);

/// <summary>
/// Skinned geometry of one NIF flattened to per-vertex positions and bone-name weights. Positions are in
/// NPC Head bone space, the frame every hair shares: skin spaces differ between mods (KS and High Poly Head
/// skin near the body origin, Vanilla hair remake skins head-local) and so do head bind poses.
/// </summary>
internal sealed class RigMesh
{
    public required Vector3[] Verts { get; init; }
    /// <summary>Per vertex: (bone name, weight).</summary>
    public required (string Bone, float W)[][] Weights { get; init; }
    /// <summary>Per vertex: index of the source shape in <see cref="Shapes"/>.</summary>
    public required int[] ShapeOf { get; init; }
    public required List<string> Shapes { get; init; }
    public required Vector3 Min { get; init; }
    public required Vector3 Max { get; init; }

    public static RigMesh From(NifFile nif)
    {
        var verts = new List<Vector3>();
        var weights = new List<(string, float)[]>();
        var shapeOf = new List<int>();
        var shapes = new List<string>();
        using var all = nif.GetShapes();
        foreach (var s in all)
        {
            using (s)
            {
                int si = shapes.Count;
                shapes.Add(s.name.get());
                var bones = Nif.BoneNames(nif, s);
                var v = Nif.HeadSpaceVerts(nif, s);
                var w = Nif.Weights(nif, s);
                for (int i = 0; i < v.Length; i++)
                {
                    verts.Add(v[i]);
                    weights.Add(w[i].Where(x => x.Bone < bones.Count).Select(x => (bones[x.Bone], x.W)).ToArray());
                    shapeOf.Add(si);
                }
            }
        }
        var min = verts.Count > 0 ? verts.Aggregate(Vector3.Min) : Vector3.Zero;
        var max = verts.Count > 0 ? verts.Aggregate(Vector3.Max) : Vector3.Zero;
        return new RigMesh { Verts = [.. verts], Weights = [.. weights], ShapeOf = [.. shapeOf], Shapes = shapes, Min = min, Max = max };
    }

    /// <summary>Index of the nearest vertex (brute force; hair meshes are small enough).</summary>
    /// <param name="hint">Preferred index on ties: duplicate positions (UV seams) can carry different weights,
    /// so when the meshes share vertex order the same index is the right match.</param>
    public int Nearest(Vector3 p, int hint = -1)
    {
        int best = -1; float bd = float.MaxValue;
        var v = Verts;
        for (int i = 0; i < v.Length; i++)
        {
            float d = Vector3.DistanceSquared(p, v[i]);
            if (d < bd) { bd = d; best = i; }
        }
        // 1e-3 tolerance: the same mesh re-exported drifts by ~2e-5 (KS SSE vs HDT Amor).
        float tol = MathF.Sqrt(bd) + 1e-3f;
        if (hint >= 0 && hint < v.Length && Vector3.DistanceSquared(p, v[hint]) <= tol * tol) return hint;
        return best;
    }

    public float NearestDistance(Vector3 p) => Vector3.Distance(p, Verts[Nearest(p)]);
}

/// <summary>Chooses the rig template for a non-SMP hair.</summary>
internal sealed class TemplatePicker(ScanReport report, ModSource src)
{
    private readonly Dictionary<string, RigMesh?> _cache = new(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<(HairNif Nif, string Xml)> Usable(IEnumerable<HairNif> smp)
    {
        foreach (var n in smp)
        {
            if (n.SmpXml == null || n.Excluded != null) continue;
            var xml = SmpXmlResolver.Anywhere(src, n.Mod, n.SmpXml);
            if (xml != null) yield return (n, xml);
        }
    }

    public RigMesh? Rig(HairNif n)
    {
        if (_cache.TryGetValue(n.FullPath, out var r)) return r;
        try { using var nif = Nif.Load(n.FullPath); r = RigMesh.From(nif); }
        catch { r = null; }
        return _cache[n.FullPath] = r;
    }

    public RigTemplate? Pick(HairNif target, RigMesh targetRig)
    {
        // 1. Same-filename SMP twin (e.g. KS SSE Amor -> KS HDT Amor); prefer identical vertex count.
        string file = Path.GetFileName(target.MeshPath);
        var twins = Usable(report.Nifs.Where(n => n.IsSmp &&
                        Path.GetFileName(n.MeshPath).Equals(file, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(t => t.Nif.VertexCount == target.VertexCount)
            .ThenByDescending(t => t.Nif.ModPriority ?? -1)
            .ToList();
        foreach (var t in twins)
        {
            var rig = Rig(t.Nif);
            if (rig == null) continue;
            double score = MeanNearest(targetRig, rig);
            // A same-named file can be a different mesh (Vanilla hair remake rebuilds vanilla hair). Only treat it
            // as a twin when the surfaces coincide; otherwise it competes in the nearest-shape pool below.
            if (score > TwinMaxMeanDistance) continue;
            return new RigTemplate(t.Nif, t.Xml, t.Nif.VertexCount == target.VertexCount ? "same-name twin (same vertex count)" : "same-name twin", score);
        }

        // 2. Nearest SMP hair by bounding box, refined by mean nearest-vertex distance on a sample.
        var pool = Usable(report.Nifs.Where(n => n.IsSmp && !n.IsHairline)).ToList();
        var prefiltered = pool
            .Select(t => (t.Nif, t.Xml, Rig: Rig(t.Nif)))
            .Where(t => t.Rig != null && t.Rig.Weights.Any(w => w.Any(b => !IsBaseBone(b.Bone))))
            .OrderBy(t => BoxDistance(targetRig, t.Rig!))
            .Take(12)
            .ToList();
        var best = prefiltered
            .Select(t => (t.Nif, t.Xml, Score: MeanNearest(targetRig, t.Rig!)))
            .OrderBy(t => t.Score)
            .FirstOrDefault();
        if (best.Nif == null || best.Score > MaxMeanDistance) return null;
        return new RigTemplate(best.Nif, best.Xml, "nearest shape", best.Score);
    }

    /// <summary>Mean nearest-vertex distance (game units, head space) under which a same-name file counts as a twin.</summary>
    public const double TwinMaxMeanDistance = 0.25;

    /// <summary>Beyond this mean distance no SMP hair is close enough to lend its rig.</summary>
    public const double MaxMeanDistance = 3.0;

    public static bool IsBaseBone(string bone) => bone.StartsWith("NPC ", StringComparison.Ordinal);

    private static double BoxDistance(RigMesh a, RigMesh b) =>
        Vector3.Distance(a.Min, b.Min) + Vector3.Distance(a.Max, b.Max);

    /// <summary>Mean distance from up to 512 sampled target vertices to their nearest template vertex.</summary>
    public static double MeanNearest(RigMesh target, RigMesh tpl)
    {
        int n = target.Verts.Length;
        if (n == 0 || tpl.Verts.Length == 0) return double.MaxValue;
        int step = Math.Max(1, n / 512);
        var idx = Enumerable.Range(0, (n + step - 1) / step).Select(i => i * step).ToArray();
        double sum = 0;
        object gate = new();
        Parallel.ForEach(idx, () => 0.0, (i, _, acc) => acc + tpl.NearestDistance(target.Verts[i]),
            acc => { lock (gate) sum += acc; });
        return sum / idx.Length;
    }
}

internal sealed class ConvertOptions
{
    public string OutModDir { get; set; } = null!;
    /// <summary>"meshes": meshes\&lt;dir&gt;\XML\&lt;name&gt;.xml; "skse": SKSE\Plugins\hdtSkinnedMeshConfigs\SMPHairAuto\...</summary>
    public string XmlStyle { get; set; } = "meshes";
    public bool Overwrite { get; set; }
    /// <summary>Skip the offline stress test (and its fallbacks) when rigging. Off by default: the region rig needs none.</summary>
    public bool SkipStressTest { get; set; } = true;
    /// <summary>Leave short hair (the per-strand rig, under 30 units) unconverted, except hairs listed in <see cref="AlwaysConvert"/>.</summary>
    public bool SkipShortHair { get; set; }
    /// <summary>"Mod|meshes\path" of hairs converted even when <see cref="SkipShortHair"/> is set (included by hand).</summary>
    public HashSet<string> AlwaysConvert { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// For the per-strand rig (on by default; --length-cap turns it off), the physics share of each vertex follows its distance from the head's
    /// surface (hair on the head keeps its head and spine weights, hair standing off it gets full physics) instead of the
    /// length-based cap. Only when the head surface is known.
    /// </summary>
    public bool HeadAwareShortHair { get; set; } = true;
    /// <summary>Short hair strands are measured from where they lie on the skull, not the scalp line (on by default; --no-skull-roots).</summary>
    public bool SkullRoots { get; set; } = true;
    /// <summary>
    /// A hair whose geometry (all but the outermost 1 % of vertices) lies closer to the head surface than this many units is a texture
    /// on the scalp: nothing in it can move, so it is not converted (and any output an earlier run left for it is removed). 0 turns
    /// the rule off; --scalp-only-distance sets it. Needs the head surface; without it nothing is skipped.
    /// </summary>
    public float ScalpOnlyDistance { get; set; } = 1.5f;
}

internal sealed class ConvertResult
{
    public string Source { get; set; } = "";
    public string? Output { get; set; }
    public string? Xml { get; set; }
    public string? XmlRef { get; set; }
    public string? Template { get; set; }
    public string? TemplateReason { get; set; }
    public double? TemplateScore { get; set; }
    public List<string> ShapeNames { get; set; } = [];
    public List<string> AddedNodes { get; set; } = [];
    public List<string> AddedBones { get; set; } = [];
    public List<ChainInfo>? Chains { get; set; }
    public List<string>? Notes { get; set; }
    /// <summary>Converted hairline companion NIF, if one was found.</summary>
    public string? Companion { get; set; }
    /// <summary>Largest distance (units) between a skinned rest-pose vertex and its original position.</summary>
    public double? RestPoseMaxError { get; set; }
    public List<string>? XsdErrors { get; set; }
    /// <summary>Extra parts of the head part and what was done with each.</summary>
    public List<string>? Parts { get; set; }
    /// <summary>Every NIF written for this hair (hair and converted parts).</summary>
    public List<string> Outputs { get; set; } = [];
    public List<string> PartXmls { get; set; } = [];
    /// <summary>Every output file written for this hair, in the order written (for folder-name casing in parallel runs).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> Written { get; } = [];
    /// <summary>Hidden collision shapes embedded in the NIFs.</summary>
    public List<string>? Colliders { get; set; }
    /// <summary>Collider head parts the plugin attaches to this hair.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<ColliderBuilder.ColliderNif> ColliderParts { get; set; } = [];
    public string? Error { get; set; }
    public string? Skipped { get; set; }
    /// <summary>Offline stress test per rigged shape (hair and parts with their own rig).</summary>
    public List<StressSummary> Stress { get; set; } = [];
}

internal sealed class Converter(ConvertOptions opt)
{
    public ConvertResult Convert(HairNif target, RigTemplate tpl)
    {
        var res = new ConvertResult
        {
            Source = target.FullPath,
            Template = tpl.Entry.FullPath,
            TemplateReason = tpl.Reason,
            TemplateScore = Math.Round(tpl.Score, 4),
        };

        string meshRel = target.MeshPath;                       // meshes\...\X.nif
        string outNif = Path.Combine(opt.OutModDir, meshRel);
        if (File.Exists(outNif) && !opt.Overwrite) { res.Skipped = "output exists (use --overwrite)"; res.Output = outNif; return res; }

        string dirRel = Path.GetDirectoryName(meshRel)!;         // meshes\...
        string name = Path.GetFileNameWithoutExtension(meshRel);
        string xmlRel = opt.XmlStyle == "skse"
            ? Path.Combine(@"SKSE\Plugins\hdtSkinnedMeshConfigs\SMPHairAuto", dirRel[("meshes".Length)..].Trim('\\').Replace('\\', '_') + "_" + name + ".xml")
            : Path.Combine(dirRel, "XML", name + ".xml");
        string xmlRef = @"Data\" + xmlRel;

        using var nif = Nif.Load(target.FullPath);
        using var tn = Nif.Load(tpl.Entry.FullPath);
        var tplRig = RigMesh.From(tn);

        res.AddedNodes = CopySkeleton(nif, tn);

        // Weight transfer, per target shape.
        var shapeRename = new Dictionary<string, string>();
        var sourceShapeVotes = new Dictionary<string, int[]>();
        using (var shapes = nif.GetShapes())
        {
            foreach (var shape in shapes)
            {
                using (shape)
                {
                    if (!shape.IsSkinned()) continue;
                    var added = TransferWeights(nif, shape, tn, tplRig, out var votes);
                    foreach (var b in added) if (!res.AddedBones.Contains(b)) res.AddedBones.Add(b);
                    sourceShapeVotes[shape.name.get()] = votes;
                }
            }
        }

        // Shape names: take the template's name when this is a same-name twin and the mapping is one-to-one,
        // so the template XML's per-vertex-shape entries apply unchanged.
        var targetToTpl = sourceShapeVotes.ToDictionary(kv => kv.Key, kv => tplRig.Shapes[Array.IndexOf(kv.Value, kv.Value.Max())]);
        bool oneToOne = targetToTpl.Values.Distinct().Count() == targetToTpl.Count;
        if (tpl.Reason.StartsWith("same-name twin") && oneToOne)
        {
            using var shapes = nif.GetShapes();
            foreach (var s in shapes)
                using (s)
                {
                    string cur = s.name.get();
                    if (targetToTpl.TryGetValue(cur, out var tplName) && tplName != cur
                        && !Nif.ShapeNames(nif).Contains(tplName))
                        NifFile.RenameShape(s, tplName); // static in the SWIG binding
                    shapeRename[cur] = s.name.get();
                }
        }
        foreach (var k in targetToTpl.Keys) shapeRename.TryAdd(k, k);

        // Root extra data pointing at the generated XML.
        using (var root = nif.GetRootNode())
            nif.AddStringExtraDataToNode((int)nif.GetBlockID(root), Nif.SmpExtraDataName, xmlRef);

        var xml = SmpXml.Build(tpl.XmlFile, tplRig.Shapes,
            targetToTpl.ToDictionary(kv => shapeRename[kv.Key], kv => kv.Value));

        Nif.Save(nif, outNif);
        string outXml = Path.Combine(opt.OutModDir, xmlRel);
        Directory.CreateDirectory(Path.GetDirectoryName(outXml)!);
        SmpXmlSystem.Normalize(xml).Save(outXml);

        res.Output = outNif;
        res.Xml = outXml;
        res.XmlRef = xmlRef;
        res.ShapeNames = shapeRename.Values.ToList();
        return res;
    }

    /// <summary>
    /// Recreates the template's node hierarchy (parents first) in the target: existing nodes are re-parented and
    /// take the template's local transform; missing ones (the physics bones and the chain above them) are added.
    /// </summary>
    private static List<string> CopySkeleton(NifFile nif, NifFile tn)
    {
        var added = new List<string>();
        var tplNodes = Nif.Nodes(tn);
        string? tplRoot = tplNodes.FirstOrDefault(n => n.Parent == null)?.Name;
        var byName = tplNodes.Where(n => n.Parent != null).ToDictionary(n => n.Name);
        var done = new HashSet<string>();
        using var root = nif.GetRootNode();

        void Ensure(Nif.NodeInfo n)
        {
            if (!done.Add(n.Name)) return;
            if (n.Parent != tplRoot && byName.TryGetValue(n.Parent!, out var p)) Ensure(p);
            var parent = n.Parent == tplRoot ? root : nif.FindBlockByNameNiNode(n.Parent!);
            var existing = nif.FindBlockByNameNiNode(n.Name);
            if (existing != null)
            {
                using (existing)
                {
                    nif.SetParentNode(existing, parent);
                    existing.transform = n.Local;
                }
            }
            else
            {
                using var node = nif.AddNode(n.Name, n.Local, parent);
                added.Add(n.Name);
            }
            if (!ReferenceEquals(parent, root)) parent?.Dispose();
        }

        foreach (var n in byName.Values) Ensure(n);
        return added;
    }

    /// <summary>
    /// Gives every target vertex the bone weights of its nearest template vertex, extending the shape's bone list
    /// with the template bones. Returns the bone names added. <paramref name="votes"/> counts, per template shape,
    /// how many target vertices took their weights from it.
    /// </summary>
    private static List<string> TransferWeights(NifFile nif, NiShape shape, NifFile tn, RigMesh tpl, out int[] votes)
    {
        var headVerts = Nif.HeadSpaceVerts(nif, shape);
        using var headXf = Nif.HeadXf(nif, shape);
        var oldBones = Nif.BoneNames(nif, shape);
        int nv = headVerts.Length;

        var nearest = new int[nv];
        Parallel.For(0, nv, i => nearest[i] = tpl.Nearest(headVerts[i], hint: i));
        votes = new int[tpl.Shapes.Count];
        foreach (int j in nearest) votes[tpl.ShapeOf[j]]++;

        // Bone list: existing bones first (indices preserved), then template bones that get weight.
        var bones = new List<string>(oldBones);
        var tplSkinToBone = TemplateSkinToBone(tn);
        foreach (int j in nearest)
            foreach (var (b, _) in tpl.Weights[j])
                if (!bones.Contains(b)) bones.Add(b);
        var added = bones.Skip(oldBones.Count).ToList();

        // Per-vertex weights: top 4 influences, normalised.
        var perVert = new (int Bone, float W)[nv][];
        for (int i = 0; i < nv; i++)
        {
            var w = tpl.Weights[nearest[i]]
                .Select(x => (Bone: bones.IndexOf(x.Bone), x.W))
                .Where(x => x.Bone >= 0 && x.W > 0)
                .OrderByDescending(x => x.W).Take(4).ToArray();
            if (w.Length == 0) w = [(bones.IndexOf(Nif.HeadBone) is var h and >= 0 ? h : 0, 1f)];
            float sum = w.Sum(x => x.W);
            perVert[i] = w.Select(x => (x.Bone, x.W / sum)).ToArray();
        }

        SkinWriter.Apply(nif, shape, bones,
            b => tplSkinToBone.TryGetValue(b, out var t) ? t.ComposeTransforms(headXf)
                 : throw new InvalidOperationException($"no skin-to-bone transform for '{b}'"), perVert);
        return added;
    }

    /// <summary>Per template bone: NPC Head space to bone space (skin-to-bone composed with inverse head transform).</summary>
    private static Dictionary<string, MatTransform> TemplateSkinToBone(NifFile tn)
    {
        var map = new Dictionary<string, MatTransform>();
        using var shapes = tn.GetShapes();
        foreach (var s in shapes)
            using (s)
            {
                var names = Nif.BoneNames(tn, s);
                using var headInv = Nif.HeadXf(tn, s).InverseTransform();
                for (int b = 0; b < names.Count; b++)
                {
                    if (map.ContainsKey(names[b])) continue;
                    using var xf = new MatTransform();
                    tn.GetShapeTransformSkinToBone(s, (uint)b, xf);
                    map[names[b]] = xf.ComposeTransforms(headInv); // head space -> bone
                }
            }
        return map;
    }
}

internal static class SmpXml
{
    /// <summary>
    /// Copies the template XML (bones, defaults, constraints, collision shapes). Shape entries that name a shape
    /// of the template NIF are replaced by one entry per target shape, cloned from the template shape it maps to;
    /// entries for shapes outside the template NIF (VirtualHead etc.) are kept verbatim.
    /// </summary>
    public static XDocument Build(string templateXml, IReadOnlyList<string> tplShapes, IReadOnlyDictionary<string, string> targetToTpl)
    {
        var doc = XDocument.Load(templateXml, LoadOptions.PreserveWhitespace);
        var sys = doc.Root ?? throw new InvalidDataException("empty SMP XML");
        var tplSet = new HashSet<string>(tplShapes);

        foreach (var kind in new[] { "per-vertex-shape", "per-triangle-shape" })
        {
            var entries = sys.Elements(kind).ToList();
            var own = entries.Where(e => tplSet.Contains((string?)e.Attribute("name") ?? "")).ToList();
            if (own.Count == 0) continue;
            var anchor = own[0];
            var fallback = own[0];
            var replacements = new List<XElement>();
            foreach (var (tgt, tplName) in targetToTpl)
            {
                var src = own.FirstOrDefault(e => (string?)e.Attribute("name") == tplName) ?? fallback;
                var clone = new XElement(src);
                clone.SetAttributeValue("name", tgt);
                replacements.Add(clone);
            }
            foreach (var r in replacements)
            {
                anchor.AddBeforeSelf(r);
                anchor.AddBeforeSelf(new XText("\n\t"));
            }
            foreach (var e in own)
            {
                if (e.PreviousNode is XText ws && string.IsNullOrWhiteSpace(ws.Value)) ws.Remove();
                e.Remove();
            }
        }
        return doc;
    }
}
