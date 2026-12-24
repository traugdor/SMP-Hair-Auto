using System.Globalization;
using System.Xml.Linq;

namespace SmpHairTool;

/// <summary>
/// The one writer of SMP XML files. FSMP reads a file once, top to bottom, and what an element means depends on what stands above it:
/// a bone takes the bone-default in effect, a constraint the constraint default or the named template last defined, and a bone that
/// a shape or a constraint uses before it is declared is created on the spot, after which the real declaration is skipped. So every
/// element keeps the order its author gave it, named defaults, loose constraints and trailing defaults included. The only move is
/// that the per-vertex shapes (the hair) go to the end, so every bone and constraint comes before them. Per-triangle shapes (the
/// colliders) stay where the author put them: a bone a collider creates at the top of a file must still be created there.
/// </summary>
internal sealed class SmpXmlSystem
{
    private readonly List<XNode> _prolog = [];      // what stands above the root element (licence comments, processing instructions)
    private readonly List<XNode> _epilog = [];      // what follows it
    private readonly List<XNode> _body = [];        // everything but the per-vertex shapes, in file order
    private readonly List<(XElement Shape, bool Kinematic)> _shapes = [];  // Kinematic: an undeclared bone of it got mass 0 where it stood
    private readonly XElement _rootTemplate;

    private SmpXmlSystem(XElement root) { _rootTemplate = new XElement(root.Name, root.Attributes()); }

    public static string Name(XElement e) => (string?)e.Attribute("name") ?? "";
    private static bool IsHairShape(XElement e) => e.Name.LocalName == "per-vertex-shape";
    private static bool IsConstraint(XElement e) => e.Name.LocalName is "generic-constraint" or "stiffspring-constraint" or "conetwist-constraint";
    private static bool IsDefault(XNode n) => n is XElement e && e.Name.LocalName.EndsWith("-default", StringComparison.Ordinal);
    private static string LinkKey(XElement c) => c.Name.LocalName + "\u0001" + (string?)c.Attribute("bodyA") + "\u0001" + (string?)c.Attribute("bodyB");

    public static SmpXmlSystem Parse(XDocument doc)
    {
        var root = doc.Root ?? throw new InvalidDataException("empty SMP XML");
        var m = new SmpXmlSystem(root);
        foreach (var n in doc.Nodes())
            if (n is XComment or XProcessingInstruction) (n.IsBefore(root) ? m._prolog : m._epilog).Add(Copy(n));
        var masses = new Dictionary<string, double>();
        foreach (var n in root.Nodes())
        {
            if (n is XElement e)
            {
                if (IsHairShape(e)) { m._shapes.Add((new XElement(e), CurrentMass(masses) == 0)); continue; }
                ReadMass(e, masses);
                m._body.Add(new XElement(e));
            }
            else if (n is XComment or XProcessingInstruction) m._body.Add(Copy(n));
        }
        return m;
    }

    private static XNode Copy(XNode n) => n is XComment c ? new XComment(c) : new XProcessingInstruction((XProcessingInstruction)n);

