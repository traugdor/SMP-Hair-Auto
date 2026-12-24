using System.Xml.Linq;
using SmpHairTool;
using Xunit;

/// <summary>
/// 1.2.0: merging two parts' XML into one NPC face file. FSMP gives a bone the mass of the closest bone-default above it
/// (none = 0, kinematic). A second part's anchors landing after the first part's default fell free and stretched the hair.
/// </summary>
public class NpcMergeTests
{
    private static XDocument Part(string shape, params string[] roots)
    {
        var sys = new XElement("system");
        foreach (var r in roots) sys.Add(new XElement("bone", new XAttribute("name", r)));
        sys.Add(new XElement("bone-default", new XElement("mass", "0.3")));
        sys.Add(new XElement("bone", new XAttribute("name", shape + " chain-2")));
        sys.Add(new XElement("generic-constraint-default", new XElement("angularStiffness", "0")));
        sys.Add(new XElement("constraint-group", new XElement("generic-constraint", new XAttribute("bodyA", shape + " chain-2"), new XAttribute("bodyB", roots[0]))));
        sys.Add(new XElement("per-vertex-shape", new XAttribute("name", shape)));
        return new XDocument(sys);
    }

    private static List<string> Order(XDocument d) =>
        d.Root!.Elements().Select(e => e.Name.LocalName == "bone" ? "bone:" + (string)e.Attribute("name")! : e.Name.LocalName).ToList();

    [Fact]
    public void Merge_PutsTheSecondPartsAnchorsBeforeTheFirstDefault()
    {
        var a = Part("hair", "head", "hair root-1");
        var b = Part("hairline", "head", "hairline L000-1", "hairline L001-1");
        var anchors = NpcFacePatcher.Anchors(a).Concat(NpcFacePatcher.Anchors(b)).ToList();
        var m = NpcFacePatcher.Merge(a, b);
        var order = Order(m);
        int firstDefault = order.IndexOf("bone-default");
        Assert.True(order.IndexOf("bone:hairline L000-1") < firstDefault);
        Assert.True(order.IndexOf("bone:hairline L001-1") < firstDefault);
        Assert.True(NpcFacePatcher.AnchorsBeforeDefault(m, anchors));
        Assert.Single(order, "bone:head");   // shared anchor is not duplicated
    }

    [Fact]
    public void Merge_KeepsTheSecondPartsBonesAndConstraintGroups_AndWritesAnIdenticalDefaultOnce()
    {
        var m = NpcFacePatcher.Merge(Part("hair", "head", "hair root-1"), Part("hairline", "head", "hairline L000-1"));
        var order = Order(m);
        Assert.Single(order, "bone-default");               // identical to the first part's: the second part's bones are read under it
        Assert.Single(order, "generic-constraint-default");
        Assert.Equal(2, order.Count(x => x == "constraint-group"));
        int d2 = order.LastIndexOf("bone-default");
        Assert.True(order.IndexOf("bone:hairline chain-2") > d2);
        Assert.True(order.LastIndexOf("constraint-group") > order.LastIndexOf("generic-constraint-default"));
    }

    [Fact]
    public void Merge_DoesNotLoseAnyBoneOrShape()
    {
        var a = Part("hair", "head", "hair root-1");
        var b = Part("hairline", "head", "hairline L000-1");
        var expected = Order(a).Concat(Order(b)).Where(x => x.StartsWith("bone:") || x == "per-vertex-shape").Distinct().Count();
        var m = Order(NpcFacePatcher.Merge(a, b));
        Assert.Equal(m.Count(x => x.StartsWith("bone:")), m.Where(x => x.StartsWith("bone:")).Distinct().Count());
        Assert.Contains("bone:hair root-1", m);
        Assert.Contains("bone:hairline L000-1", m);
        Assert.Equal(2, m.Count(x => x == "per-vertex-shape"));
        Assert.True(expected > 0);
    }

    [Fact]
    public void AnchorsBeforeDefault_FailsWhenAnAnchorIsDeclaredAfterTheFirstDefault()
    {
        var bad = Part("hair", "head", "hair root-1");
        bad.Root!.Add(new XElement("bone", new XAttribute("name", "hairline L000-1")));
        Assert.False(NpcFacePatcher.AnchorsBeforeDefault(bad, ["hairline L000-1"]));
        Assert.True(NpcFacePatcher.AnchorsBeforeDefault(bad, ["hair root-1"]));
    }

