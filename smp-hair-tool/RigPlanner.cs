using Vector3 = System.Numerics.Vector3;

namespace SmpHairTool;

/// <summary>A proposed bone chain along one card centerline (or one third of a wide card).</summary>
internal sealed class RigLine
{
    public required int Id { get; init; }
    public required int Card { get; init; }
    public required int Piece { get; init; }
    /// <summary>0 for a normal card; 0..2 for the thirds of a wide card.</summary>
    public int Third { get; init; }
    /// <summary>Centerline points, root to tip, head space.</summary>
    public required Vector3[] Points { get; set; }
    /// <summary>Arc length of each point from the line's root.</summary>
    public required float[] Arc { get; set; }
    /// <summary>Arc length from the piece's root where the line starts (vertex s minus this = arc along the line).</summary>
    public float S0 { get; init; }
    public float Length => Arc.Length == 0 ? 0 : Arc[^1];
    public int Bundle { get; set; } = -1;
    public string[] Bones { get; set; } = [];
    public Vector3[] Joints { get; set; } = [];
    public float Segment { get; set; }
    /// <summary>Line this one hangs from (split strand, floating card); null: hangs from the head.</summary>
    public int? ParentLine { get; set; }
    /// <summary>A rope tied at the gather point of a ponytail (Inspect and Fix's group plan): its vertices take the rope's weights right from the tie, with no fade from the head over the first units.</summary>
    public bool NoRootBlend { get; set; }
    /// <summary>Arc length on the parent line where this line's root sits.</summary>
    public float ParentArc { get; set; }
    public string Attach { get; set; } = "head";
    /// <summary>Set when the bone budget merged this line into another; its vertices follow that line.</summary>
    public int? MergedInto { get; set; }
    /// <summary>Degraded to no physics: its vertices stay on the head.</summary>
    public bool Rigid { get; set; }
    /// <summary>Scale on each link's angular limits (1 normal). The stress test tightens only the links that stretch.</summary>
    public float[] JointScale { get; set; } = [];
    /// <summary>Scale on the line's physics weight (1 normal). Last fallback: the strand moves less, but never goes rigid.</summary>
    public float WeightScale { get; set; } = 1;
    /// <summary>The strand's root lies on the body (within <see cref="RigPlanner.ContactDistance"/>): its links get soft contact
    /// (more damping, slightly tighter limits) so it settles on the body instead of bouncing.</summary>
    public bool Contact { get; set; }
    public float Scale(int j) => j < JointScale.Length ? JointScale[j] : 1f;
    public bool Live => MergedInto == null && !Rigid;
    /// <summary>A rope whose region above is too short for a chain: its first bone is dynamic, linked to the head.</summary>
    public bool SwingsFromHead { get; set; }
    /// <summary>A line swinging from the body, not the head: the skeleton bone its first bone is linked to (null: the head).</summary>
    public string? AttachTo { get; set; }
    /// <summary>Weights at its root when it has no parent line (null: the head alone).</summary>
    public Dictionary<string, float>? RootWeights { get; set; }
    /// <summary>A line through several separate pieces (braid links), not along one card.</summary>
    public bool Synthetic { get; init; }

    public Vector3 At(float a)
    {
        if (Points.Length == 1 || a <= 0) return Points[0];
        for (int i = 1; i < Points.Length; i++)
            if (Arc[i] >= a) { float f = (a - Arc[i - 1]) / MathF.Max(1e-5f, Arc[i] - Arc[i - 1]); return Vector3.Lerp(Points[i - 1], Points[i], f); }
        return Points[^1];
    }

    /// <summary>Arc length of the point on the line nearest to p, and its distance.</summary>
    public (float Arc, float Dist) Project(Vector3 p)
    {
        float bestA = 0, bestD = float.MaxValue;
        for (int i = 0; i + 1 < Points.Length || i == 0; i++)
        {
            if (Points.Length == 1) return (0, Vector3.Distance(p, Points[0]));
            var a = Points[i]; var b = Points[i + 1]; var ab = b - a;
            float t = Math.Clamp(Vector3.Dot(p - a, ab) / MathF.Max(1e-6f, ab.LengthSquared()), 0, 1);
            float d = Vector3.Distance(p, a + t * ab);
            if (d < bestD) { bestD = d; bestA = Arc[i] + t * (Arc[i + 1] - Arc[i]); }
            if (i + 2 >= Points.Length) break;
        }
        return (bestA, bestD);
    }
}

/// <summary>Local fallbacks chosen by the stress test.</summary>
internal sealed class Fallback
{
    /// <summary>(line, link) -> scale on that link's angular limits.</summary>
    public Dictionary<(int Line, int Joint), float> Joint { get; } = new();
    /// <summary>line -> scale on the line's physics weight.</summary>
    public Dictionary<int, float> Weight { get; } = new();
    public Fallback Clone()
    {
        var f = new Fallback();
        foreach (var kv in Joint) f.Joint[kv.Key] = kv.Value;
        foreach (var kv in Weight) f.Weight[kv.Key] = kv.Value;
        return f;
    }
    public int Count => Joint.Count + Weight.Count;
}

