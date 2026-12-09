using Vector3 = System.Numerics.Vector3;

namespace SmpHairTool;

/// <summary>
/// Simple rig for longer hair: the hair is grouped into a few big regions by where each piece's lower half hangs (in front
/// of the left shoulder, in front of the right shoulder, down the back), and each region moves as one sheet on one or two
/// linked chains. Every vertex (strands, wisps, folds, floating bits) takes its region's weights by its depth below the
/// scalp, so nothing can come loose from its region or the head. FSMP does the rest.
/// </summary>
internal static class RegionRigger
{
    /// <summary>Hair whose deepest point hangs at least this far below the scalp gets the region rig; shorter hair keeps the strand rig.</summary>
    public const float MinLength = 30f;
    /// <summary>Head space: hair whose lower half hangs at y above this is in front of the shoulders.</summary>
    public const float FrontY = 2f;
    /// <summary>A region with less than this share of the moving hair joins a neighbour.</summary>
    public const float MinRegionShare = 0.15f;
    /// <summary>A back region wider than this (left to right, units) gets two linked chains instead of one.</summary>
    public const float WideBack = 16f;
    public const int MinBones = 4, MaxBones = 5;
    /// <summary>Rope (ponytail, braid, tail): at least this long below its tie point ...</summary>
    public const float RopeLength = 12f;
    /// <summary>... and no wider than this anywhere below it (units, across the hair seen from above).</summary>
    public const float RopeWidth = 6f;
    /// <summary>The ponytail mass above a braid may be this wide (units) and still be part of the rope.</summary>
    public const float RopeMassWidth = 10f;
    /// <summary>Above a rope, a region shorter than this gets no chain of its own (the rope then swings from the head).</summary>
    public const float MinSheet = 8f;
    public const int RopeBones = 5;
    /// <summary>Hair (outside any rope) shorter than this gets no chain of its own and stays on the head (units).</summary>
    public const float MinChain = 6f;
    /// <summary>Empty 2-unit bands bridged inside a rope; a longer gap ends it.</summary>
    public const int MaxGap = 1;
    /// <summary>A rope that climbs into another region hangs from a sheet chain whose hair lies this close to its tie (units).</summary>
    public const float ParentReach = 4f;
    /// <summary>A card continues a rope's stack when its centre lies this close (seen from above) to the rope's top (units).</summary>
    public const float StackReach = 2.5f;
    /// <summary>... and at least this share of it lies over the rope's top, seen from above (strands beside the rope do not).</summary>
    public const float StackOverlap = 0.8f;
    /// <summary>
    /// With the head's surface known: a ponytail or braid card stands at least this far off the head (median, units), while hair
    /// lying on the scalp, behind the ears or at the nape is within <see cref="HugDist"/> of it.
    /// </summary>
    public const float StandOff = 1.5f;
    /// <summary>Hair rooted in the scalp this close to the head (median of the card, units) hugs it: it is never on a rope, and next to a rope it gets no chain.</summary>
    public const float HugDist = 1.2f;
    /// <summary>The same for a floating card (not rooted in the scalp): a braid's cards pass close to the neck and stay on the rope.</summary>
    public const float FloatingHugDist = 0.5f;
    /// <summary>... and only a card that ends above this height (head space, about the jaw): a lock hanging down beside the neck hangs free.</summary>
    public const float HugLowest = -4f;
    /// <summary>A scalp-class card standing at least this far off the head (median, units) beside a rope is part of the braid inside the scalp hair.</summary>
    public const float StuckStandOff = 1.25f;
    /// <summary>... reaching at least this far below the rope's tie (units); hair-tie wraps around the tie do not.</summary>
    public const float StuckDepth = 6f;
    /// <summary>A braid strip closer than this to the head or neck surface (units) still lies on them: the rope starts below the lowest such point.</summary>
    public const float NapeDist = 1.0f;
    /// <summary>A strip lies along the braid when at least this share of it touches the rope.</summary>
    public const float AlongShare = 0.1f;
    /// <summary>Ropes longer than <see cref="LongRope"/> units get <see cref="LongRopeBones"/> bones.</summary>
    public const float LongRope = 40f;
    public const int LongRopeBones = 7;
    public const float BoneSpacing = 8f;
    /// <summary>The region rig's centerline is sampled every <see cref="CenterBand"/> units of depth, with one bone about every
    /// <see cref="DenseSpacing"/> units, up to <see cref="DenseMaxBones"/> per chain (long hair).</summary>
    public const float CenterBand = 0.5f, DenseSpacing = 5f;
    public const int DenseMaxBones = 10;
    /// <summary>
    /// A rope bone with at least this share of its hair inside the head collider stays static (the rope starts below it).
    /// Hair lying on the face or forehead is a third or more; ropes that only brush the head stay well under (2-6%).
    /// </summary>
    public const float InsideShare = 0.05f;

    /// <summary>A small front region joins the back's chain only if all its pieces lie within this many units of a back piece.</summary>
    public const float JoinReach = 10f;

    private enum Region { Back, FrontLeft, FrontRight }

    public const string Spine2 = "NPC Spine2 [Spn2]";

    /// <summary>
    /// Where the body is, in head space (units, z up): the neck joint the head turns about and the Spine2 joint (upper chest).
    /// Hair lying below the skull follows the body by height: the head at the skull, the neck blending into Spine2 down to the
    /// collar, as the authors of the meshes weight it.
    /// </summary>
    internal sealed record BodyFrame(float NeckZ, float Spine2Z)
    {
        /// <summary>
        /// Head above the skull base (1 unit below the head bone), blending into Spine2 down to the neck joint: below the joint
        /// the head turns about, hair lies on the neck and shoulders and follows the body (these meshes have no neck bone).
        /// </summary>
        public float SpineShare(float z) => Rigger.Smooth(1f, MathF.Max(2f, -NeckZ), -z);

        public (string Bone, float W)[] At(float z)
        {
            float f = SpineShare(z);
            return f <= 0 ? [(RigPlanner.Head, 1)] : f >= 1 ? [(Spine2, 1)] : [(RigPlanner.Head, 1 - f), (Spine2, f)];
        }
    }

    /// <summary>
    /// Depth below the scalp: how far the vertex hangs below the scalp line (head space, z = <see cref="Segmenter.RootHeight"/>).
    /// One ruler for every strand, wisp, fold and floating bit, so hair at the same height always gets the same bone; measuring
    /// along each piece instead gave pieces that start lower, or fold back up, a different bone from their neighbours.
    /// </summary>
    public static float[] Depth(Segmentation seg, Vector3[] hv) => hv.Select(v => MathF.Max(0, Segmenter.RootHeight - v.Z)).ToArray();