    /// <summary>Follows the bone-default templates as FSMP does (a template starts from the one it extends, by default the unnamed one).</summary>
    private static void ReadMass(XElement e, Dictionary<string, double> masses)
    {
        if (e.Name.LocalName != "bone-default") return;
        double mass = masses.TryGetValue((string?)e.Attribute("extends") ?? "", out var b) ? b : CurrentMass(masses);
        var own = e.Elements().FirstOrDefault(x => x.Name.LocalName == "mass");
        if (own != null && double.TryParse(own.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) mass = v;
        masses[Name(e)] = mass;
    }

    private static double CurrentMass(Dictionary<string, double> masses) => masses.GetValueOrDefault("");

    /// <summary>
    /// Adds what a second part brings, after what is already there and in the part's own order, so its defaults and templates stand
    /// above its bones and constraints as they did in its file. The first declaration wins (bones, shapes and named collision shapes
    /// by name; constraints by kind and their two bodies). The part's anchors (bones declared before its first bone-default) go above
    /// this file's first bone-default, or they would inherit its mass; those really added are reported in <paramref name="placedAnchors"/>.
    /// A part that adds no bone or constraint adds no defaults either.
    /// </summary>
    public void Absorb(SmpXmlSystem other, List<string>? placedAnchors = null)
    {
        var ns = _rootTemplate.Name.Namespace;
        var elements = _body.OfType<XElement>().ToList();
        var bones = elements.Where(e => e.Name.LocalName == "bone").Select(Name).ToHashSet(StringComparer.Ordinal);
        var named = elements.Where(e => e.Name.LocalName != "bone" && !IsDefault(e) && e.Attribute("name") != null)
            .Select(e => e.Name.LocalName + "|" + Name(e)).ToHashSet(StringComparer.Ordinal);
        var links = elements.SelectMany(e => e.DescendantsAndSelf()).Where(IsConstraint).Select(LinkKey).ToHashSet(StringComparer.Ordinal);

        var anchors = new List<XElement>();
        var rest = new List<XElement>();
        bool seenDefault = false;
        foreach (var e in other._body.OfType<XElement>())
        {
            switch (e.Name.LocalName)
            {
                case "bone-default": seenDefault = true; rest.Add(InNamespace(e, ns)); break;
                case "bone":
                    if (!bones.Add(Name(e))) break;
                    if (seenDefault) rest.Add(InNamespace(e, ns));
                    else { anchors.Add(InNamespace(e, ns)); placedAnchors?.Add(Name(e)); }
                    break;
                case "constraint-group":
                    var group = InNamespace(e, ns);
                    group.Elements().Where(c => IsConstraint(c) && links.Contains(LinkKey(c))).ToList().ForEach(c => c.Remove());
                    if (group.HasElements) rest.Add(group);
                    break;
                default:
                    if (IsConstraint(e) ? !links.Contains(LinkKey(e)) : IsDefault(e) || e.Attribute("name") == null || named.Add(e.Name.LocalName + "|" + Name(e)))
                        rest.Add(InNamespace(e, ns));
                    break;
            }
        }

        int first = _body.FindIndex(n => n is XElement x && x.Name.LocalName == "bone-default");
        _body.InsertRange(first < 0 ? _body.Count : first, anchors);
        if (!rest.All(IsDefault)) _body.AddRange(rest);

        var shapes = _shapes.Select(s => Name(s.Shape)).ToHashSet(StringComparer.Ordinal);
        foreach (var (s, kinematic) in other._shapes)
            if (shapes.Add(Name(s))) _shapes.Add((InNamespace(s, ns), kinematic));
    }

    /// <summary>A copy of the element in the merged file's namespace (only some mods' files name one).</summary>
    private static XElement InNamespace(XElement e, XNamespace ns) =>
        new(ns + e.Name.LocalName, e.Attributes().Where(a => !a.IsNamespaceDeclaration),
            e.Nodes().Select(n => n is XElement c ? InNamespace(c, ns) : n));

    /// <summary>The file: everything in its own order, then the per-vertex shapes.</summary>
    public XDocument ToDocument()
    {
        var root = new XElement(_rootTemplate.Name, _rootTemplate.Attributes());
        var masses = new Dictionary<string, double>();
        foreach (var n in _body)
        {
            if (n is XElement e) ReadMass(e, masses);
            root.Add(n);
        }
        // A shape that moved below a bone-default with mass must not give its undeclared bones that mass: they would fall free.
        if (CurrentMass(masses) != 0 && _shapes.Any(s => s.Kinematic))
        {
            var ns = root.Name.Namespace;
            root.Add(new XElement(ns + "bone-default", new XElement(ns + "mass", 0)));
        }
        foreach (var (s, _) in _shapes) root.Add(s);
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null));
        doc.Add(_prolog);
        doc.Add(root);
        doc.Add(_epilog);
        return doc;
    }

    /// <summary>Rewrites a document with its per-vertex shapes last (templates and older files may list them above bones).</summary>
    public static XDocument Normalize(XDocument doc) => Parse(doc).ToDocument();

    /// <summary>True when nothing but shapes follows the first per-vertex shape.</summary>
    public static bool ShapesLast(XDocument doc) =>
        doc.Root!.Elements().SkipWhile(e => !IsHairShape(e)).All(e => IsHairShape(e) || e.Name.LocalName == "per-triangle-shape");
}