internal sealed class RigBundle
{
    public required int Id { get; init; }
    public List<int> Lines { get; } = [];
}

/// <summary>Coherence of the proposed weights: how sharply weights change between neighbouring vertices.</summary>
internal sealed record Coherence(float MaxEdgeJump, int TornEdges, int Edges);

internal sealed class RigProposal
{
    public required List<RigLine> Lines { get; init; }
    public required List<RigBundle> Bundles { get; init; }
    /// <summary>Per vertex: bone weights (bone name -> weight, sum 1). <see cref="RigPlanner.Head"/> is the head.</summary>
    public required (string Bone, float W)[][] Weights { get; init; }
    /// <summary>Per wisp card: the line it follows, or null (stays on the head).</summary>
    public required Dictionary<int, int?> WispFollows { get; init; }
    public required Dictionary<int, Coherence> PieceCoherence { get; init; }
    public required List<string> Notes { get; init; }
    /// <summary>
    /// Per vertex: true when it belongs to a rope (ponytail, braid, dreadlock). Its weights are final: only the rope's bones,
    /// and at the tie its parent chain or the head bone; no weight from the original mesh (head, neck, spine) is kept.
    /// </summary>
    public bool[]? RopeVerts { get; init; }
    public int BoneCount => Lines.Where(l => l.Live).Sum(l => l.Bones.Length);

    /// <summary>The live lines as physics chains. A line that hangs from another is attached to the parent's bone at that depth.</summary>
    public List<HairChain> Chains(bool hold = false)
    {
        var res = new List<HairChain>();
        foreach (var l in Lines.Where(l => l.Live && l.Bones.Length > 0))
        {
            string? attach = l.SwingsFromHead ? l.AttachTo ?? RigPlanner.Head : null;
            if (l.ParentLine is { } pl && Lines[pl] is { Live: true, Bones.Length: > 0 } p)
                attach = p.Bones[Math.Clamp((int)(l.ParentArc / MathF.Max(1e-4f, p.Segment)), 0, p.Bones.Length - 1)];
            res.Add(new HairChain
            {
                Bones = l.Bones, Joints = l.Joints, Segment = l.Segment, CenterDeg = 0,
                JointT = Enumerable.Range(0, l.Bones.Length).Select(j => j * l.Segment).ToArray(),
                AttachBone = attach,
                LinkScale = Enumerable.Range(0, l.Bones.Length).Select(j => l.Scale(j) * (l.Contact ? RigPlanner.ContactLimit : 1f)).ToArray(),
                Contact = l.Contact, Hold = hold,
            });
        }
        return res;
    }

    /// <summary>Pairs of bones at the same depth on neighbouring lines of one bundle (roots excluded), linked so the bundle moves together.</summary>
    public List<(string A, string B)> BundleLinks()
    {
        var res = new List<(string, string)>();
        foreach (var b in Bundles)
        {
            var live = b.Lines.Select(i => Lines[i]).Where(l => l.Live && l.Bones.Length > 1 && !l.Synthetic)
                .OrderBy(l => MathF.Atan2(l.Points[0].X, -l.Points[0].Y)).ToList();
            for (int i = 0; i + 1 < live.Count; i++)
                for (int j = 1; j < Math.Min(live[i].Bones.Length, live[i + 1].Bones.Length); j++)
                    res.Add((live[i].Bones[j], live[i + 1].Bones[j]));
        }
        return res;
    }
}

/// <summary>
/// Milestone 2 rig proposal from a <see cref="Segmentation"/>: bones along card centerlines, bundles of lines that move
/// together, floating cards and wisps attached to the line they hang from, and arc-length weights. Analysis only:
/// nothing here is written into a converted NIF yet.
/// </summary>
internal static class RigPlanner
{
    public const string Head = "NPC Head [Head]";
    public const float BoneSpacing = 8f;
    public const int MinBones = 2, MaxBones = 5;
    public const float MinLineLength = 3f;
    public const float RigidHang = 1.5f, Blend = 2.5f;
    public const float ParentRadius = 3f, WispRadius = 4f;
    public const float BundleRoot = 4f, BundleSeparation = 4f, BundleAngleDeg = 30f, BundleWidth = 15f;
    public const int BoneBudget = 60;
    /// <summary>The budget never cuts a chain below this many bones; it merges strands instead.</summary>
    public const int MinBudgetBones = 4;
    /// <summary>Root within this distance of the body: soft contact.</summary>
    public const float ContactDistance = 1f;
    /// <summary>Soft contact: scale on the link limits of contact strands.</summary>
    public const float ContactLimit = 0.8f;
    public const float FoldBlend = 2f;
    /// <summary>Weight-smoothing passes over each piece, so neighbouring cards and wisps blend instead of tearing at their seam.</summary>
    public const int SmoothPasses = 12;