    public static float Length(Segmentation seg, Vector3[] hv)
    {
        var d = Depth(seg, hv);
        var moving = seg.Pieces.Where(p => p.Kind != PieceKind.ScalpCap).SelectMany(p => p.Verts).ToArray();
        return moving.Length == 0 ? 0 : moving.Max(v => d[v]);
    }

    /// <param name="frame">The body below the head (null: everything hangs from the head, as before).</param>
    public static RigProposal Plan(Segmentation seg, Vector3[] hv, string prefix, BodyFrame? frame = null)
        => PlanPass(seg, hv, prefix, frame, SplitFront);

    /// <summary>Careful planning, set only by Inspect and Fix while it converts a hair Inspect flagged for a far piece: every vertex
    /// goes to the region it hangs in (back, front left, front right) whatever piece it belongs to, and each region plans its own chain.</summary>
    public static bool SplitFront;

    /// <summary>Set only by Inspect and Fix: per rig prefix, the region chains whose rope lies in their own sheet's hair. Those regions
    /// get no rope: the cards are one sheet and one chain is rebuilt from all of them.</summary>
    public static Dictionary<string, HashSet<string>> MergeRopes = new();

    /// <summary>Set only by Inspect and Fix's group-rope fix: a mass that gathers to one point (a ponytail) and hangs free from it
    /// becomes one rope tied at that point, see <see cref="GatherTie"/>. The first conversion never sets it.</summary>
    public static bool GatherRopes;
    /// <summary>With <see cref="GatherRopes"/>: the first this many vertices of the planned mesh are the hair's own (the gather point is
    /// measured on them); the rest belong to overlapping parts of the group. 0: all of them.</summary>
    [ThreadStatic] public static int GatherSeedCount;
    /// <summary>Part vertices within this distance (units) of the hair's own hanging mass join its rope.</summary>
    public const float GatherJoin = 2f;
    /// <summary>A band of height must hold at least this many vertices to count when measuring the gather point.</summary>
    public const int GatherMinBand = 5;

