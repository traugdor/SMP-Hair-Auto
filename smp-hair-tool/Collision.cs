using System.Text.RegularExpressions;

namespace SmpHairTool;

/// <summary>
/// The collision meshes converted hair collides with, wired the KS Hairdos SMP way: each collider is its own
/// single-shape NIF attached as an extra head part by the plugin, and the body colliders are built in BodySlide
/// so they match the user's body.
///
/// Body colliders come from the BodySlide project shipped with the tool (BodySlide\ next to the executable), copied
/// unchanged into every output mod: sets "SMP Hair Auto - Collision N (body)", shape data
/// "ShapeData\SMP Hair Auto\&lt;body&gt;", output "meshes\SMP Hair Auto\Collision". In order: the user's BodySlide-built
/// VirtualHairCollision_N.nif from any enabled mod; else the unbuilt CBBE reference from the shipped shape data (with a
/// note to build the set); else a body collider generated from the body mesh. Male hair has its own set the same way
/// (VirtualHairCollisionMale_N, unbuilt HIMBO reference).
/// The head collider is always generated (an ellipsoid fitted to the head mesh).
/// </summary>
internal sealed class CollisionSetup
{
    public const string OutputDir = @"SMP Hair Auto\Collision";
    public const string SetPrefix = "SMP Hair Auto - Collision";
    public const string ShapeDataDir = "SMP Hair Auto";

    /// <summary>KS-compatible tags, so the same hair XML also works with KS's own collision meshes.</summary>
    public const string BodyTag = "SMPA_VirtualHairCollision";
    public const string HeadTag = "SMPA_VirtualHeadHair";

    public List<ColliderBuilder.ColliderNif> Colliders { get; } = [];
    public List<string> Notes { get; } = [];
    public List<string> Written { get; } = [];

    /// <summary>Longest strand (units) up to which the torso-and-shoulders collider (level 1) is enough.</summary>
    public const float ShortHairHang = 20f;

    /// <summary>Bind-pose global transforms of the skeleton in the load order (for comparing hair and colliders).</summary>
    public Dictionary<string, nifly.MatTransform> Skeleton { get; } = new();

    public static CollisionSetup Create(ModSource src, string outMod, ColliderBuilder generated)
    {
        var cs = new CollisionSetup();
        var skel = ColliderBuilder.Winning(src, @"actors\character\character assets female\skeleton_female.nif");
        if (skel != null) cs.LoadSkeleton(skel);
        var head = generated.WriteColliderNifs(outMod, ColliderBuilder.HeadShape).First();
        cs.HeadFile = Path.Combine(outMod, "meshes", head.MeshRel);
        cs.Colliders.Add(head with { Declaration = head.Declaration with { Tag = HeadTag, Margin = HeadMargin, Penetration = 0.01f }, File = cs.HeadFile });

        // The BodySlide collider project ships with the tool (BodySlide\ next to the executable).
        string? bundle = BundledBodySlide();
        if (bundle == null)
        {
            cs.Notes.Add("Bundled BodySlide collider set not found next to the tool: using a body collider generated from the body mesh (no BodySlide step).");
            return WithGeneratedBody(cs, generated, outMod);
        }

        cs.CopyBodySlideProject(bundle, outMod);
        cs.AddBuiltBody(src, outMod, "VirtualHairCollision", "CBBE", male: false);
        // Neither built nor shipped: the collider generated from the female body mesh.
        if (!cs.Colliders.Any(c => c.Level > 0))
        {
            cs.Notes.Add("No body collider from the BodySlide set: using one generated from the body mesh.");
            WithGeneratedBody(cs, generated, outMod);
        }
        cs.AddBuiltBody(src, outMod, "VirtualHairCollisionMale", "HIMBO", male: true);
        cs.AddUbeBody(src, outMod);
        return cs;
    }

