using System.Text;

namespace SmpHairTool;

/// <summary>
/// Raw block access to a NIF (Skyrim LE format 83 or SE format 100): the header tables, the blocks as byte arrays, and the
/// bytes after the last block. Used for the byte-level steps of the NPC face patch (restoring texture sets, setting a
/// body-part id) and for the offline check of a patched face against its source.
/// </summary>
internal sealed class NifBlocks
{
    public byte[] Raw = [];
    public uint BsVersion;
    public List<string> TypeNames = [];
    public int[] TypeIndex = [];
    public List<string> Strings = [];
    public List<byte[]> Blocks = [];
    public byte[] Tail = [];
    /// <summary>Offset of the block size table and of the first block in <see cref="Raw"/>.</summary>
    public int SizeTableAt, DataAt;
    /// <summary>Offsets in <see cref="Raw"/> of the header's string table (its count field) and of the first byte after it.</summary>
    public int StringsAt, StringsEnd;

    /// <summary>Replaces the header's string table (the blocks' string numbers must already match it).</summary>
    public void SetStrings(List<string> strings)
    {
        using var ms = new MemoryStream();
        ms.Write(Raw, 0, StringsAt);
        ms.Write(BitConverter.GetBytes((uint)strings.Count));
        ms.Write(BitConverter.GetBytes((uint)(strings.Count == 0 ? 0 : strings.Max(x => x.Length))));
        foreach (var s in strings)
        {
            var bytes = Encoding.Latin1.GetBytes(s);
            ms.Write(BitConverter.GetBytes((uint)bytes.Length));
            ms.Write(bytes);
        }
        int newEnd = (int)ms.Length;
        ms.Write(Raw, StringsEnd, Raw.Length - StringsEnd);
        int shift = newEnd - StringsEnd;
        Raw = ms.ToArray();
        DataAt += shift;
        StringsEnd = newEnd;
        Strings = [.. strings];
    }

    public string TypeOf(int i) => TypeNames[TypeIndex[i] & 0x7FFF];

    public static NifBlocks Read(byte[] b)
    {
        var n = new NifBlocks { Raw = b };
        int p = Array.IndexOf(b, (byte)10) + 1;
        if (p <= 0) throw new InvalidDataException("not a NIF (no header line)");
        int nblocks = (int)BitConverter.ToUInt32(b, p + 9); p += 13;
        n.BsVersion = BitConverter.ToUInt32(b, p); p += 4;
        void Short() { p += 1 + b[p]; }
        Short();
        if (n.BsVersion > 130) p += 4;
        Short(); Short();
        if (n.BsVersion >= 103) Short();
        int nt = BitConverter.ToUInt16(b, p); p += 2;
        for (int i = 0; i < nt; i++)
        {
            int k = (int)BitConverter.ToUInt32(b, p); p += 4;
            n.TypeNames.Add(Encoding.Latin1.GetString(b, p, k)); p += k;
        }
        n.TypeIndex = new int[nblocks];
        for (int i = 0; i < nblocks; i++) { n.TypeIndex[i] = BitConverter.ToUInt16(b, p); p += 2; }
        n.SizeTableAt = p;
        var sizes = new int[nblocks];
        for (int i = 0; i < nblocks; i++) { sizes[i] = (int)BitConverter.ToUInt32(b, p); p += 4; }
        n.StringsAt = p;
        int ns = (int)BitConverter.ToUInt32(b, p); p += 8;
        for (int i = 0; i < ns; i++)
        {
            int k = (int)BitConverter.ToUInt32(b, p); p += 4;
            n.Strings.Add(Encoding.Latin1.GetString(b, p, k)); p += k;
        }
        n.StringsEnd = p;
        int ng = (int)BitConverter.ToUInt32(b, p); p += 4 + 4 * ng;
        n.DataAt = p;
        for (int i = 0; i < nblocks; i++)
        {
            if (p + sizes[i] > b.Length) throw new InvalidDataException("blocks run past the end of the file");
            n.Blocks.Add(b[p..(p + sizes[i])]); p += sizes[i];
        }
        n.Tail = b[p..];
        return n;
    }

    public static NifBlocks Read(string path) => Read(File.ReadAllBytes(path));