    /// <param name="fallback">Local fallbacks from the stress test: tighter limits on single links, reduced weight on single lines.
    /// its bundle), 2 at most 3 bones, 3 no physics. Line IDs are stable for the same mesh.</param>
    /// <param name="pinned">Merges to keep from an earlier round (line -> line it was merged into), so the bone budget
    /// makes the same choices again while the stress test's fallbacks are applied.</param>
    public static RigProposal Plan(Segmentation seg, Vector3[] hv, string prefix, Fallback? fallback = null,
        IReadOnlyDictionary<int, int>? pinned = null)
    {
        var notes = new List<string>();
        var lines = new List<RigLine>();
        var lineOfCard = new Dictionary<int, List<int>>();
        foreach (var c in seg.Cards)
        {
            var p = seg.Pieces[c.PieceId];
            // Folds hang as one strip from one place: no lines of their own, they follow one line (below).
            if (p.Kind == PieceKind.ScalpCap || p.Shape == PieceShape.Fold || c.Wisp || c.Lines.Count == 0 || c.Length < MinLineLength) continue;
            float inside = 0.9f * MathF.Max(1f, 0.6f * c.Width / 2);
            for (int k = 0; k < c.Lines.Count; k++)
            {
                // Centroids of a cross-section curved around the head can fall under the hair: pull them back in.
                var pts = c.Lines[k].Select(q => KeepInside(q, c.Verts, hv, inside)).ToArray();
                if (pts.Length < 2) continue;
                var arc = new float[pts.Length];
                for (int i = 1; i < pts.Length; i++) arc[i] = arc[i - 1] + Vector3.Distance(pts[i - 1], pts[i]);
                if (arc[^1] < MinLineLength) continue;
                var l = new RigLine { Id = lines.Count, Card = c.Id, Piece = c.PieceId, Third = c.Lines.Count > 1 ? k : 0, Points = pts, Arc = arc, S0 = c.S0 };
                lines.Add(l);
                (lineOfCard.TryGetValue(c.Id, out var list) ? list : lineOfCard[c.Id] = []).Add(l.Id);
            }
        }

        // Made of many small separate pieces (a braid of links, a chain of beads) and no strand long enough for a line of its
        // own: one line down the middle of the whole thing, which every piece then follows.
        if (lines.Count == 0)
        {
            var moving = Enumerable.Range(0, hv.Length).Where(i => seg.Pieces[seg.PieceOf[i]].Kind != PieceKind.ScalpCap).ToArray();
            if (moving.Length > 0)
            {
                float top = moving.Max(i => hv[i].Z);
                var pts = moving.GroupBy(i => (int)((top - hv[i].Z) / 1f)).OrderBy(g => g.Key)
                    .Select(g => g.Aggregate(Vector3.Zero, (a, i) => a + hv[i]) / g.Count()).ToArray();
                if (pts.Length >= 2)
                {
                    var arc = new float[pts.Length];
                    for (int i = 1; i < pts.Length; i++) arc[i] = arc[i - 1] + Vector3.Distance(pts[i - 1], pts[i]);
                    int card = seg.Cards.Where(c => seg.Pieces[c.PieceId].Kind != PieceKind.ScalpCap).MaxBy(c => c.Verts.Length)!.Id;
                    if (arc[^1] >= MinLineLength)
                    {
                        lines.Add(new RigLine { Id = 0, Card = card, Piece = -1, Points = pts, Arc = arc, S0 = 0, Synthetic = true });
                        notes.Add($"no strand long enough on its own: one line down the middle of {seg.Pieces.Count(p => p.Kind != PieceKind.ScalpCap)} separate pieces");
                    }
                }
            }
        }

        // Where each line hangs from: the line of the card it split from, the nearest other line (floating cards), or the head.
        foreach (var l in lines.Where(l => !l.Synthetic))
        {
            var c = seg.Cards[l.Card];
            var p = seg.Pieces[l.Piece];
            if (c.ParentCard is { } pc && lineOfCard.TryGetValue(pc, out var pl))
            {
                var parent = pl.Select(i => lines[i]).MinBy(x => x.Project(l.Points[0]).Dist)!;
                l.ParentLine = parent.Id; l.ParentArc = parent.Project(l.Points[0]).Arc; l.Attach = $"split from line {parent.Id}";
            }
            else if (p.Kind == PieceKind.Floating)
            {
                var best = lines.Where(o => o.Piece != l.Piece).Select(o => (o, P: o.Project(l.Points[0]))).DefaultIfEmpty().MinBy(x => x.P.Dist);
                if (best.o != null && best.P.Dist <= ParentRadius)
                {
                    l.ParentLine = best.o.Id; l.ParentArc = best.P.Arc;
                    l.Attach = $"hangs from line {best.o.Id} ({best.P.Dist:0.0} away)";
                }
                else l.Attach = best.o == null ? "head (no line nearby)" : $"head (nearest line {best.P.Dist:0.0} away > {ParentRadius})";
            }
        }
        BreakLoops(lines);

        var bundles = Bundle(lines);
        foreach (var (id, to) in pinned ?? new Dictionary<int, int>())
            if (id < lines.Count && to < lines.Count && id != to) lines[id].MergedInto = to;
        BreakMergeLoops(lines);
        // Soft contact: strands whose root region lies on the body.
        if (seg.BodyDist is { } bd)
            foreach (var l in lines.Where(l => !l.Synthetic))
            {
                var c = seg.Cards[l.Card];
                var root = c.Verts.Where(v => seg.S[v] - l.S0 <= 0.25f * l.Length).ToArray();
                l.Contact = root.Length > 0 && root.Min(v => bd[v]) <= ContactDistance;
            }
        PlaceBones(lines, prefix, MaxBones);
        // Bone budget: first fewer bones per line (down to 4: the first bone is fixed to the head, so fewer bones would
        // leave a long stiff root), then strands follow the nearest similar line.
        int max = MaxBones;
        int Bones() => lines.Where(l => l.Live).Sum(l => l.Bones.Length);
        while (Bones() > BoneBudget && max > MinBudgetBones) { PlaceBones(lines, prefix, --max); notes.Add($"bone budget: at most {max} bones per line"); }
        if (Bones() > BoneBudget)
        {
            int before = lines.Count(l => l.Live);
            MergeNearest(lines, () => Bones() > BoneBudget);
            notes.Add($"bone budget: {before - lines.Count(l => l.Live)} lines follow a nearby line instead of having bones");
        }

        // One piece of mesh uses only its own lines, or a single outside line when it has none left: two unrelated lines
        // pulling on one connected piece would tear it apart between them.
        var pieceFollow = new Dictionary<int, int>();
        foreach (var grp in lines.GroupBy(l => l.Piece))
        {
            var own = grp.Where(l => l.Live).ToList();
            var merged = grp.Where(l => l.MergedInto != null && !l.Rigid).ToList();
            if (merged.Count == 0) continue;
            if (own.Count > 0)
            {
                foreach (var l in merged)
                    l.MergedInto = own.MinBy(o => Enumerable.Range(0, Math.Max(1, (int)(l.Length / 2))).Average(k => o.Project(l.At(2 * k)).Dist))!.Id;
            }
            else
            {
                var target = Live(lines, grp.MaxBy(l => l.Length)!);
                if (target.Rigid || ReferenceEquals(target, grp.MaxBy(l => l.Length))) continue;
                foreach (var l in merged) l.MergedInto = target.Id;
                pieceFollow[grp.Key] = target.Id;
            }
        }
        BreakLoops(lines);
        Reattach(lines);
        if (fallback != null)
            foreach (var l in lines)
            {
                l.WeightScale = fallback.Weight.GetValueOrDefault(l.Id, 1f);
                l.JointScale = Enumerable.Range(0, l.Bones.Length).Select(j => fallback.Joint.GetValueOrDefault((l.Id, j), 1f)).ToArray();
            }

        // Wisps follow the line nearest their root (their own piece's parent card first).
        var wisp = new Dictionary<int, int?>();
        foreach (var c in seg.Cards.Where(c => c.Wisp && seg.Pieces[c.PieceId].Kind != PieceKind.ScalpCap && seg.Pieces[c.PieceId].Shape != PieceShape.Fold && c.Lines.Count > 0))
        {
            var root = c.Lines[0][0];
            // Prefer the card it split from, then any line of its own piece (or the one outside line the piece follows),
            // then the nearest line anywhere.
            var own = lines.Where(l => l.Live && l.Piece == c.PieceId).ToList();
            if (own.Count == 0 && pieceFollow.TryGetValue(c.PieceId, out var pf)) own = [lines[pf]];
            // (A merged line stands for the line it was merged into.)
            var cand = (c.ParentCard is { } pc && lineOfCard.TryGetValue(pc, out var pl) ? pl.Select(i => Live(lines, lines[i])) : own.Count > 0 ? own : lines.AsEnumerable())
                .Where(l => l.Live).Distinct().Select(l => (l, P: l.Project(root))).DefaultIfEmpty().MinBy(x => x.P.Dist);
            // A wisp that is part of a piece with lines always follows one of them (it is joined to them in the mesh);
            // a separate wisp follows a line within reach, or stays on the head.
            if (own.Count > 0)
            {
                if (cand.l == null) cand = own.Select(l => (l, P: l.Project(root))).MinBy(x => x.P.Dist);
                wisp[c.Id] = cand.l!.Id;
                continue;
            }
            if (cand.l == null || cand.P.Dist > WispRadius)
                cand = lines.Where(l => l.Live).Select(l => (l, P: l.Project(root))).DefaultIfEmpty().MinBy(x => x.P.Dist);
            wisp[c.Id] = cand.l != null && cand.P.Dist <= WispRadius ? cand.l.Id : null;
        }

        // A piece without lines of its own follows one line as a whole, so its cards (or the two halves of a fold) cannot be
        // pulled apart by different lines: the line the piece's merged lines went to, else the line nearest its root end
        // (for a fold, nearest both ends).
        foreach (var p in seg.Pieces.Where(p => p.Kind != PieceKind.ScalpCap && p.EndA != null))
        {
            if (lines.Any(l => l.Live && l.Piece == p.Id)) continue;
            int? follow = pieceFollow.TryGetValue(p.Id, out var pf) ? pf : null;
            if (follow == null)
            {
                var best = lines.Where(l => l.Live)
                    .Select(l => (l, D: p.Shape == PieceShape.Fold && p.EndB != null ? (l.Project(p.EndA!.Pos).Dist + l.Project(p.EndB.Pos).Dist) / 2 : l.Project(p.EndA!.Pos).Dist))
                    .DefaultIfEmpty().MinBy(x => x.D);
                follow = best.l != null && best.D <= WispRadius ? best.l.Id : null;
            }
            foreach (int ci in p.Cards) wisp[ci] = follow;
        }

        var weights = Weights(seg, hv, lines, lineOfCard, wisp);
        SmoothSeams(seg, weights);
        var coherence = Coherent(seg, weights);
        return new RigProposal { Lines = lines, Bundles = bundles, Weights = weights, WispFollows = wisp, PieceCoherence = coherence, Notes = notes };
    }