    private static RigProposal PlanPass(Segmentation seg, Vector3[] hv, string prefix, BodyFrame? frame, bool splitWrap)
    {
        var notes = new List<string>();
        var depth = Depth(seg, hv);
        var moving = seg.Pieces.Where(p => p.Kind != PieceKind.ScalpCap).ToList();
        int total = moving.Sum(p => p.Verts.Length);
        var gathered = GatherRopes ? GatheredMass(hv, GatherSeedCount) : null;

        // Region of each piece: where its lower half hangs.
        var regionOf = new Dictionary<int, Region>();
        var lowCenter = new Dictionary<int, Vector3>();
        foreach (var p in moving)
        {
            float dmax = p.Verts.Max(v => depth[v]);
            var low = p.Verts.Where(v => depth[v] >= 0.5f * dmax).DefaultIfEmpty(p.Verts[0]).ToArray();
            var c = low.Aggregate(Vector3.Zero, (a, v) => a + hv[v]) / low.Length;
            lowCenter[p.Id] = c;
            regionOf[p.Id] = c.Y > FrontY ? (c.X > 0 ? Region.FrontLeft : Region.FrontRight) : Region.Back;
        }

        // Hair running continuously from the back to the front (one piece with plenty of both) keeps that front region
        // together with the back.
        var merged = new Dictionary<Region, Region> { [Region.Back] = Region.Back, [Region.FrontLeft] = Region.FrontLeft, [Region.FrontRight] = Region.FrontRight };
        foreach (var p in moving.Where(p => p.Verts.Length >= 100))
        {
            int front = p.Verts.Count(v => hv[v].Y > FrontY && hv[v].Z < -2), back = p.Verts.Count(v => hv[v].Y < -FrontY && hv[v].Z < -2);
            if (front < 0.1f * p.Verts.Length || back < 0.1f * p.Verts.Length) continue;
            var fr = lowCenter[p.Id].X > 0 ? Region.FrontLeft : Region.FrontRight;
            if (merged[fr] != Region.Back) { merged[fr] = Region.Back; notes.Add($"{fr} joins the back: piece {p.Id} runs from the back to the front"); }
        }
        Region Final(Region r) => merged[r];
        // Small regions join the back.
        foreach (var r in new[] { Region.FrontLeft, Region.FrontRight })
        {
            int n = moving.Where(p => Final(regionOf[p.Id]) == r).Sum(p => p.Verts.Length);
            if (n > 0 && n < MinRegionShare * total)
            {
                // A long narrow tail (a dreadlock, a thin braid) hanging there is a rope of its own, however little hair it is:
                // joined to the back it would only follow the back's chain.
                var rv = moving.Where(p => Final(regionOf[p.Id]) == r).SelectMany(p => p.Verts).ToArray();
                if (RopeStart(rv, hv, depth) != null) { notes.Add($"{r} keeps its own rope: only {100f * n / total:0}% of the hair, but a long narrow tail"); continue; }
                // It joins the back's chain only where its hair lies near the back's: hair on the other side of the head can only
                // follow that chain around the head (it hangs stiffly or stretches), so it keeps a chain of its own (or stays on the
                // head if too short for one).
                var backCenters = moving.Where(p => Final(regionOf[p.Id]) == Region.Back).Select(p => lowCenter[p.Id]).ToList();
                float reach = backCenters.Count == 0 ? 0 : moving.Where(p => Final(regionOf[p.Id]) == r)
                    .Max(p => backCenters.Min(b => Vector3.Distance(lowCenter[p.Id], b)));
                if (backCenters.Count > 0 && reach > JoinReach) { notes.Add($"{r} keeps its own chain: only {100f * n / total:0}% of the hair, but {reach:0} units from the back's (on the other side of the head)"); continue; }
                merged[r] = Region.Back; notes.Add($"{r} joins the back: only {100f * n / total:0}% of the hair");
            }
        }

        var lines = new List<RigLine>();
        var bundles = new List<RigBundle>();
        var lineOfVert = new Dictionary<int, int>();
        // Pass 1: the groups (one or two per region) and the rope hanging at the bottom of each.
        var gs = new List<RopeGroup>();
        // Careful planning (the fix pass): every vertex goes to the region it hangs in (back, front left, front right), whatever
        // piece it belongs to, so a sheet welded across regions is cut and each region plans its own chain from its own hair.
        var vertexRegion = new Dictionary<int, Region>();
        if (splitWrap)
        {
            foreach (var p in moving) foreach (var v in p.Verts) vertexRegion[v] = hv[v].Y <= FrontY ? Region.Back : hv[v].X > 0 ? Region.FrontLeft : Region.FrontRight;
            foreach (var r in new[] { Region.FrontLeft, Region.FrontRight })
            {
                var rv = vertexRegion.Where(kv => kv.Value == r).Select(kv => kv.Key).ToArray();
                if (rv.Length == 0 || rv.Length >= MinRegionShare * total || RopeStart(rv, hv, depth) != null) continue;
                foreach (var v in rv) vertexRegion[v] = Region.Back;
                notes.Add($"{r} joins the back: only {100f * rv.Length / total:0}% of the hair");
            }
            notes.Add($"careful plan: regions assigned by vertex ({string.Join(", ", vertexRegion.GroupBy(kv => kv.Value).OrderBy(g => g.Key).Select(g => $"{g.Key} {100f * g.Count() / total:0}%"))})");
        }
        var regionGroups = splitWrap
            ? vertexRegion.GroupBy(kv => kv.Value).OrderBy(g => g.Key)
                .Select(g => (Key: g.Key, Pieces: moving.Where(p => p.Verts.Any(v => vertexRegion[v] == g.Key)).ToList(), Mine: (Func<int, bool>?)(v => vertexRegion.TryGetValue(v, out var rr) && rr == g.Key))).ToList()
            : moving.GroupBy(p => Final(regionOf[p.Id])).OrderBy(g => g.Key).Select(g => (Key: g.Key, Pieces: g.ToList(), Mine: (Func<int, bool>?)null)).ToList();
        foreach (var region in regionGroups)
        {
            var pieces = region.Pieces;
            bool wrap = !splitWrap && region.Key == Region.Back && merged.Values.Count(x => x == Region.Back) > 1 && pieces.Any(p => regionOf[p.Id] != Region.Back);
            // A wide back (not a wrap) gets two linked chains, left and right; everything else one chain.
            float width = pieces.Max(p => lowCenter[p.Id].X) - pieces.Min(p => lowCenter[p.Id].X);
            int k = region.Key == Region.Back && !wrap && width > WideBack ? 2 : 1;
            // A wide back (not a wrap) gets two linked chains, left and right (in a careful plan by vertex).
            var groups = new List<List<HairPiece>>();
            var filters = new List<Func<int, bool>?>();
            if (k == 1) { groups.Add(pieces); filters.Add(region.Mine); }
            else if (region.Mine != null)
                foreach (bool left in new[] { true, false })
                {
                    Func<int, bool> f = v => region.Mine(v) && (hv[v].X > 0) == left;
                    groups.Add(pieces.Where(p => p.Verts.Any(f)).ToList()); filters.Add(f);
                }
            else
                foreach (var g in pieces.GroupBy(p => lowCenter[p.Id].X > 0 ? 0 : 1).OrderBy(g => g.Key)) { groups.Add(g.ToList()); filters.Add(null); }
            var bundle = new RigBundle { Id = bundles.Count };
            bundles.Add(bundle);
            foreach (var grp in groups)
            {
                var filter = filters[groups.IndexOf(grp)];
                var all = grp.SelectMany(p => p.Verts).Where(v => (filter == null || filter(v)) && gathered?.Mask[v] != true).Distinct().ToArray();
                string name = groups.Count == 1 ? region.Key.ToString() : $"{region.Key}{(grp == groups[0] ? "L" : "R")}";
                // A rope (ponytail, braid, tail) hanging from the bottom of this region gets a chain of its own.
                float? tie = groups.Count == 1 && !(MergeRopes.TryGetValue(prefix, out var merge) && merge.Contains(name)) ? RopeStart(all, hv, depth) : null;
                gs.Add(new RopeGroup(grp, name, bundle, all) { Tie = tie, Rope = tie is { } t ? all.Where(v => depth[v] >= t).ToList() : null });
            }
        }
        // A mass gathered to one point (ponytail): one rope tied at the gather point, made of every vertex of the group that hangs
        // from it, whatever piece or NIF it belongs to. The tie may lie above the scalp line (its depth is then negative).
        if (gathered is { } gm)
        {
            var gverts = Enumerable.Range(0, hv.Length).Where(v => gm.Mask[v]).ToList();
            var gb = new RigBundle { Id = bundles.Count };
            bundles.Add(gb);
            gs.Add(new RopeGroup(seg.Pieces.Where(p => p.Verts.Any(v => gm.Mask[v])).ToList(), Region.Back.ToString(), gb, gverts.ToArray())
                { Tie = Segmenter.RootHeight - gm.TieZ, Rope = gverts, Gathered = true });
            notes.Add($"gathered mass: {gverts.Count} vertices hang free from a gather point {gm.TieZ:0.0} units above the head origin: one rope, no head or spine weight past its root");
        }
        // Rope membership by card: a card (piece) belongs to the rope when most of it hangs below the tie, so strands that only
        // end beside the rope keep their own weights. One large welded piece holding most of the group is cut by vertex.
        foreach (var g in gs.Where(g => g.Rope != null && !g.Gathered)) ByCard(g, seg, depth, hv);
        var inRope = new bool[hv.Length];
        foreach (var g in gs.Where(g => g.Rope != null)) foreach (var v in g.Rope!) inRope[v] = true;
        // A rope whose top runs on into another region's hair (a braid that curls from the back over the shoulder) is one
        // rope: follow it up through that hair to the real tie point. A rope below a sheet of its own hangs from that sheet.
        foreach (var g in gs.Where(g => g.Rope != null && !g.Gathered))
        {
            // Only a rope with no sheet of its own above it (it would otherwise swing from the head).
            if (g.All.Where(v => !inRope[v]).Select(v => depth[v]).DefaultIfEmpty(0).Max() >= MinSheet) continue;
            var own = g.All.ToHashSet();
            var others = moving.SelectMany(p => p.Verts).Where(v => !inRope[v] && !own.Contains(v)).ToArray();
            var (tie, added) = Climb(g.Rope!, g.Tie!.Value, others, hv, depth);
            if (added.Count == 0) continue;
            g.Tie = tie; g.Rope!.AddRange(added); g.Crossed = true;
            foreach (var v in added) inRope[v] = true;
            foreach (var v in ByCard(g, seg, depth, hv)) inRope[v] = false;
            if (g.Rope != null) foreach (var v in g.Rope) inRope[v] = true;
            notes.Add($"rope {g.Name} continues into the hair above it up to its tie at {tie:0} units");
        }
        // The real tie: a ponytail or braid modelled as a stack of upright cards continues up past the scalp line (high
        // ponytails are tied at the crown). Climb the stack, through cards classed as scalp hair too, to its top.
        var raw = hv.Select(v => Segmenter.RootHeight - v.Z).ToArray();
        // Without the head's surface, not for a rope that climbed into another region's hair: it hangs from the sheet chain there.
        foreach (var g in gs.Where(g => g.Rope is { Count: > 0 } && !g.Gathered && (!g.Crossed || seg.HeadDist != null)))
        {
            var stack = Stack(g.Rope!, seg, hv, inRope, followCurl: g.Crossed);
            if (stack.Count == 0) continue;
            g.Rope!.AddRange(stack);
            foreach (var v in stack) inRope[v] = true;
            float top = g.Rope!.Max(v => hv[v].Z);
            g.Tie = Segmenter.RootHeight - top; g.Stacked = true;
            notes.Add($"rope {g.Name} is a stack of cards: its tie is at height {top:0.0} ({g.Tie:0.0} units below the scalp line)");
        }

        // Static until the braid clears the scalp hair: braid strips that run inside the scalp hair and stayed off the rope
        // (scalp-class cards standing off the head, touching the rope) would split the braid. The whole rope then stays with
        // the head down to the lowest of them and starts swinging below it.
        if (seg.HeadDist != null)
        {
            foreach (var g in gs.Where(g => g.Rope is { Count: > 0 } && !g.Gathered))
            {
                var vox = g.Rope!.Select(v => Voxel(hv[v])).ToHashSet();
                // Only strips reaching well below the tie: the wraps of a ponytail's hair tie (knot) sit around the tie and stay
                // static anyway; a braid running down inside the scalp hair has strips alongside it far below.
                float tieZ = Segmenter.RootHeight - g.Tie!.Value;
                var stuck = seg.Pieces.Where(p => p.Kind == PieceKind.ScalpCap && !p.Verts.Any(v => inRope[v]) && MedianHead(p, seg) >= StuckStandOff
                                                  && tieZ - p.Verts.Min(v => hv[v].Z) >= StuckDepth
                                                  && p.Verts.Any(v => Touches(Voxel(hv[v]), vox))).ToList();
                if (stuck.Count == 0) continue;
                float tie = g.Tie!.Value;
                float clear = stuck.Max(p => p.Verts.Max(v => raw[v]));
                // A braid lying along the head and neck stays static, as one piece, until all of it has cleared them:
                // the braid is the rope's strips and the strips lying along it (touching it); the rope starts below the lowest
                // point where any of them still lies on the head or neck.
                var own = g.Rope!.ToHashSet();
                var along = seg.Pieces.Where(p => !p.Verts.Any(v => inRope[v] && !own.Contains(v))
                                                  && (p.Verts.Any(own.Contains) || p.Verts.Count(v => Touches(Voxel(hv[v]), vox)) >= AlongShare * p.Verts.Length)).ToList();
                // Only for a braid that itself lies along the head or neck (one of its own strips, median, within NapeDist); a
                // braid standing off the head swings from where it clears the scalp hair.
                bool lies = along.Any(p => p.Verts.Count(own.Contains) >= 0.5f * p.Verts.Length && MedianHead(p, seg) < NapeDist);
                var onHead = lies ? along.SelectMany(p => p.Verts).Where(v => seg.HeadDist![v] < NapeDist).ToArray() : [];
                if (onHead.Length > 0) clear = MathF.Max(clear, onHead.Max(v => raw[v]));
                if (clear <= tie) continue;
                // Strips lying along the braid that end above that point join it, so the static part is one piece (all head).
                foreach (var p in along.Where(p => lies && !p.Verts.Any(own.Contains) && p.Verts.Max(v => raw[v]) <= clear))
                    foreach (var v in p.Verts) { g.Rope!.Add(v); inRope[v] = true; }
                g.Tie = clear; g.Cleared = true;
                notes.Add($"rope {g.Name} runs inside the scalp hair down to {clear:0.0} units below the scalp line (beside {stuck.Count} scalp strips): static above, swinging below");
            }
        }

        var ropeIds = new HashSet<int>();
        // Ropes whose top part is static (inside the scalp hair or the head collider): that part follows the body by height.
        var staticTop = new HashSet<int>();
        var hugging = gs.Any(g => g.Rope is { Count: > 0 }) && seg.HeadDist != null
            ? seg.Pieces.Where(p => Hugs(p, seg, hv)).Select(p => p.Id).ToHashSet() : null;
        // Pass 2: each group's sheet chain from its hair outside the ropes, then its rope.
        foreach (var g in gs)
        {
            var grp = g.Pieces; string name = g.Name; var bundle = g.Bundle;
            var verts = g.Rope == null && !g.All.Any(v => inRope[v]) ? g.All : g.All.Where(v => !inRope[v]).ToArray();
            // Next to a rope, hair lying on the head (scalp, ears, nape) stays on the head instead of swinging with the rope's chain.
            if (hugging != null) verts = verts.Where(v => !hugging.Contains(seg.PieceOf[v])).ToArray();
            float len = verts.Length == 0 ? 0 : verts.Max(v => depth[v]);
            RigLine? l = null;
            // Hair shorter than MinChain gets no chain of its own and stays on the head; above a rope it needs MinSheet.
            if (len >= MinSheet || g.Tie == null && len >= MinChain)
            {
            // Centerline: centroid of the group's hair in each 1-unit band of depth; "arc" is the depth itself.
            // It runs to the deepest hair, so the tips hang from a bone of their own height.
            // The chain stays on the hair's own middle: sampled every half unit, smoothed once, with a bone about every 5 units, so
            // the links do not cut across a curving mesh.
            float bandW = CenterBand;
            var bands = verts.GroupBy(v => (int)(depth[v] / bandW)).OrderBy(g => g.Key).ToList();
            var pts = bands.Select(b => b.Aggregate(Vector3.Zero, (a, v) => a + hv[v]) / b.Count()).ToArray();
            var arc = bands.Select(b => b.Average(v => depth[v])).ToArray();
            arc[0] = 0;
            for (int i = 1; i < arc.Length; i++) arc[i] = MathF.Max(arc[i], arc[i - 1] + 1e-3f);
            if (pts.Length >= 2)
            {
            pts = Smooth(pts, 1);
            var card = seg.Cards.Where(c => grp.Any(p => p.Id == c.PieceId)).MaxBy(c => c.Verts.Length)!.Id;
            l = new RigLine { Id = lines.Count, Card = card, Piece = -1, Points = pts, Arc = arc, S0 = 0, Bundle = bundle.Id };
            int nb = Math.Clamp((int)MathF.Ceiling(l.Length / DenseSpacing), MinBones, DenseMaxBones);
            l.Segment = l.Length / nb;
            // More links in the same length: each swings less, so the whole chain is as flexible as one with the usual bone count.
            if (nb > MaxBones) l.JointScale = Enumerable.Repeat(MaxBones / (float)nb, nb).ToArray();
            var line = l;
            l.Joints = Enumerable.Range(0, nb).Select(j => line.At(j * line.Segment)).ToArray();
            l.Bones = Enumerable.Range(1, nb).Select(j => $"{prefix} {name} {j}").ToArray();
            l.Attach = $"region {name}: {grp.Count} pieces";
            lines.Add(l);
            bundle.Lines.Add(l.Id);
            foreach (var v in verts) lineOfVert[v] = l.Id;
            notes.Add($"region {name}: {grp.Count} pieces, {100f * verts.Length / total:0}% of the hair, chain of {nb} bones over {l.Length:0} units");
            }
            }
            g.Sheet = l;
            if (g.Rope != null && !g.Crossed) AddRope(g);
        }
        foreach (var g in gs.Where(g => g.Rope != null && g.Crossed)) AddRope(g);

        void AddRope(RopeGroup g)
        {
            float a0 = g.Tie!.Value;
            var rv = g.Rope!.Order().ToArray();
            // A rope that clears the scalp hair lower down: its line starts there; the hair above stays on it, static (arc 0).
            RigLine Build() => Rope(g.Cleared ? rv.Where(v => raw[v] >= a0).ToArray() : rv, hv, raw, a0, lines.Count, prefix, g.Name, g.Bundle.Id);
            var rope = Build();
            // A rope starts where it leaves the head: a rope bone whose hair mostly lies inside the head collider (strands lying
            // on the forehead or the face) would be pushed out of it by SMP every frame, so that part stays static and the rope
            // starts below it.
            if (seg.HeadInside is { } ins)
                for (int round = 0; round < 8; round++)
                {
                    int k = 0;
                    while (k < rope.Bones.Length - 1)
                    {
                        float lo = rope.S0 + k * rope.Segment, hi = lo + rope.Segment;
                        var sv = rv.Where(v => raw[v] >= lo && raw[v] < hi).ToArray();
                        if (sv.Length == 0 || sv.Count(v => ins[v]) < InsideShare * sv.Length) break;
                        k++;
                    }
                    if (k == 0) break;
                    a0 = rope.S0 + k * rope.Segment;
                    g.Tie = a0; g.Cleared = true;
                    notes.Add($"rope {g.Name}: {k} bone(s) at its top lie inside the head collider: static down to {a0:0.0} units below the scalp line");
                    rope = Build();
                }
            // The gathered rope hangs from its tie with no fade from the head: the first bone (static, as every chain's first bone) carries the root.
            if (g.Gathered) rope.NoRootBlend = true;
            ropeIds.Add(rope.Id);
            if (g.Cleared) staticTop.Add(rope.Id);
            // The rope hangs from its own region's sheet chain; a rope that climbed into another region's hair hangs from the
            // sheet chain holding the hair around its tie point. With no such chain it swings from the head.
            // A stacked rope tied at the crown hangs from the head.
            var parent = g.Stacked ? null : g.Crossed ? ParentNear(rv, a0, gs.Select(x => x.Sheet).OfType<RigLine>(), lineOfVert, hv, depth) : g.Sheet;
            if (parent != null) { rope.ParentLine = parent.Id; rope.ParentArc = MathF.Min(a0, parent.Length); rope.Attach = $"rope hanging from {parent.Bones[0][(prefix.Length + 1)..^2]} at {a0:0} units"; }
            else
            {
                rope.SwingsFromHead = true; rope.Attach = $"rope hanging from the head at {a0:0} units";
                // Tied below the skull (a braid lying over the neck and shoulder): its root follows the body there, and below the
                // neck joint it hangs from Spine2, not from the head (the head turns about the neck joint, above it).
                float tieZ = Segmenter.RootHeight - a0;
                if (frame != null && frame.SpineShare(tieZ) > 0)
                {
                    rope.RootWeights = frame.At(tieZ).ToDictionary(x => x.Bone, x => x.W);
                    if (tieZ < frame.NeckZ) { rope.AttachTo = Spine2; rope.Attach = $"rope hanging from Spine2 at {a0:0} units (below the neck joint)"; }
                }
            }
            lines.Add(rope);
            // Painted last: the rope's vertices belong to the rope alone, whatever sheet they also touch.
            foreach (var v in rv) lineOfVert[v] = rope.Id;
            notes.Add($"rope below {g.Name}: from {a0:0} to {rope.S0 + rope.Length:0} units below the scalp, {rope.Bones.Length} bones, " +
                      $"{100f * rv.Length / total:0}% of the hair; it {rope.Attach}");
        }

        // Weights by depth on the piece's region chain; the scalp blend keeps the roots on the head.
        var w = new (string Bone, float W)[hv.Length][];
        for (int v = 0; v < hv.Length; v++)
        {
            int pid = seg.PieceOf[v];
            bool onRope = inRope[v] && lineOfVert.TryGetValue(v, out int ri) && ropeIds.Contains(ri);
            if (!onRope && (seg.Pieces[pid].Kind == PieceKind.ScalpCap || !lineOfVert.ContainsKey(v))) { w[v] = [(RigPlanner.Head, 1)]; continue; }
            var line = lines[lineOfVert[v]];
            // Rope: arc from its own tie point, root blending into the sheet chain (or the head) over its first units.
            // The static top of a rope follows what it lies on: the head, or the neck down to Spine2.
            if (onRope && frame != null && staticTop.Contains(line.Id) && raw[v] < line.S0) { w[v] = frame.At(hv[v].Z); continue; }
            var acc = onRope ? RigPlanner.LineWeights(lines, line, MathF.Max(0, raw[v] - line.S0), false, hv[v]) : RigPlanner.LineWeights(lines, line, depth[v], true, hv[v]);
            var top = acc.Where(kv => kv.Value > 1e-4f).OrderByDescending(kv => kv.Value).Take(4).ToArray();
            float sum = top.Sum(kv => kv.Value);
            w[v] = top.Select(kv => (kv.Key, kv.Value / sum)).ToArray();
        }
        return new RigProposal
        {
            Lines = lines, Bundles = bundles, Weights = w, WispFollows = new(), PieceCoherence = new(), Notes = notes,
            RopeVerts = inRope.Any(x => x) ? inRope : null,
        };
    }

