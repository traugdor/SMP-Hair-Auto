using System.Numerics;
using System.Text;
using System.Xml.Linq;
using nifly;
using SmpHairTool;
using Vector3 = System.Numerics.Vector3;

// Makes a body collider BodySlide project from a body's own BodySlide set: each coverage level is the part of the body that
// the matching reference collider level covers, with the body's own vertices, triangles, weights and sliders.
//
// collider-gen --body <nif> --shape <name> --osp <slider set file> --set <set name> --reference <folder of VirtualHairCollision_1..N.nif>
//              --label <HIMBO> --prefix <VirtualHairCollisionMale> --out <BodySlide folder>
var a = new Dictionary<string, string>();
for (int i = 0; i + 1 < args.Length; i += 2) a[args[i].TrimStart('-')] = args[i + 1];
string label = a["label"], prefix = a["prefix"], shapeName = a["shape"], outDir = a["out"];

var sourceSet = XDocument.Load(a["osp"]).Root!.Elements("SliderSet").Single(s => (string?)s.Attribute("name") == a["set"]);
var sliders = sourceSet.Elements("Slider").Where(s => (string?)s.Attribute("uv") != "true" && (string?)s.Attribute("zap") != "true").ToList();
string sourceDir = Path.GetDirectoryName(a["body"])!;
var osds = new Dictionary<string, Dictionary<string, List<(ushort I, Vector3 D)>>>(StringComparer.OrdinalIgnoreCase);

// Reference levels, by file number; the one with the most vertices stands for the whole body.
var reference = Directory.GetFiles(a["reference"], "VirtualHairCollision_*.nif")
    .Select(f => (Level: int.Parse(Path.GetFileNameWithoutExtension(f).Split('_')[^1]), Verts: Positions(f)))
    .OrderBy(x => x.Level).ToList();
var full = reference.MaxBy(x => x.Verts.Length).Verts;

Vector3[] body = Positions(a["body"], shapeName);
var nearest = new Vector3[body.Length];
Parallel.For(0, body.Length, i => nearest[i] = full.MinBy(q => Vector3.DistanceSquared(q, body[i])));

var sets = new List<XElement>();
foreach (var (level, verts) in reference)
{
    var covered = verts.Select(Key).ToHashSet();
    var keep = Enumerable.Range(0, body.Length).Where(i => covered.Contains(Key(nearest[i]))).ToHashSet();
    string name = $"{prefix}_{level}", osdName = $"Collision Shape {level}.osd";
    var map = Build(a["body"], shapeName, name, keep, Path.Combine(outDir, "ShapeData", "SMP Hair Auto", label, name + ".nif"), out int tris);

    var data = new List<(string Name, List<(ushort, Vector3)> Diffs)>();
    var elements = new List<XElement>();
    foreach (var slider in sliders)
    {
        var diffs = new List<(ushort, Vector3)>();
        foreach (var d in slider.Elements("Data").Where(d => (string?)d.Attribute("target") == shapeName))
        {
            var parts = d.Value.Split('\\');
            string file = Path.Combine(sourceDir, parts[0]);
            if (!osds.TryGetValue(file, out var osd)) osds[file] = osd = ReadOsd(file);
            if (osd.TryGetValue(parts[^1], out var list))
                diffs.AddRange(list.Where(x => map.ContainsKey(x.I)).Select(x => (map[x.I], x.D)));
        }
        if (diffs.Count == 0) continue;
        string dataName = name + (string)slider.Attribute("name")!;
        data.Add((dataName, diffs));
        var e = new XElement("Slider", slider.Attributes());
        e.Add(new XElement("Data", new XAttribute("name", dataName), new XAttribute("target", name), new XAttribute("local", "true"), $@"{osdName}\{dataName}"));
        elements.Add(e);
    }
    WriteOsd(Path.Combine(outDir, "ShapeData", "SMP Hair Auto", label, osdName), data);
    sets.Add(new XElement("SliderSet", new XAttribute("name", $"SMP Hair Auto - Collision {level} ({label})"),
        new XElement("DataFolder", $@"SMP Hair Auto\{label}"),
        new XElement("SourceFile", name + ".nif"),
        new XElement("OutputPath", @"Meshes\SMP Hair Auto\Collision"),
        new XElement("OutputFile", new XAttribute("GenWeights", "false"), name),
        new XElement("Shape", new XAttribute("target", name), name),
        elements));
    Console.WriteLine($"{name}: {keep.Count} vertices, {tris} triangles, {elements.Count} sliders");
}

Save(new XElement("SliderSetInfo", new XAttribute("version", "1"), sets), Path.Combine(outDir, "SliderSets", $"SMP Hair Auto Collision ({label}).osp"));
var members = sets.Select(s => (string)s.Attribute("name")!).ToList();
Save(new XElement("SliderGroups", new[] { label, $"SMP Hair Auto - Collisions ({label})" }.Select(g =>
    new XElement("Group", new XAttribute("name", g), members.Select(m => new XElement("Member", new XAttribute("name", m)))))),
    Path.Combine(outDir, "SliderGroups", $"SMP Hair Auto Collision ({label}).xml"));

static (int, int, int) Key(Vector3 v) => ((int)MathF.Round(v.X * 100), (int)MathF.Round(v.Y * 100), (int)MathF.Round(v.Z * 100));