    /// <summary>Moves p towards the nearest of the card's vertices until it is within <paramref name="limit"/> of it.</summary>
    private static Vector3 KeepInside(Vector3 p, int[] verts, Vector3[] hv, float limit)
    {
        var q = hv[verts.MinBy(i => Vector3.DistanceSquared(hv[i], p))];
        float d = Vector3.Distance(p, q);
        return d <= limit ? p : q + (p - q) * (limit / d);
    }

    /// <summary>
    /// After merges, a line hangs from the live line its parent became, at the point nearest its root, or from the head
    /// when that line is now too far away. Weights, the stress test and the XML links all use this one decision.
    /// </summary>
    private static void Reattach(List<RigLine> lines)
    {
        foreach (var l in lines.Where(l => l.ParentLine != null))
        {
            var p = Live(lines, lines[l.ParentLine!.Value]);
            var pp = p.Project(l.Points[0]);
            if (ReferenceEquals(p, l) || !p.Live || pp.Dist > 2 * ParentRadius) { l.ParentLine = null; l.Attach = "head (parent line too far after merges)"; continue; }
            l.ParentLine = p.Id; l.ParentArc = pp.Arc;
        }
        BreakLoops(lines);
    }

    /// <summary>Merge targets must not loop back to the line itself.</summary>
    private static void BreakMergeLoops(List<RigLine> lines)
    {
        foreach (var l in lines)
        {
            var seen = new HashSet<int> { l.Id };
            for (var q = l.MergedInto; q != null; q = lines[q.Value].MergedInto)
                if (!seen.Add(q.Value)) { l.MergedInto = null; break; }
        }
    }