    /// <summary>The file with the current blocks (the header up to the first block is kept, with the new block sizes).</summary>
    public byte[] ToBytes()
    {
        var head = Raw[..DataAt];
        for (int i = 0; i < Blocks.Count; i++) BitConverter.GetBytes((uint)Blocks[i].Length).CopyTo(head, SizeTableAt + 4 * i);
        using var ms = new MemoryStream();
        ms.Write(head);
        foreach (var bl in Blocks) ms.Write(bl);
        ms.Write(Tail);
        return ms.ToArray();
    }

    /// <summary>Name of a block that starts with a name string index (nodes, shapes), or "".</summary>
    public string NameOf(int i)
    {
        string t = TypeOf(i);
        if (t is "NiTriShape" or "BSTriShape" or "BSDynamicTriShape" or "NiNode" or "BSFadeNode" or "BSFaceGenNiNodeSkinned" or "NiStringExtraData")
        {
            int s = BitConverter.ToInt32(Blocks[i], 0);
            return s >= 0 && s < Strings.Count ? Strings[s] : "";
        }
        return "";
    }
}

/// <summary>The byte-level steps applied to a face NIF after nifly has saved it, and the offline check of the result.</summary>
internal static class NpcFaceNif
{
    /// <summary>
    /// nifly rewrites the texture paths of texture-set blocks (adds a textures\ prefix). Those blocks hold no block or string
    /// references, so the source's own blocks go back in byte for byte (blocks were only appended, so indices match).
    /// </summary>
    public static int RestoreTextureSets(string srcPath, string patchedPath)
    {
        var src = NifBlocks.Read(srcPath); var dst = NifBlocks.Read(patchedPath);
        int fixedCount = 0;
        for (int i = 0; i < src.Blocks.Count; i++)
        {
            if (src.TypeOf(i) != "BSShaderTextureSet") continue;
            if (dst.TypeOf(i) != "BSShaderTextureSet") throw new InvalidDataException($"block {i} is not a texture set in the patched file");
            if (!dst.Blocks[i].AsSpan().SequenceEqual(src.Blocks[i])) { dst.Blocks[i] = src.Blocks[i]; fixedCount++; }
        }
        if (fixedCount > 0) File.WriteAllBytes(patchedPath, dst.ToBytes());
        return fixedCount;
    }

    /// <summary>Block types whose first field is their name (a string number), and that are remapped by <see cref="RestoreStringOrder"/>.</summary>
    private static readonly HashSet<string> NamedFirst =
    [
        "NiNode", "BSFadeNode", "BSFaceGenNiNodeSkinned", "NiTriShape", "BSTriShape", "BSDynamicTriShape", "NiStringExtraData", "NiAlphaProperty",
        "NiIntegerExtraData", "BSXFlags", "BSBound", "BSFaceGenBaseMorphExtraData",
    ];

    /// <summary>
    /// nifly writes the header's string table in the order the blocks first use the strings (and leaves out strings no block uses); a face
    /// file made by the Creation Kit often keeps another order, so the patched file's table differs from the source's. This puts the
    /// source's strings back at their original positions (the strings the patch added follow them) and renumbers the name fields of the
    /// blocks to match. The offline check then confirms every untouched block is byte-identical to the source's.
    /// Returns the number of strings that moved (0: nothing to do).
    /// </summary>
    public static int RestoreStringOrder(string srcPath, string patchedPath)
    {
        var src = NifBlocks.Read(srcPath); var dst = NifBlocks.Read(patchedPath);
        if (dst.Strings.Count >= src.Strings.Count && dst.Strings.Take(src.Strings.Count).SequenceEqual(src.Strings)) return 0;
        if (src.Strings.Distinct().Count() != src.Strings.Count || dst.Strings.Distinct().Count() != dst.Strings.Count) return 0;     // duplicates: cannot tell the numbers apart
        var target = new List<string>(src.Strings);
        foreach (var s in dst.Strings) if (!target.Contains(s)) target.Add(s);
        var index = new Dictionary<string, int>();
        for (int i = 0; i < target.Count; i++) index[target[i]] = i;
        var map = dst.Strings.Select(s => index[s]).ToArray();
        int moved = map.Select((m, i) => m != i ? 1 : 0).Sum();
        void Remap(byte[] block, int at)
        {
            int v = BitConverter.ToInt32(block, at);
            if (v >= 0 && v < map.Length) BitConverter.GetBytes(map[v]).CopyTo(block, at);
        }
        for (int i = 0; i < dst.Blocks.Count; i++)
        {
            string t = dst.TypeOf(i);
            if (!NamedFirst.Contains(t)) continue;
            Remap(dst.Blocks[i], 0);
            if (t == "NiStringExtraData") Remap(dst.Blocks[i], 4);
        }
        dst.SetStrings(target);
        File.WriteAllBytes(patchedPath, dst.ToBytes());
        return moved;
    }

