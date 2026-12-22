using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using nifly;
using Vector3 = System.Numerics.Vector3;

namespace SmpHairTool;

/// <summary>Where a converted hair and its XML go, and the Data-relative path the NIF stores.</summary>
internal sealed record OutputPaths(string Nif, string Xml, string XmlRef)
{
    public static OutputPaths For(ConvertOptions opt, string meshRel)
    {
        string dirRel = Path.GetDirectoryName(meshRel)!;             // meshes\...
        string name = Path.GetFileNameWithoutExtension(meshRel);
        string xmlRel = opt.XmlStyle == "skse"
            ? Path.Combine(@"SKSE\Plugins\hdtSkinnedMeshConfigs\SMPHairAuto",
                dirRel["meshes".Length..].Trim('\\').Replace('\\', '_') + "_" + name + ".xml")
            : Path.Combine(dirRel, "XML", name + ".xml");
        return new OutputPaths(Path.Combine(opt.OutModDir, meshRel), Path.Combine(opt.OutModDir, xmlRel), @"Data\" + xmlRel);
    }
}

/// <summary>
/// Converts a hair to SMP in place: physics chains are generated from the hair's own mesh, its own shapes are
/// re-weighted, and an XML is written from built-in defaults. No template is needed. Every NIF of the head part
/// (the hair plus its extra parts from the plugin's HDPT record, e.g. hairline and braid) is converted: parts
/// that duplicate the hair (KS hairlines) copy its rig; separate pieces (braids) get chains of their own.
/// Each NIF gets hidden collision meshes so it collides with the body without any outside collider.
/// </summary>
internal sealed class ProceduralConverter(ConvertOptions opt, RigSettings rs, ModSource src,
    Dictionary<string, HeadPart>? headParts, CollisionSetup? collision)
{
    private sealed record Part(string MeshRel, string File, string Role);
    /// <param name="RopeClear">Rope vertices' distances off the head and off the body collider at rest (null without a rope).</param>
    private sealed record ShapePlan(string Shape, Vector3[] HeadVerts, (string Bone, float W)[][] Weights, (float Head, float Body)[]? RopeClear = null);
    /// <param name="Strand">Some shape has the per-strand rig (short hair): its links spring back to the rest pose.</param>
    private sealed record Rigged(List<HairChain> Chains, List<ShapePlan> Plans, List<string> Notes,
        List<(string A, string B)> BundleLinks, List<StressSummary> Stress, bool Strand = false)
    {
        /// <summary>How far the hair stands off the head surface (distance below which 99 % of its vertices lie); null when the head surface is unknown.</summary>
        public float? StandOff { get; init; }
        /// <summary>Some shape has the region rig (long hair, or a tail).</summary>
        public bool Regions { get; init; }
    }

    /// <summary>Suffix of a hair's files while they are being written (renamed when the whole hair is done).</summary>
    public const string Partial = ".partial";

    /// <summary>Parts closer than this (mean nearest-vertex distance) to the main hair reuse its rig.</summary>
    public const float DuplicatePartDistance = 0.3f;

    /// <summary>
    /// A part used by more head parts than this is a shared cap (scalps, generic hairlines) and is left alone;
    /// a style's own pieces are shared only by its few race variants (Abracadabra / Abracadabra_Elf).
    /// </summary>
    public const int MaxPartSharing = 3;

    /// <summary>Removes the hair's earlier output: its NIF and XML, and the part NIFs (hairlines) that share its XML.</summary>
    private void RemoveOutput(IEnumerable<Part> parts, OutputPaths mainPaths)
    {
        static string Norm(string? s) => (s ?? "").Replace('/', '\\').Trim().ToLowerInvariant();
        foreach (var part in parts)
        {
            string p = OutputPaths.For(opt, part.MeshRel).Nif;
            if (!File.Exists(p)) continue;
            try
            {
                using var pn = Nif.Load(p);
                if (Norm(Nif.SmpXmlPath(pn)) == Norm(mainPaths.XmlRef)) File.Delete(p);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or EndOfStreamException) { }
        }
        foreach (var f in new[] { mainPaths.Nif, mainPaths.Xml })
            try { if (File.Exists(f)) File.Delete(f); } catch (IOException) { }
    }

    /// <summary>
    /// Set only by Inspect and Fix while it converts hairs flagged for a free-hanging mass that kept head or spine weight: the hair
    /// and its overlapping parts of the same kind are planned as ONE mesh (one rig, one XML), and only chains of the per-strand
    /// rig hold their shape. The first conversion of every hair never sets it.
    /// </summary>
    public static bool GroupPlan;

    /// <summary>Called with the hair and each output file just before the file is replaced (Inspect and Fix keeps what it replaces until the fix is confirmed).</summary>
    public static Action<HairNif, string>? BeforeCommit;

    /// <summary>Parts whose mean distance to the hair's own vertices (units) is within this overlap it: they are the same hair (a group plan joins them).</summary>
    public const float GroupOverlap = 2f;
    /// <summary>A NIF hangs (is not a cap or a scrunchie) when at least this share of its vertices lies at least <see cref="RegionRigger.MinChain"/> below the scalp line.</summary>
    public const float HangingShare = 0.1f;

    public ConvertResult Convert(HairNif target)
    {
        var opened = new List<NifFile>();
        try { return Convert(target, opened); }
        finally { foreach (var n in opened) n.Dispose(); }
    }

    private ConvertResult Convert(HairNif target, List<NifFile> opened)
    {
        var res = new ConvertResult { Source = target.FullPath, TemplateReason = "procedural", Parts = [] };
        var mainPaths = OutputPaths.For(opt, target.MeshPath);
        if (File.Exists(mainPaths.Nif) && !opt.Overwrite) { res.Skipped = "output exists (use --overwrite)"; res.Output = mainPaths.Nif; return res; }
        // A part of another hair (its hairline, a tie, a braid) is written by that hair's conversion, pointing at the hair's one XML.
        // Converting the part again on its own would replace that with a NIF and an XML of its own: two physics systems for one
        // hair, and the part's bones missing from the hair's XML.
        if (File.Exists(mainPaths.Nif) && IsExtraPart(target.MeshPath) && WrittenByAnotherHair(mainPaths))
        { res.Skipped = "written as part of its hair's group (shared XML); convert the hair to redo it"; res.Output = mainPaths.Nif; return res; }

        var parts = FindParts(target, out var skippedParts);
        using var main = Nif.Load(target.FullPath);
        // Group plan: the hair and the parts joined to it are one rig; each NIF keeps the plans of its own shapes.
        var loaded = new Dictionary<string, NifFile>(StringComparer.OrdinalIgnoreCase);
        var joinedPlans = new Dictionary<string, List<ShapePlan>>(StringComparer.OrdinalIgnoreCase);
        var groupNotes = new List<string>();
        Rigged mainRig;
        Rigged groupRig;
        if (GroupPlan)
        {
            groupRig = PlanGroup(main, target, parts, opened, loaded, joinedPlans, groupNotes);
            mainRig = groupRig with { Plans = joinedPlans[target.FullPath] };
        }
        else groupRig = mainRig = Plan(main, BonePrefix(target.MeshPath));
        if (mainRig.Plans.Count == 0) { res.Skipped = "no skinned shape weighted to NPC Head"; return res; }
        // A texture on the scalp (nothing stands off or hangs from the head): nothing to simulate. An output an earlier run left for it goes.
        if (opt.ScalpOnlyDistance > 0 && mainRig.StandOff is { } stand && stand < opt.ScalpOnlyDistance)
        {
            if (opt.Overwrite && !GroupPlan) RemoveOutput(parts, mainPaths);
            res.Skipped = $"scalp only: the whole hair lies within {stand:0.0} units of the head (limit {opt.ScalpOnlyDistance:0.0}), nothing to move";
            return res;
        }
        res.Notes = [.. mainRig.Notes, .. groupNotes];
        res.Stress.AddRange(mainRig.Stress.Select(x => x.Named(Path.GetFileName(target.MeshPath))));
        if (mainRig.Stress.Any(x => x.Status == "FAIL")) { res.Skipped = "stress test failed: " + string.Join("; ", mainRig.Notes); return res; }
        // Short hair (the per-strand rig) only when asked: its results may need the weights fine-tuned by hand.
        if (opt.SkipShortHair && mainRig.Strand && !mainRig.Regions && !opt.AlwaysConvert.Contains($"{target.Mod}|{target.MeshPath}"))
        { res.Skipped = "short hair (under 30 units, per-strand rig): not converted; tick \"Convert short hairs\" or include it by hand"; return res; }
        res.Parts!.AddRange(skippedParts);

        var outputs = new List<(Part Part, NifFile Nif, Rigged Rig, OutputPaths Paths)>();
        if (mainRig.Chains.Count > 0) outputs.Add((new Part(target.MeshPath, target.FullPath, "hair"), main, mainRig, mainPaths));

        var mainVerts = groupRig.Plans.SelectMany(p => p.HeadVerts).ToArray();
        var mainWeights = groupRig.Plans.SelectMany(p => p.Weights).ToArray();
        var pending = new List<string>();
        var orphans = new List<string>();
        try
        {
            foreach (var part in parts)
            {
                if (!loaded.TryGetValue(part.File, out var pn)) { pn = Nif.Load(part.File); opened.Add(pn); }
                if (Nif.SmpXmlPath(pn) != null) { res.Notes.Add($"{part.MeshRel}: already SMP, left alone"); continue; }
                var pv = HeadVertsOf(pn);
                if (pv.Count == 0) { res.Notes.Add($"{part.MeshRel}: not skinned to NPC Head, left alone"); continue; }

                double dist = mainVerts.Length == 0 ? double.MaxValue : MeanNearest(pv.SelectMany(x => x.Verts).ToArray(), mainVerts);
                Rigged rig;
                string role;
                if (joinedPlans.TryGetValue(part.File, out var joined))
                {
                    // Planned with the hair as one mesh (group plan): the hair's chains, the weights of this NIF's own shapes.
                    role = "part of the hair's group plan (one rig, shared XML)";
                    rig = groupRig with { Plans = joined };
                }
                else if (dist < DuplicatePartDistance && mainRig.Chains.Count > 0)
                {
                    // Same surface as the hair (KS hairline copies): same bones, weights from the nearest hair vertex.
                    role = "duplicate of hair (same rig)";
                    var plans = pv.Select(x =>
                    {
                        // Group plan: a cap or scrunchie (nothing hangs from it) keeps its own head weights; only hanging copies follow the rig.
                        // (A hairline copy of a joined NIF of the same size is no cap, even where that NIF itself hangs little: it follows the rig.)
                        bool copyOfJoined = joinedPlans.Values.Any(pl => { var jv = pl.SelectMany(q => q.HeadVerts).ToArray(); return jv.Length > 0 && x.Verts.Length >= 0.5f * jv.Length && x.Verts.Length <= 2f * jv.Length && MeanNearest(x.Verts, jv) < DuplicatePartDistance; });
                        if (joinedPlans.Count > 1 && !Hangs(x.Verts) && !copyOfJoined) return new ShapePlan(x.Shape, x.Verts, OriginalWeightsOf(pn, x.Shape));
                        var near = new int[x.Verts.Length];
                        Parallel.For(0, near.Length, i => near[i] = NearestIndex(mainVerts, x.Verts[i], i));
                        return new ShapePlan(x.Shape, x.Verts, near.Select(j => mainWeights[j]).ToArray());
                    }).ToList();
                    rig = new Rigged(mainRig.Chains, plans, [], mainRig.BundleLinks, [], mainRig.Strand);
                }
                else
                {
                    // Separate parts keep the strand rig, except a braid, dreadlock or tail: a part that hangs from the head as a rope
                    // (the same test the hair itself uses) is planned as a rope, one free chain.
                    rig = Plan(pn, BonePrefix(part.MeshRel), regionsAllowed: false, ropeOnly: true);
                    res.Stress.AddRange(rig.Stress.Select(x => x.Named(Path.GetFileName(part.MeshRel))));
                    if (rig.Stress.Any(x => x.Status == "FAIL")) { res.Parts!.Add($"{part.MeshRel}: left alone (stress test failed)"); continue; }
                    role = rig.Chains.Count > 0 ? $"own rig ({rig.Chains.Count} chains, shared XML)" : "no physics (" + string.Join("; ", rig.Notes) + ")";
                    if (rig.Chains.Count == 0) { res.Parts!.Add($"{part.MeshRel}: {role}"); continue; }
                }
                res.Parts!.Add($"{part.MeshRel}: {role}");
                outputs.Add((part, pn, rig, OutputPaths.For(opt, part.MeshRel)));
            }

            if (outputs.Count == 0) { res.Skipped = string.Join("; ", res.Notes.DefaultIfEmpty("nothing long enough for physics")); return res; }

            // Every file of the hair is written under a temporary name and renamed only when all of them are done, so a crash
            // or kill never leaves a half-written hair (a NIF without its XML) in the output mod.
            // FSMP names head part geometry after the head part's editor ID; keep the NIF name too for non-head-part use.
            // A NIF shape name that is also the editor ID of a head part using another model (hair mods copy shape names between
            // their NIFs) makes FSMP attach that other part's geometry, skinned to that hair's bones, to this system: those bones
            // are created again here without defaults or constraints and fall free. Such names are left out of the XML.
            var ownModels = new[] { target.MeshPath }.Concat(parts.Select(p => p.MeshRel)).Select(HeadPartIndex.Norm).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var foreignIds = HeadPartIndex.EditorIds.Where(kv => !ownModels.Contains(kv.Key)).SelectMany(kv => kv.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ownIds = HeadPartIndex.EditorIds.Where(kv => ownModels.Contains(kv.Key)).SelectMany(kv => kv.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<string> ShapesOf(Part part, Rigged rig)
            {
                var names = rig.Plans.Select(p => p.Shape).ToList();
                foreach (var n in names.Where(n => foreignIds.Contains(n) && !ownIds.Contains(n)).Distinct())
                    res.Notes!.Add($"{Path.GetFileName(part.MeshRel)}: shape \"{n}\" is also the name of another hair's head part; left out of the XML so that part's bones are not created again here");
                return names.Where(n => !foreignIds.Contains(n) || ownIds.Contains(n))
                    .Concat(HeadPartIndex.EditorIds.GetValueOrDefault(HeadPartIndex.Norm(part.MeshRel)) ?? [])
                    .Distinct().ToList();
            }
            // One XML per hair, as in KS: every NIF of the hair (the hair, its hairline copies and every extra part, whatever rig it got)
            // points at the owner's XML, and that one XML lists the chains, bones and shapes of all of them. Separate XMLs for the parts
            // would be separate physics systems, each recreating bones of the others without their defaults and constraints (the hair falls off the head).
            // The owner is the hair itself, or the first part with physics when the hair has none.
            var owner = outputs.FirstOrDefault(o => o.Part.File == target.FullPath);
            if (owner.Nif == null) owner = outputs[0];
            var ownerPaths = owner.Paths;
            var sharing = outputs.Where(o => o.Part.File != owner.Part.File).ToList();
            var allChains = owner.Rig.Chains.Concat(sharing.Where(o => !ReferenceEquals(o.Rig.Chains, owner.Rig.Chains)).SelectMany(o => o.Rig.Chains)).Distinct().ToList();
            var allLinks = owner.Rig.BundleLinks.Concat(sharing.Where(o => !ReferenceEquals(o.Rig.BundleLinks, owner.Rig.BundleLinks)).SelectMany(o => o.Rig.BundleLinks)).Distinct().ToList();
            bool ownRigParts = sharing.Any(o => !ReferenceEquals(o.Rig.Chains, owner.Rig.Chains));
            foreach (var (part, nif, rig, paths) in outputs)
            {
                bool shared = part.File != owner.Part.File;
                RigNif(nif, rig.Chains, rig.Plans.ToDictionary(p => p.Shape, p => (Func<int, (string, float)[]>)(i => p.Weights[i])), ownerPaths.XmlRef);
                var hairShapes = ShapesOf(part, rig);
                if (!shared) hairShapes = hairShapes.Concat(sharing.SelectMany(o => ShapesOf(o.Part, o.Rig))).Distinct().ToList();
                // Colliders are separate head parts (added by the plugin); the XML refers to their shapes by name.
                var cols = new List<EmbeddedCollider>();
                // The hair's sex decides which head part of a both-sexes collider the plugin attaches (see HairPlugin):
                // female (or unknown) hair the female one, male hair the male one, unisex hair both.
                byte sex = HeadPartIndex.Sexes.GetValueOrDefault(HeadPartIndex.Norm(target.MeshPath));
                bool isMale = (sex & 0x02) != 0, isFemale = (sex & 0x04) != 0 || !isMale;
                var colliders = collision?.For(allChains.Select(ch => ch.Length).DefaultIfEmpty(0).Max())
                    .Where(c => (isFemale && c.Fits(female: true)) || (isMale && c.Fits(female: false))).ToList();
                foreach (var c in colliders ?? [])
                {
                    if (collision == null) { cols.Add(c.Declaration); continue; }
                    var (g, pw) = HairGlobalAll(outputs.Select(o => (o.Nif, o.Rig)), collision);
                    string why = "";
                    // The head and neck collider is the same for every hair (fixed margin; hair that starts inside it has its physics
                    // weight cleared instead); body colliders: up to their default margin, lower where moving hair rests close to them.
                    float m = c.Level == 0 || g.Length == 0 ? c.Declaration.Margin : collision.FitMargin(c, g, pw, out why, 1.0f);
                    if (g.Length > 0 && c.Level != 0) res.Notes!.Add($"{Path.GetFileName(part.MeshRel)}: {c.Declaration.Shape} margin {m} ({why})");
                    bool oneSex = c.FemaleOnly || c.MaleOnly;
                    if (oneSex || isFemale) cols.Add(c.Declaration with { Margin = m });
                    if (!oneSex && isMale) cols.Add(c.Declaration with { Shape = ColliderBuilder.MaleShape(c.Declaration.Shape), Margin = m });
                }
                Nif.Save(nif, paths.Nif + Partial);
                pending.Add(paths.Nif);
                // Group plan: a part that now shares the hair's XML no longer needs the XML its first conversion wrote for it.
                if (shared && !paths.Xml.Equals(ownerPaths.Xml, StringComparison.OrdinalIgnoreCase) && File.Exists(paths.Xml)) orphans.Add(paths.Xml);
                if (shared) { res.Outputs.Add(paths.Nif); res.RestPoseMaxError = Math.Max(res.RestPoseMaxError ?? 0, Math.Round(Validator.RestPose(paths.Nif + Partial).Max, 5)); continue; }
                var chainBones = allChains.SelectMany(ch => ch.Bones).ToHashSet();
                var anchors = AllSkinBones(nif).Concat(sharing.SelectMany(o => AllSkinBones(o.Nif))).Concat(colliders?.SelectMany(c => c.Bones) ?? []).Distinct()
                    .Where(b => !chainBones.Contains(b)).ToList();
                // Braids and ponytails are thick: give the hair a small margin of its own when no rope vertex starts within the
                // colliders' margins plus that much at rest (so nothing is pushed out or jitters at rest).
                float hairMargin = 0;
                var clear = outputs.SelectMany(o => o.Rig.Plans).Where(p => p.RopeClear != null).SelectMany(p => p.RopeClear!).ToArray();
                if (clear.Length > 0)
                {
                    float hm = cols.Where(c => c.Tag == CollisionSetup.HeadTag).Select(c => c.Margin).DefaultIfEmpty(0).Max();
                    float bm = cols.Where(c => c.Tag == CollisionSetup.BodyTag).Select(c => c.Margin).DefaultIfEmpty(0).Max();
                    int inside = clear.Count(c => c.Head < hm + RopeMargin || c.Body < bm + RopeMargin);
                    if (inside <= 0.005 * clear.Length) hairMargin = RopeMargin;
                    res.Notes!.Add($"{Path.GetFileName(part.MeshRel)}: hair margin {hairMargin} ({100.0 * inside / clear.Length:0.0}% of rope vertices within the colliders' margins + {RopeMargin} at rest)");
                }
                // Short hair holds its shape (springs back to the rest pose): the hair's own mesh and its copies (hairlines), not
                // pieces attached to another hair as extra parts (braids, buns), which keep their physics.
                bool hold = ReferenceEquals(owner.Rig.Chains, mainRig.Chains) && mainRig.Strand && !IsExtraPart(target.MeshPath);
                var xml = ProcXml.Build(allChains, hairShapes, cols, anchors, Path.GetFileName(part.MeshRel), bundleLinks: allLinks, hairMargin: hairMargin, holdShape: hold, holdPerChain: GroupPlan || ownRigParts);
                Directory.CreateDirectory(Path.GetDirectoryName(paths.Xml)!);
                SmpXmlSystem.Normalize(xml).Save(paths.Xml + Partial);
                pending.Add(paths.Xml);

                double err = Validator.RestPose(paths.Nif + Partial).Max;
                res.RestPoseMaxError = Math.Max(res.RestPoseMaxError ?? 0, Math.Round(err, 5));
                res.Outputs.Add(paths.Nif);
                {
                    res.Output = paths.Nif; res.Xml = paths.Xml; res.XmlRef = paths.XmlRef; res.ShapeNames = hairShapes;
                    res.AddedBones = allChains.SelectMany(c => c.Bones).ToList();
                    res.Chains = allChains.Select(ChainInfo.From).ToList();
                    res.Colliders = cols.Select(c => c.Shape).ToList();
                    res.ColliderParts = colliders ?? [];
                }
            }
            foreach (var f in pending) { BeforeCommit?.Invoke(target, f); File.Move(f + Partial, f, overwrite: true); res.Written.Add(f); }
            pending.Clear();
            // Backed up first (BeforeCommit), so a fix that is put back restores them.
            foreach (var f in orphans) { BeforeCommit?.Invoke(target, f); try { File.Delete(f); res.Notes.Add($"group plan: removed {Path.GetFileName(f)} (the hair and its parts share one XML now)"); } catch (IOException) { } }
            res.Output ??= outputs[0].Paths.Nif;
            res.Xml ??= outputs[0].Paths.Xml;
            return res;
        }
        finally
        {
            foreach (var f in pending) try { File.Delete(f + Partial); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Every output file converting <paramref name="target"/> may write (its NIF and XML, and those of its parts), to keep hairs
    /// that share one in a single work item when converting in parallel.
    /// </summary>
    public IEnumerable<string> OutputKeys(HairNif target)
    {
        var rels = new[] { target.MeshPath }.Concat(FindParts(target, out _).Select(p => p.MeshRel));
        return rels.SelectMany(r => { var o = OutputPaths.For(opt, r); return new[] { o.Nif, o.Xml }; })
            .Select(p => Path.GetFullPath(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The meshes (relative paths) of the extra parts converting <paramref name="target"/> would convert with it (hairline, braid...); reads only.</summary>
    public List<string> PartMeshes(HairNif target) => FindParts(target, out _).Select(p => p.MeshRel).ToList();

    /// <summary>Extra parts from the HDPT record (resolved to the winning file); falls back to "&lt;name&gt;Hl.nif".</summary>
    private List<Part> FindParts(HairNif target, out List<string> skipped)
    {
        string model = HeadPartIndex.Norm(target.MeshPath);
        var rels = new List<string>();
        if (headParts != null && headParts.TryGetValue(model, out var hp)) rels.AddRange(hp.ExtraParts);
        else if (Companion(target.FullPath) is { } c)
            rels.Add(HeadPartIndex.Norm(Path.Combine(Path.GetDirectoryName(target.MeshPath)!, Path.GetFileName(c))));

        var parts = new List<Part>();
        skipped = [];
        foreach (var rel in rels.Distinct())
        {
            var file = ColliderBuilder.Winning(src, rel);
            if (file == null || file.Equals(target.FullPath, StringComparison.OrdinalIgnoreCase)) continue;
            file = ActualCase(file);
            // Scalps and other shared caps are used by many hairs: converting them would change every one of those.
            if (HairMatcher.ExcludeReason("", rel) is { } why) { skipped.Add($"{rel}: left alone ({why})"); continue; }
            if (headParts != null && headParts.Values.Count(h => h.ExtraParts.Contains(rel)) > MaxPartSharing && !Companion(target.FullPath)?.Equals(file, StringComparison.OrdinalIgnoreCase) == true)
            { skipped.Add($"{rel}: left alone (shared by several head parts)"); continue; }
            // Keep the original file-name casing for the output path.
            parts.Add(new Part(Path.Combine("meshes", Path.GetRelativePath(Path.Combine(ModRoot(file), "meshes"), file)), file, "part"));
        }
        return parts;
    }

    /// <summary>
    /// Group plan: the hair's shapes and those of its extra parts that overlap it and hang (not a cap or scrunchie) are planned as one mesh when the hair is a mass
    /// gathered to one point (a ponytail): everything hanging from that gather point becomes one rope, see <see cref="RegionRigger.GatherTie"/>. A hairline copy of the hair (same surface) keeps
    /// copying the hair's weights afterwards; caps, scrunchies and parts of another kind are planned alone, as before. The plans
    /// come back per NIF in <paramref name="plansByFile"/> (keyed by the NIF's file, the hair's included).
    /// </summary>
    private Rigged PlanGroup(NifFile main, HairNif target, List<Part> parts, List<NifFile> opened, Dictionary<string, NifFile> loaded,
        Dictionary<string, List<ShapePlan>> plansByFile, List<string> notes)
    {
        // The hair and its parts are one hair: the NIF that is a mass gathered to one point (a ponytail) leads, and every other part
        // that hangs and has vertices within GatherJoin of that mass joins it, so all of it hanging from the gather point is one rope.
        // With no such mass the hair is planned alone, exactly as in the first conversion.
        var cands = new List<(string File, NifFile Nif, string Rel, Vector3[] V)> { (target.FullPath, main, target.MeshPath, HeadVertsOf(main).SelectMany(x => x.Verts).ToArray()) };
        foreach (var part in parts)
        {
            var pn = Nif.Load(part.File);
            opened.Add(pn);
            loaded[part.File] = pn;
            if (Nif.SmpXmlPath(pn) != null) continue;
            var pv = HeadVertsOf(pn).SelectMany(x => x.Verts).ToArray();
            if (pv.Length > 0) cands.Add((part.File, pn, part.MeshRel, pv));
        }
        var mainVerts = cands[0].V;
        int lead = cands.FindIndex(c => c.V.Length > 0 && RegionRigger.GatherTie(Enumerable.Range(0, c.V.Length).ToArray(), c.V) != null);
        var members = new List<(string File, NifFile Nif, string Rel)> { (target.FullPath, main, target.MeshPath) };
        var seedVerts = mainVerts.Length;
        bool gathered = lead >= 0;
        if (gathered)
        {
            var joined = new List<(string File, NifFile Nif, string Rel, Vector3[] V)> { cands[lead] };
            foreach (var c in cands.Where((_, i) => i != lead))
            {
                bool isMain = c.File == target.FullPath;
                if (joined.Any(j => MeanNearest(c.V, j.V) < DuplicatePartDistance) && !isMain) continue;   // a hairline copy: copies the hair's weights afterwards
                var all = joined.SelectMany(j => j.V).Concat(c.V).ToArray();
                // The hair itself always joins: it is the hair the head part belongs to, and the part of it that hangs from the gather point
                // (its vertices inside the mass) becomes rope, while the rest of it (scalp hair) is planned as before. Only other parts need
                // vertices in the mass to join.
                if (isMain) { joined.Add(c); continue; }
                int near = RegionRigger.GatheredMass(all, joined.Sum(j => j.V.Length)) is { } gm ? Enumerable.Range(joined.Sum(j => j.V.Length), c.V.Length).Count(i => gm.Mask[i]) : 0;
                if (!Hangs(c.V) || near < RegionRigger.GatherMinBand)
                {
                    notes.Add($"{c.Rel}: group plan: not joined ({(Hangs(c.V) ? "nothing of it hangs from the gather point" : "a cap or scrunchie: nothing hangs from it")})");
                    continue;
                }
                joined.Add(c);
            }
            if (gathered)
            {
                members = joined.Select(j => (j.File, j.Nif, j.Rel)).ToList();
                seedVerts = cands[lead].V.Length;
            }
        }
        if (members.Count > 1) notes.Add($"group plan: {string.Join(", ", members.Select(m => Path.GetFileName(m.Rel)))} planned as one mesh");
        var rig = PlanMembers(members.Select(m => m.Nif).ToList(), BonePrefix(target.MeshPath), regionsAllowed: true, combine: gathered, seedVerts: seedVerts);
        int at = 0;
        foreach (var m in members)
        {
            int n = HeadVertsOf(m.Nif).Count;
            plansByFile[m.File] = rig.Plans.Skip(at).Take(n).ToList();
            at += n;
        }
        return rig;
    }

    /// <summary>At least <see cref="HangingShare"/> of the vertices (head space) hang <see cref="RegionRigger.MinChain"/> or more below the scalp line.</summary>
    private static bool Hangs(Vector3[] hv) =>
        hv.Length > 0 && hv.Count(v => Segmenter.RootHeight - v.Z >= RegionRigger.MinChain) >= HangingShare * hv.Length;

    /// <summary>The path with the on-disk casing of each component (head part models are stored lower-case).</summary>
    private static string ActualCase(string path)
    {
        var parts = Path.GetFullPath(path).Split('\\');
        string cur = parts[0] + "\\";
        foreach (var p in parts.Skip(1))
        {
            var hit = Directory.EnumerateFileSystemEntries(cur).FirstOrDefault(e => Path.GetFileName(e).Equals(p, StringComparison.OrdinalIgnoreCase));
            cur = hit ?? Path.Combine(cur, p);
        }
        return cur;
    }

    private static string ModRoot(string file)
    {
        var d = new DirectoryInfo(Path.GetDirectoryName(file)!);
        while (d != null && !d.Name.Equals("meshes", StringComparison.OrdinalIgnoreCase)) d = d.Parent;
        return d?.Parent?.FullName ?? Path.GetDirectoryName(file)!;
    }

    private Rigged Plan(NifFile nif, string prefix, bool regionsAllowed = true, bool ropeOnly = false) => PlanMembers([nif], prefix, regionsAllowed, combine: false, ropeOnly: ropeOnly);

    /// <summary>
    /// Plans the shapes of <paramref name="nifs"/> skinned to NPC Head. Normally every shape is rigged on its own;
    /// with <paramref name="combine"/> all of them are one mesh (head-space vertices and triangles concatenated, one segmentation,
    /// one rig, weights written back per shape): the way a hair split over several NIFs is rigged by Inspect and Fix's group plan.
    /// </summary>
    private Rigged PlanMembers(IReadOnlyList<NifFile> nifs, string prefix, bool regionsAllowed, bool combine, int seedVerts = 0, bool ropeOnly = false)
    {
        var plans = new List<ShapePlan>();
        var notes = new List<string>();
        var chains = new List<HairChain>();
        var links = new List<(string, string)>();
        var stress = new List<StressSummary>();
        var body = collision == null ? null : BodyModel.From(collision);
        var headM = collision != null && collision.Skeleton.TryGetValue(Nif.HeadBone, out var hg) ? StressTest.ToMatrix(hg) : System.Numerics.Matrix4x4.Identity;
        var frame = BodyFrameOf(collision);
        bool strand = false, anyRegions = false;
        var standOff = new List<float>(); bool standKnown = true;
        // Shapes (and their lists) stay open until every unit is planned: a combined unit spans several NIFs.
        var holders = new List<IDisposable>();
        var units = new List<List<(NifFile Nif, NiShape S)>>();
        int shapeCount = 0;
        try
        {
            RegionRigger.GatherSeedCount = combine ? seedVerts : 0;
            var eligible = new List<(NifFile Nif, NiShape S)>();
            foreach (var nif in nifs)
            {
                var shapes = nif.GetShapes();
                holders.Add(shapes);
                shapeCount += shapes.Count;
                foreach (var s in shapes)
                {
                    holders.Add(s);
                    if (!s.IsSkinned() || !Nif.BoneNames(nif, s).Contains(Nif.HeadBone)) continue;
                    eligible.Add((nif, s));
                }
            }
            if (combine) { if (eligible.Count > 0) units.Add(eligible); }
            else units.AddRange(eligible.Select(m => new List<(NifFile, NiShape)> { m }));

            int si = 0;
            foreach (var unit in units)
            {
                string p = !combine && shapeCount > 1 ? $"{prefix} s{si}" : prefix;
                // The unit as one mesh: shape k occupies vertices [off[k], off[k] + n[k]).
                var hvParts = unit.Select(m => Nif.HeadSpaceVerts(m.Nif, m.S)).ToList();
                var off = new int[unit.Count + 1];
                for (int k = 0; k < unit.Count; k++) off[k + 1] = off[k] + hvParts[k].Length;
                var hv = hvParts.SelectMany(x => x).ToArray();
                var tris = new List<int>();
                for (int k = 0; k < unit.Count; k++) tris.AddRange(Triangles(unit[k].S).Select(i => i + off[k]));
                var gParts = collision == null ? null : unit.Select(m => collision.GlobalVerts(m.Nif, m.S, Nif.HeadBone)).ToList();
                var g = gParts == null || gParts.Any(x => x == null) ? null : gParts.SelectMany(x => x!).ToArray();
                var surf = g == null ? null : collision!.HeadSurface(g);
                if (surf?.Dist is { } sd) standOff.AddRange(sd); else standKnown = false;
                var seg = Segmenter.Run(hv, tris.ToArray(), g == null ? null : collision!.BodyDistances(g), surf?.Dist);
                seg.HeadInside = surf?.Inside;
                // Hair lying below the skull follows Spine2 there (only when the mesh is skinned to it, as KS hair is).
                var shapeFrame = unit.Any(m => Nif.BoneNames(m.Nif, m.S).Contains(RegionRigger.Spine2)) ? frame : null;
                var orig = unit.SelectMany(m => OriginalWeights(m.Nif, m.S)).ToArray();
                var sum = new StressSummary { Shape = string.Join(", ", unit.Select(m => m.S.name.get())) };

                // Rig, stress test, and fall back locally until it passes: first tighten only the links that stretch (to half
                // their swing), then reduce the physics weight of only the lines that still fail (halving, down to a quarter).
                // Nothing goes rigid, and the fallbacks stop before the hair drops below the liveliness floor.
                var fb = new Fallback();
                Dictionary<int, int>? pinned = null;
                RigProposal rig;
                (string Bone, float W)[][] w;
                (Fallback Fb, RigProposal Rig, (string, float)[][] W, StressReport Rep)? prev = null;
                // Long hair gets the region rig; shorter hair too when it has a tail (ponytail, braid), which then becomes a rope.
                // ropeOnly (a separate part): only a rope (a tail hanging from the head) gets the region rig, never length alone.
                bool regions = regionsAllowed && RegionRigger.Length(seg, hv) >= RegionRigger.MinLength ||
                               (regionsAllowed || ropeOnly) && RegionRigger.Plan(seg, hv, p).Lines.Any(l => l.Bones.Any(b => b.Contains(" Rope ")));
                // Short hair: measure every strand from where it lies on the skull, so volume standing off the head is rigged too.
                if (!regions && opt.SkullRoots && seg.HeadDist != null)
                {
                    seg = Segmenter.Run(hv, tris.ToArray(), seg.BodyDist, seg.HeadDist, skullRoots: true);
                    seg.HeadInside = surf?.Inside;
                }
                if (regions) anyRegions = true; else strand = true;
                for (int round = 0; ; round++)
                {
                    rig = regions ? RegionRigger.Plan(seg, hv, p, shapeFrame) : RigPlanner.Plan(seg, hv, p, fb, pinned);
                    if (regions) { notes.AddRange(rig.Notes.Select(n => $"{sum.Shape}: {n}")); w = FinalWeights(rig, orig, uncapped: true); sum.Status = "SKIPPED"; break; }
                    w = FinalWeights(rig, orig, freeTips: true, offHead: opt.HeadAwareShortHair ? OffHeadShare(seg, hv) : null);
                    if (opt.SkipStressTest) { sum.Status = "SKIPPED"; break; }
                    var rep = StressTest.Run(seg, rig, hv, w, headM, body);
                    if (round == 0)
                    {
                        sum.FirstRound = rep;
                        pinned = rig.Lines.Where(l => l.MergedInto != null).ToDictionary(l => l.Id, l => l.MergedInto!.Value);
                        sum.Floor = Liveliness.Floor(rep.Length);
                        sum.Reference = Liveliness.KsMedian(rep.Length);
                    }
                    if (round > 0 && Liveliness.Below(rep, sum.Floor!) && prev is { } pv)
                    {
                        sum.History.Add($"round {round}: liveliness would drop below the floor (tip travel {rep.TipTravel:0.00}, mean physics {rep.MeanPhysics:0.00}); kept round {round - 1}");
                        (fb, rig, w, rep) = pv;
                        sum.Final = rep; sum.StoppedAtFloor = true;
                        break;
                    }
                    sum.Final = rep;
                    sum.Rounds = round + 1;
                    if (rep.Failures.Count == 0) break;
                    if (round == 0 && Liveliness.Below(rep, sum.Floor!))
                    {
                        sum.History.Add("round 0 is already at or below the liveliness floor: no fallbacks applied");
                        sum.StoppedAtFloor = true;
                        break;
                    }
                    prev = (fb.Clone(), rig, w, rep);
                    bool changed = false;
                    foreach (var f in rep.Failures.Where(f => f.Line >= 0).OrderBy(f => f.Line).ThenBy(f => f.Joint))
                    {
                        string why = $"{f.Check} {f.Value:0.00} in {f.Pose}";
                        var key = (f.Line, f.Joint);
                        float js = fb.Joint.GetValueOrDefault(key, 1f);
                        if (js > 0.5f) { fb.Joint[key] = 0.5f; changed = true; sum.History.Add($"round {round}: line {f.Line} link {f.Joint}: {why} -> half the swing on that link"); continue; }
                        float ws = fb.Weight.GetValueOrDefault(f.Line, 1f);
                        if (ws > 0.26f) { fb.Weight[f.Line] = ws * 0.5f; changed = true; sum.History.Add($"round {round}: line {f.Line}: {why} -> physics weight x{ws * 0.5f:0.##}"); }
                    }
                    if (!changed || round >= 12) break;
                }
                sum.Chains = rig.Lines.Count(l => l.Live && l.Bones.Length > 0);
                sum.Bones = rig.BoneCount;
                sum.Fallbacks = fb.Count;
                sum.Lines = rig.Lines.Select(l => (object)new
                {
                    Line = l.Id, l.Piece, l.Card, l.MergedInto, Bones = l.Bones.Length, l.JointScale, l.WeightScale, l.Contact, Hangs = l.Attach,
                }).ToList();
                sum.ContactChains = rig.Lines.Count(l => l.Live && l.Bones.Length > 0 && l.Contact);

                // Honest rigid share: hair that should move (beyond the scalp blend) but ends with no physics weight.
                var chainBones = rig.Lines.Where(l => l.Live).SelectMany(l => l.Bones).ToHashSet();
                var shouldMove = Enumerable.Range(0, hv.Length)
                    .Where(i => seg.Rep[i] == i && seg.Pieces[seg.PieceOf[i]].Kind != PieceKind.ScalpCap && seg.S[i] >= RigPlanner.RigidHang + RigPlanner.Blend).ToArray();
                int still = shouldMove.Count(i => w[i].Where(x => chainBones.Contains(x.Bone)).Sum(x => x.W) < 0.05f);
                sum.RigidSharePct = shouldMove.Length == 0 ? 0 : MathF.Round(100f * still / shouldMove.Length, 1);
                if (sum.Status != "SKIPPED")
                    sum.Status = sum.RigidSharePct > 30 || sum.Final!.Failures.Any(f => f.Check == "weights") ? "FAIL"
                        : fb.Count > 0 || sum.Final.Failures.Count > 0 ? "PARTIAL" : "PASS";
                notes.Add($"{sum.Shape}: stress {sum.Status}" + (fb.Count > 0 ? $", {fb.Count} local fallback(s)" : "") + $", {sum.RigidSharePct}% rigid");
                stress.Add(sum);

                // Hair that starts inside the head collider (or its margin) would be pushed out by SMP every frame: it keeps no
                // physics weight there, and regains it smoothly further out. After the stress verdict, which judges the rig itself.
                if (surf != null)
                {
                    int cleared = ClearHeadOverlap(w, surf.Value.Signed, hv, shapeFrame);
                    if (cleared > 0) notes.Add($"{sum.Shape}: {cleared} vertices start inside the head collider: physics weight cleared there (blended out over {CollisionSetup.ClearBlend} units)");
                }

                // Only the strand rig holds its shape (per chain in Inspect and Fix's group plan; see ProcXml.Build).
                var shapeChains = rig.Chains(hold: !regions);
                if (shapeChains.Count == 0) notes.Add($"{sum.Shape}: no strand long enough for a chain");
                chains.AddRange(shapeChains);
                links.AddRange(rig.BundleLinks());
                var ropeVerts = rig.RopeVerts is { } rv && surf is { } sf && seg.BodyDist is { } bdist
                    // Only the moving part of the rope: the hair at its tie stays with the head and is never pushed.
                    ? Enumerable.Range(0, hv.Length).Where(v => rv[v] && w[v].Where(x => !x.Bone.StartsWith("NPC ")).Sum(x => x.W) >= 0.5f)
                        .ToDictionary(v => v, v => (MathF.Abs(sf.Signed[v]), bdist[v])) : null;
                for (int k = 0; k < unit.Count; k++)
                {
                    int a = off[k], b = off[k + 1];
                    (float, float)[]? ropeClear = ropeVerts?.Where(kv => kv.Key >= a && kv.Key < b).Select(kv => kv.Value).ToArray();
                    plans.Add(new ShapePlan(unit[k].S.name.get(), hv[a..b], w[a..b], ropeClear));
                }
                si++;
            }
        }
        finally
        {
            RegionRigger.GatherSeedCount = 0;
            foreach (var h in holders) h.Dispose();
        }
        float? stand = null;
        if (standKnown && standOff.Count > 0) { standOff.Sort(); stand = standOff[Math.Min(standOff.Count - 1, (int)(standOff.Count * 0.99))]; }
        return new Rigged(chains, plans, notes, links, stress, strand) { Regions = anyRegions, StandOff = stand };
    }

    /// <summary>Near the head collider a vertex keeps its physics weight only when that is the majority of its weight (see <see cref="ClearHeadOverlap"/>).</summary>
    internal const float MinPhysicsNearHead = 0.5f;

    /// <summary>
    /// Clears the physics weight of every vertex that starts inside the head collider or its margin, blending back to full over
    /// <see cref="CollisionSetup.ClearBlend"/> beyond it (<see cref="CollisionSetup.PhysicsKeep"/>). The weight taken from the physics
    /// bones goes to the vertex's own non-physics weights, or to the head (the body by height where the mesh is skinned to Spine2).
    /// Returns how many vertices changed.
    /// </summary>
    internal static int ClearHeadOverlap((string Bone, float W)[][] w, float[] signed, Vector3[] hv, RegionRigger.BodyFrame? frame)
    {
        int changed = 0;
        for (int v = 0; v < w.Length; v++)
        {
            float keep = CollisionSetup.PhysicsKeep(signed[v]);
            if (keep >= 1f) continue;
            float phys = w[v].Where(x => x.Bone.StartsWith("SMPA")).Sum(x => x.W);
            if (phys <= 1e-4f) continue;
            // A vertex left with a minority of physics weight next to the colliders is worse than a static one: the head and body
            // carry most of it, so a contact cannot be resolved there and SMP throws the few physics bones it has (a strand stretching
            // out sideways after an SMP reset). Where physics would be a minority, none is kept.
            if (phys * keep < MinPhysicsNearHead) keep = 0f;
            var acc = new Dictionary<string, float>();
            foreach (var (b, x) in w[v].Where(x => !x.Bone.StartsWith("SMPA"))) acc[b] = acc.GetValueOrDefault(b) + x;
            float rest = acc.Values.Sum(), freed = phys * (1 - keep);
            if (rest > 1e-4f) foreach (var b in acc.Keys.ToList()) acc[b] += freed * acc[b] / rest;
            else foreach (var (b, x) in frame?.At(hv[v].Z) ?? [(RigPlanner.Head, 1f)]) acc[b] = acc.GetValueOrDefault(b) + freed * x;
            foreach (var (b, x) in w[v].Where(x => x.Bone.StartsWith("SMPA"))) acc[b] = acc.GetValueOrDefault(b) + x * keep;
            var top = acc.Where(kv => kv.Value > 1e-4f).OrderByDescending(kv => kv.Value).Take(4).ToArray();
            float sum = top.Sum(kv => kv.Value);
            w[v] = top.Select(kv => (kv.Key, kv.Value / sum)).ToArray();
            changed++;
        }
        return changed;
    }

    /// <summary>The output NIF points at an XML other than the one this mesh would get on its own: another hair's conversion wrote it as its part.</summary>
    private static bool WrittenByAnotherHair(OutputPaths paths)
    {
        static string Norm(string? s) => (s ?? "").Replace('/', '\\').Trim().ToLowerInvariant();
        try
        {
            using var n = Nif.Load(paths.Nif);
            string? x = Nif.SmpXmlPath(n);
            return x != null && Norm(x) != Norm(paths.XmlRef);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or EndOfStreamException) { return false; }
    }

    /// <summary>The mesh is an extra part of another head part (a braid or bun attached to a hair).</summary>
    private bool IsExtraPart(string meshRel)
    {
        string m = HeadPartIndex.Norm(meshRel);
        return headParts != null && headParts.Values.Any(h => h.ExtraParts.Contains(m));
    }

    /// <summary>The neck and Spine2 joints in head space, from the skeleton in the load order (null without one).</summary>
    private static RegionRigger.BodyFrame? BodyFrameOf(CollisionSetup? collision)
    {
        if (collision == null || !collision.Skeleton.TryGetValue(Nif.HeadBone, out var h) || !collision.Skeleton.TryGetValue(ColliderBuilder.NeckBone, out var n)
            || !collision.Skeleton.TryGetValue(RegionRigger.Spine2, out var sp)) return null;
        if (!System.Numerics.Matrix4x4.Invert(StressTest.ToMatrix(h), out var inv)) return null;
        float Z(nifly.MatTransform m) => Vector3.Transform(Vector3.Zero, StressTest.ToMatrix(m) * inv).Z;
        return new RegionRigger.BodyFrame(Z(n), Z(sp));
    }

    /// <summary>
    /// Proposal weights to NIF weights: the head share keeps the original weights; the physics share is capped for
    /// short hair (KS's Amor tips: 0.35; long hair tips move fully).
    /// </summary>
    /// <param name="freeTips">Per-strand rig (short hair): the cap applies to the upper strand only and rises to full
    /// physics over the last 40% of each chain, as on KS's hand-made rigs (their tips move fully: p95 physics weight 0.93-1.0,
    /// against 0.35-0.64 under a flat cap, which left short hair stiff).</param>
    /// <param name="uncapped">Region rig: no cap at all. Below the scalp blend every vertex is 100% on its chain, with no
    /// head, neck or spine weight left (KS's hand rigs: 0.00 in the bottom fifth of every long hair).</param>
    internal static (string Bone, float W)[][] FinalWeightsForTest(RigProposal rig, (string Bone, float W)[][] orig) => FinalWeights(rig, orig, uncapped: true);

    /// <summary>A strand lifts off the head where it first stands this far off the head's surface (units).</summary>
    public const float LiftOff = 1.0f;
    /// <summary>Along the strand, physics ramps in over this many units after the lift-off point.</summary>
    public const float LiftBlend = 3f;

    /// <summary>Touching strands closer than this (units) count as one surface when measuring how far hair is from the head.</summary>
    public const float StrandReach = 0.6f;
    /// <summary>Head-space height below which hair close to the head surface rests on the neck, not on the skull.</summary>
    public const float SkullBottom = 0f;

    /// <summary>
    /// Per vertex, how much of the rig's physics weight it takes when the head's surface is known: the distance travelled from
    /// the head (from hair standing less than <see cref="LiftOff"/> off it), measured over the hair itself, along its own strand
    /// and across to touching strands (closer than <see cref="StrandReach"/>), ramping to full physics over
    /// <see cref="LiftBlend"/> units. Touching strands thus get the same share side by side instead of one staying on the head
    /// while its neighbour swings. Null without a head surface.
    /// </summary>
    internal static float[]? OffHeadShare(Segmentation seg, Vector3[] hv)
    {
        if (seg.HeadDist is not { } hd) return null;
        int n = hv.Length;
        var cells = new Dictionary<(int, int, int), List<int>>();
        (int, int, int) Key(Vector3 p) => ((int)MathF.Floor(p.X / StrandReach), (int)MathF.Floor(p.Y / StrandReach), (int)MathF.Floor(p.Z / StrandReach));
        for (int v = 0; v < n; v++) if (seg.Rep[v] == v) { var k = Key(hv[v]); if (!cells.TryGetValue(k, out var l)) cells[k] = l = []; l.Add(v); }
        var dist = Enumerable.Repeat(float.MaxValue, n).ToArray();
        var pq = new PriorityQueue<int, float>();
        // Hair on the skull (not hair resting against the neck lower down, which hangs free) is where the distance starts.
        for (int v = 0; v < n; v++) if (seg.Rep[v] == v && hd[v] < LiftOff && hv[v].Z >= SkullBottom) { dist[v] = 0; pq.Enqueue(v, 0); }
        while (pq.TryDequeue(out int a, out float d))
        {
            if (d > dist[a]) continue;
            void Relax(int b) { float nd = d + Vector3.Distance(hv[a], hv[b]); if (nd < dist[b]) { dist[b] = nd; pq.Enqueue(b, nd); } }
            foreach (int b in seg.Adj[a]) Relax(b);
            var (x, y, z) = Key(hv[a]);
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                if (cells.TryGetValue((x + dx, y + dy, z + dz), out var l))
                    foreach (int b in l) if (b != a && Vector3.DistanceSquared(hv[a], hv[b]) <= StrandReach * StrandReach) Relax(b);
        }
        var f = new float[n];
        for (int v = 0; v < n; v++) { float dv = dist[seg.Rep[v]]; f[v] = dv == float.MaxValue ? 1f : Rigger.Smooth(0, LiftBlend, dv); }
        return f;
    }

    private static (string Bone, float W)[][] FinalWeights(RigProposal rig, (string Bone, float W)[][] orig, bool freeTips = false, bool uncapped = false, float[]? offHead = null)
    {
        float maxLen = rig.Lines.Where(l => l.Live && l.Bones.Length > 0).Select(l => l.Length).DefaultIfEmpty(0).Max();
        float cap = uncapped ? 1f : Math.Clamp((maxLen - 10f) / 25f, 0.35f, 1f);
        // Position of each bone along its chain: 0 at the root bone, 1 at the last.
        var along = rig.Lines.Where(l => l.Live && l.Bones.Length > 0)
            .SelectMany(l => l.Bones.Select((b, j) => (b, F: l.Bones.Length == 1 ? 1f : j / (float)(l.Bones.Length - 1))))
            .ToDictionary(x => x.b, x => x.F);
        var scaleOf = rig.Lines.Where(l => l.Live).SelectMany(l => l.Bones.Select(b => (b, l.WeightScale))).ToDictionary(x => x.b, x => x.WeightScale);
        var res = new (string, float)[orig.Length][];
        for (int v = 0; v < orig.Length; v++)
        {
            var pw = rig.Weights[v];
            if (rig.RopeVerts?[v] == true)
            {
                res[v] = pw.Select(x => (x.Bone == RigPlanner.Head ? Nif.HeadBone : x.Bone, x.W)).ToArray();
                continue;
            }
            float chain = pw.Where(x => x.Bone != RigPlanner.Head).Sum(x => x.W);
            // Lines whose weight the stress test reduced move less (weighted by how much of the vertex they carry).
            float ws = chain <= 0 ? 1 : pw.Where(x => x.Bone != RigPlanner.Head).Sum(x => x.W * (scaleOf.TryGetValue(x.Bone, out var k) ? k : 1f)) / chain;
            float capV = cap;
            if (offHead != null && !uncapped) capV = offHead[v];
            else if (freeTips && chain > 0)
            {
                float f = pw.Where(x => x.Bone != RigPlanner.Head).Sum(x => x.W * along.GetValueOrDefault(x.Bone)) / chain;
                capV = cap + (1 - cap) * Rigger.Smooth(0.6f, 1f, f);
            }
            float physC = chain * capV * ws;
            var acc = new Dictionary<string, float>();
            foreach (var (b, x) in orig[v]) acc[b] = acc.GetValueOrDefault(b) + x * (1 - physC);
            if (chain > 0) foreach (var (b, x) in pw) if (b != RigPlanner.Head) acc[b] = acc.GetValueOrDefault(b) + x / chain * physC;
            var top = acc.Where(kv => kv.Value > 1e-4f).OrderByDescending(kv => kv.Value).Take(4).ToArray();
            float s = top.Sum(kv => kv.Value);
            res[v] = s <= 0 ? [(Nif.HeadBone, 1f)] : top.Select(kv => (kv.Key, kv.Value / s)).ToArray();
        }
        return res;
    }

    /// <summary>Hair margin for hairs with a rope (braid, ponytail), when the rest check allows it (units).</summary>
    public const float RopeMargin = 0.3f;

    /// <summary>Hair vertices at bind pose in skeleton space, with their physics weight (share not on NPC bones).</summary>
    private static (Vector3[] Verts, float[] Phys) HairGlobal(NifFile nif, Rigged rig, CollisionSetup collision)
    {
        var verts = new List<Vector3>(); var phys = new List<float>();
        using var shapes = nif.GetShapes();
        foreach (var p in rig.Plans)
        {
            var s = shapes.FirstOrDefault(x => x.name.get() == p.Shape);
            var g = s == null ? null : collision.GlobalVerts(nif, s, Nif.HeadBone);
            if (g == null || g.Length != p.Weights.Length) continue;
            verts.AddRange(g);
            phys.AddRange(p.Weights.Select(w => w.Where(x => !x.Bone.StartsWith("NPC ")).Sum(x => x.W)));
        }
        foreach (var s in shapes) s.Dispose();
        return (verts.ToArray(), phys.ToArray());
    }

    /// <summary>The hair vertices of every NIF of the hair together (the collider margins fit the whole hair, parts included).</summary>
    private static (Vector3[] Verts, float[] Phys) HairGlobalAll(IEnumerable<(NifFile Nif, Rigged Rig)> all, CollisionSetup collision)
    {
        var v = new List<Vector3>(); var w = new List<float>();
        foreach (var (n, r) in all) { var (g, pw) = HairGlobal(n, r, collision); v.AddRange(g); w.AddRange(pw); }
        return (v.ToArray(), w.ToArray());
    }

    /// <summary>Every bone any shape in the NIF is skinned to (hair and colliders).</summary>
    private static List<string> AllSkinBones(NifFile nif)
    {
        var all = new List<string>();
        using var shapes = nif.GetShapes();
        foreach (var s in shapes) using (s) if (s.IsSkinned()) foreach (var b in Nif.BoneNames(nif, s)) if (!all.Contains(b)) all.Add(b);
        return all;
    }

    private static (string Bone, float W)[][] OriginalWeightsOf(NifFile nif, string shape)
    {
        using var shapes = nif.GetShapes();
        foreach (var s in shapes) using (s) if (s.name.get() == shape) return OriginalWeights(nif, s);
        throw new InvalidOperationException($"shape {shape} not found");
    }

    private static List<(string Shape, Vector3[] Verts)> HeadVertsOf(NifFile nif)
    {
        var r = new List<(string, Vector3[])>();
        using var shapes = nif.GetShapes();
        foreach (var s in shapes)
            using (s)
                if (s.IsSkinned() && Nif.BoneNames(nif, s).Contains(Nif.HeadBone))
                    r.Add((s.name.get(), Nif.HeadSpaceVerts(nif, s)));
        return r;
    }

    private static double MeanNearest(Vector3[] a, Vector3[] b)
    {
        int step = Math.Max(1, a.Length / 400);
        var idx = Enumerable.Range(0, (a.Length + step - 1) / step).Select(i => i * step).ToArray();
        var d = new double[idx.Length];
        Parallel.For(0, idx.Length, k => d[k] = Vector3.Distance(a[idx[k]], b[NearestIndex(b, a[idx[k]], -1)]));
        return d.Average();
    }

    /// <summary>Adds the chain nodes under NPC Head, re-weights the listed shapes and adds the SMP extra data.</summary>
    private static void RigNif(NifFile nif, List<HairChain> chains, Dictionary<string, Func<int, (string Bone, float W)[]>> weights, string xmlRef)
    {
        using var head = nif.FindBlockByNameNiNode(Nif.HeadBone) ?? AddHead(nif);
        foreach (var c in chains)
        {
            var parent = head;
            for (int j = 0; j < c.Bones.Length; j++)
            {
                var local = j == 0 ? c.Joints[0] : c.Joints[j] - c.Joints[j - 1];
                using var xf = Translation(local);
                var node = nif.FindBlockByNameNiNode(c.Bones[j]) ?? nif.AddNode(c.Bones[j], xf, parent);
                if (!ReferenceEquals(parent, head)) parent.Dispose();
                parent = node;
            }
            if (!ReferenceEquals(parent, head)) parent.Dispose();
        }
        var jointOf = chains.SelectMany(c => c.Bones.Select((b, j) => (b, c.Joints[j]))).ToDictionary(x => x.b, x => x.Item2);

        using (var shapes = nif.GetShapes())
            foreach (var s in shapes)
                using (s)
                {
                    if (!weights.TryGetValue(s.name.get(), out var wf)) continue;
                    using var headXf = Nif.HeadXf(nif, s);
                    var bones = Nif.BoneNames(nif, s);
                    int nv = s.GetNumVertices();
                    var named = Enumerable.Range(0, nv).Select(wf).ToArray();
                    foreach (var b in named.SelectMany(w => w.Select(x => x.Bone)).Distinct())
                        if (!bones.Contains(b)) bones.Add(b);
                    var perVert = named.Select(w => w.Select(x => (bones.IndexOf(x.Bone), x.W)).ToArray()).ToArray();
                    // Bones are axis-aligned with the head: head space -> bone space is a translation by -joint.
                    SkinWriter.Apply(nif, s, bones, b =>
                    {
                        using var t = Translation(-jointOf[b]);
                        return t.ComposeTransforms(headXf);
                    }, perVert);
                }

        using var root = nif.GetRootNode();
        nif.AddStringExtraDataToNode((int)nif.GetBlockID(root), Nif.SmpExtraDataName, xmlRef);
    }

    private static NiNode AddHead(NifFile nif)
    {
        using var shapes = nif.GetShapes();
        using var s = shapes[0];
        using var h = Nif.HeadXf(nif, s);
        using var inv = h.InverseTransform();
        using var root = nif.GetRootNode();
        return nif.AddNode(Nif.HeadBone, inv, root);
    }

    private static MatTransform Translation(Vector3 v)
    {
        var t = new MatTransform();
        using var tr = new nifly.Vector3(v.X, v.Y, v.Z);
        t.translation = tr;
        return t;
    }

    private static int[] Triangles(NiShape s)
    {
        using var tv = new vectorTriangle();
        if (!s.GetTriangles(tv)) return [];
        var r = new int[tv.Count * 3];
        for (int i = 0; i < tv.Count; i++)
            using (var t = tv[i]) { r[3 * i] = t.p1; r[3 * i + 1] = t.p2; r[3 * i + 2] = t.p3; }
        return r;
    }

    private static (string Bone, float W)[][] OriginalWeights(NifFile nif, NiShape s)
    {
        var bones = Nif.BoneNames(nif, s);
        return Nif.Weights(nif, s).Select(w =>
        {
            var x = w.Where(p => p.Bone < bones.Count).Select(p => (bones[p.Bone], p.W)).ToArray();
            return x.Length > 0 ? x : [(Nif.HeadBone, 1f)];
        }).ToArray();
    }

    private static int NearestIndex(Vector3[] pts, Vector3 p, int hint)
    {
        int best = 0; float bd = float.MaxValue;
        for (int i = 0; i < pts.Length; i++) { float d = Vector3.DistanceSquared(p, pts[i]); if (d < bd) { bd = d; best = i; } }
        float tol = MathF.Sqrt(bd) + 1e-3f;
        return hint >= 0 && hint < pts.Length && Vector3.DistanceSquared(p, pts[hint]) <= tol * tol ? hint : best;
    }

    /// <summary>KS-style hairline companion: "&lt;name&gt;hl.nif" next to the hair (any case).</summary>
    public static string? Companion(string nifPath)
    {
        string dir = Path.GetDirectoryName(nifPath)!;
        string want = Path.GetFileNameWithoutExtension(nifPath) + "hl.nif";
        return Directory.EnumerateFiles(dir, "*.nif").FirstOrDefault(f => Path.GetFileName(f).Equals(want, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Bone prefix from the mesh path, so different hairs (and elf variants) never share bone names.</summary>
    private static string BonePrefix(string meshRel)
    {
        string dir = Path.GetFileName(Path.GetDirectoryName(meshRel) ?? "");
        string file = Path.GetFileNameWithoutExtension(meshRel);
        string tag = Regex.Replace(file, @"[^A-Za-z0-9]+", "");
        if (dir.Equals("elves", StringComparison.OrdinalIgnoreCase)) tag += "Elf";
        return "SMPA " + tag;
    }
}

internal sealed class ChainInfo
{
    public int Bones { get; set; }
    public float LengthUnits { get; set; }
    public float CenterDeg { get; set; }
    public string Root { get; set; } = "";

    public static ChainInfo From(HairChain c) => new()
    {
        Bones = c.Bones.Length,
        LengthUnits = MathF.Round(c.Length, 1),
        CenterDeg = MathF.Round(c.CenterDeg),
        Root = c.Joints[0].ToString("0.0", CultureInfo.InvariantCulture),
    };
}

/// <summary>Builds an SMP XML for procedural chains from built-in defaults.</summary>
internal static class ProcXml
{
    private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static XElement V(string name, float x, float y, float z) =>
        new(name, new XAttribute("x", F(x)), new XAttribute("y", F(y)), new XAttribute("z", F(z)));
    private static XElement Identity(string name) => new(name,
        new XElement("basis", new XAttribute("x", 0), new XAttribute("y", 0), new XAttribute("z", 0), new XAttribute("w", 1)),
        V("origin", 0, 0, 0));

    /// <summary>
    /// Angular limits (radians) of each link: about x forward/back swing, about y sideways (tighter, against splaying),
    /// about z twist along the strand. Longer hair swings a little more.
    /// </summary>
    /// <summary>Extra damping on soft-contact strands (roots resting on the body).</summary>
    public const float ContactDamping = 0.15f;

    public static (float Swing, float Side, float Twist) Limits(float maxLen)
    {
        float swing = Math.Clamp(0.25f + maxLen * 0.003f, 0.25f, 0.4f);
        return (swing, swing * 0.6f, 0.15f);
    }

    /// <param name="anchors">Skeleton bones the NIF's shapes are skinned to. FSMP only skins a collision shape's
    /// vertices to bones declared in the XML, so every one is declared, as a kinematic (mass 0) body.</param>
    /// <summary>Short hair (per-strand rig): links spring back to the rest pose with this stiffness (KS's short hairs: 50).</summary>
    public const float HoldStiffness = 50f;
    /// <summary>... and swing at most this far (radians; KS's short hairs: 0.1-0.2).</summary>
    public const float HoldSwing = 0.2f;

    /// <param name="holdShape">Short hair (per-strand rig): the links spring back to the rest pose and swing less, so gravity
    /// does not drag the volume down (without a spring, every link sags to its limit).</param>
    public static XDocument Build(List<HairChain> chains, List<string> hairShapes, List<EmbeddedCollider> colliders,
        List<string> anchors, string source, IReadOnlyList<string>? externalTags = null, List<(string A, string B)>? bundleLinks = null,
        float hairMargin = 0, bool holdShape = false, bool holdPerChain = false)
    {
        float maxLen = chains.Max(c => c.Length);
        // KS long hairs use damping 0.6-0.7; longer hair gets slightly more damping and a little more swing.
        // KS long hairs use damping 0.6-0.7.
        float damping = Math.Clamp(0.6f + maxLen * 0.003f, 0.6f, 0.7f);
        var (swing, side, twist) = Limits(maxLen);
        // holdPerChain (Inspect and Fix's group plan): only the chains marked Hold (per-strand rig) hold their shape; rope and region
        // chains keep the free limits. Otherwise the whole hair holds, as always.
        bool Held(HairChain c) => holdShape && (!holdPerChain || c.Hold);
        var (hSwing, hSide, hTwist) = (MathF.Min(swing, HoldSwing), MathF.Min(side, HoldSwing * 0.6f), MathF.Min(twist, HoldSwing));

        var sys = new XElement("system");
        sys.Add(new XComment($" Generated by smp-hair-tool from {source}: {chains.Count} chains, {chains.Sum(c => c.Bones.Length)} bones. "));

        // Colliders: hidden meshes inside this NIF, so "private" is enough and nothing outside is needed.
        foreach (var c in colliders)
            sys.Add(new XElement("per-triangle-shape", new XAttribute("name", c.Shape),
                new XElement("margin", F(c.Margin)),
                new XElement("penetration", F(c.Penetration)),
                new XElement("shared", "private"),
                new XElement("tag", c.Tag),
                new XElement("can-collide-with-tag", "hair")));

        // Declared before bone-default, so mass 0: kinematic anchors that follow the skeleton.
        // As in KS, each chain's first bone is kinematic too: the root of every strand bundle follows the head.
        // A chain that hangs from another chain (split strand, floating card) has a dynamic root, linked to that chain below.
        // The first bone of every chain must be kinematic (tested in game: a dynamic rope root tied to the head or to another chain
        // by a constraint lets the strand fly off or stretch after a physics reset). So a chain hanging from the head or from
        // another chain also starts with a kinematic bone that follows its node under the head, with no constraint of its own.
        // The one exception is a chain that hangs from Spine2: its root has to follow the body, not the head.
        bool RootDynamic(HairChain c) => c.AttachBone == RegionRigger.Spine2;
        var kinematic = anchors.Prepend(Nif.HeadBone).Concat(chains.Where(c => !RootDynamic(c)).Select(c => c.Bones[0])).Distinct().ToList();
        foreach (var b in kinematic)
            sys.Add(new XElement("bone", new XAttribute("name", b)));

        sys.Add(new XElement("bone-default",
            new XElement("mass", "0.3"),
            V("inertia", 10, 10, 10),
            Identity("centerOfMassTransform"),
            new XElement("linearDamping", F(damping)),
            new XElement("angularDamping", F(damping)),
            new XElement("friction", "0.3"),
            new XElement("rollingFriction", "0"),
            new XElement("restitution", "0")));
        foreach (var b in chains.Where(c => !c.Contact).SelectMany(c => c.Bones).Where(b => !kinematic.Contains(b))) sys.Add(new XElement("bone", new XAttribute("name", b)));
        // Soft contact: strands whose root rests on the body settle instead of bouncing: more damping, no restitution.
        var contactBones = chains.Where(c => c.Contact).SelectMany(c => c.Bones).Where(b => !kinematic.Contains(b)).ToList();
        if (contactBones.Count > 0)
        {
            float cd = MathF.Min(0.9f, damping + ContactDamping);
            sys.Add(new XElement("bone-default",
                new XElement("mass", "0.3"),
                V("inertia", 10, 10, 10),
                Identity("centerOfMassTransform"),
                new XElement("linearDamping", F(cd)),
                new XElement("angularDamping", F(MathF.Min(0.95f, cd + 0.05f))),
                new XElement("friction", "0.5"),
                new XElement("rollingFriction", "0"),
                new XElement("restitution", "0")));
            foreach (var b in contactBones) sys.Add(new XElement("bone", new XAttribute("name", b)));
        }

        XElement ConstraintDefault(float x, float y, float z, float k = 0) => new("generic-constraint-default",
            Identity("frameInA"),
            new XElement("useLinearReferenceFrameA", "false"),
            V("linearLowerLimit", 0, 0, 0), V("linearUpperLimit", 0, 0, 0),
            V("angularLowerLimit", -x, -y, -z), V("angularUpperLimit", x, y, z),
            V("linearStiffness", 0, 0, 0), V("angularStiffness", k, k, k),
            V("linearDamping", 0, 0, 0), V("angularDamping", 0, 0, 0),
            V("linearEquilibrium", 0, 0, 0), V("angularEquilibrium", 0, 0, 0));

        // Links only (the kinematic first bone needs no constraint). Sideways and twist are tighter than
        // forward/back so a bundle swings as one piece instead of splaying.
        // Each link's limits scale with its chain's per-link scale (tightened links, soft contact): one default per scale.
        var allLinks = chains.SelectMany(c => c.Bones.Skip(1).Select((b, j) => (A: b, B: c.Bones[j], K: c.Scale(j + 1), Hold: Held(c))))
            .Concat(chains.Where(c => RootDynamic(c)).Select(c => (A: c.Bones[0], B: c.AttachBone!, K: c.Scale(0), Hold: Held(c))));
        foreach (var grp in allLinks.GroupBy(l => (K: MathF.Round(l.K, 3), l.Hold)).OrderBy(g => g.Key.Hold).ThenByDescending(g => g.Key.K))
        {
            float k = grp.Key.K;
            bool hold = grp.Key.Hold;
            sys.Add(hold ? ConstraintDefault(hSwing * k, hSide * k, hTwist * k, HoldStiffness) : ConstraintDefault(swing * k, side * k, twist * k));
            sys.Add(new XElement("constraint-group", grp.Select(l =>
                new XElement("generic-constraint", new XAttribute("bodyA", l.A), new XAttribute("bodyB", l.B)))));
        }

        // Bundles: bones at the same depth on neighbouring strands of one bundle stay close, so a bundle swings as one
        // piece instead of splaying. Loose limits: they may slide a little against each other.
        if (bundleLinks is { Count: > 0 })
        {
            var defaults = ConstraintDefault(0.3f, 0.3f, 0.3f);
            defaults.Element("linearLowerLimit")!.ReplaceWith(V("linearLowerLimit", -1, -1, -1));
            defaults.Element("linearUpperLimit")!.ReplaceWith(V("linearUpperLimit", 1, 1, 1));
            sys.Add(defaults);
            sys.Add(new XElement("constraint-group", bundleLinks.Select(l =>
                new XElement("generic-constraint", new XAttribute("bodyA", l.A), new XAttribute("bodyB", l.B)))));
        }

        foreach (var s in hairShapes.Distinct())
            sys.Add(new XElement("per-vertex-shape", new XAttribute("name", s),
                new XElement("margin", hairMargin.ToString(CultureInfo.InvariantCulture)), // as KS: the colliders carry the margin (ropes: a little of their own)
                // Colliders outside this NIF (on the body) need cross-mesh collision on the same skeleton: "internal".
                new XElement("shared", externalTags is { Count: > 0 } ? "internal" : "private"),
                new XElement("tag", "hair"),
                colliders.Select(c => c.Tag).Concat(externalTags ?? []).Distinct().Select(t => new XElement("can-collide-with-tag", t))));

        return new XDocument(new XDeclaration("1.0", "UTF-8", null), sys);
    }
}
