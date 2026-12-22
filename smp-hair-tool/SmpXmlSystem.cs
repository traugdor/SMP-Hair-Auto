using System.Xml.Linq;

namespace SmpHairTool;

/// <summary>
/// An SMP XML as a model instead of a list of elements, so the file order is produced by one writer and cannot be wrong.
/// FSMP reads the file top to bottom: a bone gets the values of the closest bone-default above it, and a bone a shape
/// skins to that is not declared yet is created on the spot with no defaults, after which the real declaration is skipped.
/// So <see cref="ToDocument"/> always writes: colliders, kinematic anchors (bones with no default), the bones with the
/// defaults they were read under, the constraint defaults and groups, and the per-vertex shapes last.
/// </summary>
internal sealed class SmpXmlSystem
{
    private readonly List<XNode> _leading = [];      // comments before the root content
    private readonly List<XElement> _colliders = []; // per-triangle-shape and any element this model does not know
    private readonly List<XElement> _anchors = [];   // bones declared before any bone-default (mass 0, kinematic)
    private readonly List<(XElement? Default, XElement Bone)> _bones = [];
    private readonly List<(XElement? Default, XElement Group)> _groups = [];
    private readonly List<XElement> _shapes = [];
    private readonly XElement _rootTemplate;

    private SmpXmlSystem(XElement root) { _rootTemplate = new XElement(root.Name, root.Attributes()); }

    public static string Name(XElement e) => (string?)e.Attribute("name") ?? "";
    private static string LinkKey(XElement g) => (string?)g.Attribute("bodyA") + "\u0001" + (string?)g.Attribute("bodyB");

    /// <summary>Reads the file in order, remembering which bone-default and generic-constraint-default each bone and group was read under.</summary>
    public static SmpXmlSystem Parse(XDocument doc)
    {
        var root = doc.Root ?? throw new InvalidDataException("empty SMP XML");
        var m = new SmpXmlSystem(root);
        foreach (var n in root.Nodes().TakeWhile(n => n is XComment)) m._leading.Add(n);
        XElement? bd = null, cd = null;
        foreach (var e in root.Elements())
        {
            switch (e.Name.LocalName)
            {
                case "bone-default": bd = e; break;
                case "generic-constraint-default": cd = e; break;
                case "bone": if (bd == null) m._anchors.Add(new XElement(e)); else m._bones.Add((bd, new XElement(e))); break;
                case "constraint-group": m._groups.Add((cd, new XElement(e))); break;
                case "per-vertex-shape": m._shapes.Add(new XElement(e)); break;
                default: m._colliders.Add(new XElement(e)); break;
            }
        }
        return m;
    }

    /// <summary>
    /// Adds what a second part brings. First declaration wins (bones, shapes, colliders by name; constraints by their two bodies).
    /// Anchors the part really adds are reported in <paramref name="placedAnchors"/>.
    /// </summary>
    public void Absorb(SmpXmlSystem other, List<string>? placedAnchors = null)
    {
        var declared = _anchors.Concat(_bones.Select(b => b.Bone)).Select(Name).ToHashSet(StringComparer.Ordinal);
        var names = _colliders.Where(e => e.Attribute("name") != null).Select(e => e.Name.LocalName + "|" + Name(e)).ToHashSet();
        var shapes = _shapes.Select(Name).ToHashSet(StringComparer.Ordinal);
        var links = _groups.SelectMany(g => g.Group.Elements("generic-constraint")).Select(LinkKey).ToHashSet(StringComparer.Ordinal);
        foreach (var c in other._colliders)
            if (c.Attribute("name") == null || names.Add(c.Name.LocalName + "|" + Name(c))) _colliders.Add(new XElement(c));
        foreach (var a in other._anchors)
            if (declared.Add(Name(a))) { _anchors.Add(new XElement(a)); placedAnchors?.Add(Name(a)); }
        foreach (var (d, b) in other._bones)
            if (declared.Add(Name(b))) _bones.Add((d, new XElement(b)));
        foreach (var (d, g) in other._groups)
        {
            var fresh = g.Elements("generic-constraint").Where(l => links.Add(LinkKey(l))).Select(l => new XElement(l)).ToList();
            if (fresh.Count > 0) _groups.Add((d, new XElement(g.Name, g.Attributes(), fresh)));
        }
        foreach (var s in other._shapes)
            if (shapes.Add(Name(s))) _shapes.Add(new XElement(s));
    }

    /// <summary>The one writer. Every bone and constraint comes before every shape, whatever order the parts came in.</summary>
    public XDocument ToDocument()
    {
        var root = new XElement(_rootTemplate.Name, _rootTemplate.Attributes());
        foreach (var n in _leading) root.Add(n);
        foreach (var e in _colliders) root.Add(e);
        foreach (var a in _anchors) root.Add(a);
        // A default is written only where it changes; bones read under no default (mass 0) cannot follow one that was written, so they go first.
        XElement? lastBd = null;
        foreach (var (d, b) in _bones)
        {
            if (d != null && (lastBd == null || !XNode.DeepEquals(lastBd, d))) { root.Add(new XElement(d)); lastBd = d; }
            root.Add(b);
        }
        XElement? lastCd = null;
        foreach (var (d, g) in _groups.Where(x => x.Default == null).Concat(_groups.Where(x => x.Default != null)))
        {
            if (d != null && (lastCd == null || !XNode.DeepEquals(lastCd, d))) { root.Add(new XElement(d)); lastCd = d; }
            root.Add(g);
        }
        foreach (var s in _shapes) root.Add(s);
        return new XDocument(new XDeclaration("1.0", "utf-8", null), root);
    }

    /// <summary>Rewrites a document in the guaranteed order (templates and older files may list shapes above bones).</summary>
    public static XDocument Normalize(XDocument doc) => Parse(doc).ToDocument();

    /// <summary>True when no per-vertex-shape sits above a bone, constraint default or constraint group.</summary>
    public static bool ShapesLast(XDocument doc)
    {
        bool shape = false;
        foreach (var e in doc.Root!.Elements())
        {
            if (e.Name == "per-vertex-shape") shape = true;
            else if (shape && e.Name is { LocalName: "bone" or "bone-default" or "generic-constraint-default" or "constraint-group" }) return false;
        }
        return true;
    }
}