    /// <summary>
    /// Where a rope (tail) starts in this group of hair: its tie point. Going up from the bottom, the tail is every band that
    /// is one connected bundle no wider than <see cref="RopeMassWidth"/> (the ponytail mass); the tie is the top of it, at
    /// least 2 below the scalp line. It counts as a rope when it hangs at least <see cref="RopeLength"/> below the tie and its
    /// lower half (the braid or the tail end) is no wider than <see cref="RopeWidth"/>. Null for sheets and split locks.
    /// </summary>
    public static float? RopeStart(int[] verts, Vector3[] hv, float[] depth)
    {
        if (verts.Length == 0) return null;
        float bottom = verts.Max(v => depth[v]);
        var bands = verts.GroupBy(v => (int)(depth[v] / 2)).ToDictionary(g => g.Key, g => g.ToArray());
        int last = (int)(bottom / 2);
        int start = -1;
        var widths = new Dictionary<int, float>();
        for (int b = last; b >= 1; b--)
        {
            // A one-band gap (a sparse stretch of a low-poly tail) is bridged; a longer gap ends the rope. Empty bands never
            // move the tie point up themselves.
            if (!bands.TryGetValue(b, out var band) || band.Length < 5) { if (start >= 0 && start - b > MaxGap) break; continue; }
            float w = Bundle(band, hv);
            if (w > RopeMassWidth) break;
            widths[b] = w;
            start = b;
        }
        if (start < 1) return null;
        float at = start * 2f;
        if (bottom - at < RopeLength) return null;
        // The lower half of the tail must be a thin rope, not just a narrow sheet edge.
        var lower = widths.Where(kv => kv.Key * 2f >= at + (bottom - at) / 2).Select(kv => kv.Value).OrderBy(x => x).ToList();
        return lower.Count > 0 && lower[lower.Count / 2] <= RopeWidth ? at : null;
    }

