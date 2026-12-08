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

        // Unrecognized RimWorld XML roots (like translation files) should be ignored with zero diagnostics
        var langDoc = XmlParser.Parse("<LanguageData><SomeKey>Translated</SomeKey></LanguageData>");
        Assert.Empty(analyzer.Diagnose(langDoc));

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

    [Fact]
    public void AuditsRealAboutXmlAndOfficialDlcPatchesWithZeroErrors() {
        var env = RimWorldLocator.Discover(null, Directory.Exists(CustomizeWeaponPath) ? CustomizeWeaponPath : null);
        if (env is null) return;

        using var loaded = RimWorldSchemaLoader.Load(env);
        var analyzer = new DocumentAnalyzer(loaded.Schema);

        // 1. ModMetaData reflection: hides ModMetaDataInternal, formats nested generics, and ignores empty-string defaults
        const string metaXml =
            "<ModMetaData><packageId></packageId><modDependenciesByVersion></modDependenciesByVersion></ModMetaData>";
        var metaDoc = XmlParser.Parse(metaXml);
        Assert.Empty(analyzer.Diagnose(metaDoc));

        var pkgHover = analyzer.Hover(metaDoc, new TextPosition(0, 16));
        Assert.NotNull(pkgHover);
        Assert.Contains("string ModMetaData.packageId", pkgHover.Markdown);
        Assert.DoesNotContain("ModMetaDataInternal", pkgHover.Markdown);

        var versionedHover = analyzer.Hover(metaDoc,
            metaDoc.Source.GetPosition(metaXml.IndexOf("modDependenciesByVersion", StringComparison.Ordinal) + 2));
        Assert.NotNull(versionedHover);
        Assert.Contains("VersionedData<List<ModDependency>>", versionedHover.Markdown);

        foreach (var aboutPath in new[] {
                     Path.Combine(env.RimWorldRoot, "Data", "Core", "About", "About.xml"),
                     Path.Combine(CustomizeWeaponPath, "About", "About.xml")
                 }) {
            if (!File.Exists(aboutPath)) continue;
            var aboutDiagnostics = analyzer.Diagnose(XmlParser.Parse(File.ReadAllText(aboutPath)));
            Assert.DoesNotContain(aboutDiagnostics, d => d.Severity <= DiagnosticSeverity.Warning);
        }

        // 2. PatchOperation reflection: runtime fields excluded, private enums work, base PatchOperation excluded
        const string patchClassXml = "<Patch><Operation Class=\"\"></Operation></Patch>";
        var patchClassDoc = XmlParser.Parse(patchClassXml);
        var patchClasses = analyzer.Complete(patchClassDoc,
                patchClassDoc.Source.GetPosition(patchClassXml.IndexOf("Class=\"", StringComparison.Ordinal) + 7))
            .Select(i => i.Label).ToHashSet();
        Assert.DoesNotContain("PatchOperation", patchClasses);
        Assert.Contains("PatchOperationReplace", patchClasses);
        Assert.Contains("PatchOperationSequence", patchClasses);

        const string patchOpXml = "<Patch><Operation Class=\"PatchOperationSequence\"><</Operation></Patch>";
        var patchOpDoc = XmlParser.Parse(patchOpXml);
        var seqFields = analyzer.Complete(patchOpDoc,
                patchOpDoc.Source.GetPosition(patchOpXml.IndexOf("<</Operation>", StringComparison.Ordinal) + 1))
            .Select(i => i.Label).ToHashSet();
        Assert.Contains("operations", seqFields);
        Assert.Contains("success", seqFields);
        Assert.DoesNotContain("sourceFile", seqFields);
        Assert.DoesNotContain("neverSucceeded", seqFields);
        Assert.DoesNotContain("lastFailedOperation", seqFields);

        const string successXml =
            "<Patch><Operation Class=\"PatchOperationAdd\"><success></success></Operation></Patch>";
        var successDoc = XmlParser.Parse(successXml);
        var successValues = analyzer.Complete(successDoc,
                successDoc.Source.GetPosition(successXml.IndexOf("</success>", StringComparison.Ordinal)))
            .Select(i => i.Label).ToHashSet();
        Assert.Superset(new HashSet<string> { "Normal", "Invert", "Always", "Never" }, successValues);

        // 3. Audit every installed official DLC Patch XML in RimWorld/Data/*/Patches/*.xml
        var dataDir = Path.Combine(env.RimWorldRoot, "Data");
        if (Directory.Exists(dataDir)) {
            var patchFiles = Directory.EnumerateFiles(dataDir, "*.xml", SearchOption.AllDirectories)
                .Where(p => p.Contains($"{Path.DirectorySeparatorChar}Patches{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var file in patchFiles) {
                var diags = analyzer.Diagnose(XmlParser.Parse(File.ReadAllText(file)))
                    .Where(d => d.Severity <= DiagnosticSeverity.Warning)
                    .ToList();
                Assert.True(diags.Count == 0,
                    $"Unexpected diagnostics in {file}: {string.Join("; ", diags.Select(d => $"{d.Code}: {d.Message}"))}");
            }
        }
    }
}