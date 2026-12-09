using nifly;
using Vector3 = System.Numerics.Vector3;

namespace SmpHairTool;

/// <summary>A collision mesh embedded in a hair NIF and how the XML should declare it.</summary>
internal sealed record EmbeddedCollider(string Shape, string Tag, float Margin, float Penetration);

/// <summary>
/// Builds hidden collision meshes inside each converted hair NIF, so collisions need nothing outside the hair:
/// no KS virtual meshes, no SMP body, no BodySlide rerun. The body collider is the upper body of the female body
/// mesh that wins in the load order (whatever BodySlide built), inflated slightly so strands rest on the skin; the
/// head collider is an ellipsoid fitted to the head mesh. Shapes without a shader are not rendered (KS's
/// VirtualHead/VirtualHairCollision meshes work the same way). Falls back to default ellipsoids if no body or
/// head mesh is found.
/// </summary>
internal sealed class ColliderBuilder : IDisposable
{
    public const string BodyShape = "SMPA_BodyCollider";
    public const string HeadShape = "SMPA_HeadCollider";
    /// <summary>
    /// The head part of a collider for male characters. A head part is either female or male (KS's VirtualHead is female
    /// only), so a collider both sexes use is two head parts on the same NIF: the female one named by its shape, this one.
    /// </summary>
    public static string MaleShape(string shape) => shape + "Male";
    public const string BodyTag = "SMPA_Body";
    public const string HeadTag = "SMPA_Head";

    /// <summary>Skeleton bones whose skin can be touched by hair. Arms below the elbow, legs and hands are dropped.</summary>
    private static readonly string[] UpperBody =
    [
        "NPC Spine [Spn0]", "NPC Spine1 [Spn1]", "NPC Spine2 [Spn2]", "NPC Neck [Neck]", "NPC Pelvis [Pelv]",
        "NPC L Clavicle [LClv]", "NPC R Clavicle [RClv]", "NPC L UpperArm [LUar]", "NPC R UpperArm [RUar]",
        "NPC L UpperarmTwist1 [LUt1]", "NPC R UpperarmTwist1 [RUt1]", "NPC L UpperarmTwist2 [LUt2]", "NPC R UpperarmTwist2 [RUt2]",
    ];

    public float BodyInflate { get; set; } = 0.4f;
    /// <summary>The head collider mesh sits at skin level (the head mesh itself, not pushed out): one collider for every hair.</summary>
    public float HeadInflate { get; set; } = 0f;
    /// <summary>The fallback ellipsoid (no usable head mesh) only approximates the head, so it keeps a cushion.</summary>
    public float EllipsoidInflate { get; set; } = 0.5f;
    /// <summary>Grid cell (units) for simplifying the body collider.</summary>
    public float BodyCell { get; set; } = 1.5f;
    public int BodyColliderVertices { get; private set; }
    public string? BodySource { get; }
    public string? HeadSource { get; }

    private readonly NifFile? _body;
    private readonly string? _bodyShapeName;
    private readonly (Vector3 Center, Vector3 Radii) _headEllipsoid;
    /// <summary>
    /// Generated colliders are built once in a scratch SSE NIF and cloned into each hair: creating geometry
    /// directly in an older NiTriShape-based hair NIF leaves nifly's skin reference unusable.
    /// </summary>
    private readonly NifFile _generated = new();
    private readonly bool _hasBody;
    /// <summary>Node names of the skeleton in the load order; collider weights only use bones that exist there.</summary>
    private readonly HashSet<string>? _skeletonBones;
    /// <summary>Bind-pose global transforms of the skeleton's nodes (body space).</summary>
    private readonly Dictionary<string, MatTransform>? _skeleton;