    /// <summary>
    /// The gather point of a mass of hair that hangs free from one gathered root (a ponytail), as a height in head space (z up), or
    /// null when the mesh is not such a mass. Measured on the mass itself, not from the scalp line: going down from the top of the mesh,
    /// the narrow top (every band up to <see cref="RopeMassWidth"/> wide) is the gathered root, and the gather point is where it ends
    /// (the tie may lie above the scalp line); the mass must then fan out wider and hang at least <see cref="RopeLength"/> below it,
    /// may narrow again towards its end, must be one connected bundle in every band, must hold most of the mesh below the point, and
    /// must hang to one side of the head axis (a cap or dome of hair around the head is not a tail). A mass narrow all the way down is
    /// a rope for <see cref="RopeStart"/>, which runs first and is unchanged.
    /// </summary>
    public static float? GatherTie(int[] verts, Vector3[] hv)
    {
        if (verts.Length < 2 * GatherMinBand) return null;
        var bands = verts.GroupBy(v => (int)MathF.Floor(hv[v].Z / 2)).OrderByDescending(g => g.Key).Select(g => (g.Key, V: g.ToArray())).Where(b => b.V.Length >= GatherMinBand).ToList();
        if (bands.Count < 2) return null;
        float? tie = null; bool narrow = true; float widest = 0;
        foreach (var (key, band) in bands)
        {
            float w = Bundle(band, hv, float.MaxValue);
            if (float.IsInfinity(w)) return null;
            widest = MathF.Max(widest, w);
            if (narrow && w <= RopeMassWidth) tie = key * 2f; else narrow = false;
        }
        if (tie is not { } tz || widest <= RopeMassWidth) return null;
        if (tz - verts.Min(v => hv[v].Z) < RopeLength) return null;
        var below = verts.Where(v => hv[v].Z <= tz).ToArray();
        if (below.Length < 0.5f * verts.Length) return null;
        float x0 = below.Min(v => hv[v].X), x1 = below.Max(v => hv[v].X), y0 = below.Min(v => hv[v].Y), y1 = below.Max(v => hv[v].Y);
        if (x0 <= 0 && 0 <= x1 && y0 <= 0 && 0 <= y1) return null;
        return tz;
    }