    /// <summary>A line must not hang from itself through a chain of parents (merges can create one): such a line hangs from the head.</summary>
    private static void BreakLoops(List<RigLine> lines)
    {
        foreach (var l in lines)
        {
            if (l.ParentLine == l.Id) { l.ParentLine = null; l.Attach = "head (parent loop)"; continue; }
            var seen = new HashSet<int> { l.Id };
            for (var q = l.ParentLine; q != null; q = lines[q.Value].ParentLine)
                if (!seen.Add(q.Value)) { l.ParentLine = null; l.Attach = "head (parent loop)"; break; }
        }
    }

    private static List<RigBundle> Bundle(List<RigLine> lines)
    {
        var parent = Enumerable.Range(0, lines.Count).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        var members = Enumerable.Range(0, lines.Count).ToDictionary(i => i, i => new List<int> { i });
        var pairs = new List<(int A, int B, float Sep)>();
        for (int a = 0; a < lines.Count; a++)
            for (int b = a + 1; b < lines.Count; b++)
            {
                var la = lines[a]; var lb = lines[b];
                if (Vector3.Distance(la.Points[0], lb.Points[0]) > BundleRoot) continue;
                float half = MathF.Min(la.Length, lb.Length) / 2;
                float sep = 0; int k = 0;
                for (float t = 0; t <= half; t += 1f, k++) sep += Vector3.Distance(la.At(t), lb.At(t));
                sep /= Math.Max(1, k);
                if (sep > BundleSeparation) continue;
                var da = la.At(la.Length / 2) - la.Points[0]; var db = lb.At(lb.Length / 2) - lb.Points[0];
                float cos = Vector3.Dot(Vector3.Normalize(da), Vector3.Normalize(db));
                if (float.IsNaN(cos) || cos < MathF.Cos(BundleAngleDeg * MathF.PI / 180)) continue;
                pairs.Add((a, b, sep));
            }
        foreach (var (a, b, _) in pairs.OrderBy(p => p.Sep))
        {
            int ra = Find(a), rb = Find(b);
            if (ra == rb) continue;
            var all = members[ra].Concat(members[rb]).ToList();
            float width = 0;
            foreach (int x in all) foreach (int y in all) width = MathF.Max(width, Vector3.Distance(lines[x].Points[0], lines[y].Points[0]));
            if (width > BundleWidth) continue;
            parent[rb] = ra; members[ra] = all; members.Remove(rb);
        }
        // A line that hangs from another (split strand, floating card) moves with it: same bundle.
        // Width is measured between roots; a hanging line's root is where it meets its parent.
        Vector3 Root(int i) => lines[i].ParentLine is { } p ? lines[p].At(lines[i].ParentArc) : lines[i].Points[0];
        foreach (var l in lines.OrderBy(l => l.Id))
        {
            if (l.ParentLine is not { } pl) continue;
            int ra = Find(pl), rb = Find(l.Id);
            if (ra == rb) continue;
            var all = members[ra].Concat(members[rb]).ToList();
            float width = 0;
            foreach (int x in all) foreach (int y in all) width = MathF.Max(width, Vector3.Distance(Root(x), Root(y)));
            if (width > BundleWidth) continue;
            parent[rb] = ra; members[ra] = all; members.Remove(rb);
        }
        var bundles = new List<RigBundle>();
        foreach (var root in members.Keys.OrderBy(r => members[r].Min()))
        {
            var bdl = new RigBundle { Id = bundles.Count };
            foreach (int i in members[root].OrderBy(i => i)) { bdl.Lines.Add(i); lines[i].Bundle = bdl.Id; }
            bundles.Add(bdl);
        }
        return bundles;
    }

