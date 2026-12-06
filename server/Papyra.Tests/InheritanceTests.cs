using Papyra.Server.Analysis;
using Papyra.Server.RimWorld;
using Papyra.Server.Text;
using Papyra.Server.Xml;
using Xunit;

namespace Papyra.Tests;

public sealed class InheritanceTests {
    private static (DocumentAnalyzer Analyzer, DefInheritanceIndex Index) CreateSetup() {
        var index = new DefInheritanceIndex();
        const string baseXml = """
            <Defs>
              <ThingDef Name="BaseItem" Abstract="True">
                <stackLimit>10</stackLimit>
                <useHitPoints>false</useHitPoints>
                <graphicData>
                  <texPath>Base/Item</texPath>
                  <drawSize>0.7</drawSize>
                </graphicData>
              </ThingDef>
              <ThingDef Name="BaseSpecial" ParentName="BaseItem" Abstract="True">
                <stackLimit>25</stackLimit>
              </ThingDef>
            </Defs>
            """;
        index.UpdateDocument("file:///base.xml", XmlParser.Parse(baseXml), isFromMod: true, sourceLabel: "Mod");

        const string vanillaXml = """
            <Defs>
              <ThingDef Name="VanillaBase" Abstract="True">
                <stackLimit>75</stackLimit>
              </ThingDef>
            </Defs>
            """;
        index.UpdateDocument("file:///core.xml", XmlParser.Parse(vanillaXml), isFromMod: false, sourceLabel: "Core");

        var analyzer = new DocumentAnalyzer(TestSchemas.CreateMinimalDefs(), inheritanceIndex: index);
        return (analyzer, index);
    }

    [Fact]
    public void DetectsRedundantInheritedAndDefaultValuesAndAllowsValidOverrides() {
        var (analyzer, _) = CreateSetup();

        const string childXml = """
            <Defs>
              <ThingDef ParentName="BaseSpecial">
                <defName>My_Item</defName>
                <stackLimit>25</stackLimit>
                <useHitPoints>true</useHitPoints>
                <graphicData>
                  <drawSize>0.7</drawSize>
                </graphicData>
              </ThingDef>
            </Defs>
            """;

        var doc = XmlParser.Parse(childXml);
        var diagnostics = analyzer.Diagnose(doc);

        // stackLimit=25 inherited from BaseSpecial -> PAP021
        Assert.Contains(diagnostics, d => d.Code == "PAP021" && d.Message.Contains("stackLimit") && d.Message.Contains("BaseSpecial"));

        // graphicData/drawSize=0.7 inherited from BaseItem -> PAP021
        Assert.Contains(diagnostics, d => d.Code == "PAP021" && d.Message.Contains("drawSize") && d.Message.Contains("BaseItem"));

        // useHitPoints=true overrides BaseItem's false (even though true is C# default!) -> NO diagnostic
        Assert.DoesNotContain(diagnostics, d => d.Message.Contains("useHitPoints"));
    }

    [Fact]
    public void RespectsInheritFalseOnNestedSubtree() {
        var (analyzer, _) = CreateSetup();

        const string childXml = """
            <Defs>
              <ThingDef ParentName="BaseItem">
                <defName>My_Item</defName>
                <graphicData Inherit="False">
                  <drawSize>0.7</drawSize>
                </graphicData>
              </ThingDef>
              <ThingDef ParentName="BaseItem">
                <defName>My_Item_Default</defName>
                <graphicData Inherit="False">
                  <drawSize>1</drawSize>
                </graphicData>
              </ThingDef>
            </Defs>
            """;

        var doc = XmlParser.Parse(childXml);
        var diagnostics = analyzer.Diagnose(doc);

        // First def: Inherit="False" breaks inheritance of 0.7 -> NOT redundant
        Assert.DoesNotContain(diagnostics, d => d.Code == "PAP021");

        // Second def: Inherit="False" falls back to C# default 1 -> PAP020
        Assert.Contains(diagnostics, d => d.Code == "PAP020" && d.Message.Contains("drawSize"));
    }