    /// <summary>
    /// Re-writing a skin collapses the skin partitions, so a dismember skin instance can list more parts than the partition block it points
    /// at has partitions. The part list is cut to the partition count (the first parts are kept). Returns the number of instances changed.
    /// </summary>
    public static int TrimDismemberParts(string path)
    {
        var f = NifBlocks.Read(path);
        int changed = 0;
        for (int i = 0; i < f.Blocks.Count; i++)
        {
            if (f.TypeOf(i) != "BSDismemberSkinInstance") continue;
            var d = f.Blocks[i];
            if (d.Length < 20) continue;
            int part = BitConverter.ToInt32(d, 4);
            if (part < 0 || part >= f.Blocks.Count || f.TypeOf(part) != "NiSkinPartition") continue;
            uint parts = BitConverter.ToUInt32(f.Blocks[part], 0);
            int nb = (int)BitConverter.ToUInt32(d, 12);
            int po = 16 + 4 * nb;
            if (po + 4 > d.Length) continue;
            uint np = BitConverter.ToUInt32(d, po);
            if (np <= parts || parts == 0 || po + 4 + 4 * (long)np != d.Length) continue;
            var nd = new byte[po + 4 + 4 * (int)parts];
            Array.Copy(d, nd, nd.Length);
            BitConverter.GetBytes(parts).CopyTo(nd, po);
            f.Blocks[i] = nd; changed++;
        }
        if (changed > 0) File.WriteAllBytes(path, f.ToBytes());
        return changed;
    }

    /// <summary>
    /// Sets the body-part id of the single dismember partition of the named shape. The body collider is a head-shaped copy; its
    /// one partition gets a head slot (230) instead of the copy's default.
    /// </summary>
    public static void SetBodyPart(string path, string shapeName, ushort id)
    {
        var f = NifBlocks.Read(path);
        int shape = -1;
        for (int i = 0; i < f.Blocks.Count; i++)
            if (f.TypeOf(i) is "NiTriShape" or "BSTriShape" or "BSDynamicTriShape" && f.NameOf(i) == shapeName) { shape = i; break; }
        if (shape < 0) throw new InvalidDataException($"shape '{shapeName}' not found");
        var parsed = Parse(f.TypeOf(shape), f.Blocks[shape], f.BsVersion) ?? throw new InvalidDataException($"cannot read shape '{shapeName}'");
        int skin = parsed.Skin;
        if (skin < 0 || skin >= f.Blocks.Count || f.TypeOf(skin) != "BSDismemberSkinInstance") throw new InvalidDataException($"shape '{shapeName}' has no dismember skin instance");
        var d = f.Blocks[skin];
        int nb = (int)BitConverter.ToUInt32(d, 12);
        int po = 16 + 4 * nb;
        if (BitConverter.ToUInt32(d, po) != 1) throw new InvalidDataException($"shape '{shapeName}' has {BitConverter.ToUInt32(d, po)} partitions, expected 1");
        BitConverter.GetBytes(id).CopyTo(d, po + 4 + 2);
        File.WriteAllBytes(path, f.ToBytes());
    }

    // ---------------------------------------------------------------- offline check