    private static void PlaceBones(List<RigLine> lines, string prefix, int maxBones)
    {
        foreach (var l in lines)
        {
            if (l.Rigid) { l.Bones = []; l.Joints = []; l.Segment = l.Length; continue; }
            int cap = maxBones;
            int nb = Math.Clamp((int)MathF.Ceiling(l.Length / BoneSpacing), MinBones, Math.Max(MinBones, cap));
            l.Segment = l.Length / nb;
            l.Joints = Enumerable.Range(0, nb).Select(j => l.At(j * l.Segment)).ToArray();
            l.Bones = Enumerable.Range(1, nb).Select(j => $"{prefix} L{l.Id:000}-{j}").ToArray();
        }
    }

    /// <summary>
    /// Merges lines into the nearest similar line until <paramref name="more"/> is false. Distance from a line to another:
    /// the mean distance of its points to the other line, plus 3 units when they are different pieces of the mesh (a strand
    /// should follow a line of its own piece first, so no seam opens inside a piece). The shorter line follows the longer.
    /// </summary>
    private static void MergeNearest(List<RigLine> lines, Func<bool> more)
    {
        var live = lines.Where(l => l.Live && l.Bones.Length > 0).ToList();
        var pairs = new List<(RigLine Drop, RigLine Keep, float D)>();
        foreach (var d in live)
            foreach (var k in live)
            {
                if (ReferenceEquals(d, k) || k.Length < d.Length || (k.Length == d.Length && k.Id > d.Id)) continue;
                float sum = 0; int n = 0;
                for (float t = 0; t <= d.Length; t += 2f, n++) sum += k.Project(d.At(t)).Dist;
                pairs.Add((d, k, sum / Math.Max(1, n) + (d.Piece == k.Piece ? 0 : 3)));
            }
        foreach (var (drop, keep, _) in pairs.OrderBy(p => p.D).ThenBy(p => p.Drop.Id))
        {
            if (!more()) break;
            if (!drop.Live || !keep.Live) continue;
            drop.MergedInto = keep.Id;
            foreach (var l in lines.Where(l => l.ParentLine == drop.Id && l.Id != keep.Id)) l.ParentLine = keep.Id;
            if (keep.ParentLine == drop.Id) keep.ParentLine = drop.ParentLine == keep.Id ? null : drop.ParentLine;
        }
    }

    private static RigLine Live(List<RigLine> lines, RigLine l)
    {
        for (int hops = 0; l.MergedInto is { } m && hops < lines.Count; hops++) l = lines[m];
        return l;
    }

