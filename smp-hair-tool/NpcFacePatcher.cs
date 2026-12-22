using System.Xml.Linq;
using nifly;

namespace SmpHairTool;

/// <summary>One collider shape to put into an NPC's face NIF: the head collider (a hidden copy of the NPC's own head shape) or a body collider.</summary>
internal sealed record FaceCollider(string Shape, bool IsHead, string? BodyNif);

/// <summary>What the patch of one face file did, for the report.</summary>
internal sealed class FacePatchResult
{
    public List<string> HairShapes = [];
    public List<string> ColliderShapes = [];
    public List<string> AddedNodes = [];
    public List<string> Log = [];
    public string? Skipped;
}

/// <summary>
/// Patches an NPC's baked FaceGen NIF so its converted hair has physics: the NPC's original file is the starting point (every block
/// that is not part of the patch stays byte for byte), the converted hair's bones are added and its shape re-weighted, the XML link is
/// added, and the colliders the hair record lists as extra parts are added as hidden shapes. Colliders carry NO extra bone nodes:
/// both are skinned to the NPC's own head and Spine2 nodes only (a baked face whose colliders add other bone nodes is rejected by
/// the game, which then builds the head at runtime: dark face, hair textures lost).
/// </summary>
internal static class NpcFacePatcher
{
    public const string Spine2 = "NPC Spine2 [Spn2]";
    public const ushort ColliderBodyPart = 230;

    public sealed class Context
    {
        /// <summary>Output mod: converted hair NIFs and XMLs are read from its meshes\ folder.</summary>
        public required string Conv { get; init; }
        /// <summary>Head part editor ID (the shape name in a FaceGen NIF) -> its model.</summary>
        public required IReadOnlyDictionary<string, string> HdptModel { get; init; }
        /// <summary>Head part editor ID -> head part type (1 = face).</summary>
        public required IReadOnlyDictionary<string, uint> HdptType { get; init; }
        /// <summary>A mesh (path relative to meshes) that is not in the output mod: an already-SMP hair in its own mod or archive.</summary>
        public Func<string, string?>? FindMesh { get; init; }
        /// <summary>A file by its path relative to the game's Data folder (the XML of an already-SMP hair).</summary>
        public Func<string, string?>? FindFile { get; init; }
    }

    /// <summary>The format of a face NIF: 83 = Skyrim LE (NiTriShape), 100 = Skyrim SE (BSTriShape family).</summary>
    public static uint BsVersion(string path)
    {
        var b = File.ReadAllBytes(path);
        int p = Array.IndexOf(b, (byte)10) + 1;
        return BitConverter.ToUInt32(b, p + 13);
    }

    private static uint BsVerOf(NifFile n) { using var h = n.GetHeader(); using var v = h.GetVersion(); return v.Stream(); }

    /// <summary>True when the face already carries SMP physics (a link to an XML) or one of our collider shapes.</summary>
    public static bool HasSmp(string path)
    {
        using var nif = Nif.Load(path);
        if (Nif.SmpXmlPath(nif) != null) return true;
        using var shapes = nif.GetShapes();
        bool any = shapes.Any(s => s.name.get().StartsWith("SMPA_", StringComparison.OrdinalIgnoreCase));
        foreach (var s in shapes) s.Dispose();
        return any;
    }