    private sealed class R(byte[] d)
    {
        public int P;
        public ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || P + n > d.Length) throw new InvalidDataException($"reads past its data ({P}+{n} > {d.Length})");
            var v = d.AsSpan(P, n); P += n; return v;
        }
        public byte U8() => Take(1)[0];
        public ushort U16() => BitConverter.ToUInt16(Take(2));
        public uint U32() => BitConverter.ToUInt32(Take(4));
        public int I32() => BitConverter.ToInt32(Take(4));
        public ulong U64() => BitConverter.ToUInt64(Take(8));
        public int Left => d.Length - P;
    }

    private sealed class Part { public int Nv, Nb; public List<int> Bones = []; public List<int> VMap = []; }
    private sealed class Parsed
    {
        public int Data = -1, Skin = -1, Shader = -1, Alpha = -1, Part = -1, Root = -1, Verts;
        public List<int> Children = [], Bones = [];
        public List<(int, int)> DismemberParts = [];
        public List<List<(int V, float W)>> SkinBones = [];
        public List<Part> Parts = [];
        public long SseData, SseVSize; public ulong SseDesc;
        public bool HasSse;
    }

    private static void AvObject(R r, uint bsver)
    {
        r.I32(); uint ne = r.U32(); for (uint i = 0; i < ne; i++) r.I32(); r.I32();
        if (bsver > 26) r.U32(); else r.U16();
        r.Take(52); r.I32();
    }

    private static Parsed? Parse(string t, byte[] d, uint bsver)
    {
        var r = new R(d); var o = new Parsed();
        switch (t)
        {
            case "NiNode" or "BSFadeNode" or "BSFaceGenNiNodeSkinned":
                AvObject(r, bsver); uint nc = r.U32(); for (uint i = 0; i < nc; i++) o.Children.Add(r.I32());
                uint ne = r.U32(); for (uint i = 0; i < ne; i++) r.I32();
                break;
            case "NiStringExtraData": r.I32(); r.I32(); break;
            case "NiTriShape":
                AvObject(r, bsver); o.Data = r.I32(); o.Skin = r.I32();
                uint nm = r.U32(); r.Take(8 * (int)nm); r.I32(); r.U8();
                o.Shader = r.I32(); o.Alpha = r.I32();
                break;
            case "BSTriShape" or "BSDynamicTriShape":
                AvObject(r, bsver); r.Take(16); o.Skin = r.I32(); o.Shader = r.I32(); o.Alpha = r.I32();
                ulong desc = r.U64(); int ntri = (int)(bsver >= 130 ? r.U32() : r.U16()); int nv = r.U16(); uint dsz = r.U32();
                int vsz = (int)(desc & 0xF) * 4;
                if (dsz != 0) { r.Take(vsz * nv); r.Take(6 * ntri); }
                if (bsver == 100) { uint pds = r.U32(); r.Take((int)pds); }
                if (t == "BSDynamicTriShape") { uint dd = r.U32(); r.Take((int)dd); }
                o.Verts = nv;
                break;
            case "NiSkinInstance" or "BSDismemberSkinInstance":
                o.Data = r.I32(); o.Part = r.I32(); o.Root = r.I32(); uint nb = r.U32(); for (uint i = 0; i < nb; i++) o.Bones.Add(r.I32());
                if (t == "BSDismemberSkinInstance") { uint np = r.U32(); for (uint i = 0; i < np; i++) o.DismemberParts.Add((r.U16(), r.U16())); }
                break;
            case "NiTriShapeData" when bsver < 100:
                {
                    r.I32(); int nv2 = r.U16(); r.U8(); r.U8();
                    if (r.U8() != 0) r.Take(12 * nv2);
                    ushort flags = r.U16(); r.U32();
                    if (r.U8() != 0) { r.Take(12 * nv2); if ((flags & 0x1000) != 0) r.Take(24 * nv2); }
                    r.Take(16);
                    if (r.U8() != 0) r.Take(16 * nv2);
                    if ((flags & 0x1) != 0) r.Take(8 * nv2);
                    r.U16(); r.I32();
                    int ntri2 = r.U16(); r.U32();
                    if (r.U8() != 0) r.Take(6 * ntri2);
                    int ngroups = r.U16();
                    for (int i = 0; i < ngroups; i++) r.Take(2 * r.U16());
                    o.Verts = nv2;
                    break;
                }
            case "NiSkinData":
                {
                    r.Take(52); uint nb2 = r.U32(); bool hw = r.U8() != 0;
                    for (uint i = 0; i < nb2; i++)
                    {
                        r.Take(52 + 16); int nv3 = r.U16(); var l = new List<(int, float)>();
                        if (hw) for (int k = 0; k < nv3; k++) { var s = r.Take(6); l.Add((BitConverter.ToUInt16(s), BitConverter.ToSingle(s[2..]))); }
                        o.SkinBones.Add(l);
                    }
                    break;
                }
            case "NiSkinPartition":
                {
                    uint np2 = r.U32();
                    if (bsver == 100) { uint dsz2 = r.U32(); uint vsz2 = r.U32(); o.SseDesc = r.U64(); r.Take((int)dsz2); o.SseData = dsz2; o.SseVSize = vsz2; o.HasSse = true; }
                    for (uint i = 0; i < np2; i++)
                    {
                        int nv4 = r.U16(), nt = r.U16(), nb3 = r.U16(), ns = r.U16(), nw = r.U16();
                        var part = new Part { Nv = nv4, Nb = nb3 };
                        for (int k = 0; k < nb3; k++) part.Bones.Add(r.U16());
                        if (r.U8() != 0) for (int k = 0; k < nv4; k++) part.VMap.Add(r.U16());
                        if (r.U8() != 0) r.Take(4 * nv4 * nw);
                        var sl = new List<int>(); for (int k = 0; k < ns; k++) sl.Add(r.U16());
                        if (r.U8() != 0) { if (ns != 0) r.Take(2 * sl.Sum()); else r.Take(6 * nt); }
                        if (r.U8() != 0) r.Take(nv4 * nw);
                        r.U16();
                        if (bsver == 100) { r.U64(); r.Take(6 * nt); }
                        o.Parts.Add(part);
                    }
                    break;
                }
            default: return null;
        }
        if (r.Left != 0) throw new InvalidDataException($"{r.Left} bytes left over");
        return o;
    }

    public sealed record CheckResult(string Summary, List<string> Problems);

    /// <summary>
    /// Offline structural check of a patched FaceGen NIF against its source: every block of a known layout parses exactly to its end,
    /// every other block is byte-identical to the source block at the same index, the format did not change, no SE-only shape
    /// types in an LE file, skin references point at blocks of the right type, bone and vertex indices are in range and weights sum to 1.
    /// </summary>
    public static CheckResult Check(string srcPath, string patchedPath)
    {
        var src = NifBlocks.Read(srcPath); var dst = NifBlocks.Read(patchedPath);
        var errors = new List<string>();
        uint bsver = dst.BsVersion;
        if (bsver != src.BsVersion) errors.Add($"format changed: bsver {src.BsVersion} -> {bsver}");
        if (!dst.Strings.Take(src.Strings.Count).SequenceEqual(src.Strings))
        {
            int at = 0;
            while (at < src.Strings.Count && at < dst.Strings.Count && src.Strings[at] == dst.Strings[at]) at++;
            string S(List<string> l) => at < l.Count ? $"\"{l[at]}\"" : "(none)";
            errors.Add($"the source's strings are not kept in place (source {src.Strings.Count} strings, patched {dst.Strings.Count}; first difference at index {at}: " +
                       $"source {S(src.Strings)}, patched {S(dst.Strings)}; source strings missing from the patched file: " +
                       $"{string.Join(", ", src.Strings.Except(dst.Strings).Take(6).Select(x => $"\"{x}\""))}; duplicates in the source: {src.Strings.Count - src.Strings.Distinct().Count()})");
        }
        var parsed = new Dictionary<int, (string T, Parsed P)>();
        int known = 0, same = 0, copies = 0;
        for (int i = 0; i < dst.Blocks.Count; i++)
        {
            string t = dst.TypeOf(i); var d = dst.Blocks[i];
            if (bsver < 100 && t is "BSTriShape" or "BSDynamicTriShape" or "BSSubIndexTriShape") errors.Add($"[{i}] {t} in an LE-format file (bsver {bsver})");
            Parsed? p;
            try { p = Parse(t, d, bsver); }
            catch (InvalidDataException e) { errors.Add($"[{i}] {t}: {e.Message}"); continue; }
            if (p == null)
            {
                if (i < src.Blocks.Count && src.TypeOf(i) == t && src.Blocks[i].AsSpan().SequenceEqual(d)) same++;
                else if (Enumerable.Range(0, src.Blocks.Count).Any(k => src.TypeOf(k) == t && src.Blocks[k].AsSpan().SequenceEqual(d))) copies++;
                else errors.Add($"[{i}] {t}: unknown layout and not identical to the source block");
            }
            else { known++; parsed[i] = (t, p); }
        }
        string TypeAt(int i) => i >= 0 && i < dst.Blocks.Count ? dst.TypeOf(i) : "";
        int shapes = 0;
        foreach (var (i, (t, p)) in parsed)
        {
            if (t is not ("NiTriShape" or "BSTriShape" or "BSDynamicTriShape") || p.Skin < 0) continue;
            shapes++;
            string name = dst.NameOf(i);
            if (!parsed.TryGetValue(p.Skin, out var sk) || sk.T is not ("NiSkinInstance" or "BSDismemberSkinInstance")) { errors.Add($"{name}: bad skin ref"); continue; }
            var s = sk.P;
            if (TypeAt(s.Data) != "NiSkinData" || TypeAt(s.Part) != "NiSkinPartition") errors.Add($"{name}: bad skin data/partition ref");
            if (TypeAt(s.Root) is not ("NiNode" or "BSFadeNode" or "BSFaceGenNiNodeSkinned")) errors.Add($"{name}: bad skeleton root");
            var bad = s.Bones.Where(b => TypeAt(b) is not ("NiNode" or "BSFadeNode")).ToList();
            if (bad.Count > 0) errors.Add($"{name}: bone refs not nodes {string.Join(",", bad)}");
            if (!parsed.ContainsKey(s.Data) || !parsed.ContainsKey(s.Part)) continue;
            int nv = t == "NiTriShape" ? BitConverter.ToUInt16(dst.Blocks[p.Data], 4) : p.Verts;
            var sd = parsed[s.Data].P; var sp = parsed[s.Part].P;
            // A skinned SE BSTriShape (not a BSDynamicTriShape) keeps its vertices in the skin partition and has 0 in its own header:
            // the vertex count is then the partition's vertex data size over its vertex size.
            if (nv == 0 && bsver == 100 && t == "BSTriShape" && sp.SseVSize > 0) nv = (int)(sp.SseData / sp.SseVSize);
            if (sd.SkinBones.Count != s.Bones.Count) errors.Add($"{name}: skin data has {sd.SkinBones.Count} bones, instance {s.Bones.Count}");
            var sums = new double[nv];
            foreach (var bw in sd.SkinBones)
                foreach (var (v, w) in bw)
                {
                    if (v >= nv) { errors.Add($"{name}: weight on vertex {v} >= {nv}"); break; }
                    sums[v] += w;
                }
            int off = sums.Count(x => Math.Abs(x - 1) > 0.01);
            if (off > 0) errors.Add($"{name}: {off} vertices whose weights do not sum to 1");
            for (int k = 0; k < sp.Parts.Count; k++)
            {
                if (sp.Parts[k].VMap.Any(v => v >= nv)) errors.Add($"{name}: partition {k} maps past vertex count");
                if (sp.Parts[k].Bones.Any(b => b >= s.Bones.Count)) errors.Add($"{name}: partition {k} bone index out of range");
            }
            if (sk.T == "BSDismemberSkinInstance" && s.DismemberParts.Count != sp.Parts.Count)
                errors.Add($"{name}: {s.DismemberParts.Count} dismember parts vs {sp.Parts.Count} partitions");
            if (bsver == 100)
            {
                if (sp.SseVSize != (long)(sp.SseDesc & 0xF) * 4 || sp.SseData != sp.SseVSize * nv)
                    errors.Add($"{name}: SE partition vertex data {sp.SseData} bytes, expected {(long)(sp.SseDesc & 0xF) * 4} x {nv}");
            }
            else if (sp.HasSse) errors.Add($"{name}: SE partition data in LE file");
        }
        string summary = $"bsver {bsver} ({(bsver < 100 ? "LE" : "SE")} format), {dst.Blocks.Count} blocks: {known} parsed exactly to their end, " +
                         $"{same} identical to source, {copies} exact copies of a source block; {shapes} skinned shapes checked; problems: {errors.Count}";
        return new CheckResult(summary, errors);
    }
}