    public ColliderBuilder(ModSource src, bool male = false, string? bodyOverride = null)
    {
        string bodyRel = male ? @"actors\character\character assets\malebody_1.nif" : @"actors\character\character assets\femalebody_1.nif";
        string headRel = male ? @"actors\character\character assets\malehead.nif" : @"actors\character\character assets\femalehead.nif";
        BodySource = bodyOverride ?? Winning(src, bodyRel);
        string? skel = Winning(src, male ? @"actors\character\character assets\skeleton.nif" : @"actors\character\character assets female\skeleton_female.nif");
        if (skel != null)
        {
            using var sk = Nif.Load(skel);
            var nodes = Nif.Nodes(sk).ToDictionary(n => n.Name);
            _skeletonBones = nodes.Keys.ToHashSet();
            _skeleton = new();
            MatTransform G(string name)
            {
                if (_skeleton.TryGetValue(name, out var g)) return g;
                var n = nodes[name];
                using var id = new MatTransform();
                g = n.Parent == null || !nodes.ContainsKey(n.Parent) ? id.ComposeTransforms(n.Local) : G(n.Parent).ComposeTransforms(n.Local);
                return _skeleton[name] = g;
            }
            foreach (var name in nodes.Keys) G(name);
        }
        HeadSource = Winning(src, headRel);

        if (BodySource != null)
        {
            _body = Nif.Load(BodySource);
            using var shapes = _body.GetShapes();
            _bodyShapeName = shapes.Where(s => s.IsSkinned()).OrderByDescending(s => s.GetNumVertices()).FirstOrDefault()?.name.get();
            foreach (var s in shapes) s.Dispose();
        }
        _headEllipsoid = HeadSource != null ? FitHead(HeadSource) : (new Vector3(0, 1.5f, 5.5f), new Vector3(8.5f, 10.5f, 10.5f));

        using (var ver = NiVersion.getSSE()) _generated.Create(ver);
        EmbedEllipsoid(_generated, HeadShape, Nif.HeadBone, _headEllipsoid.Center, _headEllipsoid.Radii + new Vector3(EllipsoidInflate));
        _hasBody = _bodyShapeName != null && BuildBodyCollider();
        if (!_hasBody)
            _hasBody = EmbedEllipsoid(_generated, BodyShape, "NPC Spine2 [Spn2]", new Vector3(0, -2f, -22f), new Vector3(14f, 9f, 15f));
    }

    /// <summary>The file a mod manager would deploy for meshes\&lt;rel&gt;: the highest-priority enabled mod that has it.</summary>
    public static string? Winning(ModSource src, string meshRel) => src.Mods
        .Where(m => m.Enabled != false)
        .OrderByDescending(m => m.Priority ?? -1)
        .Select(m => Path.Combine(m.Dir, "meshes", meshRel))
        .FirstOrDefault(File.Exists);

    /// <summary>Adds the colliders to <paramref name="nif"/> (used to build the standalone collider NIFs).</summary>
    public List<EmbeddedCollider> Embed(NifFile nif)
    {
        var list = new List<EmbeddedCollider>();
        if (_hasBody && CloneGenerated(nif, BodyShape)) list.Add(new(BodyShape, BodyTag, 0.5f, 1f));
        if (CloneGenerated(nif, HeadShape)) list.Add(new(HeadShape, HeadTag, 0.2f, 1f));
        return list;
    }

    private bool CloneGenerated(NifFile nif, string name)
    {
        using var shapes = _generated.GetShapes();
        var src = shapes.FirstOrDefault(s => s.name.get() == name);
        if (src == null) return false;
        using var clone = nif.CloneShape(src, name, _generated);
        foreach (var s in shapes) s.Dispose();
        return clone != null;
    }

