using nifly;
using Vector3 = System.Numerics.Vector3;

namespace SmpHairTool;

/// <summary>Tuning for the procedural rig. Distances are game units in NPC Head bone space (z up, +y front, +x left).</summary>
internal sealed class RigSettings
{
    /// <summary>Vertices at or above this head-space height seed the scalp (hang distance 0).</summary>
    public float RootHeight { get; set; } = 4f;
    /// <summary>Hang distance below which hair stays fully on its original (head) weights.</summary>
    public float RigidHang { get; set; } = 1.5f;
    /// <summary>Hang distance over which weights blend from rigid to the chains.</summary>
    public float Blend { get; set; } = 2.5f;
    /// <summary>Target spacing between chain bones (KS long hairs: 7.7-8 units).</summary>
    public float BoneSpacing { get; set; } = 8f;
    public int MinBones { get; set; } = 2;
    public int MaxBones { get; set; } = 5;
    /// <summary>KS rigs long hair with 2-3 chains (left, right, back); more independent chains splay apart.</summary>
    public int MaxGroups { get; set; } = 4;
    /// <summary>Angular width (degrees) of occupied azimuth covered by one chain.</summary>
    public float GroupWidthDeg { get; set; } = 100f;
    /// <summary>Hair whose longest strand hangs less than this gets no physics.</summary>
    public float MinHang { get; set; } = 3f;
    /// <summary>Fraction of the angle between two neighbouring chains over which vertices blend between them.
    /// Wide blending makes the hair deform as one sheet instead of separate shards.</summary>
    public float GroupBlendFraction { get; set; } = 0.6f;
    /// <summary>Connected pieces smaller than this fraction of the shape are rigged as one unit (cards, wisps).</summary>
    public float SmallComponentFraction { get; set; } = 0.15f;
}

/// <summary>A chain of physics bones hanging from NPC Head [Head].</summary>
internal sealed class HairChain
{
    public required string[] Bones { get; init; }
    /// <summary>Joint positions in head space, one per bone.</summary>
    public required Vector3[] Joints { get; init; }
    /// <summary>Hang distance of each joint.</summary>
    public required float[] JointT { get; init; }
    public required float Segment { get; init; }
    public required float CenterDeg { get; init; }
    /// <summary>Bone of another chain this chain's root is attached to (null: the root is kinematic on the head).</summary>
    public string? AttachBone { get; init; }
    /// <summary>Scale on each link's angular limits, per bone (1 normal; lower on links the stress test tightened, and on soft-contact strands).</summary>
    public float[]? LinkScale { get; init; }
    /// <summary>Root rests on the body: soft contact (more damping).</summary>
    public bool Contact { get; init; }
    /// <summary>Per-strand (short hair) chain: its links spring back to the rest pose when the hair is converted per chain (see <see cref="ProcXml.Build"/>).</summary>
    public bool Hold { get; init; }
    public float Scale(int j) => LinkScale != null && j < LinkScale.Length ? LinkScale[j] : 1f;
    public float Length => JointT[^1] + Segment;
}

/// <summary>A procedural rig for one hair shape: per-vertex hang distance, chains, and the resulting weights.</summary>
internal sealed class ShapeRig
{
    public required Vector3[] HeadVerts { get; init; }
    public required float[] Hang { get; init; }
    public required float[] ThetaDeg { get; init; }
    public required float[] Rigid { get; init; }
    public required List<HairChain> Chains { get; init; }
    public required RigSettings Settings { get; init; }
    /// <summary>
    /// Most physics weight any vertex gets. Short hair is mostly rigid (KS's Amor tips: 0.35); long hair tips move
    /// fully (KS's long hairs: 1.0).
    /// </summary>
    public float PhysicsCap => Math.Clamp((Chains.Select(c => c.Length).DefaultIfEmpty(0).Max() - 10f) / 25f, 0.35f, 1f);
    public float MaxHang => Hang.Length == 0 ? 0 : Hang.Max();