    /// <summary>
    /// The mass that hangs from the gather point of the mesh's first <paramref name="seedCount"/> vertices (0: all of them): the seed
    /// vertices at or below the point, and the other vertices (other NIFs of the group) at or below it within <see cref="GatherJoin"/>
    /// of them. Null when the seed is not a gathered mass.
    /// </summary>
    public static (float TieZ, bool[] Mask)? GatheredMass(Vector3[] hv, int seedCount)
    {
        int n = seedCount > 0 && seedCount <= hv.Length ? seedCount : hv.Length;
        if (GatherTie(Enumerable.Range(0, n).ToArray(), hv) is not { } tz) return null;
        var mask = new bool[hv.Length];
        var cells = new Dictionary<(int, int, int), List<int>>();
        (int, int, int) Key(Vector3 p) => ((int)MathF.Floor(p.X / GatherJoin), (int)MathF.Floor(p.Y / GatherJoin), (int)MathF.Floor(p.Z / GatherJoin));
        for (int v = 0; v < n; v++)
            if (hv[v].Z <= tz) { mask[v] = true; var k = Key(hv[v]); if (!cells.TryGetValue(k, out var l)) cells[k] = l = []; l.Add(v); }
        for (int v = n; v < hv.Length; v++)
        {
            if (hv[v].Z > tz) continue;
            var (x, y, z) = Key(hv[v]);
            for (int dx = -1; dx <= 1 && !mask[v]; dx++) for (int dy = -1; dy <= 1 && !mask[v]; dy++) for (int dz = -1; dz <= 1 && !mask[v]; dz++)
                if (cells.TryGetValue((x + dx, y + dy, z + dz), out var l) && l.Any(s => Vector3.DistanceSquared(hv[s], hv[v]) <= GatherJoin * GatherJoin)) mask[v] = true;
        }
        return (tz, mask);
    }

    /// <summary>Width of a band when it is one connected bundle (1.5-unit cells seen from above) no wider than <paramref name="limit"/>, else infinity.</summary>
    private static float Bundle(int[] band, Vector3[] hv, float limit = RopeMassWidth)
    {
        float wx = band.Max(v => hv[v].X) - band.Min(v => hv[v].X), wy = band.Max(v => hv[v].Y) - band.Min(v => hv[v].Y);
        float w = MathF.Max(wx, wy);
        if (w > limit) return float.PositiveInfinity;
        // Connected cells (1.5 units seen from above); a few stray strands beside the bundle (under 15% of the band) are allowed.
        var count = band.GroupBy(v => ((int)MathF.Floor(hv[v].X / 1.5f), (int)MathF.Floor(hv[v].Y / 1.5f))).ToDictionary(g => g.Key, g => g.Count());
        var seen = new HashSet<(int, int)>();
        int best = 0;
        foreach (var c0 in count.Keys)
        {
            if (seen.Contains(c0)) continue;
            int n = 0;
            var st = new Stack<(int, int)>();
            st.Push(c0); seen.Add(c0);
            while (st.Count > 0)
            {
                var (x, y) = st.Pop();
                n += count[(x, y)];
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        if (count.ContainsKey((x + dx, y + dy)) && seen.Add((x + dx, y + dy))) st.Push((x + dx, y + dy));
            }
            best = Math.Max(best, n);
        }
        return best >= 0.85f * band.Length ? w : float.PositiveInfinity;
    }