    public static FacePatchResult Patch(string srcNif, string dstNif, string dstXml, string xmlRef, Context ctx, IReadOnlyList<FaceCollider> colliders)
    {
        var res = new FacePatchResult();
        using var nif = Nif.Load(srcNif);
        XDocument? merged = null;
        var anchorNames = new List<string>();
        var rigNodes = new HashSet<string>(StringComparer.Ordinal);
        // Largest shape first, so the main hair's XML (its collider margins) leads the merged one.
        var bySize = new List<(string Name, int Verts)>();
        using (var all0 = nif.GetShapes()) foreach (var sh in all0) using (sh) bySize.Add((sh.name.get(), sh.GetNumVertices()));
        foreach (var name in bySize.OrderByDescending(x => x.Verts).Select(x => x.Name))
        {
            if (!ctx.HdptModel.TryGetValue(name, out var model)) continue;
            string convNif = Path.Combine(ctx.Conv, "meshes", HeadPartIndex.Norm(model));
            bool fromOutput = File.Exists(convNif);
            if (!fromOutput) { var fm = ctx.FindMesh?.Invoke(HeadPartIndex.Norm(model)); if (fm == null) continue; convNif = fm; }
            using var cn = Nif.Load(convNif);
            string? x = Nif.SmpXmlPath(cn);
            if (x == null) continue;
            x = x.Replace('/', '\\');
            string xmlRel = x.StartsWith(@"Data\", StringComparison.OrdinalIgnoreCase) ? x[5..] : x;
            string xmlFile = Path.Combine(ctx.Conv, xmlRel);
            if (!File.Exists(xmlFile) && !fromOutput && ctx.FindFile?.Invoke(xmlRel) is { } xf) xmlFile = xf;
            if (!File.Exists(xmlFile)) { res.Skipped = $"the XML of converted hair '{HeadPartIndex.Norm(model)}' is missing ({xmlFile})"; return res; }
            var doc = XDocument.Load(xmlFile);
            // A hair converted by this tool lists its shape by name; an already-SMP hair (a bone-chain XML of another mod) need not.
            if (fromOutput && !doc.Root!.Elements("per-vertex-shape").Any(e => (string?)e.Attribute("name") == name))
            { res.Skipped = $"the XML of converted hair '{HeadPartIndex.Norm(model)}' has no shape '{name}'"; return res; }
            if (merged == null) { anchorNames.AddRange(Anchors(doc)); merged = doc; }
            else merged = Merge(merged, doc, anchorNames);
            res.Log.Add($"'{name}' <- {HeadPartIndex.Norm(model)}");
            foreach (var n in Nif.Nodes(cn)) rigNodes.Add(n.Name);
            Rig(nif, name, cn, res.Log);
            res.HairShapes.Add(name);
        }
        if (merged == null) { res.Skipped = "no converted hair shape in this face"; return res; }
        if (!AnchorsBeforeDefault(merged, anchorNames)) { res.Skipped = "internal check failed: a kinematic anchor ended up after the first bone-default in the merged XML (it would fall free)"; return res; }

        // The colliders go next to the NPC's own head shape (same parent, same skeleton root).
        if (colliders.Count > 0)
        {
            using var all = nif.GetShapes();
            var head = all.FirstOrDefault(sh => ctx.HdptType.TryGetValue(sh.name.get(), out var t) && t == 1);
            if (head == null) { res.Skipped = "no face head part shape in this face file (unknown layout)"; foreach (var sh in all) sh.Dispose(); return res; }
            using var headParent = nif.GetParentNode(head);
            var headCopies = new List<NiShape>();
            try
            {
                foreach (var c in colliders)
                {
                    if (c.IsHead)
                    {
                        // A hidden copy of the NPC's own head shape (same format, no material): FSMP uses its geometry, the game does not draw it.
                        var clone = nif.CloneShape(head, c.Shape);
                        headCopies.Add(clone);
                        nif.DeleteShader(clone);
                        nif.RemoveAlphaProperty(clone);
                        clone.flags |= 1;
                        res.Log.Add($"+ collider shape '{c.Shape}' (copy of '{head.name.get()}', no material, hidden)");
                    }
                    else AddBodyCollider(nif, c.BodyNif ?? throw new InvalidDataException("body collider without a file"), c.Shape, headParent, head, res.Log);
                    res.ColliderShapes.Add(c.Shape);
                }
                // The head copies are hung under the head's parent after the body colliders (the order of the proven hand-built files).
                foreach (var clone in headCopies) Attach(nif, clone, head, headParent);
            }
            finally { foreach (var clone in headCopies) clone.Dispose(); foreach (var sh in all) sh.Dispose(); }
        }
        using (var root = nif.GetRootNode())
            nif.AddStringExtraDataToNode((int)nif.GetBlockID(root), Nif.SmpExtraDataName, xmlRef);
        // optimize=false: nifly otherwise recomputes every shape's bounds; sortBlocks=false keeps the original block order.
        Directory.CreateDirectory(Path.GetDirectoryName(dstNif)!);
        using (var opt = new NifSaveOptions { optimize = false, sortBlocks = false })
            if (nif.Save(dstNif, opt) != 0) throw new IOException("save failed: " + dstNif);
        Directory.CreateDirectory(Path.GetDirectoryName(dstXml)!);
        SmpXmlSystem.Normalize(merged).Save(dstXml);
        res.AddedNodes = rigNodes.ToList();
        return res;
    }

    /// <summary>Takes the new shape out of the root's children, puts it under the head shape's parent and gives it the head's skeleton root.</summary>
    private static void Attach(NifFile nif, NiShape shape, NiShape head, NiNode parent)
    {
        using (var root = nif.GetRootNode())
        using (var rootKids = root.childRefs)
            rootKids.RemoveBlockRef(nif.GetBlockID(shape));
        nif.SetParentNode(shape, parent);
        using var hsr = head.SkinInstanceRef(); using var csr = shape.SkinInstanceRef();
        using var hs = Nif.Block<NiSkinInstance>(nif, hsr.index)!; using var cs = Nif.Block<NiSkinInstance>(nif, csr.index)!;
        using var ht = hs.targetRef; using var ct = cs.targetRef;
        ct.index = ht.index;
    }

    /// <summary>
    /// Body collider: a copy of the NPC's own head shape (a valid skinned shape of the file's own format) whose geometry is replaced by the
    /// BodySlide collider's vertices and triangles. Its vertices are re-expressed in the head shape's skin space through the collider's
    /// own Spine2 bind, so the shape ends in the same place without changing any bind data of the head file, and it is skinned rigidly to
    /// the NPC's own Spine2 node. No bone node is added.
    /// </summary>
    private static void AddBodyCollider(NifFile dst, string srcPath, string name, NiNode parent, NiShape head, List<string> log)
    {
        using var src = Nif.Load(srcPath);
        using var shapes = src.GetShapes();
        using var s = shapes[0];
        var srcBones = Nif.BoneNames(src, s);
        int srcSpine = srcBones.IndexOf(Spine2);
        if (srcSpine < 0) throw new InvalidDataException($"the body collider {Path.GetFileName(srcPath)} has no '{Spine2}' bone");
        var verts = Nif.Verts(src, s);
        var cb = Nif.BoneNames(dst, head); int hi = cb.IndexOf(Spine2);
        if (hi < 0) throw new InvalidDataException($"the face's head shape has no '{Spine2}' bone");
        using var tSrc = new MatTransform(); src.GetShapeTransformSkinToBone(s, (uint)srcSpine, tSrc);
        using var tDst = new MatTransform(); dst.GetShapeTransformSkinToBone(head, (uint)hi, tDst); using var tDstInv = tDst.InverseTransform();
        var vertsOut = verts.Select(v => Nif.Apply(tDstInv, Nif.Apply(tSrc, v))).ToArray();
        double chk = 0; for (int q = 0; q < verts.Length; q += 97) chk = Math.Max(chk, (Nif.Apply(tDst, vertsOut[q]) - Nif.Apply(tSrc, verts[q])).Length());
        if (chk > 0.01) throw new InvalidDataException($"body collider placement is off by {chk:0.####} units");
        log.Add($"   rebase check: max bone-space difference {chk:0.#####} units");

        using var vv = new vectorVector3(vertsOut.Select(v => new nifly.Vector3(v.X, v.Y, v.Z)));
        using var tv = new vectorTriangle();
        using (var tris = new vectorTriangle()) { s.GetTriangles(tris); foreach (var t in tris) tv.Add(t); }
        using var uv = new vectorVector2(verts.Select(_ => new Vector2(0, 0)));
        using var clone0 = dst.CloneShape(head, name);
        dst.DeleteShader(clone0);
        dst.RemoveAlphaProperty(clone0);
        string cname = clone0.name.get();
        using var all2 = dst.GetShapes();
        using var clone = all2.First(x => x.name.get() == cname);
        dst.SetVertsForShape(clone, vv);
        dst.SetUvsForShape(clone, uv);
        if (BsVerOf(dst) >= 100)
        {
            using var bts = Nif.Block<BSTriShape>(dst, dst.GetBlockID(clone))!;
            bts.SetTriangles(tv);
            log.Add($"   body collider (SE shape): {bts.GetNumVertices()} vertices, {bts.GetNumTriangles()} triangles (source {verts.Length}/{tv.Count})");
        }
        else
        {
            using var dr = clone.DataRef(); using var data = Nif.Block<NiTriShapeData>(dst, dr.index)!; data.SetTriangles(tv);
            log.Add($"   body collider data: {data.GetNumVertices()} vertices, {data.GetNumTriangles()} triangles (source {verts.Length}/{tv.Count})");
        }
        using (var ns = new vectorVector3(verts.Select(_ => new nifly.Vector3(0, 0, 1)))) dst.SetNormalsForShape(clone, ns);
        // The head copy carries the head's body-part partitions; the new triangles do not belong to them. Start from one default
        // partition covering every triangle.
        dst.SetDefaultPartition(clone);
        // Skin: the head copy's bones (head and Spine2) only, every vertex rigid to Spine2.
        var bones = Nif.BoneNames(dst, clone).ToList();
        int spineIdx = bones.IndexOf(Spine2);
        var perVert = verts.Select(_ => new[] { (spineIdx, 1f) }).ToArray();
        MatTransform Xf(string b)
        {
            var xf = new MatTransform();
            src.GetShapeTransformSkinToBone(s, (uint)srcBones.IndexOf(b), xf);
            return xf;
        }
        SkinWriter.Apply(dst, clone, bones, Xf, perVert);
        SkinWriter.Apply(dst, clone, bones, Xf, perVert);
        clone.flags |= 1;     // hidden: FSMP still uses the geometry, the game does not draw it
        Attach(dst, clone, head, parent);
        log.Add($"+ collider shape '{name}' (copy of the head shape with the geometry of {Path.GetFileName(srcPath)}: {verts.Length} verts, rigid to Spine2, hidden)");
    }

    /// <summary>Adds the converted NIF's extra nodes (same parents, same local transforms) and re-weights the FaceGen shape.</summary>
    private static void Rig(NifFile nif, string shapeName, NifFile cn, List<string> log)
    {
        var have = Nif.Nodes(nif).Select(n => n.Name).ToHashSet();
        var pending = Nif.Nodes(cn).Where(n => !have.Contains(n.Name) && n.Parent != null).ToList();
        while (pending.Count > 0)
        {
            int before = pending.Count;
            foreach (var n in pending.ToList())
            {
                using var parent = nif.FindBlockByNameNiNode(n.Parent!);
                if (parent == null) continue;
                using (nif.AddNode(n.Name, n.Local, parent)) { }
                pending.Remove(n);
            }
            if (pending.Count == before) throw new InvalidDataException("unresolvable node parents: " + string.Join(", ", pending.Select(p => p.Name)));
        }

        using var cshapes = cn.GetShapes();
        using var csh = cshapes[0];
        var cBones = Nif.BoneNames(cn, csh);
        var cW = Nif.Weights(cn, csh);
        var cPts = Nif.HeadSpaceVerts(cn, csh);
        using var cHead = Nif.HeadXf(cn, csh);
        using var cHeadInv = cHead.InverseTransform();

        using var shapes = nif.GetShapes();
        using var s = shapes.First(x => x.name.get() == shapeName);
        var bones = Nif.BoneNames(nif, s);
        foreach (var b in cBones) if (!bones.Contains(b)) bones.Add(b);
        var pts = Nif.HeadSpaceVerts(nif, s);
        var perVert = new (int, float)[pts.Length][];
        var dist = new double[pts.Length];
        Parallel.For(0, pts.Length, i =>
        {
            int best = 0; float bd = float.MaxValue;
            for (int j = 0; j < cPts.Length; j++) { float d = System.Numerics.Vector3.DistanceSquared(pts[i], cPts[j]); if (d < bd) { bd = d; best = j; } }
            perVert[i] = cW[best].Where(w => w.Bone < cBones.Count).Select(w => (bones.IndexOf(cBones[w.Bone]), w.W)).ToArray();
            if (perVert[i].Length == 0) perVert[i] = [(bones.IndexOf(Nif.HeadBone), 1f)];
            dist[i] = Math.Sqrt(bd);
        });
        using var fHead = Nif.HeadXf(nif, s);
        // FaceGen skin -> head space -> converted skin -> bone.
        SkinWriter.Apply(nif, s, bones, b =>
        {
            using var c2b = new MatTransform();
            cn.GetShapeTransformSkinToBone(csh, (uint)cBones.IndexOf(b), c2b);
            using var step = c2b.ComposeTransforms(cHeadInv);
            return step.ComposeTransforms(fHead);
        }, perVert);
        log.Add($"   {pts.Length} verts (converted mesh {cPts.Length}); vertex match distance: median {dist.Order().ElementAt(dist.Length / 2):0.###}, max {dist.Max():0.###}; bones {bones.Count}");
    }

    /// <summary>
    /// Merges the XML of a second part (e.g. the hairline) into the first, through <see cref="SmpXmlSystem"/>: the files are read
    /// into a model and written back by one writer, so the order is a guarantee and not a hope. Every bone and constraint comes
    /// before every per-vertex-shape (FSMP creates a bone a shape skins to when it reads the shape, bare, and skips the real
    /// declaration later); anchors (bones with no default, mass 0) come before every bone-default; each bone keeps the
    /// bone-default it was read under, and each group its constraint default. The first declaration of a bone, shape or
    /// constraint wins, so the same XML reached through several shapes adds nothing twice. Only anchors this really places are
    /// reported in <paramref name="placedAnchors"/>, which the caller checks.
    /// </summary>
    internal static XDocument Merge(XDocument a, XDocument b, List<string>? placedAnchors = null)
    {
        var m = SmpXmlSystem.Parse(a);
        m.Absorb(SmpXmlSystem.Parse(b), placedAnchors);
        return m.ToDocument();
    }

    /// <summary>Bones a part declares before its own first bone-default (its kinematic anchors).</summary>
    internal static List<string> Anchors(XDocument doc)
    {
        var res = new List<string>();
        foreach (var e in doc.Root!.Elements())
        {
            if (e.Name == "bone-default") break;
            if (e.Name == "bone") res.Add((string)e.Attribute("name")!);
        }
        return res;
    }

    /// <summary>True when none of the given anchor bones is declared after the merged document's first bone-default.</summary>
    internal static bool AnchorsBeforeDefault(XDocument merged, IEnumerable<string> anchorNames)
    {
        var set = anchorNames.ToHashSet();
        bool seenDefault = false;
        foreach (var e in merged.Root!.Elements())
        {
            if (e.Name == "bone-default") seenDefault = true;
            else if (seenDefault && e.Name == "bone" && set.Contains((string)e.Attribute("name")!)) return false;
        }
        return true;
    }
}
