using Papyra.Server.Analysis;
using Papyra.Server.RimWorld;
using Papyra.Server.Text;
using Papyra.Server.Xml;
using Xunit;

namespace Papyra.Tests;

public sealed class RimWorldLoaderTests {
    private const string CustomizeWeaponPath =
        "/Users/lizhen/Library/Application Support/Steam/steamapps/common/RimWorld/Mods/CustomizeWeapon";

    [Fact]
    public void LoadsVanillaAndCustomizeWeaponModDefsWhenInstalled() {
        var env = RimWorldLocator.Discover(null, Directory.Exists(CustomizeWeaponPath) ? CustomizeWeaponPath : null);
        if (env is null) {
            return; // Skip gracefully on machines without RimWorld installed
        }

        using var loaded = RimWorldSchemaLoader.Load(env);
        Assert.True(loaded.VanillaDefCount > 100, $"Expected >100 vanilla defs, got {loaded.VanillaDefCount}");

        var analyzer = new DocumentAnalyzer(loaded.Schema);

        // Non-<Defs> XML (like About.xml) should be ignored with zero diagnostics
        var aboutDoc = XmlParser.Parse("<ModMetaData><name>CustomizeWeapon</name></ModMetaData>");
        Assert.Empty(analyzer.Diagnose(aboutDoc));

        // <Defs> completion includes vanilla ThingDef and (when mod present) mod defs sorted first
        var defsDoc = XmlParser.Parse("<Defs>\n  <\n</Defs>");
        var completions = analyzer.Complete(defsDoc, new TextPosition(1, 3));
        Assert.Contains(completions, c => c.Label == "ThingDef");

        if (Directory.Exists(CustomizeWeaponPath)) {
            Assert.True(loaded.ModDefCount > 0, "Expected at least 1 custom Def from CWF.dll");
            var adapterComp = Assert.Single(completions, c => c.Label == "CWF.AdapterDef");
            var thingComp = Assert.Single(completions, c => c.Label == "ThingDef");
            Assert.True(string.CompareOrdinal(adapterComp.SortText, thingComp.SortText) < 0,
                "Mod Defs should sort before vanilla Defs.");
        }
    }

    [Fact]
    public void ResolvesThingDefDefaultsAndPolymorphicCompClass() {
        var env = RimWorldLocator.Discover(null, Directory.Exists(CustomizeWeaponPath) ? CustomizeWeaponPath : null);
        if (env is null) return;

        using var loaded = RimWorldSchemaLoader.Load(env);
        var analyzer = new DocumentAnalyzer(loaded.Schema);

        // ThingDef stackLimit defaults to 1 in C#
        var doc = XmlParser.Parse("""
                                  <Defs>
                                    <ThingDef>
                                      <defName>Test_Item</defName>
                                      <stackLimit>1</stackLimit>
                                      <notARealField>x</notARealField>
                                    </ThingDef>
                                  </Defs>
                                  """);

        var diagnostics = analyzer.Diagnose(doc);
        Assert.Contains(diagnostics, d => d.Code == "PAP020" && d.Message.Contains("stackLimit"));
        Assert.Contains(diagnostics, d => d.Code == "PAP011" && d.Message.Contains("notARealField"));

        if (Directory.Exists(CustomizeWeaponPath)) {
            // Polymorphic Class="CWF.CompProperties_DynamicTraits" inside <comps><li>
            const string compXml =
                "<Defs><CWF.AdapterDef><comps><li Class=\"CWF.CompProperties_DynamicTraits\"><</li></comps></CWF.AdapterDef></Defs>";
            var compDoc = XmlParser.Parse(compXml);
            var cursor = compXml.IndexOf("<</li>", StringComparison.Ordinal) + 1;
            var items = analyzer.Complete(compDoc, compDoc.Source.GetPosition(cursor));
            Assert.Contains(items, i => i.Label == "supportParts");

            // Class="..." attribute value completion inside <comps><li> suggests mod CompProperties first
            const string classAttrXml = "<Defs><ThingDef><comps><li Class=\"\"/></comps></ThingDef></Defs>";
            var classDoc = XmlParser.Parse(classAttrXml);
            var classOffset = classAttrXml.IndexOf("Class=\"", StringComparison.Ordinal) + "Class=\"".Length;
            var classItems = analyzer.Complete(classDoc, classDoc.Source.GetPosition(classOffset));
            var modComp = Assert.Single(classItems, i => i.Label == "CWF.CompProperties_DynamicTraits");
            var vanillaComp = Assert.Single(classItems, i => i.Label == "CompProperties_Forbiddable");
            Assert.True(
                string.CompareOrdinal(modComp.SortText, vanillaComp.SortText) < 0,
                "Mod CompProperties subclasses should sort before vanilla ones.");
        }
    }
}