    /// <summary>The rope's chain: <see cref="RopeBones"/> bones evenly over its full length from the tie point; arc = depth below the tie.</summary>
    private static RigLine Rope(int[] verts, Vector3[] hv, float[] depth, float at, int id, string prefix, string region, int bundle)
    {
        var bands = verts.GroupBy(v => (int)(depth[v] - at)).OrderBy(g => g.Key).ToList();
        var pts = Smooth(bands.Select(b => b.Aggregate(Vector3.Zero, (a, v) => a + hv[v]) / b.Count()).ToArray());
        var arc = bands.Select(b => b.Average(v => depth[v]) - at).ToArray();
        arc[0] = 0;
        for (int i = 1; i < arc.Length; i++) arc[i] = MathF.Max(arc[i], arc[i - 1] + 1e-3f);
        var l = new RigLine { Id = id, Card = 0, Piece = -1, Points = pts, Arc = arc, S0 = at, Bundle = -1 };
        int nb = l.Length > LongRope ? LongRopeBones : RopeBones;
        l.Segment = l.Length / nb;
        l.Joints = Enumerable.Range(0, nb).Select(j => l.At(j * l.Segment)).ToArray();
        l.Bones = Enumerable.Range(1, nb).Select(j => $"{prefix} {region} Rope {j}").ToArray();
        return l;
    }

    private sealed class RopeGroup(List<HairPiece> pieces, string name, RigBundle bundle, int[] all)
    {
        public List<HairPiece> Pieces { get; } = pieces;
        public string Name { get; } = name;
        public RigBundle Bundle { get; } = bundle;
        public int[] All { get; } = all;
        public float? Tie { get; set; }
        public List<int>? Rope { get; set; }
        public bool Crossed { get; set; }
        public bool Stacked { get; set; }
        public bool Cleared { get; set; }
        public bool Gathered { get; set; }
        public RigLine? Sheet { get; set; }
    }

    /// <summary>
    /// Follows a rope into other hair. First, band by band down the rope, the other hair touching the rope in that band joins it
    /// (the rest of the same braid, assigned to another region). Then, going up from the rope's top band, the bundles touching
    /// it join while together they are no wider than <see cref="RopeMassWidth"/>; a wider bundle, a gap or the scalp band
    /// stops it. Returns the tie point and the vertices added.
    /// </summary>
    private static (float Tie, List<int> Added) Climb(List<int> rope, float tie, int[] candidates, Vector3[] hv, float[] depth)
    {
        var added = new List<int>();
        if (rope.Count == 0 || candidates.Length == 0) return (tie, added);
        var byBand = candidates.GroupBy(v => (int)(depth[v] / 2)).ToDictionary(g => g.Key, g => g.ToArray());
        var ropeBand = rope.GroupBy(v => (int)(depth[v] / 2)).ToDictionary(g => g.Key, g => g.ToList());
        int topBand = (int)(tie / 2);
        foreach (var (b, rv) in ropeBand.OrderBy(kv => kv.Key))
        {
            if (!byBand.TryGetValue(b, out var band)) continue;
            var rc = rv.Select(v => Cell(hv[v])).ToHashSet();
            var touching = Components(band, hv).Where(c => Touch(c.Select(v => Cell(hv[v])).ToHashSet(), rc)).SelectMany(c => c).ToList();
            if (touching.Count == 0 || Width(rv.Concat(touching).ToList(), hv) > RopeMassWidth) continue;
            added.AddRange(touching);
            if (b == topBand) rv.AddRange(touching);
        }
        var cells = ropeBand.TryGetValue(topBand, out var t0) ? t0.Select(v => Cell(hv[v])).ToHashSet() : [];
        for (int b = topBand - 1; b >= 1 && cells.Count > 0; b--)
        {
            if (!byBand.TryGetValue(b, out var band)) break;
            var touching = Components(band, hv).Where(c => Touch(c.Select(v => Cell(hv[v])).ToHashSet(), cells)).SelectMany(c => c).ToList();
            if (touching.Count < 5 || Width(touching, hv) > RopeMassWidth) break;
            added.AddRange(touching);
            cells = touching.Select(v => Cell(hv[v])).ToHashSet();
            tie = b * 2f;
        }
        return (tie, added);
    }

    /// <summary>
    /// Keeps only the rope's own cards: a piece is on the rope, whole, when at least half of it is in the rope; one large welded
    /// piece (a quarter of the group or more) is cut by vertex instead. Returns the vertices given back. A rope left
    /// shorter than <see cref="RopeLength"/> is dropped.
    /// </summary>
    private static List<int> ByCard(RopeGroup g, Segmentation seg, float[] depth, Vector3[] hv)
    {
        var rope = g.Rope!.ToHashSet();
        var back = new List<int>();
        foreach (var pid in rope.Select(v => seg.PieceOf[v]).Distinct().ToList())
        {
            var pv = seg.Pieces[pid].Verts;
            int inside = pv.Count(rope.Contains);
            if (pv.Length >= 0.25f * g.All.Length) continue;
            if (inside >= 0.5f * pv.Length && !Hugs(seg.Pieces[pid], seg, hv)) { foreach (var v in pv) rope.Add(v); continue; }   // the whole card
            foreach (var v in pv) if (rope.Remove(v)) back.Add(v);
        }
        if (rope.Count == 0 || rope.Max(v => depth[v]) - g.Tie!.Value < RopeLength) { back.AddRange(rope); g.Rope = null; g.Tie = null; return back; }
        g.Rope = rope.Order().ToList();
        return back;
    }