    /// <summary>Chain-only weights for a vertex (sum 1), blending the two nearest chains by angle and bones by hang.</summary>
    public List<(string Bone, float W)> ChainWeights(float t, float theta)
    {
        var res = new List<(string, float)>();
        if (Chains.Count == 0) return res;
        var near = Chains.Select(c => (C: c, D: Rigger.AngDist(theta, c.CenterDeg))).OrderBy(x => x.D).Take(2).ToList();
        float width = near.Count == 1 ? 1f : MathF.Max(10f, Settings.GroupBlendFraction * Rigger.AngDist(near[0].C.CenterDeg, near[1].C.CenterDeg));
        float m1 = near.Count == 1 ? 1f : 0.5f + 0.5f * Rigger.Smooth(0, width, near[1].D - near[0].D);
        Add(near[0].C, m1);
        if (near.Count > 1 && m1 < 1f) Add(near[1].C, 1f - m1);
        return res;

        void Add(HairChain c, float m)
        {
            int n = c.Bones.Length;
            float u = (t - c.JointT[0]) / c.Segment - 0.5f; // 0 at the middle of bone 0
            if (u <= 0) { res.Add((c.Bones[0], m)); return; }
            int i = (int)MathF.Floor(u);
            if (i >= n - 1) { res.Add((c.Bones[n - 1], m)); return; }
            float f = Rigger.Smooth(0, 1, u - i);
            res.Add((c.Bones[i], m * (1 - f)));
            res.Add((c.Bones[i + 1], m * f));
        }
    }
}

