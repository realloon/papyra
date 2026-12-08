using Papyra.Server.Analysis;
using Papyra.Server.Schema;
using Papyra.Server.Text;
using Papyra.Server.Xml;
using Xunit;

namespace Papyra.Tests;

public sealed class DocumentAnalyzerTests {
    private readonly DocumentAnalyzer _analyzer = new(TestSchemas.CreateMinimalDefs());

    [Fact]
    public void DetectsUnknownTagInvalidScalarAndRedundantDefault() {
        const string xml = """
                           <Defs>
                             <ThingDef>
                               <defName>Gun_Test</defName>
                               <stackLimit>abc</stackLimit>
                               <useHitPoints>true</useHitPoints>
                               <bogus>123</bogus>
                             </ThingDef>
                           </Defs>
                           """;

        var doc = XmlParser.Parse(xml);
        var diagnostics = _analyzer.Diagnose(doc);

        Assert.Contains(diagnostics, d => d.Code == "PAP015" && d.Message.Contains("Invalid int"));
        var redundant = Assert.Single(diagnostics, d => d.Code == "PAP020");
        Assert.Equal(DiagnosticSeverity.Hint, redundant.Severity);
        Assert.Contains("useHitPoints", redundant.Message);
        Assert.Contains(DiagnosticTag.Unnecessary, redundant.Tags);
        Assert.Contains(diagnostics, d => d.Code == "PAP011" && d.Message.Contains("Unknown element '<bogus>'"));
    }

    [Fact]
    public void AllowsConfiguringRedundantDefaultSeverity() {
        const string xml = "<Defs><ThingDef><stackLimit>1</stackLimit></ThingDef></Defs>";
        var doc = XmlParser.Parse(xml);

        var warningAnalyzer = new DocumentAnalyzer(
            TestSchemas.CreateMinimalDefs(),
            new AnalyzerOptions { RedundantDefaultSeverity = DiagnosticSeverity.Warning });
        var warningDiag = Assert.Single(warningAnalyzer.Diagnose(doc), d => d.Code == "PAP020");
        Assert.Equal(DiagnosticSeverity.Warning, warningDiag.Severity);

        var disabledAnalyzer = new DocumentAnalyzer(
            TestSchemas.CreateMinimalDefs(),
            new AnalyzerOptions { RedundantDefaultSeverity = null });
        Assert.DoesNotContain(disabledAnalyzer.Diagnose(doc), d => d.Code == "PAP020");
    }

    [Fact]
    public void CompletesRemainingChildFieldsWhenTypingIncompleteTag() {
        const string xml = "<Defs>\n  <ThingDef>\n    <defName>Test</defName>\n    <\n  </ThingDef>\n</Defs>";
        var doc = XmlParser.Parse(xml);

        var items = _analyzer.Complete(doc, new TextPosition(3, 5));
        var labels = items.Select(i => i.Label).ToHashSet();

        Assert.DoesNotContain("defName", labels);
        Assert.Contains("label", labels);
        Assert.Contains("stackLimit", labels);
        Assert.Contains("useHitPoints", labels);
        Assert.Contains("graphicData", labels);
        Assert.Contains("weaponTags", labels);
    }

    [Fact]
    public void CompletesBooleanValuesInsideBoolElement() {
        const string xml = "<Defs><ThingDef><useHitPoints></useHitPoints></ThingDef></Defs>";
        var doc = XmlParser.Parse(xml);

        var offset = xml.IndexOf("</useHitPoints>", StringComparison.Ordinal);
        var items = _analyzer.Complete(doc, doc.Source.GetPosition(offset));

        Assert.Equal(["true", "false"], items.Select(i => i.Label).ToArray());
    }