    /// <summary>Weights of a line at arc length a, including the blend into its parent (or the head) at its root.</summary>
    /// <param name="pos">Where the vertex is (unused for merged lines: see below).</param>
    internal static Dictionary<string, float> LineWeights(List<RigLine> lines, RigLine l, float a, bool rigidRoot, Vector3 pos, int depth = 0)
    {
        var live = Live(lines, l);
        // Merged line: continue along the line it was merged into, from the point next to the merged line's root, so the
        // arc (and the weights) stay continuous over the mesh.
        // Within one piece every line measures depth from the same root, so the depth carries over exactly.
        if (!ReferenceEquals(live, l))
        {
            if (live.Piece == l.Piece) a = a + l.S0 - live.S0;
            else { a = live.Project(l.Points[0]).Arc + a; rigidRoot = false; }
        }
        l = live;
        if (l.Rigid) return new() { [Head] = 1 };
        var res = new Dictionary<string, float>();
        void Add(string b, float w) { if (w > 0) res[b] = res.GetValueOrDefault(b) + w; }

        // Chain part: smooth blend between neighbouring bones by arc length.
        var chain = new Dictionary<string, float>();
        int n = l.Bones.Length;
        float u = a / MathF.Max(1e-4f, l.Segment) - 0.5f;
        if (n == 0) { }
        else if (u <= 0) chain[l.Bones[0]] = 1;
        else
        {
            int i = (int)MathF.Floor(u);
            if (i >= n - 1) chain[l.Bones[n - 1]] = 1;
            else { float f = Rigger.Smooth(0, 1, u - i); chain[l.Bones[i]] = 1 - f; chain[l.Bones[i + 1]] = f; }
        }

        // Root part: the head (rooted strands, first RigidHang units) or the parent line at the attachment.
        float r = rigidRoot ? 1 - Rigger.Smooth(RigidHang, RigidHang + Blend, a) : 1 - Rigger.Smooth(0, Blend, a);
        Dictionary<string, float> root;
        // The root hangs from the (live) parent line at the point nearest the root, unless merges left that line far away.
        var parentLive = l.ParentLine is { } pl && depth < 8 ? Live(lines, lines[pl]) : null;
        var pp = parentLive == null || ReferenceEquals(parentLive, l) ? default : parentLive.Project(l.Points[0]);
        if (parentLive != null && !ReferenceEquals(parentLive, l) && pp.Dist <= 2 * ParentRadius)
            root = LineWeights(lines, parentLive, pp.Arc, false, l.Points[0], depth + 1);
        else root = l.RootWeights != null ? new(l.RootWeights) : new() { [Head] = 1 };
        if (!rigidRoot && l.ParentLine == null) r = 1 - Rigger.Smooth(0, Blend, a); // floating, no parent: root stays on the head
        if (l.NoRootBlend) r = 0;
        if (n == 0) r = 1;
        foreach (var (b, w) in root) Add(b, w * r);
        foreach (var (b, w) in chain) Add(b, w * (1 - r));
        return res;
    }

    private static (string Bone, float W)[][] Weights(Segmentation seg, Vector3[] hv, List<RigLine> lines,
        Dictionary<int, List<int>> lineOfCard, Dictionary<int, int?> wisp)
    {
        var w = new (string, float)[hv.Length][];
        for (int v = 0; v < hv.Length; v++)
        {
            int ci = seg.CardOf[v];
            if (ci < 0) { w[v] = [(Head, 1)]; continue; }
            var c = seg.Cards[ci];
            var p = seg.Pieces[c.PieceId];
            Dictionary<string, float> acc;
            if (p.Kind == PieceKind.ScalpCap) acc = new() { [Head] = 1 };
            else if (lineOfCard.TryGetValue(ci, out var own))
            {
                // Nearest of the card's lines (thirds), blended with the second nearest near a boundary.
                var cand = own.Select(i => lines[i]).Select(l => (l, P: l.Project(hv[v]))).OrderBy(x => x.P.Dist).ToList();
                bool rigidRoot = p.Kind == PieceKind.Rooted && c.ParentCard == null;
                float a0 = MathF.Max(0, seg.S[v] - cand[0].l.S0);
                acc = LineWeights(lines, cand[0].l, a0, rigidRoot, hv[v]);
                if (cand.Count > 1)
                {
                    float zone = MathF.Max(0.3f, c.Width / 6);
                    float f = 0.5f * (1 - Rigger.Smooth(0, zone, cand[1].P.Dist - cand[0].P.Dist));
                    if (f > 0)
                    {
                        var other = LineWeights(lines, cand[1].l, MathF.Max(0, seg.S[v] - cand[1].l.S0), rigidRoot, hv[v]);
                        acc = Mix(acc, other, f);
                    }
                }
            }
            else if (wisp.GetValueOrDefault(ci) is { } fl && c.Lines.Count > 0)
            {
                // A wisp takes the weights of the line next to it: from the point next to the wisp's root, down by the
                // wisp's own arc length (continuous along the wisp).
                var l = lines[fl];
                float attach = l.Project(c.Lines[0][0]).Arc;
                acc = LineWeights(lines, l, attach + MathF.Max(0, seg.S[v] - c.S0), false, hv[v]);
            }
            else if (c.ParentCard is { } pc && lineOfCard.TryGetValue(pc, out var pl))
            {
                var l = lines[pl[0]];
                acc = LineWeights(lines, l, l.Project(hv[v]).Arc, false, hv[v]);
            }
            else acc = new() { [Head] = 1 };

            // Folds: blend the two halves where they meet so the strip cannot tear at the cut.
            if (!float.IsNaN(seg.FoldCut[v]) && seg.FoldCut[v] < FoldBlend)
            {
                var near = seg.Cards.Where(o => o.PieceId == c.PieceId && o.Half != c.Half && lineOfCard.ContainsKey(o.Id)).SelectMany(o => lineOfCard[o.Id])
                    .Select(i => (l: lines[i], P: lines[i].Project(hv[v]))).DefaultIfEmpty().MinBy(x => x.P.Dist);
                if (near.l != null)
                {
                    float f = 0.5f * (1 - seg.FoldCut[v] / FoldBlend);
                    acc = Mix(acc, LineWeights(lines, near.l, near.P.Arc, false, hv[v]), f);
                }
            }

            var top = acc.Where(kv => kv.Value > 1e-4f).OrderByDescending(kv => kv.Value).Take(4).ToArray();
            float sum = top.Sum(kv => kv.Value);
            w[v] = sum <= 0 ? [(Head, 1)] : top.Select(kv => (kv.Key, kv.Value / sum)).ToArray();
        }
        return w;
    }