    /// <summary>
    /// Upper body of the body mesh (vertices whose dominant bone is torso, shoulder, upper arm, breast, belly or
    /// butt), inflated along the normals and simplified by vertex clustering into a light collision mesh that
    /// keeps the body's own skinning. Built once into the scratch NIF.
    /// </summary>
    private bool BuildBodyCollider()
    {
        using var shapes = _body!.GetShapes();
        var src = shapes.First(s => s.name.get() == _bodyShapeName);
        var bones = Nif.BoneNames(_body, src);
        var verts = Nif.Verts(_body, src);
        var w = Nif.Weights(_body, src);
        using var nrm = _body.GetNormalsForShape(src);
        using var tv = new vectorTriangle();
        src.GetTriangles(tv);
        var tris = tv.Select(t => { using (t) return (t.p1, t.p2, t.p3); }).ToList();

        bool Keep(string b) => (_skeletonBones == null || _skeletonBones.Contains(b)) &&
            (UpperBody.Contains(b) || b.Contains("Breast") || b.Contains("Butt") || b.Contains("Belly") || b.Contains("Back"));
        var keep = new bool[verts.Length];
        for (int i = 0; i < verts.Length; i++)
        {
            var top = w[i].OrderByDescending(x => x.W).FirstOrDefault();
            keep[i] = w[i].Count > 0 && top.Bone < bones.Count && Keep(bones[top.Bone]);
        }

        // Inflate, then cluster on a grid: one vertex per occupied cell, positions and weights averaged.
        var pos = new Vector3[verts.Length];
        for (int i = 0; i < verts.Length; i++)
        {
            var n = nrm != null && i < nrm.Count ? Vec(nrm[i]) : Vector3.Zero;
            pos[i] = verts[i] + n * BodyInflate;
        }
        var cellOf = new int[verts.Length];
        var cells = new Dictionary<(int, int, int), int>();
        var sumPos = new List<Vector3>();
        var sumW = new List<Dictionary<int, float>>();
        var count = new List<int>();
        for (int i = 0; i < verts.Length; i++)
        {
            if (!keep[i]) { cellOf[i] = -1; continue; }
            var key = ((int)MathF.Floor(pos[i].X / BodyCell), (int)MathF.Floor(pos[i].Y / BodyCell), (int)MathF.Floor(pos[i].Z / BodyCell));
            if (!cells.TryGetValue(key, out int c)) { c = cells[key] = sumPos.Count; sumPos.Add(Vector3.Zero); sumW.Add([]); count.Add(0); }
            cellOf[i] = c;
            sumPos[c] += pos[i]; count[c]++;
            // Only standard upper-body bones: genital/anus helpers may not exist in every skeleton.
            var useful = w[i].Where(x => x.Bone < bones.Count && Keep(bones[x.Bone])).ToList();
            foreach (var (b, x) in useful.Count > 0 ? useful : w[i]) sumW[c][b] = sumW[c].GetValueOrDefault(b) + x;
        }
        var newPos = sumPos.Select((p, c) => p / count[c]).ToArray();
        var newTris = new HashSet<(int, int, int)>();
        foreach (var (a, b, c) in tris)
        {
            int x = cellOf[a], y = cellOf[b], z = cellOf[c];
            if (x < 0 || y < 0 || z < 0 || x == y || y == z || x == z) continue;
            // Canonical rotation keeps winding while removing duplicates.
            var t = x < y && x < z ? (x, y, z) : y < z ? (y, z, x) : (z, x, y);
            newTris.Add(t);
        }
        var usedBones = sumW.SelectMany(d => d.Keys).Distinct().OrderBy(b => b).ToList();
        var perVert = sumW.Select(d =>
        {
            var top = d.OrderByDescending(kv => kv.Value).Take(4).ToArray();
            float s = top.Sum(kv => kv.Value);
            return top.Select(kv => (usedBones.IndexOf(kv.Key), kv.Value / s)).ToArray();
        }).ToArray();

        var skinToBone = new Dictionary<string, MatTransform>();
        foreach (int b in usedBones)
        {
            var xf = new MatTransform();
            _body.GetShapeTransformSkinToBone(src, (uint)b, xf);
            skinToBone[bones[b]] = xf;
        }
        foreach (var s in shapes) s.Dispose();

        using var vv = new vectorVector3(newPos.Select(p => new nifly.Vector3(p.X, p.Y, p.Z)));
        using var tv2 = new vectorTriangle(newTris.Select(t => new Triangle((ushort)t.Item1, (ushort)t.Item2, (ushort)t.Item3)));
        using var uv = new vectorVector2(newPos.Select(_ => new Vector2(0, 0)));
        using var shape = _generated.CreateShapeFromData(BodyShape, vv, tv2, uv);
        if (shape == null) return false;
        _generated.DeleteShader(shape);
        _generated.CreateSkinning(shape);
        using (var root = _generated.GetRootNode())
            foreach (var (name, xf) in skinToBone)
                if (_generated.FindBlockByNameNiNode(name) == null)
                    using (var inv = xf.InverseTransform()) using (_generated.AddNode(name, inv, root)) { }
        var names = usedBones.Select(b => bones[b]).ToList();
        SkinWriter.Apply(_generated, shape, names, n =>
        {
            var copy = new MatTransform();
            return copy.ComposeTransforms(skinToBone[n]);
        }, perVert);
        BodyColliderVertices = newPos.Length;
        foreach (var xf in skinToBone.Values) xf.Dispose();
        return true;
    }