    [Fact]
    public void ReturnsHoverWithTypeAndDefaultValue() {
        const string xml = "<Defs><ThingDef><stackLimit>75</stackLimit></ThingDef></Defs>";
        var doc = XmlParser.Parse(xml);

        var offset = xml.IndexOf("stackLimit", StringComparison.Ordinal) + 2;
        var hover = _analyzer.Hover(doc, doc.Source.GetPosition(offset));

        Assert.NotNull(hover);
        Assert.Contains("int stackLimit", hover.Markdown);
        Assert.Contains("Default: `1`", hover.Markdown);
    }

    [Fact]
    public void ProvidesQuickFixRemovingWholeLineForSingleAndAllRedundantFields() {
        const string xml =
            "<Defs>\n" +
            "  <ThingDef>\n" +
            "    <defName>Test</defName>\n" +
            "    <stackLimit>1</stackLimit>\n" +
            "    <useHitPoints>true</useHitPoints>\n" +
            "    <label>Sword</label>\n" +
            "  </ThingDef>\n" +
            "</Defs>\n";

        var doc = XmlParser.Parse(xml);
        var cursorOffset = xml.IndexOf("stackLimit", StringComparison.Ordinal);
        var actions = _analyzer.GetCodeActions(doc, new TextSpan(cursorOffset, cursorOffset));

        Assert.Equal(2, actions.Count);

        var singleFix = actions[0];
        Assert.Equal("Remove redundant '<stackLimit>'", singleFix.Title);
        Assert.True(singleFix.IsPreferred);
        var afterSingle = ApplyEdits(xml, singleFix.Edits);
        Assert.Equal(
            "<Defs>\n" +
            "  <ThingDef>\n" +
            "    <defName>Test</defName>\n" +
            "    <useHitPoints>true</useHitPoints>\n" +
            "    <label>Sword</label>\n" +
            "  </ThingDef>\n" +
            "</Defs>\n",
            afterSingle);

        var removeAllFix = actions[1];
        Assert.Equal("Remove all redundant fields (2)", removeAllFix.Title);
        Assert.False(removeAllFix.IsPreferred);
        var afterAll = ApplyEdits(xml, removeAllFix.Edits);
        Assert.Equal(
            "<Defs>\n" +
            "  <ThingDef>\n" +
            "    <defName>Test</defName>\n" +
            "    <label>Sword</label>\n" +
            "  </ThingDef>\n" +
            "</Defs>\n",
            afterAll);
    }

    [Fact]
    public void ProvidesInlineQuickFixWhenElementSharesLine() {
        const string xml = "<Defs><ThingDef><stackLimit>1</stackLimit><label>X</label></ThingDef></Defs>";
        var doc = XmlParser.Parse(xml);
        var offset = xml.IndexOf("stackLimit", StringComparison.Ordinal);
        var action = Assert.Single(_analyzer.GetCodeActions(doc, new TextSpan(offset, offset)));

        var result = ApplyEdits(xml, action.Edits);
        Assert.Equal("<Defs><ThingDef><label>X</label></ThingDef></Defs>", result);
    }

    [Fact]
    public void RejectsCommaOnlyFlagsEnumValuesAndAcceptsValidCombinations() {
        var schema = TestSchemas.CreateMinimalDefs();
        var flagsEnum = new SchemaType {
            Name = "TestFlags",
            Kind = SchemaTypeKind.Enum,
            EnumValues = ["None", "Alpha", "Beta"],
            IsFlagsEnum = true
        };
        schema.RootType.Fields["ThingDef"].Type.WithField("flags", flagsEnum);
        var analyzer = new DocumentAnalyzer(schema);

        Assert.Contains(
            analyzer.Diagnose(XmlParser.Parse("<Defs><ThingDef><flags>,</flags></ThingDef></Defs>")),
            d => d.Code == "PAP015");
        Assert.Contains(
            analyzer.Diagnose(XmlParser.Parse("<Defs><ThingDef><flags>, ,</flags></ThingDef></Defs>")),
            d => d.Code == "PAP015");
        Assert.Empty(
            analyzer.Diagnose(XmlParser.Parse("<Defs><ThingDef><flags>Alpha, Beta</flags></ThingDef></Defs>")));
    }