    /// <summary>
    /// Jacobi smoothing of the weights over each (non-cap) piece's welded graph: every pass moves a vertex halfway to its
    /// neighbours' average. Cards, wisps and fold halves of one connected piece then blend across their seams over a few
    /// edges instead of switching bones from one vertex to the next, which would tear the mesh. Scalp caps are left alone.
    /// </summary>
    private static void SmoothSeams(Segmentation seg, (string Bone, float W)[][] w)
    {
        int n = w.Length;
        var reps = Enumerable.Range(0, n).Where(i => seg.Rep[i] == i && seg.Cards[seg.CardOf[i]] is var c && seg.Pieces[c.PieceId].Kind != PieceKind.ScalpCap).ToArray();
        var cur = new Dictionary<int, Dictionary<string, float>>();
        foreach (int r in reps) cur[r] = w[r].ToDictionary(x => x.Bone, x => x.W);
        for (int pass = 0; pass < SmoothPasses; pass++)
        {
            var next = new Dictionary<int, Dictionary<string, float>>(cur.Count);
            foreach (int r in reps)
            {
                var nb = seg.Adj[r].Distinct().Where(cur.ContainsKey).ToList();
                if (nb.Count == 0) { next[r] = cur[r]; continue; }
                var acc = new Dictionary<string, float>();
                foreach (var (b, x) in cur[r]) acc[b] = acc.GetValueOrDefault(b) + 0.5f * x;
                foreach (int q in nb) foreach (var (b, x) in cur[q]) acc[b] = acc.GetValueOrDefault(b) + 0.5f * x / nb.Count;
                next[r] = acc;
            }
            cur = next;
        }
        foreach (int r in reps)
        {
            var top = cur[r].Where(kv => kv.Value > 1e-4f).OrderByDescending(kv => kv.Value).Take(4).ToArray();
            float sum = top.Sum(kv => kv.Value);
            w[r] = sum <= 0 ? [(Head, 1)] : top.Select(kv => (kv.Key, kv.Value / sum)).ToArray();
        }
        for (int i = 0; i < n; i++) if (seg.Rep[i] != i) w[i] = w[seg.Rep[i]];
    }

    private static Dictionary<string, float> Mix(Dictionary<string, float> a, Dictionary<string, float> b, float f)
    {
        var r = new Dictionary<string, float>();
        foreach (var (k, v) in a) r[k] = r.GetValueOrDefault(k) + v * (1 - f);
        foreach (var (k, v) in b) r[k] = r.GetValueOrDefault(k) + v * f;
        return r;
    }

    /// <summary>Per piece: the largest weight change across one edge (0..1, half the L1 distance) and how many edges change by over 0.5.</summary>
    private static Dictionary<int, Coherence> Coherent(Segmentation seg, (string Bone, float W)[][] w)
    {
        var res = new Dictionary<int, (float Max, int Torn, int Edges)>();
        // Welded copies share a position: compare through the representative.
        for (int a = 0; a < seg.Adj.Length; a++)
            foreach (int b in seg.Adj[a])
            {
                if (b <= a) continue;
                int pc = seg.PieceOf[a];
                float d = 0;
                var wb = w[b].ToDictionary(x => x.Bone, x => x.W);
                foreach (var (bone, x) in w[a]) { d += MathF.Abs(x - wb.GetValueOrDefault(bone)); wb.Remove(bone); }
                d += wb.Values.Sum();
                d /= 2;
                var e = res.GetValueOrDefault(pc);
                res[pc] = (MathF.Max(e.Max, d), e.Torn + (d > 0.5f ? 1 : 0), e.Edges + 1);
            }
        return res.ToDictionary(kv => kv.Key, kv => new Coherence(kv.Value.Max, kv.Value.Torn, kv.Value.Edges));
    }
}