static void Save(XElement root, string path)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    new XDocument(new XDeclaration("1.0", "UTF-8", null), root).Save(path);
}

static Vector3[] Positions(string file, string? shape = null)
{
    using var nif = Nif.Load(file);
    using var shapes = nif.GetShapes();
    return Nif.Verts(nif, shapes.First(s => shape == null || s.name.get() == shape));
}

// Writes the kept part of the body as a one-shape BSDynamicTriShape NIF (head parts need that type).
// Returns old vertex index -> new vertex index.
static Dictionary<ushort, ushort> Build(string source, string shapeName, string name, HashSet<int> keep, string path, out int triangles)
{
    using var nif = Nif.Load(source);
    NiShape shape;
    using (var all = nif.GetShapes())
    {
        shape = all.First(s => s.name.get() == shapeName);
        foreach (var other in all.Where(s => s.name.get() != shapeName)) nif.DeleteShape(other);
    }

    // Only triangles that lie wholly inside the region stay, and only the vertices they use.
    var used = new HashSet<int>();
    using (var tv = new vectorTriangle())
    {
        shape.GetTriangles(tv);
        foreach (var t in tv)
            using (t)
                if (keep.Contains(t.p1) && keep.Contains(t.p2) && keep.Contains(t.p3)) { used.Add(t.p1); used.Add(t.p2); used.Add(t.p3); }
    }
    keep.IntersectWith(used);
    var map = keep.Order().Select((old, i) => (old, i)).ToDictionary(x => (ushort)x.old, x => (ushort)x.i);

    int count = shape.GetNumVertices();
    using (var drop = new vectoruint16(Enumerable.Range(0, count).Where(i => !keep.Contains(i)).Select(i => (ushort)i)))
        if (drop.Count > 0) nif.DeleteVertsForShape(shape, drop);

    var weights = Nif.Weights(nif, shape);
    if (weights.Any(w => w.Count == 0)) throw new InvalidDataException($"{name}: vertices without bone weights");
    var perVert = weights.Select(w =>
    {
        var top = w.OrderByDescending(x => x.W).Take(4).ToArray();
        float sum = top.Sum(x => x.W);
        return top.Select(x => (x.Bone, x.W / sum)).ToArray();
    }).ToArray();
    var bones = Nif.BoneNames(nif, shape);

    using var verts = nif.GetVertsForShape(shape);
    var tris = new vectorTriangle();
    shape.GetTriangles(tris);
    triangles = tris.Count;
    var uvs = new vectorVector2();
    using (var src = nif.GetUvsForShape(shape)) foreach (var uv in src) uvs.Add(uv);

    nif.DeleteShader(shape);
    nif.RemoveAlphaProperty(shape);
    uint id = nif.GetBlockID(shape);
    using var skinAfter = shape.SkinInstanceRef();
    uint skin = skinAfter.index;

    var dyn = new BSDynamicTriShape();
    using (var version = NiVersion.getSSE()) dyn.Create(version, verts, tris, uvs);
    dyn.name = new NiStringRef(name);
    dyn.flags = shape.flags;
    dyn.transform = shape.transform;
    using (var r = dyn.SkinInstanceRef()) r.index = skin;
    dyn.SetSkinned(true);
    using (var hdr = nif.GetHeader()) hdr.ReplaceBlock(id, dyn);
    GC.SuppressFinalize(dyn); // the file owns the block now

    using (var all = nif.GetShapes())
    {
        var added = all.Single();
        SkinWriter.Apply(nif, added, bones, _ => throw new InvalidOperationException("no new bones expected"), perVert);
        nif.CalcNormalsForShape(added);
        nif.CalcTangentsForShape(added);
        using var block = Nif.Block<BSDynamicTriShape>(nif, nif.GetBlockID(added)) ?? throw new InvalidDataException($"{name}: shape was not replaced");
        block.CalcDynamicData();
    }
    Nif.Save(nif, path);
    return map;
}

static Dictionary<string, List<(ushort, Vector3)>> ReadOsd(string path)
{
    using var r = new BinaryReader(File.OpenRead(path));
    if (r.ReadUInt32() != 0x4F534400) throw new InvalidDataException($"not an OSD file: {path}");
    r.ReadUInt32(); // version
    var result = new Dictionary<string, List<(ushort, Vector3)>>();
    for (uint n = r.ReadUInt32(); n > 0; n--)
    {
        string name = Encoding.UTF8.GetString(r.ReadBytes(r.ReadByte()));
        var list = new List<(ushort, Vector3)>();
        for (int k = r.ReadUInt16(); k > 0; k--) list.Add((r.ReadUInt16(), new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle())));
        result[name] = list;
    }
    return result;
}

static void WriteOsd(string path, List<(string Name, List<(ushort I, Vector3 D)> Diffs)> data)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using var w = new BinaryWriter(File.Create(path));
    w.Write(0x4F534400u);
    w.Write(1u);
    w.Write((uint)data.Count);
    foreach (var (name, diffs) in data)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        w.Write(checked((byte)bytes.Length));
        w.Write(bytes);
        w.Write(checked((ushort)diffs.Count));
        foreach (var (i, d) in diffs) { w.Write(i); w.Write(d.X); w.Write(d.Y); w.Write(d.Z); }
    }
}