    [Fact]
    public void SuggestsAllRegisteredRootsForEmptyDocument() {
        var analyzer = new DocumentAnalyzer(TestSchemas.CreateMultiRoot());
        var items = analyzer.Complete(XmlParser.Parse("<"), new TextPosition(0, 1));

        Assert.Equal(["Defs", "ModMetaData", "Patch"], items.Select(i => i.Label).ToArray());
    }

    [Fact]
    public void ValidatesAndCompletesModMetaDataWithoutDefAttributeNoise() {
        var analyzer = new DocumentAnalyzer(TestSchemas.CreateMultiRoot());
        const string xml = """
                           <ModMetaData>
                             <packageId>Author.MyMod</packageId>
                             <packageId>Author.Duplicate</packageId>
                             <author>Anonymous</author>
                             <steamAppId>notANumber</steamAppId>
                             <descriptionsByVersion>
                               <v1.6>Version specific text</v1.6>
                             </descriptionsByVersion>
                             <modDependencies>
                               <li>
                                 <packageId>brrainz.harmony</packageId>
                                 <unknownDepField>x</unknownDepField>
                               </li>
                             </modDependencies>
                             <unknownMetaField>y</unknownMetaField>
                           </ModMetaData>
                           """;

        var diagnostics = analyzer.Diagnose(XmlParser.Parse(xml));
        Assert.Contains(diagnostics, d => d.Code == "PAP012" && d.Message.Contains("packageId"));
        Assert.Contains(diagnostics, d => d.Code == "PAP020" && d.Message.Contains("author"));
        Assert.Contains(diagnostics, d => d.Code == "PAP015" && d.Message.Contains("steamAppId"));
        Assert.Contains(diagnostics, d => d.Code == "PAP011" && d.Message.Contains("unknownDepField"));
        Assert.Contains(diagnostics, d => d.Code == "PAP011" && d.Message.Contains("unknownMetaField"));
        Assert.DoesNotContain(diagnostics, d => d.Message.Contains("v1.6"));

        // Non-repeatable root filters already-used fields while suggesting remaining ones
        const string editXml = "<ModMetaData>\n  <packageId>A.B</packageId>\n  <\n</ModMetaData>";
        var fieldLabels = analyzer.Complete(XmlParser.Parse(editXml), new TextPosition(2, 3))
            .Select(i => i.Label).ToHashSet();
        Assert.DoesNotContain("packageId", fieldLabels);
        Assert.Contains("supportedVersions", fieldLabels);
        Assert.Contains("modDependencies", fieldLabels);

        // About.xml elements should not suggest Def attributes like ParentName or Class
        const string attrXml = "<ModMetaData><packageId >A.B</packageId></ModMetaData>";
        var attrOffset = attrXml.IndexOf(" >", StringComparison.Ordinal) + 1;
        var attrDoc = XmlParser.Parse(attrXml);
        Assert.Empty(analyzer.Complete(attrDoc, attrDoc.Source.GetPosition(attrOffset)));
    }