    private static Vector3 Vec(nifly.Vector3 v) { using (v) return new Vector3(v.x, v.y, v.z); }
    /// <summary>A low-poly ellipsoid skinned 100% to one bone; positions given in head space.</summary>
    private static bool EmbedEllipsoid(NifFile nif, string name, string bone, Vector3 center, Vector3 radii)
    {
        // Bind the bone's frame: head space for the head; for the body fallback, Spine2 sits ~(0,-4.4,-29.1) below the head.
        var boneOrigin = bone == Nif.HeadBone ? Vector3.Zero : new Vector3(0, -4.4f, -29.1f);
        const int rings = 10, segs = 16;
        var pts = new List<Vector3>();
        var tris = new List<(int, int, int)>();
        pts.Add(center + new Vector3(0, 0, radii.Z));
        for (int r = 1; r < rings; r++)
        {
            double phi = Math.PI * r / rings;
            for (int s = 0; s < segs; s++)
            {
                double th = 2 * Math.PI * s / segs;
                pts.Add(center + new Vector3((float)(radii.X * Math.Sin(phi) * Math.Cos(th)), (float)(radii.Y * Math.Sin(phi) * Math.Sin(th)), (float)(radii.Z * Math.Cos(phi))));
            }
        }
        pts.Add(center - new Vector3(0, 0, radii.Z));
        int Ring(int r, int s) => 1 + (r - 1) * segs + (s % segs);
        for (int s = 0; s < segs; s++) tris.Add((0, Ring(1, s + 1), Ring(1, s)));
        for (int r = 1; r < rings - 1; r++)
            for (int s = 0; s < segs; s++)
            {
                tris.Add((Ring(r, s), Ring(r, s + 1), Ring(r + 1, s)));
                tris.Add((Ring(r, s + 1), Ring(r + 1, s + 1), Ring(r + 1, s)));
            }
        int last = pts.Count - 1;
        for (int s = 0; s < segs; s++) tris.Add((last, Ring(rings - 1, s), Ring(rings - 1, s + 1)));

        // Skin space = head space for these generated shapes.
        using var vv = new vectorVector3(pts.Select(p => new nifly.Vector3(p.X, p.Y, p.Z)));
        // Wound so normals face outward: FSMP pushes hair out along the triangle normal.
        using var tv = new vectorTriangle(tris.Select(t => new Triangle((ushort)t.Item1, (ushort)t.Item3, (ushort)t.Item2)));
        using var uv = new vectorVector2(pts.Select(_ => new Vector2(0, 0)));
        using var nv = new vectorVector3(pts.Select(p => { var d = System.Numerics.Vector3.Normalize(p - center); return new nifly.Vector3(d.X, d.Y, d.Z); }));
        using var shape = nif.CreateShapeFromData(name, vv, tv, uv, nv);
        if (shape == null) return false;
        nif.DeleteShader(shape);
        nif.CreateSkinning(shape);

        using var node = nif.FindBlockByNameNiNode(bone);
        if (node == null)
        {
            using var root = nif.GetRootNode();
            using var t = new MatTransform();
            using var o = new nifly.Vector3(boneOrigin.X, boneOrigin.Y, boneOrigin.Z);
            t.translation = o;
            using var added = nif.AddNode(bone, t, root);
        }
        var perVert = pts.Select(_ => new[] { (0, 1f) }).ToArray();
        SkinWriter.Apply(nif, shape, [bone], _ =>
        {
            var t = new MatTransform();
            using var o = new nifly.Vector3(-boneOrigin.X, -boneOrigin.Y, -boneOrigin.Z);
            t.translation = o;
            return t;
        }, perVert);
        return true;
    }