/// <summary>Builds physics chains and weights from a hair mesh alone (no template).</summary>
internal static class Rigger
{
    public static float Smooth(float a, float b, float x)
    {
        if (b <= a) return x >= b ? 1 : 0;
        float t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    public static float AngDist(float a, float b)
    {
        float d = MathF.Abs(a - b) % 360f;
        return d > 180 ? 360 - d : d;
    }

    /// <summary>Azimuth around the head's vertical axis: 0 = back, +90 = left, ±180 = front.</summary>
    public static float Theta(Vector3 v) => MathF.Atan2(v.X, -v.Y) * 180f / MathF.PI;

    public static ShapeRig? Plan(Vector3[] hv, int[] tris, string bonePrefix, RigSettings s, out string? why)
    {
        why = null;
        int n = hv.Length;
        var hang = HangDistance(hv, tris, s.RootHeight, out var comp);
        var theta = hv.Select(Theta).ToArray();
        CoherentComponents(theta, hang, comp, s.SmallComponentFraction);
        var rigid = RigidFraction(hv, hang, s);

        var hanging = Enumerable.Range(0, n).Where(i => hang[i] > s.RigidHang + 0.5f).ToArray();
        float maxHang = n == 0 ? 0 : hang.Max();
        if (maxHang < s.MinHang || hanging.Length < Math.Max(20, n / 100))
        {
            why = $"too short for physics (longest hang {maxHang:0.0} units)";
            return new ShapeRig { HeadVerts = hv, Hang = hang, ThetaDeg = theta, Rigid = rigid, Chains = [], Settings = s };
        }

        var centers = ClusterAngles(hanging.Select(i => theta[i]).ToArray(), s.MaxGroups, s.GroupWidthDeg);
        var assign = hanging.Select(i => Nearest(centers, theta[i])).ToArray();

        var chains = new List<HairChain>();
        for (int k = 0; k < centers.Count; k++)
        {
            var members = hanging.Where((_, j) => assign[j] == k).ToArray();
            if (members.Length < 10) continue;
            var ts = members.Select(i => hang[i]).OrderBy(x => x).ToArray();
            float L = ts[(int)(ts.Length * 0.95)];
            if (L - s.RigidHang < 2f) continue;
            int nb = Math.Clamp((int)MathF.Ceiling((L - s.RigidHang) / s.BoneSpacing), s.MinBones, s.MaxBones);
            float seg = (L - s.RigidHang) / nb;
            var jt = new float[nb];
            var jp = new Vector3[nb];
            for (int j = 0; j < nb; j++)
            {
                jt[j] = s.RigidHang + j * seg;
                float lo = jt[j] - seg / 2, hi = jt[j] + seg / 2;
                var band = members.Where(i => hang[i] >= lo && hang[i] < hi).ToArray();
                if (band.Length >= 3) jp[j] = band.Aggregate(Vector3.Zero, (a, i) => a + hv[i]) / band.Length;
                else if (j >= 2) jp[j] = jp[j - 1] + (jp[j - 1] - jp[j - 2]);
                else if (j == 1) jp[j] = jp[0] + new Vector3(0, 0, -seg);
                else
                {
                    // No vertices right at the root band: start from the member closest to the scalp.
                    var top = members.OrderBy(i => hang[i]).Take(Math.Min(10, members.Length)).ToArray();
                    jp[j] = top.Aggregate(Vector3.Zero, (a, i) => a + hv[i]) / top.Length;
                }
            }
            chains.Add(new HairChain
            {
                Bones = Enumerable.Range(1, nb).Select(j => $"{bonePrefix} {chains.Count + 1}-{j}").ToArray(),
                Joints = jp,
                JointT = jt,
                Segment = seg,
                CenterDeg = centers[k],
            });
        }
        if (chains.Count == 0) why = "no strand group long enough for a chain";
        return new ShapeRig { HeadVerts = hv, Hang = hang, ThetaDeg = theta, Rigid = rigid, Chains = chains, Settings = s };
    }

    /// <summary>
    /// Geodesic distance over the mesh (coincident vertices welded) from the scalp seeds (z &gt;= rootHeight).
    /// Components without seeds start from their highest vertex at its vertical drop below rootHeight.
    /// </summary>
    public static float[] HangDistance(Vector3[] v, int[] tris, float rootHeight) => HangDistance(v, tris, rootHeight, out _);

    public static float[] HangDistance(Vector3[] v, int[] tris, float rootHeight, out int[] component) => HangDistance(v, tris, rootHeight, null, out component);

    /// <summary>With skull roots: the root is the piece's contact with the skull within this height of its highest contact (units).</summary>
    public const float TopContact = 2f;

    /// <summary>
    /// Geodesic distance of every vertex from its piece's root. The root is every vertex at or above
    /// <paramref name="rootHeight"/>, or, when <paramref name="onSkull"/> is given, every vertex lying on the skull (a piece
    /// without any keeps the height rule). A piece with no root vertex starts from its top.
    /// </summary>
    public static float[] HangDistance(Vector3[] v, int[] tris, float rootHeight, Func<int, bool>? onSkull, out int[] component)
    {
        int n = v.Length;
        var rep = new int[n];
        var weld = new Dictionary<(int, int, int), int>();
        for (int i = 0; i < n; i++)
        {
            var key = ((int)MathF.Round(v[i].X * 50), (int)MathF.Round(v[i].Y * 50), (int)MathF.Round(v[i].Z * 50));
            if (!weld.TryGetValue(key, out int r)) weld[key] = r = i;
            rep[i] = r;
        }
        var adj = new List<int>[n];
        void Link(int a, int b) { a = rep[a]; b = rep[b]; if (a == b) return; (adj[a] ??= []).Add(b); (adj[b] ??= []).Add(a); }
        for (int t = 0; t + 2 < tris.Length; t += 3) { Link(tris[t], tris[t + 1]); Link(tris[t + 1], tris[t + 2]); Link(tris[t + 2], tris[t]); }

        var dist = Enumerable.Repeat(float.MaxValue, n).ToArray();
        var pq = new PriorityQueue<int, float>();
        var floating = new List<int>();
        // Components and their seeds.
        var comp = Enumerable.Repeat(-1, n).ToArray();
        int nc = 0;
        for (int i = 0; i < n; i++)
        {
            if (rep[i] != i || comp[i] >= 0) continue;
            var stack = new Stack<int>(); stack.Push(i); comp[i] = nc;
            var members = new List<int>();
            while (stack.Count > 0)
            {
                int a = stack.Pop(); members.Add(a);
                if (adj[a] != null) foreach (int b in adj[a]) if (comp[b] < 0) { comp[b] = nc; stack.Push(b); }
            }
            var seeds = onSkull == null ? [] : members.Where(onSkull).ToList();
            // Only the top-most contact with the skull is the root: a curl or wave touching the skull again lower down does not
            // restart the strand.
            if (seeds.Count > 0) { float zTop = seeds.Max(a => v[a].Z); seeds = seeds.Where(a => v[a].Z >= zTop - TopContact).ToList(); }
            if (seeds.Count == 0) seeds = members.Where(a => v[a].Z >= rootHeight).ToList();
            if (seeds.Count > 0) foreach (int a in seeds) { dist[a] = 0; pq.Enqueue(a, 0); }
            else if (onSkull != null) floating.Add(members.MaxBy(a => v[a].Z));
            else
            {
                int top = members.MaxBy(a => v[a].Z);
                dist[top] = MathF.Max(0, rootHeight - v[top].Z);
                pq.Enqueue(top, dist[top]);
            }
            nc++;
        }
        void Spread()
        {
            while (pq.TryDequeue(out int a, out float d))
            {
                if (d > dist[a] || adj[a] == null) continue;
                foreach (int b in adj[a])
                {
                    float nd = d + Vector3.Distance(v[a], v[b]);
                    if (nd < dist[b]) { dist[b] = nd; pq.Enqueue(b, nd); }
                }
            }
        }
        Spread();
        if (floating.Count > 0)
        {
            // Measured from the skull, a floating piece (wisp, loose card) starts where the rooted hair next to its top is:
            // the same arc, so it lines up with the strands it lies on.
            var rooted = Enumerable.Range(0, n).Where(i => rep[i] == i && dist[i] < float.MaxValue).ToArray();
            var grid = new PointGrid(v, rooted, 2f);
            foreach (int top in floating)
            {
                int q = rooted.Length == 0 ? -1 : grid.NearestIndex(v[top], 8);
                dist[top] = q < 0 ? MathF.Max(0, rootHeight - v[top].Z) : dist[q] + Vector3.Distance(v[q], v[top]);
                pq.Enqueue(top, dist[top]);
            }
            Spread();
        }
        component = Enumerable.Range(0, n).Select(i => comp[rep[i]]).ToArray();
        return Enumerable.Range(0, n).Select(i => dist[rep[i]]).ToArray();
    }

    /// <summary>
    /// Gives every vertex of a small connected piece (hair card, wisp, flyaway) the azimuth of the piece's root,
    /// so the whole piece follows one blend of chains along its length. Per-vertex azimuths would split a thin wisp
    /// across chains that move differently and stretch it into spikes.
    /// </summary>
    private static void CoherentComponents(float[] theta, float[] hang, int[] comp, float smallFraction)
    {
        int limit = Math.Max(50, (int)(theta.Length * smallFraction));
        foreach (var g in Enumerable.Range(0, theta.Length).GroupBy(i => comp[i]))
        {
            var members = g.ToArray();
            if (members.Length >= limit) continue;
            var root = members.OrderBy(i => hang[i]).Take(Math.Max(1, members.Length / 10)).ToArray();
            double sx = root.Sum(i => Math.Cos(theta[i] * Math.PI / 180)), sy = root.Sum(i => Math.Sin(theta[i] * Math.PI / 180));
            float mean = (float)(Math.Atan2(sy, sx) * 180 / Math.PI);
            foreach (int i in members) theta[i] = mean;
        }
    }

    /// <summary>
    /// 1 for hair that must follow the head rigidly: close to the scalp in hang distance, or lying on the skull
    /// (the inner layer of hair around the cranium, estimated from the mesh itself).
    /// </summary>
    private static float[] RigidFraction(Vector3[] hv, float[] hang, RigSettings s)
    {
        var top = hv.Where(p => p.Z >= s.RootHeight).ToArray();
        var c = new Vector3(0, 0, 3f);
        if (top.Length > 20)
        {
            c.X = (top.Min(p => p.X) + top.Max(p => p.X)) / 2;
            c.Y = (top.Min(p => p.Y) + top.Max(p => p.Y)) / 2;
        }
        var radii = top.Select(p => Vector3.Distance(p, c)).OrderBy(r => r).ToArray();
        float skull = radii.Length > 20 ? radii[radii.Length / 10] : 9f;
        var r = new float[hv.Length];
        for (int i = 0; i < hv.Length; i++)
        {
            float byHang = 1 - Smooth(s.RigidHang, s.RigidHang + s.Blend, hang[i]);
            // Above the jaw line only: hair resting on the cranium is not a strand.
            float onSkull = hv[i].Z > -2f ? 1 - Smooth(skull + 0.5f, skull + 3f, Vector3.Distance(hv[i], c)) : 0f;
            r[i] = MathF.Max(byHang, onSkull);
        }
        return r;
    }

    /// <summary>k-means on the circle; k from the angular spread (about one group per 45 degrees occupied).</summary>
    private static List<float> ClusterAngles(float[] th, int maxGroups, float groupWidthDeg)
    {
        var bins = new int[36];
        foreach (var t in th) bins[(int)((t + 180f) / 10f) % 36]++;
        int occupied = bins.Count(b => b >= Math.Max(3, th.Length / 200));
        int k = Math.Clamp((int)MathF.Round(occupied * 10f / groupWidthDeg), 1, Math.Min(maxGroups, Math.Max(1, th.Length / 150)));

        // Start at the widest empty gap so the seeds spread over the occupied arc.
        var sorted = th.OrderBy(x => x).ToArray();
        int gapAt = 0; float gap = sorted[0] + 360 - sorted[^1];
        for (int i = 1; i < sorted.Length; i++) if (sorted[i] - sorted[i - 1] > gap) { gap = sorted[i] - sorted[i - 1]; gapAt = i; }
        var rot = sorted.Skip(gapAt).Concat(sorted.Take(gapAt)).ToArray();
        var centers = Enumerable.Range(0, k).Select(j => rot[(int)((j + 0.5f) / k * rot.Length)]).ToList();

        for (int iter = 0; iter < 20; iter++)
        {
            var sx = new double[k]; var sy = new double[k]; var cnt = new int[k];
            foreach (var t in th)
            {
                int c = Nearest(centers, t);
                sx[c] += Math.Cos(t * Math.PI / 180); sy[c] += Math.Sin(t * Math.PI / 180); cnt[c]++;
            }
            for (int c = 0; c < k; c++) if (cnt[c] > 0) centers[c] = (float)(Math.Atan2(sy[c], sx[c]) * 180 / Math.PI);
            // Drop groups that ended up tiny; their vertices join a neighbour.
            var keep = Enumerable.Range(0, k).Where(c => cnt[c] >= th.Length * 0.03).ToList();
            if (keep.Count < k && keep.Count > 0) { centers = keep.Select(c => centers[c]).ToList(); k = centers.Count; }
        }
        return centers;
    }

    public static int Nearest(List<float> centers, float t)
    {
        int best = 0; float bd = float.MaxValue;
        for (int c = 0; c < centers.Count; c++) { float d = AngDist(t, centers[c]); if (d < bd) { bd = d; best = c; } }
        return best;
    }

    /// <summary>
    /// Final per-vertex weights: rigid fraction keeps the original weights, the rest goes to the chains.
    /// At most 4 influences, normalised.
    /// </summary>
    /// <param name="contactScale">Physics share multiplier for hair resting on the body (1 = free).</param>
    public static (string Bone, float W)[] VertexWeights(ShapeRig rig, int v, (string Bone, float W)[] original, float contactScale = 1f)
    {
        float r = rig.Chains.Count == 0 ? 1f : 1f - (1f - rig.Rigid[v]) * rig.PhysicsCap * contactScale;
        var acc = new Dictionary<string, float>();
        foreach (var (b, w) in original) acc[b] = acc.GetValueOrDefault(b) + w * r;
        if (r < 1f)
            foreach (var (b, w) in rig.ChainWeights(rig.Hang[v], rig.ThetaDeg[v]))
                acc[b] = acc.GetValueOrDefault(b) + w * (1 - r);
        var top = acc.Where(kv => kv.Value > 1e-4f).OrderByDescending(kv => kv.Value).Take(4).ToArray();
        float sum = top.Sum(kv => kv.Value);
        if (sum <= 0) return [(Nif.HeadBone, 1f)];
        return top.Select(kv => (kv.Key, kv.Value / sum)).ToArray();
    }
}