    [Fact]
    public void CompletesValidatesAndHoversPolymorphicPatchOperations() {
        var analyzer = new DocumentAnalyzer(TestSchemas.CreateMultiRoot());

        // <Operation> and <operations><li> auto-insert Class="$1" with TriggerSuggest
        var opItem =
            Assert.Single(analyzer.Complete(XmlParser.Parse("<Patch>\n  <\n</Patch>"), new TextPosition(1, 3)));
        Assert.Equal("Operation", opItem.Label);
        Assert.Equal("Operation Class=\"$1\">\n\t$0\n</Operation>", opItem.InsertText);
        Assert.True(opItem.TriggerSuggest);

        const string seqLiXml =
            "<Patch><Operation Class=\"PatchOperationSequence\"><operations><</operations></Operation></Patch>";
        var seqLiDoc = XmlParser.Parse(seqLiXml);
        var liItem = Assert.Single(analyzer.Complete(seqLiDoc,
            seqLiDoc.Source.GetPosition(seqLiXml.IndexOf("<</operations>", StringComparison.Ordinal) + 1)));
        Assert.Equal("li", liItem.Label);
        Assert.Equal("li Class=\"$1\">\n\t$0\n</li>", liItem.InsertText);
        Assert.True(liItem.TriggerSuggest);

        // Class="..." suggests concrete PatchOperation subclasses
        const string classXml = "<Patch><Operation Class=\"\"></Operation></Patch>";
        var classDoc = XmlParser.Parse(classXml);
        var classItems = analyzer.Complete(classDoc,
            classDoc.Source.GetPosition(classXml.IndexOf("Class=\"", StringComparison.Ordinal) + 7));
        var classLabels = classItems.Select(i => i.Label).ToHashSet();
        Assert.Contains("PatchOperationAdd", classLabels);
        Assert.Contains("PatchOperationSequence", classLabels);

        // Patch attributes include Class/MayRequire/IsNull but not Def inheritance attributes
        const string attrXml = "<Patch><Operation ></Operation></Patch>";
        var attrDoc = XmlParser.Parse(attrXml);
        var attrLabels = analyzer.Complete(attrDoc,
                attrDoc.Source.GetPosition(attrXml.IndexOf(" >", StringComparison.Ordinal) + 1))
            .Select(i => i.Label).ToHashSet();
        Assert.Contains("Class", attrLabels);
        Assert.Contains("MayRequire", attrLabels);
        Assert.DoesNotContain("ParentName", attrLabels);
        Assert.DoesNotContain("Inherit", attrLabels);

        // Nested sequence + conditional + opaque <value> + missing Class on bare <Operation>
        const string patchXml = """
                                <Patch>
                                  <Operation Class="PatchOperationSequence">
                                    <operations>
                                      <li Class="PatchOperationAdd">
                                        <xpath>/Defs/ThingDef[defName="Steel"]/comps</xpath>
                                        <order>Prepend</order>
                                        <value>
                                          <li Class="AnyCustomTag"><arbitraryXml>123</arbitraryXml></li>
                                        </value>
                                      </li>
                                      <li Class="PatchOperationConditional">
                                        <xpath>/Defs/ThingDef</xpath>
                                        <match Class="PatchOperationAdd">
                                          <xpath>/Defs/ThingDef</xpath>
                                          <order>BadOrder</order>
                                        </match>
                                      </li>
                                    </operations>
                                  </Operation>
                                  <Operation>
                                    <xpath>/Defs/ThingDef</xpath>
                                  </Operation>
                                </Patch>
                                """;
        var patchDoc = XmlParser.Parse(patchXml);
        var diagnostics = analyzer.Diagnose(patchDoc);
        Assert.Contains(diagnostics, d => d.Code == "PAP015" && d.Message.Contains("BadOrder"));
        Assert.Contains(diagnostics,
            d => d.Code == "PAP011" && d.Message.Contains("<xpath>") && d.Message.Contains("PatchOperation"));
        Assert.DoesNotContain(diagnostics, d => d.Message.Contains("arbitraryXml"));

        // Hover on <Operation Class="PatchOperationSequence"> shows concrete class signature
        var opHover = analyzer.Hover(patchDoc,
            patchDoc.Source.GetPosition(patchXml.IndexOf("Operation", StringComparison.Ordinal) + 2));
        Assert.NotNull(opHover);
        Assert.Contains("Verse.PatchOperationSequence : PatchOperation", opHover.Markdown);
    }

    private static string ApplyEdits(string text, IReadOnlyList<TextEdit> edits) {
        var result = text;
        foreach (var edit in edits.OrderByDescending(e => e.Span.Start)) {
            result = result[..edit.Span.Start] + edit.NewText + result[edit.Span.End..];
        }

        return result;
    }
}