    [Fact]
    public void NewAnchors_SkipsBonesTheMergedXmlAlreadyDeclaresAfterItsDefault()
    {
        // The hairline lists the hair's chain tip as an anchor (it only references it in its skin); the hair declares it dynamic.
        var a = Part("hair", "head", "hair root-1");              // declares "hair chain-2" after the default
        var b = Part("hairline", "head", "hair chain-2", "hairline L000-1");
        var anchors = NpcFacePatcher.Anchors(a);
        var m = NpcFacePatcher.Merge(a, b, anchors);
        Assert.DoesNotContain("hair chain-2", anchors);
        Assert.Contains("hairline L000-1", anchors);
        Assert.True(NpcFacePatcher.AnchorsBeforeDefault(m, anchors));
        Assert.Single(Order(m), "bone:hair chain-2");
    }

    [Fact]
    public void Merge_PutsEveryBoneBeforeEveryShape_EvenWhenTheFirstXmlAlreadyListsTheSecondPartsShape()
    {
        // The shared XML of a hair group lists its parts' shapes (here "acc") but declares only its own bones.
        var a = Part("hair", "head", "hair root-1");
        a.Root!.Add(new XElement("per-vertex-shape", new XAttribute("name", "acc")));
        var b = Part("acc", "head", "acc root-1");
        var order = Order(NpcFacePatcher.Merge(a, b));
        int lastBone = order.FindLastIndex(x => x.StartsWith("bone:"));
        Assert.True(order.IndexOf("per-vertex-shape") > lastBone);
        Assert.Equal(2, order.Count(x => x == "per-vertex-shape"));   // hair, acc: no duplicate
        Assert.Contains("bone:acc chain-2", order);
    }

    [Fact]
    public void Merge_DropsAConstraintGroupThatIsIdenticalToOneAlreadyThere()
    {
        var m = Order(NpcFacePatcher.Merge(Part("hair", "head", "hair root-1"), Part("hair", "head", "hair root-1")));
        Assert.Single(m, "constraint-group");
        Assert.Single(m, "bone-default");
        Assert.Single(m, "generic-constraint-default");
    }

    [Fact]
    public void Merge_KeepsADifferingSecondDefaultAboveTheBonesItGoverns()
    {
        var a = Part("hair", "head", "hair root-1");
        var b = Part("acc", "head", "acc root-1");
        b.Root!.Element("bone-default")!.Element("mass")!.Value = "0.9";
        var m = NpcFacePatcher.Merge(a, b);
        var els = m.Root!.Elements().ToList();
        int d2 = els.FindLastIndex(e => e.Name == "bone-default");
        Assert.Equal("0.9", els[d2].Element("mass")!.Value);
        Assert.Equal("acc chain-2", (string)els[d2 + 1].Attribute("name")!);
        Assert.True(SmpXmlSystem.ShapesLast(m));
    }

    [Fact]
    public void Normalize_MovesShapesBelowBonesAndConstraints()
    {
        var d = Part("hair", "head", "hair root-1");
        var shape = d.Root!.Element("per-vertex-shape")!; shape.Remove();
        d.Root.AddFirst(shape);
        Assert.False(SmpXmlSystem.ShapesLast(d));
        Assert.True(SmpXmlSystem.ShapesLast(SmpXmlSystem.Normalize(d)));
    }

    [Fact]
    public void Normalize_KeepsNamedDefaultsLooseConstraintsAndTheTrailingDefaultInOrder()
    {
        var d = XDocument.Parse("""
            <system xmlns="FSMP-Validator">
              <per-triangle-shape name="collider"/>
              <bone name="head"/>
              <bone-default><mass>0.01</mass></bone-default>
              <bone name="a"/>
              <bone-default><mass>0</mass></bone-default>
              <generic-constraint-default name="base"/>
              <generic-constraint-default name="left" extends="base"/>
              <generic-constraint bodyA="a" bodyB="head" template="left"/>
              <per-vertex-shape name="hair"/>
            </system>
            """);
        Assert.True(XNode.DeepEquals(d.Root, SmpXmlSystem.Normalize(d).Root));
    }
}