    /// <summary>Ellipsoid around the cranium of the head mesh, in head space (vertices above the jaw).</summary>
    private static (Vector3, Vector3) FitHead(string headNif)
    {
        using var nif = Nif.Load(headNif);
        using var shapes = nif.GetShapes();
        var best = shapes.Where(s => s.IsSkinned() && Nif.BoneNames(nif, s).Contains(Nif.HeadBone))
                         .OrderByDescending(s => s.GetNumVertices()).FirstOrDefault();
        var hv = best != null ? Nif.HeadSpaceVerts(nif, best) : [];
        foreach (var s in shapes) s.Dispose();
        var pts = hv.Where(p => p.Z > -1f).ToArray();
        if (pts.Length < 50) return (new Vector3(0, 1.5f, 5.5f), new Vector3(8.5f, 10.5f, 10.5f));
        var min = pts.Aggregate(Vector3.Min); var max = pts.Aggregate(Vector3.Max);
        var c = (min + max) / 2;
        var r = (max - min) / 2;
        // The face sticks out at the front; the cranium is what hair hangs around, so trim the front a little.
        return (c - new Vector3(0, r.Y * 0.08f, 0), new Vector3(r.X, r.Y * 0.92f, r.Z));
    }

    /// <summary>Where the collider NIFs go inside the output mod (relative to meshes\).</summary>
    public const string ColliderDir = @"SMP Hair Auto\Colliders";

    /// <param name="Level">0 = head; 1..4 = body coverage (KS levels: 1 torso+shoulders, 2 +arms/pelvis/thighs, 4 full body).</param>
    public sealed record ColliderNif(EmbeddedCollider Declaration, string MeshRel, bool FemaleOnly, List<string> Bones, int Level = 0, string? File = null, bool MaleOnly = false, bool Ube = false)
    {
        /// <summary>A collider made for one sex only goes on that sex; the head collider fits both.</summary>
        public bool Fits(bool female) => female ? !MaleOnly : !FemaleOnly;
    }

    /// <summary>
    /// Writes each collider as its own single-shape NIF. Head parts attach exactly one shape per NIF, so the
    /// colliders must be separate head parts, as KS does with VirtualHead / VirtualHairCollision_N.
    /// </summary>
    public List<ColliderNif> WriteColliderNifs(string outMod, string? only = null)
    {
        var result = new List<ColliderNif>();
        foreach (var (shape, tag, margin, femaleOnly) in new[] { (BodyShape, BodyTag, 0.5f, BodySource != null), (HeadShape, HeadTag, 0.2f, false) })
        {
            if (only != null && shape != only) continue;
            // Head parts are BSDynamicTriShape and nifly cannot convert a generated BSTriShape, so the head collider
            // is the (BSDynamicTriShape) head mesh itself, inflated. The generated ellipsoid is only a fallback.
            using var nif = shape == HeadShape && HeadSource != null ? HeadCollider() ?? NewNif() : NewNif();
            bool built;
            using (var have = nif.GetShapes()) built = have.Count > 0;
            if (!built && !CloneGenerated(nif, shape)) continue;
            var bones = new List<string>();
            using (var shapes = nif.GetShapes()) foreach (var s in shapes) using (s) bones.AddRange(Nif.BoneNames(nif, s));
            string rel = Path.Combine(ColliderDir, shape + ".nif");
            Nif.Save(nif, Path.Combine(outMod, "meshes", rel));
            result.Add(new ColliderNif(new EmbeddedCollider(shape, tag, margin, 1f), rel, femaleOnly, bones.Distinct().ToList()));
        }
        return result;
    }