    /// <summary>
    /// Body colliders of one sex: the user's BodySlide-built file from any enabled mod, else the unbuilt reference shipped
    /// for <paramref name="body"/>.
    /// </summary>
    private void AddBuiltBody(ModSource src, string outMod, string prefix, string body, bool male)
    {
        foreach (int level in new[] { 1, 2 })
        {
            string file = $"{prefix}_{level}.nif";
            string rel = Path.Combine(OutputDir, file);
            string dest = Path.Combine(outMod, "meshes", rel);
            // 1. Built from our BodySlide set (e.g. into a BodySlide output mod): use that, copy nothing.
            var ours = ColliderBuilder.Winning(src, rel);
            if (ours != null)
            {
                if (File.Exists(dest)) File.Delete(dest);
                Colliders.Add(Describe(ours, rel, level, male));
                continue;
            }
            // 2. Not built yet: the unbuilt reference from the bundled shape data, until the user builds the set.
            var reference = Path.Combine(outMod, @"CalienteTools\BodySlide\ShapeData", ShapeDataDir, body, file);
            if (!File.Exists(reference)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(reference, dest, overwrite: true);
            Written.Add(dest);
            Notes.Add($"{file}: not built in BodySlide yet; using the unbuilt {body} reference. Build the 'SMP Hair Auto - Collisions ({body})' group in BodySlide to fit your body.");
            Colliders.Add(Describe(dest, rel, level, male));
        }
    }

    /// <summary>UBE races' body colliders, from the user's own build of the hair colliders UBE ships (see <see cref="Ube"/>).</summary>
    private void AddUbeBody(ModSource src, string outMod)
    {
        bool races = Ube.Load(src).Ube.Count > 0;
        foreach (int level in new[] { 1, 2 })
        {
            string name = $"VirtualHairCollisionUBE_{level}";
            string rel = Path.Combine(OutputDir, name + ".nif");
            string dest = Path.Combine(outMod, "meshes", rel);
            string? built = races ? Ube.Built(src, level) : null;
            if (built == null)
            {
                if (File.Exists(dest)) File.Delete(dest);
                if (races) Notes.Add($"UBE: no built UBE hair collider of level {level} found; UBE characters use the ordinary female collider. Build UBE's KS Hairdos SMP collision {level} set in BodySlide.");
                continue;
            }
            // A copy under our own name: other bodies' builds overwrite the file at KS's path.
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(built, dest, overwrite: true);
            Written.Add(dest);
            var c = Describe(dest, rel, level, male: false);
            Colliders.Add(c with { Declaration = c.Declaration with { Shape = "SMPA_" + name }, Ube = true });
            Notes.Add($"UBE: level {level} collider taken from {built}");
        }
    }

    /// <summary>The BodySlide folder shipped with the tool (SliderSets, SliderGroups, ShapeData\SMP Hair Auto), or null.</summary>
    public static string? BundledBodySlide()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "BodySlide");
        return Directory.Exists(Path.Combine(dir, "ShapeData", ShapeDataDir)) ? dir : null;
    }

    private static CollisionSetup WithGeneratedBody(CollisionSetup cs, ColliderBuilder generated, string outMod)
    {
        var body = generated.WriteColliderNifs(outMod, ColliderBuilder.BodyShape).First();
        cs.Colliders.Add(body with { Declaration = body.Declaration with { Tag = BodyTag, Margin = 1.0f, Penetration = 0.01f }, Level = 2 });
        return cs;
    }

    private static ColliderBuilder.ColliderNif Describe(string file, string rel, int level, bool male)
    {
        using var nif = Nif.Load(file);
        using var shapes = nif.GetShapes();
        var s = shapes[0];
        // The declaration name is the collider head part's editor ID: that is the name FSMP sees in game.
        var c = new ColliderBuilder.ColliderNif(new EmbeddedCollider("SMPA_" + s.name.get(), BodyTag, 1.0f, 0.01f), rel, FemaleOnly: !male, Nif.BoneNames(nif, s), level, file, MaleOnly: male);
        foreach (var x in shapes) x.Dispose();
        return c;
    }

    private void LoadSkeleton(string path)
    {
        using var nif = Nif.Load(path);
        var nodes = Nif.Nodes(nif).ToDictionary(n => n.Name);
        nifly.MatTransform G(string name)
        {
            if (Skeleton.TryGetValue(name, out var g)) return g;
            var n = nodes[name];
            using var id = new nifly.MatTransform();
            g = n.Parent == null || !nodes.ContainsKey(n.Parent) ? id.ComposeTransforms(n.Local) : G(n.Parent).ComposeTransforms(n.Local);
            return Skeleton[name] = g;
        }
        foreach (var name in nodes.Keys) G(name);
    }

    /// <summary>Vertex positions of a shape at bind pose in skeleton space, via one of its bones.</summary>
    public System.Numerics.Vector3[]? GlobalVerts(nifly.NifFile nif, nifly.NiShape shape, string bone)
    {
        if (!Skeleton.TryGetValue(bone, out var g)) return null;
        using var stb = Nif.SkinToBone(nif, shape, bone);
        if (stb == null) return null;
        using var m = g.ComposeTransforms(stb);
        return Nif.Verts(nif, shape).Select(v => Nif.Apply(m, v)).ToArray();
    }

    private readonly Dictionary<string, System.Numerics.Vector3[]> _colliderVerts = new();
    private readonly object _load = new();

    /// <summary>Loads every collider mesh the conversion reads, so parallel conversions only read them afterwards.</summary>
    public void Warm()
    {
        foreach (var c in Colliders) ColliderVerts(c);
        HeadDistances([]);
        BodyModel.From(this);
    }

    /// <summary>
    /// Largest collider margin (up to KS's 1.0) at which almost no moving hair vertex already sits inside the
    /// margin zone at rest. KS's SMP meshes are modelled with clearance from the body; converted hair often rests
    /// on it, and hair that starts inside the margin is pushed out every frame and bounces.
    /// </summary>
    private System.Numerics.Vector3[] ColliderVerts(ColliderBuilder.ColliderNif c)
    {
        if (c.File == null) return [];
        lock (_load)
        if (!_colliderVerts.TryGetValue(c.File, out var cv))
        {
            using var nif = Nif.Load(c.File);
            using var shapes = nif.GetShapes();
            var s = shapes[0];
            cv = GlobalVerts(nif, s, "NPC Spine2 [Spn2]") ?? [];
            foreach (var x in shapes) x.Dispose();
            _colliderVerts[c.File] = cv;
            return cv;
        }
        else return cv;
    }

    /// <summary>The head collider's mesh (in the output mod), for <see cref="HeadDistances"/>.</summary>
    public string? HeadFile { get; private set; }
    private (System.Numerics.Vector3[] P, int[] T)? _head;

    /// <summary>
    /// Distance from each point (skeleton space) to the head collider's surface: how far hair stands off the head. Hair lying
    /// on the scalp, behind the ears or at the nape is within about a unit; a ponytail or braid stands off it. Null if unknown.
    /// </summary>
    public float[]? HeadDistances(System.Numerics.Vector3[] pts) => HeadSurface(pts)?.Dist;

    /// <summary>Hair this close behind the head collider's surface counts as inside it (deeper is past the open neck end).</summary>
    public const float InsideDepth = 1.0f;
    /// <summary>
    /// The head collider used to be the head mesh pushed out by this much. <see cref="HeadSurface"/> still reports distances to
    /// that older, larger surface (<c>Dist</c>), because the hug, stand-off and nape thresholds of the rigger were set against it.
    /// </summary>
    public const float LegacyHeadOffset = 0.5f;
    /// <summary>Physics weight returns to full over this distance beyond the margin (units).</summary>
    public const float ClearBlend = 0.5f;

    /// <summary>
    /// How much of its physics weight a point keeps given its signed distance to the head collider's mesh (negative = behind the
    /// surface): none when it starts inside the collider or its margin (SMP would push it out every frame), full beyond
    /// <see cref="ClearBlend"/> past the margin, smooth in between. Points deeper than <see cref="InsideDepth"/> are past the
    /// open neck end and keep theirs.
    /// </summary>
    public static float PhysicsKeep(float signed)
    {
        if (signed <= -InsideDepth) return 1f;
        float t = Math.Clamp((signed - HeadMargin) / ClearBlend, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// <see cref="HeadDistances"/> (to the legacy surface, see <see cref="LegacyHeadOffset"/>), whether each point starts inside
    /// the collider or its margin (behind the nearest triangle, its outward side by the mesh winding, within
    /// <see cref="InsideDepth"/>, or ahead of it by less than <see cref="HeadMargin"/>: SMP pushes it out every frame), and the
    /// signed distance to the collider mesh itself.
    /// </summary>
    public (float[] Dist, bool[] Inside, float[] Signed)? HeadSurface(System.Numerics.Vector3[] pts)
    {
        lock (_load)
        if (_head == null)
        {
            if (HeadFile == null || !File.Exists(HeadFile)) return null;
            using var nif = Nif.Load(HeadFile);
            using var shapes = nif.GetShapes();
            var s = shapes[0];
            var p = GlobalVerts(nif, s, Nif.BoneNames(nif, s).FirstOrDefault() ?? Nif.HeadBone);
            using var tv = new nifly.vectorTriangle();
            s.GetTriangles(tv);
            var t = new int[tv.Count * 3];
            for (int i = 0; i < tv.Count; i++) using (var x = tv[i]) { t[3 * i] = x.p1; t[3 * i + 1] = x.p2; t[3 * i + 2] = x.p3; }
            foreach (var x in shapes) x.Dispose();
            if (p == null) return null;
            _head = (p, t);
            // Outward side of the winding: the side most triangles face away from the centre.
            var centre = p.Aggregate(System.Numerics.Vector3.Zero, (a, b) => a + b) / p.Length;
            int outward = 0;
            for (int k = 0; k + 2 < t.Length; k += 3)
                if (System.Numerics.Vector3.Dot(System.Numerics.Vector3.Cross(p[t[k + 1]] - p[t[k]], p[t[k + 2]] - p[t[k]]), p[t[k]] - centre) > 0) outward++;
            _headOut = 2 * outward >= t.Length / 3 ? 1f : -1f;
        }
        var (hp, ht) = _head.Value;
        float sign = _headOut;
        var d = new float[pts.Length];
        var inside = new bool[pts.Length];
        var signed = new float[pts.Length];
        Parallel.For(0, pts.Length, i =>
        {
            float best = float.MaxValue;
            int bk = 0;
            System.Numerics.Vector3 bq = default;
            for (int k = 0; k + 2 < ht.Length; k += 3)
            {
                var q = ClosestOnTriangle(pts[i], hp[ht[k]], hp[ht[k + 1]], hp[ht[k + 2]]);
                float x = System.Numerics.Vector3.DistanceSquared(pts[i], q);
                if (x < best) { best = x; bk = k; bq = q; }
            }
            float skin = MathF.Sqrt(best);
            var n = System.Numerics.Vector3.Cross(hp[ht[bk + 1]] - hp[ht[bk]], hp[ht[bk + 2]] - hp[ht[bk]]) * sign;
            float s = System.Numerics.Vector3.Dot(pts[i] - bq, n) < 0 ? -skin : skin;
            signed[i] = s;
            d[i] = MathF.Abs(s - LegacyHeadOffset);
            inside[i] = s < HeadMargin && s > -InsideDepth;
        });
        return (d, inside, signed);
    }
    private float _headOut = 1f;

    /// <summary>Closest point to p on triangle abc (Ericson, Real-Time Collision Detection 5.1.5).</summary>
    private static System.Numerics.Vector3 ClosestOnTriangle(System.Numerics.Vector3 p, System.Numerics.Vector3 a, System.Numerics.Vector3 b, System.Numerics.Vector3 c)
    {
        var ab = b - a; var ac = c - a; var ap = p - a;
        float d1 = System.Numerics.Vector3.Dot(ab, ap), d2 = System.Numerics.Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) return a;
        var bp = p - b; float d3 = System.Numerics.Vector3.Dot(ab, bp), d4 = System.Numerics.Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) return b;
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) return a + ab * (d1 / (d1 - d3));
        var cp = p - c; float d5 = System.Numerics.Vector3.Dot(ab, cp), d6 = System.Numerics.Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) return c;
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) return a + ac * (d2 / (d2 - d6));
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) return b + (c - b) * ((d4 - d3) / (d4 - d3 + (d5 - d6)));
        float den = 1 / (va + vb + vc);
        return a + ab * (vb * den) + ac * (vc * den);
    }

    /// <summary>Distance from each point (skeleton space) to the widest body collider's nearest vertex; null if unknown.</summary>
    public float[]? BodyDistances(System.Numerics.Vector3[] pts)
    {
        var c = Colliders.Where(x => x.Level > 0 && x.File != null).OrderByDescending(x => x.Level).FirstOrDefault();
        if (c == null) return null;
        var cv = ColliderVerts(c);
        if (cv.Length == 0) return null;
        var d = new float[pts.Length];
        Parallel.For(0, pts.Length, i =>
        {
            float best = float.MaxValue;
            foreach (var q in cv) { float x = System.Numerics.Vector3.DistanceSquared(pts[i], q); if (x < best) best = x; }
            d[i] = MathF.Sqrt(best);
        });
        return d;
    }

    /// <summary>
    /// Margin of the head and neck collider, the same for every hair: the collider is the head mesh at skin level, and hair that
    /// would start inside it or its margin has its physics weight cleared instead (<see cref="PhysicsKeep"/>).
    /// </summary>
    public const float HeadMargin = 0.25f;

    public float FitMargin(ColliderBuilder.ColliderNif c, System.Numerics.Vector3[] hairGlobal, float[] physWeight, out string why, float max = 1.0f)
    {
        why = "";
        var cv = ColliderVerts(c);
        if (cv.Length == 0) return c.Declaration.Margin;
        var moving = Enumerable.Range(0, hairGlobal.Length).Where(i => physWeight[i] > 0.3f).ToArray();
        if (moving.Length == 0) return c.Declaration.Margin;
        var d = new float[moving.Length];
        // The head and neck collider: moving hair that starts inside it (behind its surface) is reported; no margin helps it.
        // The margin itself is still fitted by the nearest collider vertex, as before.
        var surf = c.Level == 0 && c.File != null && c.File.Equals(HeadFile, StringComparison.OrdinalIgnoreCase)
            ? HeadSurface(moving.Select(i => hairGlobal[i]).ToArray()) : null;
        int nIn = surf?.Inside.Count(x => x) ?? 0;
        string insideNote = nIn > 0 ? $"; {nIn} moving vertices start inside it" : "";
        Parallel.For(0, moving.Length, k =>
        {
            var p = hairGlobal[moving[k]]; float best = float.MaxValue;
            foreach (var q in cv) { float x = System.Numerics.Vector3.DistanceSquared(p, q); if (x < best) best = x; }
            d[k] = MathF.Sqrt(best);
        });
        foreach (var m in new[] { 1.0f, 0.75f, 0.5f, 0.35f, 0.25f, 0.15f }.Where(x => x <= max))
        {
            double inside = d.Count(x => x < m) / (double)d.Length;
            if (inside <= 0.005) { why = $"{inside:P1} of moving hair within {m}{insideNote}"; return m; }
        }
        why = $"{d.Count(x => x < 0.15f) / (double)d.Length:P1} of moving hair within 0.15 even so{insideNote}";
        return 0.15f;
    }

    /// <summary>Head collider plus one body collider per sex: level 1 (torso, shoulders) for short hair, level 2 (+arms, pelvis, thighs) otherwise.</summary>
    public List<ColliderBuilder.ColliderNif> For(float longestHang)
    {
        int level = longestHang <= ShortHairHang ? 1 : 2;
        var bodies = Colliders.Where(c => c.Level > 0).GroupBy(c => (c.MaleOnly, c.Ube)).Select(g => g.OrderBy(c => Math.Abs(c.Level - level)).First());
        return Colliders.Where(c => c.Level == 0).Concat(bodies).ToList();
    }

    /// <summary>Copies the bundled slider sets, groups and shape data into the output mod, unchanged.</summary>
    private void CopyBodySlideProject(string bundle, string outMod)
    {
        string dst = Path.Combine(outMod, @"CalienteTools\BodySlide");
        foreach (var f in Directory.EnumerateFiles(bundle, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(dst, Path.GetRelativePath(bundle, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target, overwrite: true);
            if (!f.EndsWith(".osd", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".nif", StringComparison.OrdinalIgnoreCase)) Written.Add(target);
        }
    }
}