    /// <summary>
    /// The cards above a rope that continue it upward (a ponytail or braid modelled as a stack of cards): narrow (no wider than
    /// <see cref="RopeWidth"/>), upright (at least as tall as wide), reaching above the rope's top from inside it (or from at most 1 unit above it), and centred on
    /// the rope's top (within <see cref="StackReach"/>, with <see cref="StackOverlap"/> of it over the rope's top seen from above). Cards lying flat over the head are not upright and stop the climb.
    /// </summary>
    private static List<int> Stack(List<int> rope, Segmentation seg, Vector3[] hv, bool[] inRope, bool followCurl)
    {
        var added = new List<int>();
        var taken = new HashSet<int>(rope.Select(v => seg.PieceOf[v]));
        var cur = rope.ToList();
        for (int guard = 0; guard < 64; guard++)
        {
            float top = cur.Max(v => hv[v].Z);
            var near = cur.Where(v => hv[v].Z >= top - 3).ToArray();
            var c = near.Aggregate(Vector3.Zero, (a, v) => a + hv[v]) / near.Length;
            var foot = near.Select(v => Cell(hv[v])).ToHashSet();
            var vox = near.Select(v => Voxel(hv[v])).ToHashSet();
            var next = seg.Pieces.Where(p => !taken.Contains(p.Id) && !p.Verts.Any(v => inRope[v])).Where(p =>
            {
                var pv = p.Verts;
                float minZ = pv.Min(v => hv[v].Z), maxZ = pv.Max(v => hv[v].Z);
                if (minZ > top + 1f || maxZ < top + 0.5f) return false;
                float wide = MathF.Max(pv.Max(v => hv[v].X) - pv.Min(v => hv[v].X), pv.Max(v => hv[v].Y) - pv.Min(v => hv[v].Y));
                // A braid that curled across regions: follow it by touch, its cards standing off the head (it is not one column).
                if (followCurl && seg.HeadDist != null)
                    return wide <= RopeWidth && MedianHead(p, seg) >= StandOff && pv.Any(v => Touches(Voxel(hv[v]), vox));
                if (wide > RopeWidth || maxZ - minZ < 0.95f * wide) return false;
                if (pv.Count(v => foot.Contains(Cell(hv[v]))) < StackOverlap * pv.Length) return false;
                var pc = pv.Aggregate(Vector3.Zero, (a, v) => a + hv[v]) / pv.Length;
                return MathF.Sqrt((pc.X - c.X) * (pc.X - c.X) + (pc.Y - c.Y) * (pc.Y - c.Y)) <= StackReach;
            }).OrderBy(p => p.Id).ToList();
            if (next.Count == 0) break;
            foreach (var p in next) { taken.Add(p.Id); added.AddRange(p.Verts); cur.AddRange(p.Verts); }
        }
        return added;
    }

    /// <summary>The sheet chain holding the most hair around a rope's tie point (within <see cref="ParentReach"/>), or null.</summary>
    private static RigLine? ParentNear(int[] rope, float tie, IEnumerable<RigLine> sheets, Dictionary<int, int> lineOfVert, Vector3[] hv, float[] depth)
    {
        var top = rope.Where(v => depth[v] < tie + 2).DefaultIfEmpty(rope[0]).ToArray();
        var tc = top.Aggregate(Vector3.Zero, (a, v) => a + hv[v]) / top.Length;
        return sheets
            .Select(sl => (sl, n: lineOfVert.Count(kv => kv.Value == sl.Id && depth[kv.Key] >= tie - 3 && depth[kv.Key] <= tie && Vector3.Distance(hv[kv.Key], tc) <= ParentReach)))
            .Where(x => x.n >= 5).OrderByDescending(x => x.n).ThenBy(x => x.sl.Id).Select(x => x.sl).FirstOrDefault();
    }

    private static (int, int, int) Voxel(Vector3 p) => ((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));

    private static bool Touches((int X, int Y, int Z) c, HashSet<(int, int, int)> set)
    {
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
                for (int dz = -1; dz <= 1; dz++)
                    if (set.Contains((c.X + dx, c.Y + dy, c.Z + dz))) return true;
        return false;
    }

    private static float MedianHead(HairPiece p, Segmentation seg)
    {
        var d = p.Verts.Select(v => seg.HeadDist![v]).OrderBy(x => x).ToArray();
        return d[d.Length / 2];
    }

    /// <summary>The card lies on the head (scalp, behind the ear, nape): within <see cref="HugDist"/> of it (median).</summary>
    private static bool Hugs(HairPiece p, Segmentation seg, Vector3[] hv) =>
        seg.HeadDist != null && MedianHead(p, seg) < (p.Kind == PieceKind.Floating ? FloatingHugDist : HugDist) &&
        p.Verts.Min(v => hv[v].Z) >= HugLowest;

    private static (int, int) Cell(Vector3 p) => ((int)MathF.Floor(p.X / 1.5f), (int)MathF.Floor(p.Y / 1.5f));

    private static bool Touch(HashSet<(int, int)> a, HashSet<(int, int)> b)
    {
        foreach (var (x, y) in a)
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    if (b.Contains((x + dx, y + dy))) return true;
        return false;
    }

    private static float Width(IReadOnlyCollection<int> vs, Vector3[] hv) =>
        MathF.Max(vs.Max(v => hv[v].X) - vs.Min(v => hv[v].X), vs.Max(v => hv[v].Y) - vs.Min(v => hv[v].Y));

    /// <summary>Connected bundles of one band (1.5-unit cells seen from above, diagonal neighbours included), in a stable order.</summary>
    private static List<List<int>> Components(int[] band, Vector3[] hv)
    {
        var byCell = band.GroupBy(v => Cell(hv[v])).ToDictionary(g => g.Key, g => g.ToList());
        var seen = new HashSet<(int, int)>();
        var res = new List<List<int>>();
        foreach (var c0 in byCell.Keys.OrderBy(c => c.Item1).ThenBy(c => c.Item2))
        {
            if (!seen.Add(c0)) continue;
            var comp = new List<int>();
            var st = new Stack<(int, int)>();
            st.Push(c0);
            while (st.Count > 0)
            {
                var (x, y) = st.Pop();
                comp.AddRange(byCell[(x, y)]);
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        if (byCell.ContainsKey((x + dx, y + dy)) && seen.Add((x + dx, y + dy))) st.Push((x + dx, y + dy));
            }
            comp.Sort();
            res.Add(comp);
        }
        return res;
    }

    private static Vector3[] Smooth(Vector3[] p, int passes = 3)
    {
        if (p.Length < 3) return p;
        var r = (Vector3[])p.Clone();
        for (int pass = 0; pass < passes; pass++)
        {
            var q = (Vector3[])r.Clone();
            for (int i = 1; i < r.Length - 1; i++) q[i] = (r[i - 1] + r[i] + r[i + 1]) / 3;
            r = q;
        }
        return r;
    }
}