    /// <summary>The skeleton chain from the root to the head, as the head/neck collider declares it (body space, like KS's VirtualHead).</summary>
    private static readonly string[] HeadChain =
        ["NPC", "NPC Root [Root]", "NPC COM [COM ]", "NPC Spine [Spn0]", "NPC Spine1 [Spn1]", "NPC Spine2 [Spn2]", "NPC Neck [Neck]", Nif.HeadBone];
    public const string NeckBone = "NPC Neck [Neck]";

    /// <summary>
    /// The head and neck collider, built like the colliders the game attaches (KS's VirtualHead, BodySlide's collision
    /// sets): a plain skin instance, the skeleton chain NPC .. Spine2, Neck, Head as nodes, and vertices in body space.
    /// The shape is the head mesh from the load order (skull, face and neck down to the collar), pushed out along its normals;
    /// the neck is weighted to the neck bone so it bends with the neck (head at the skull, Spine2 at the collar).
    /// </summary>
    private bool BuildHeadNeck(NifFile nif)
    {
        if (_skeleton == null || HeadChain.Any(b => !_skeleton.ContainsKey(b))) return false;
        using var headNif = Nif.Load(HeadSource!);
        using var shapes = headNif.GetShapes();
        var src = shapes.Where(s => s.IsSkinned() && Nif.BoneNames(headNif, s).Contains(Nif.HeadBone))
                        .OrderByDescending(s => s.GetNumVertices()).FirstOrDefault();
        if (src == null) return false;
        var hv = Nif.HeadSpaceVerts(headNif, src);
        var tris = new List<(int, int, int)>();
        using (var tv = new vectorTriangle())
        {
            src.GetTriangles(tv);
            foreach (var t in tv) using (t) tris.Add((t.p1, t.p2, t.p3));
        }

        // Push out along the face normals (head meshes carry model-space normal maps, not vertex normals).
        var nrm = new Vector3[hv.Length];
        foreach (var (a, b, c) in tris) { var fn = Vector3.Cross(hv[b] - hv[a], hv[c] - hv[a]); nrm[a] += fn; nrm[b] += fn; nrm[c] += fn; }
        var centre = hv.Aggregate(Vector3.Zero, (x, y) => x + y) / hv.Length;
        int outward = Enumerable.Range(0, hv.Length).Count(i => Vector3.Dot(nrm[i], hv[i] - centre) > 0);
        float sign = outward >= hv.Length / 2 ? 1f : -1f;
        var hs = hv.Select((p, i) => nrm[i].LengthSquared() > 0 ? p + Vector3.Normalize(nrm[i]) * sign * HeadInflate : p).ToArray();
        // Body space: the head bone's bind transform.
        var gv = hs.Select(p => Nif.Apply(_skeleton[Nif.HeadBone], p)).ToArray();

        // The head mesh's own shape (a BSDynamicTriShape, which head parts must be; nifly cannot make one from scratch).
        using var shape = nif.CloneShape(src, HeadShape, headNif);
        foreach (var s in shapes) s.Dispose();
        if (shape == null) return false;
        nif.DeleteShader(shape);
        nif.RemoveAlphaProperty(shape);

        // Nodes: the skeleton chain, each relative to the previous one; the clone's own bone nodes are reused.
        nifly.NiNode? parent = null;
        string? prev = null;
        foreach (var b in HeadChain)
        {
            using var local = prev == null ? _skeleton[b].ComposeTransforms(new MatTransform()) : _skeleton[prev].InverseTransform().ComposeTransforms(_skeleton[b]);
            var node = nif.FindBlockByNameNiNode(b);
            if (node == null) node = parent == null ? nif.AddNode(b, local) : nif.AddNode(b, local, parent);
            else
            {
                if (parent != null) nif.SetParentNode(node, parent);
                nif.SetNodeTransformToParent(b, local);
            }
            parent?.Dispose();
            parent = node;
            prev = b;
        }
        parent?.Dispose();

        // Vertices in body space; every bone's skin transform is its inverse bind transform.
        using (var v = new vectorVector3(gv.Select(p => new nifly.Vector3(p.X, p.Y, p.Z)))) nif.SetVertsForShape(shape, v);
        using (var id = new MatTransform()) nif.SetShapeTransformGlobalToSkin(shape, id);
        var old = Nif.BoneNames(nif, shape);
        // A custom head (a creature or SMP head) may carry bones the skeleton lacks (MouthL, ...): none of them keeps any weight
        // below (the collider moves with Head, Neck and Spine2 only), so they get the head bone's transform.
        var missing = old.Where(b => !_skeleton.ContainsKey(b)).ToList();
        if (missing.Count > 0)
            Notes.Add($"head mesh {HeadSource}: bones not in the skeleton ({string.Join(", ", missing.Take(6))}{(missing.Count > 6 ? ", ..." : "")}) were ignored for the head collider");
        for (int k = 0; k < old.Count; k++)
            using (var inv = (_skeleton.TryGetValue(old[k], out var g) ? g : _skeleton[Nif.HeadBone]).InverseTransform())
                nif.SetShapeTransformSkinToBone(shape, (uint)k, inv);

        // Weights along the neck: head above the skull base, the neck bone down the neck, Spine2 at the collar. The face and
        // jaw (in front of the neck) stay on the head.
        float neckDrop = _skeleton[Nif.HeadBone].translation.z - _skeleton[NeckBone].translation.z;
        var bones = old.Concat(new[] { Nif.HeadBone, NeckBone, "NPC Spine2 [Spn2]" }).Distinct().ToList();
        int iHead = bones.IndexOf(Nif.HeadBone), iNeck = bones.IndexOf(NeckBone), iSpine = bones.IndexOf("NPC Spine2 [Spn2]");
        var perVert = hv.Select(p =>
        {
            float s = -p.Z;                                    // below the head bone (head space)
            bool front = p.Y > 3f;                             // chin and jaw
            if (front || s <= 1f) return new[] { (iHead, 1f) };
            if (s <= neckDrop)
            {
                float f = Rigger.Smooth(1f, neckDrop, s);
                return f <= 0 ? [(iHead, 1f)] : f >= 1 ? [(iNeck, 1f)] : new[] { (iHead, 1 - f), (iNeck, f) };
            }
            float g = 0.6f * Rigger.Smooth(neckDrop, neckDrop + 4f, s);
            return g <= 0 ? [(iNeck, 1f)] : new[] { (iNeck, 1 - g), (iSpine, g) };
        }).ToArray();
        SkinWriter.Apply(nif, shape, bones, b => _skeleton[b].InverseTransform(), perVert);
        // Like KS's VirtualHead and BodySlide's collision sets: the shape at the origin (its vertices are in body space), one
        // body partition (32) instead of the head mesh's head/ear partitions, and vertex normals.
        using (var id = new MatTransform()) shape.transform = id;
        using (var parts = new NiVectorBSDismemberSkinInstancePartitionInfo())
        {
            var info = new BSDismemberSkinInstance.PartitionInfo { flags = PartitionFlags.PF_EDITOR_VISIBLE, partID = 32 };
            parts.push_back(info);
            using var triParts = new vectorint(Enumerable.Repeat(0, tris.Count));
            nif.SetShapePartitions(shape, parts, triParts, true);
        }
        nif.CalcNormalsForShape(shape);
        nif.CalcTangentsForShape(shape);
        // BSDynamicTriShape renders from its dynamic vertex buffer: rebuild it from the moved vertices.
        using (var dyn = Nif.Block<BSDynamicTriShape>(nif, nif.GetBlockID(shape))) dyn?.CalcDynamicData();
        return true;
    }