    [Fact]
    public void SkipsRedundantDefaultCheckWhenParentNameIsUnresolved() {
        var (analyzer, _) = CreateSetup();

        const string childXml = """
            <Defs>
              <ThingDef ParentName="SomeThirdPartyBase">
                <defName>My_Item</defName>
                <stackLimit>1</stackLimit>
              </ThingDef>
            </Defs>
            """;

        var doc = XmlParser.Parse(childXml);
        var diagnostics = analyzer.Diagnose(doc);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void DetectsCircularInheritance() {
        var (analyzer, index) = CreateSetup();

        const string cycleXml = """
            <Defs>
              <ThingDef Name="CycleA" ParentName="CycleB" Abstract="True" />
              <ThingDef Name="CycleB" ParentName="CycleA" Abstract="True" />
            </Defs>
            """;
        var doc = XmlParser.Parse(cycleXml);
        index.UpdateDocument("file:///cycle.xml", doc);

        var diagnostics = analyzer.Diagnose(doc);
        Assert.Contains(diagnostics, d => d.Code == "PAP018" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void CompletesParentNameWithModBasesSortedFirst() {
        var (analyzer, _) = CreateSetup();

        const string xml = "<Defs><ThingDef Name=\"BaseItem\" ParentName=\"\"></ThingDef></Defs>";
        var doc = XmlParser.Parse(xml);
        var offset = xml.IndexOf("ParentName=\"", StringComparison.Ordinal) + "ParentName=\"".Length;

        var items = analyzer.Complete(doc, doc.Source.GetPosition(offset));
        var labels = items.Select(i => i.Label).ToList();

        Assert.DoesNotContain("BaseItem", labels); // excludes self
        Assert.Contains("BaseSpecial", labels);
        Assert.Contains("VanillaBase", labels);
        Assert.True(
            string.CompareOrdinal(
                items.Single(i => i.Label == "BaseSpecial").SortText,
                items.Single(i => i.Label == "VanillaBase").SortText) < 0);
    }

    [Fact]
    public void ProvidesGoToDefinitionAndHoverForParentNameAndInheritedField() {
        var (analyzer, _) = CreateSetup();

        const string xml = """
            <Defs>
              <ThingDef ParentName="BaseSpecial">
                <stackLimit>25</stackLimit>
              </ThingDef>
            </Defs>
            """;
        var doc = XmlParser.Parse(xml);

        var parentOffset = xml.IndexOf("BaseSpecial", StringComparison.Ordinal) + 3;
        var def = analyzer.GoToDefinition(doc, doc.Source.GetPosition(parentOffset));
        Assert.NotNull(def);
        Assert.Equal("file:///base.xml", def.Uri);

        var parentHover = analyzer.Hover(doc, doc.Source.GetPosition(parentOffset));
        Assert.NotNull(parentHover);
        Assert.Contains("BaseSpecial", parentHover.Markdown);
        Assert.Contains("BaseItem", parentHover.Markdown);

        var fieldOffset = xml.IndexOf("stackLimit", StringComparison.Ordinal) + 2;
        var fieldHover = analyzer.Hover(doc, doc.Source.GetPosition(fieldOffset));
        Assert.NotNull(fieldHover);
        Assert.Contains("Inherited from `BaseSpecial` (Mod): `25`", fieldHover.Markdown);
    }

    [Fact]
    public void ShowsInheritedValueInChildFieldCompletionAndQuickFixesRedundantInheritedField() {
        var (analyzer, _) = CreateSetup();

        const string xml = "<Defs>\n  <ThingDef ParentName=\"BaseSpecial\">\n    <stackLimit>25</stackLimit>\n    <\n  </ThingDef>\n</Defs>\n";
        var doc = XmlParser.Parse(xml);

        var compOffset = xml.IndexOf("    <\n", StringComparison.Ordinal) + 5;
        var items = analyzer.Complete(doc, doc.Source.GetPosition(compOffset));
        var hitPointsItem = Assert.Single(items, i => i.Label == "useHitPoints");
        Assert.Contains("inherited: false", hitPointsItem.Detail);

        var fixOffset = xml.IndexOf("stackLimit", StringComparison.Ordinal);
        var fix = Assert.Single(analyzer.GetCodeActions(doc, new TextSpan(fixOffset, fixOffset)));
        Assert.Equal("Remove redundant '<stackLimit>'", fix.Title);
    }

    [Fact]
    public void FindsReferencesOnlyForModRegisteredNamesAndSupportsSelfDefinitionPeek() {
        var (analyzer, index) = CreateSetup();

        const string childXml = """
            <Defs>
              <ThingDef ParentName="BaseItem">
                <defName>Child_One</defName>
              </ThingDef>
              <ThingDef ParentName="VanillaBase">
                <defName>Child_Vanilla</defName>
              </ThingDef>
            </Defs>
            """;
        var childDoc = XmlParser.Parse(childXml);
        index.UpdateDocument("file:///children.xml", childDoc);

        const string baseXml = """
            <Defs>
              <ThingDef Name="BaseItem" Abstract="True">
                <stackLimit>10</stackLimit>
              </ThingDef>
              <ThingDef Name="BaseSpecial" ParentName="BaseItem" Abstract="True">
                <stackLimit>25</stackLimit>
              </ThingDef>
            </Defs>
            """;
        var baseDoc = XmlParser.Parse(baseXml);
        index.UpdateDocument("file:///base.xml", baseDoc);

        // Find references from Name="BaseItem" (both BaseSpecial in base.xml and Child_One in children.xml)
        var nameOffset = baseXml.IndexOf("BaseItem", StringComparison.Ordinal) + 2;
        var refsWithDecl = analyzer.FindReferences(baseDoc, baseDoc.Source.GetPosition(nameOffset), includeDeclaration: true);
        Assert.Equal(3, refsWithDecl.Count);
        Assert.Contains(refsWithDecl, r => r.Uri == "file:///children.xml");

        var refsWithoutDecl = analyzer.FindReferences(baseDoc, baseDoc.Source.GetPosition(nameOffset), includeDeclaration: false);
        Assert.Equal(2, refsWithoutDecl.Count);

        // GoToDefinition on Mod Name="..." returns itself so VS Code triggers Peek References
        var selfDef = analyzer.GoToDefinition(baseDoc, baseDoc.Source.GetPosition(nameOffset));
        Assert.NotNull(selfDef);
        Assert.Equal("file:///base.xml", selfDef.Uri);

        // References on vanilla-registered ParentName="VanillaBase" returns empty (Mod-registered Names only)
        var vanillaOffset = childXml.IndexOf("VanillaBase", StringComparison.Ordinal) + 2;
        var vanillaRefs = analyzer.FindReferences(childDoc, childDoc.Source.GetPosition(vanillaOffset));
        Assert.Empty(vanillaRefs);
    }

    [Fact]
    public void CompletesAttributeNamesAndBooleanAttributeValuesInsideOpenTags() {
        var (analyzer, _) = CreateSetup();

        // Incomplete tag `<ThingDef ` with trailing space
        const string openDefXml = "<Defs>\n  <ThingDef \n</Defs>";
        var openDefDoc = XmlParser.Parse(openDefXml);
        var spaceOffset = openDefXml.IndexOf("<ThingDef ", StringComparison.Ordinal) + "<ThingDef ".Length;
        var defAttrs = analyzer.Complete(openDefDoc, openDefDoc.Source.GetPosition(spaceOffset));
        var parentNameItem = Assert.Single(defAttrs, i => i.Label == "ParentName");
        Assert.True(parentNameItem.TriggerSuggest);
        Assert.Contains(defAttrs, i => i.Label == "Name");
        Assert.Contains(defAttrs, i => i.Label == "Abstract");
        Assert.Contains(defAttrs, i => i.Label == "Class");

        // Typing partial attribute name `<ThingDef Name="X" Par>`
        const string partialAttrXml = "<Defs><ThingDef Name=\"X\" Par></ThingDef></Defs>";
        var partialDoc = XmlParser.Parse(partialAttrXml);
        var parOffset = partialAttrXml.IndexOf("Par", StringComparison.Ordinal) + 3;
        var partialAttrs = analyzer.Complete(partialDoc, partialDoc.Source.GetPosition(parOffset));
        Assert.Contains(partialAttrs, i => i.Label == "ParentName");
        Assert.DoesNotContain(partialAttrs, i => i.Label == "Name");

        // Boolean attribute value completion for Abstract=""
        const string abstractXml = "<Defs><ThingDef Abstract=\"\"></ThingDef></Defs>";
        var abstractDoc = XmlParser.Parse(abstractXml);
        var absOffset = abstractXml.IndexOf("Abstract=\"", StringComparison.Ordinal) + "Abstract=\"".Length;
        var absValues = analyzer.Complete(abstractDoc, abstractDoc.Source.GetPosition(absOffset));
        Assert.Equal(["True", "False"], absValues.Select(v => v.Label).ToArray());

        // Child element `<li ` offers Class / Inherit / IsNull but not ParentName
        const string liXml = "<Defs><ThingDef><weaponTags><li ></weaponTags></ThingDef></Defs>";
        var liDoc = XmlParser.Parse(liXml);
        var liOffset = liXml.IndexOf("<li ", StringComparison.Ordinal) + "<li ".Length;
        var liAttrs = analyzer.Complete(liDoc, liDoc.Source.GetPosition(liOffset));
        Assert.Contains(liAttrs, i => i.Label == "Class");
        Assert.Contains(liAttrs, i => i.Label == "Inherit");
        Assert.DoesNotContain(liAttrs, i => i.Label == "ParentName");
    }
}
