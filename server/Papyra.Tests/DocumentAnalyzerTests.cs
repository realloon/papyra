using Papyra.Server.Analysis;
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
        Assert.Contains(DiagnosticTag.Unnecessary, redundant.Tags!);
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
        var flagsEnum = new Papyra.Server.Schema.SchemaType {
            Name = "TestFlags",
            Kind = Papyra.Server.Schema.SchemaTypeKind.Enum,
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

    private static string ApplyEdits(string text, IReadOnlyList<TextEdit> edits) {
        var result = text;
        foreach (var edit in edits.OrderByDescending(e => e.Span.Start)) {
            result = result[..edit.Span.Start] + edit.NewText + result[edit.Span.End..];
        }

        return result;
    }
}