    /// <summary>Notes about the colliders (an unusual head mesh, a fallback taken), for the log and the report.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>
    /// The head and neck collider from the head mesh; an unusual head mesh that cannot be used falls back to the inflated head,
    /// then to the generated ellipsoid, with a note instead of stopping the conversion.
    /// </summary>
    private NifFile? HeadCollider()
    {
        // Each attempt starts from a new file, so a failed one leaves nothing behind.
        foreach (var (build, what) in new (Func<NifFile, bool>, string)[] { (BuildHeadNeck, "the head and neck collider"), (CloneInflatedHead, "the plain head shape") })
        {
            var nif = NewNif();
            try { if (build(nif)) return nif; }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or IOException or ArgumentException or NullReferenceException)
            { Notes.Add($"head mesh {HeadSource} could not be used for {what} ({ex.GetType().Name}: {ex.Message})"); }
            nif.Dispose();
        }
        Notes.Add("using a generated head shape for the head collider");
        return null;
    }

    private static NifFile NewNif()
    {
        var nif = new NifFile();
        using (var ver = NiVersion.getSSE()) nif.Create(ver);
        return nif;
    }

    /// <summary>The head mesh from the load order, shader removed and pushed out along its normals.</summary>
    private bool CloneInflatedHead(NifFile nif)
    {
        using var head = Nif.Load(HeadSource!);
        using var shapes = head.GetShapes();
        var src = shapes.Where(s => s.IsSkinned() && Nif.BoneNames(head, s).Contains(Nif.HeadBone))
                        .OrderByDescending(s => s.GetNumVertices()).FirstOrDefault();
        if (src == null) return false;
        using var clone = nif.CloneShape(src, HeadShape, head);
        foreach (var s in shapes) s.Dispose();
        if (clone == null) return false;
        // Head meshes use model-space normal maps, so there are no vertex normals: derive them from the faces.
        var pos = Nif.Verts(nif, clone);
        var nrm = new Vector3[pos.Length];
        using (var tv = new vectorTriangle())
        {
            clone.GetTriangles(tv);
            foreach (var t in tv)
                using (t)
                {
                    var fn = Vector3.Cross(pos[t.p2] - pos[t.p1], pos[t.p3] - pos[t.p1]);
                    nrm[t.p1] += fn; nrm[t.p2] += fn; nrm[t.p3] += fn;
                }
        }
        var centre = pos.Aggregate(Vector3.Zero, (a, b) => a + b) / Math.Max(1, pos.Length);
        // Winding decides the sign; flip if most normals point inward.
        int outward = Enumerable.Range(0, pos.Length).Count(i => Vector3.Dot(nrm[i], pos[i] - centre) > 0);
        float sign = outward >= pos.Length / 2 ? 1f : -1f;
        using (var v = new vectorVector3(pos.Select((p, i) =>
               {
                   var d = nrm[i].LengthSquared() > 0 ? Vector3.Normalize(nrm[i]) * sign : Vector3.Zero;
                   var q = p + d * HeadInflate;
                   return new nifly.Vector3(q.X, q.Y, q.Z);
               })))
            nif.SetVertsForShape(clone, v);
        // BSDynamicTriShape renders from its dynamic vertex buffer: rebuild it from the moved vertices.
        using (var dyn = Nif.Block<BSDynamicTriShape>(nif, nif.GetBlockID(clone))) dyn?.CalcDynamicData();
        nif.DeleteShader(clone);
        nif.RemoveAlphaProperty(clone);
        return true;
    }

    public void Dispose() { _body?.Dispose(); _generated.Dispose(); }
}
