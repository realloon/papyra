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
                <defName>My_ConcreteItem</defName>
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
        Assert.Contains("`My_ConcreteItem` → `BaseSpecial` → `BaseItem`", parentHover.Markdown);
        Assert.Contains("Defined in Mod (`base.xml:", parentHover.Markdown);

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

    [Fact]
    public void CachesVanillaXmlByVersionAndExpansionsAndInvalidatesOnChange() {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"papyra-cache-test-{Guid.NewGuid():N}");
        var fakeRimWorld = Path.Combine(tempRoot, "RimWorld");
        var coreDefs = Path.Combine(fakeRimWorld, "Data", "Core", "Defs");
        var cacheDir = Path.Combine(tempRoot, "Cache");
        Directory.CreateDirectory(coreDefs);

        try {
            File.WriteAllText(Path.Combine(fakeRimWorld, "Version.txt"), "1.7.5000 rev100");
            File.WriteAllText(Path.Combine(coreDefs, "Base.xml"), """
                <Defs>
                  <ThingDef Name="BaseTest" Abstract="True">
                    <stackLimit>50</stackLimit>
                    <graphicData>
                      <drawSize>0.8</drawSize>
                    </graphicData>
                  </ThingDef>
                  <ThingDef>
                    <defName>ConcreteTest</defName>
                    <label>concrete label</label>
                  </ThingDef>
                </Defs>
                """);

            var env = new RimWorldEnvironment(fakeRimWorld, Path.Combine(fakeRimWorld, "Assembly-CSharp.dll"), "1.7", []);

            // 1. Cold load -> parses XML and writes cache
            var cold = DefInheritanceIndex.Load(env, workspaceRoot: null, cacheDirectory: cacheDir);
            Assert.False(cold.UsedVanillaCache);
            Assert.Equal(1, cold.VanillaNamedDefCount);

            // 2. Warm load -> hits cache and preserves nested scalar values & defNames
            var warm = DefInheritanceIndex.Load(env, workspaceRoot: null, cacheDirectory: cacheDir);
            Assert.True(warm.UsedVanillaCache);
            Assert.Equal(1, warm.VanillaNamedDefCount);
            Assert.Equal(1, warm.VanillaDefCount);
            var cachedBase = warm.FindByName("BaseTest");
            Assert.NotNull(cachedBase);
            Assert.Equal("Core", cachedBase.SourceLabel);
            var cachedDef = warm.FindDef("ConcreteTest", new HashSet<string> { "ThingDef" });
            Assert.NotNull(cachedDef);
            Assert.Equal("concrete label", cachedDef.Label);

            var childDoc = XmlParser.Parse("<Defs><ThingDef ParentName=\"BaseTest\"><graphicData><drawSize>0.8</drawSize></graphicData></ThingDef></Defs>");
            var analyzer = new DocumentAnalyzer(TestSchemas.CreateMinimalDefs(), inheritanceIndex: warm);
            Assert.Contains(analyzer.Diagnose(childDoc), d => d.Code == "PAP021" && d.Message.Contains("drawSize"));

            // 3. Updating Version.txt invalidates cache
            File.WriteAllText(Path.Combine(fakeRimWorld, "Version.txt"), "1.7.5028 rev893");
            var afterVersionBump = DefInheritanceIndex.Load(env, workspaceRoot: null, cacheDirectory: cacheDir);
            Assert.False(afterVersionBump.UsedVanillaCache);

            // 4. Adding a DLC folder under Data/ invalidates cache
            Directory.CreateDirectory(Path.Combine(fakeRimWorld, "Data", "Royalty", "Defs"));
            var afterDlcAdded = DefInheritanceIndex.Load(env, workspaceRoot: null, cacheDirectory: cacheDir);
            Assert.False(afterDlcAdded.UsedVanillaCache);

            // 5. Corrupt cache file gracefully falls back to parsing
            foreach (var bin in Directory.EnumerateFiles(cacheDir, "*.bin")) {
                File.WriteAllText(bin, "corrupted garbage");
            }
            var afterCorrupt = DefInheritanceIndex.Load(env, workspaceRoot: null, cacheDirectory: cacheDir);
            Assert.False(afterCorrupt.UsedVanillaCache);
            Assert.Equal(1, afterCorrupt.VanillaNamedDefCount);
        } finally {
            if (Directory.Exists(tempRoot)) {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void SupportsDefRefCompletionHoverDefinitionAndModDefNameReferences() {
        var schema = TestSchemas.CreateMinimalDefs();
        var index = new DefInheritanceIndex();
        index.AttachSchema(schema);

        const string coreSkillsXml = """
            <Defs>
              <SkillDef>
                <defName>Crafting</defName>
                <label>crafting</label>
              </SkillDef>
            </Defs>
            """;
        index.UpdateDocument("file:///core/Skills.xml", XmlParser.Parse(coreSkillsXml), isFromMod: false, sourceLabel: "Core");

        const string modDefsXml = """
            <Defs>
              <SkillDef>
                <defName>Mod_Gunsmithing</defName>
                <label>gunsmithing</label>
              </SkillDef>
              <ThingDef>
                <defName>Mod_Workbench</defName>
                <label>weapon bench</label>
              </ThingDef>
            </Defs>
            """;
        var modDefsDoc = XmlParser.Parse(modDefsXml);
        index.UpdateDocument("file:///mod/Defs/Bench.xml", modDefsDoc, isFromMod: true, sourceLabel: "Mod");

        const string itemXml = """
            <Defs>
              <ThingDef>
                <defName>Mod_Rifle</defName>
                <workSkill>Crafting</workSkill>
                <recipeUsers>
                  <li>Mod_Workbench</li>
                </recipeUsers>
              </ThingDef>
            </Defs>
            """;
        var itemDoc = XmlParser.Parse(itemXml);
        index.UpdateDocument("file:///mod/Defs/Item.xml", itemDoc, isFromMod: true, sourceLabel: "Mod");

        var analyzer = new DocumentAnalyzer(schema, inheritanceIndex: index);

        // 1. DefRef completion inside <workSkill> returns only SkillDefs, Mod first
        var skillOffset = itemXml.IndexOf("Crafting", StringComparison.Ordinal);
        var skillItems = analyzer.Complete(itemDoc, itemDoc.Source.GetPosition(skillOffset));
        Assert.Contains(skillItems, i => i.Label == "Mod_Gunsmithing");
        Assert.Contains(skillItems, i => i.Label == "Crafting");
        Assert.DoesNotContain(skillItems, i => i.Label == "Mod_Workbench");
        Assert.True(
            string.CompareOrdinal(
                skillItems.Single(i => i.Label == "Mod_Gunsmithing").SortText,
                skillItems.Single(i => i.Label == "Crafting").SortText) < 0);

        // 2. DefRef Hover and GoToDefinition on <workSkill>Crafting</workSkill>
        var hover = analyzer.Hover(itemDoc, itemDoc.Source.GetPosition(skillOffset + 2));
        Assert.NotNull(hover);
        Assert.Contains("Crafting", hover.Markdown);
        Assert.Contains("SkillDef", hover.Markdown);
        Assert.Contains("crafting", hover.Markdown);

        var defJump = analyzer.GoToDefinition(itemDoc, itemDoc.Source.GetPosition(skillOffset + 2));
        Assert.NotNull(defJump);
        Assert.Equal("file:///core/Skills.xml", defJump.Uri);

        // 3. Mod <defName> FindReferences & self-definition Peek trigger on Mod_Workbench
        var benchDefOffset = modDefsXml.IndexOf("Mod_Workbench", StringComparison.Ordinal) + 3;
        var selfDef = analyzer.GoToDefinition(modDefsDoc, modDefsDoc.Source.GetPosition(benchDefOffset));
        Assert.NotNull(selfDef);
        Assert.Equal("file:///mod/Defs/Bench.xml", selfDef.Uri);

        var benchRefs = analyzer.FindReferences(modDefsDoc, modDefsDoc.Source.GetPosition(benchDefOffset), includeDeclaration: false);
        var refLoc = Assert.Single(benchRefs);
        Assert.Equal("file:///mod/Defs/Item.xml", refLoc.Uri);

        // 4. Vanilla DefRef (Crafting) does not return partial references
        Assert.Empty(analyzer.FindReferences(itemDoc, itemDoc.Source.GetPosition(skillOffset + 2)));
    }

    [Fact]
    public void ScansVanillaXmlWithBomNonAsciiNamedConcreteDefsAndSkipsLists() {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"papyra-scanner-test-{Guid.NewGuid():N}");
        var coreDefs = Path.Combine(tempRoot, "RimWorld", "Data", "Core", "Defs");
        var cacheDir = Path.Combine(tempRoot, "Cache");
        Directory.CreateDirectory(coreDefs);

        try {
            File.WriteAllText(Path.Combine(tempRoot, "RimWorld", "Version.txt"), "1.7.0001");
            const string xml = """
                <Defs>
                  <ThingDef Name="NamedConcrete" Abstract="False">
                    <defName>Item_NamedConcrete</defName>
                    <label>中文标签</label>
                    <stackLimit>42</stackLimit>
                    <weaponTags>
                      <li>TagA</li>
                    </weaponTags>
                    <graphicData Inherit="False">
                      <drawSize>1.5</drawSize>
                    </graphicData>
                  </ThingDef>
                  <ThingDef>
                    <!-- 中文注释 --><defName>Item_AfterUnicode</defName>
                    <label>after unicode</label>
                  </ThingDef>
                </Defs>
                """;
            // Write with UTF-8 BOM
            File.WriteAllText(Path.Combine(coreDefs, "Unicode.xml"), xml, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var env = new RimWorldEnvironment(Path.Combine(tempRoot, "RimWorld"), "Assembly-CSharp.dll", "1.7", []);
            var cold = DefInheritanceIndex.Load(env, workspaceRoot: null, cacheDirectory: cacheDir);
            Assert.False(cold.UsedVanillaCache);
            Assert.Equal(1, cold.VanillaNamedDefCount);
            Assert.Equal(2, cold.VanillaDefCount);

            var afterUnicode = cold.FindDefSingleTag("Item_AfterUnicode", "ThingDef");
            Assert.NotNull(afterUnicode);
            Assert.Equal("after unicode", afterUnicode.Label);
            // Verify UTF-16 column matches SourceText/XmlParser after non-ASCII comment on the same line
            var expectedCol = new SourceText(xml).GetPosition(xml.IndexOf("Item_AfterUnicode", StringComparison.Ordinal)).Character;
            Assert.Equal(expectedCol, afterUnicode.DefNameRange.Start.Character);

            // Warm load from v4 cache exercises lazy Element tree deserialization
            var warm = DefInheritanceIndex.Load(env, workspaceRoot: null, cacheDirectory: cacheDir);
            Assert.True(warm.UsedVanillaCache);
            var named = warm.FindByName("NamedConcrete");
            Assert.NotNull(named);
            Assert.Equal("42", named.Element.Children.First(c => c.Name == "stackLimit").InnerText);
            var weaponTags = Assert.Single(named.Element.Children, c => c.Name == "weaponTags");
            Assert.False(weaponTags.HasChildren);
            Assert.True(weaponTags.HasOmittedChildren);

            // Verify skipped <li> container is NOT misreported as inheriting "" in hover, completion, or diagnostics
            var childXml = "<Defs>\n  <ThingDef ParentName=\"NamedConcrete\">\n    <weaponTags><li>TagB</li></weaponTags>\n    <\n  </ThingDef>\n</Defs>";
            var childDoc = XmlParser.Parse(childXml);
            var analyzer = new DocumentAnalyzer(TestSchemas.CreateMinimalDefs(), inheritanceIndex: warm);
            var weaponTagsOffset = childXml.IndexOf("weaponTags", StringComparison.Ordinal) + 2;
            var weaponTagsHover = analyzer.Hover(childDoc, childDoc.Source.GetPosition(weaponTagsOffset));
            Assert.NotNull(weaponTagsHover);
            Assert.DoesNotContain("Inherited from", weaponTagsHover.Markdown);

            // Flip a byte inside the lazy element tree payload in the cache file -> checksum rejects and falls back cleanly
            foreach (var bin in Directory.EnumerateFiles(cacheDir, "*.bin")) {
                var raw = File.ReadAllBytes(bin);
                raw[raw.Length / 2] ^= 0xFF;
                File.WriteAllBytes(bin, raw);
            }
            var afterBitFlip = DefInheritanceIndex.Load(env, workspaceRoot: null, cacheDirectory: cacheDir);
            Assert.False(afterBitFlip.UsedVanillaCache);
            Assert.Equal(1, afterBitFlip.VanillaNamedDefCount);
            Assert.Equal(2, afterBitFlip.VanillaDefCount);
        } finally {
            if (Directory.Exists(tempRoot)) {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void ScansNestedSameNameTagsAndLoosePreFilterAttributesAccurately() {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"papyra-nested-test-{Guid.NewGuid():N}");
        var coreDefs = Path.Combine(tempRoot, "RimWorld", "Data", "Core", "Defs");
        var cacheDir = Path.Combine(tempRoot, "Cache");
        Directory.CreateDirectory(coreDefs);

        try {
            File.WriteAllText(Path.Combine(tempRoot, "RimWorld", "Version.txt"), "1.7.0002");

            // File 1: nested same-name tags (<li><li>...</li></li> and <node><node>...</node></node>) + <defName MayRequire=...>
            File.WriteAllText(Path.Combine(coreDefs, "Nested.xml"), """
                <Defs>
                  <ThingDef Name="BaseWithNestedLi" Abstract="True">
                    <nestedList>
                      <li><li>a</li><li>b</li></li>
                    </nestedList>
                    <stackLimit>15</stackLimit>
                  </ThingDef>
                  <ThingDef>
                    <defName MayRequire="Ludeon.RimWorld.Royalty">Item_WithAttrDefName</defName>
                    <node><node>inner</node><after>x</after></node>
                    <label>nested label</label>
                  </ThingDef>
                  <ThingDef>
                    <defName>Item_AfterNested</defName>
                  </ThingDef>
                </Defs>
                """);

            // File 2: lowercase `name = "..."` with spaces around `=` and no <defName>
            File.WriteAllText(Path.Combine(coreDefs, "LowercaseName.xml"), """
                <Defs>
                  <ThingDef name = "LowerBase" Abstract="True">
                    <stackLimit>33</stackLimit>
                  </ThingDef>
                </Defs>
                """);

            var env = new RimWorldEnvironment(Path.Combine(tempRoot, "RimWorld"), "Assembly-CSharp.dll", "1.7", []);
            var index = DefInheritanceIndex.Load(env, workspaceRoot: null, cacheDirectory: cacheDir);

            Assert.Equal(2, index.VanillaNamedDefCount);
            Assert.Equal(2, index.VanillaDefCount);

            var baseNested = index.FindByName("BaseWithNestedLi");
            Assert.NotNull(baseNested);
            Assert.Equal("15", baseNested.Element.Children.First(c => c.Name == "stackLimit").InnerText);

            var withAttr = index.FindDefSingleTag("Item_WithAttrDefName", "ThingDef");
            Assert.NotNull(withAttr);
            Assert.Equal("nested label", withAttr.Label);

            Assert.NotNull(index.FindDefSingleTag("Item_AfterNested", "ThingDef"));

            var lowerBase = index.FindByName("LowerBase");
            Assert.NotNull(lowerBase);
            Assert.Equal("33", lowerBase.Element.Children.First(c => c.Name == "stackLimit").InnerText);
        } finally {
            if (Directory.Exists(tempRoot)) {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
