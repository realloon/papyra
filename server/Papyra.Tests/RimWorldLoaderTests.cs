using System.Reflection;
using System.Reflection.Emit;
using Papyra.Server.Analysis;
using Papyra.Server.RimWorld;
using Papyra.Server.Text;
using Papyra.Server.Xml;
using Xunit;

namespace Papyra.Tests;

public sealed class RimWorldLoaderTests {
    [Fact]
    public void LoadsRealRimWorldSchemaAndMetadataWhenInstalled() {
        var env = RimWorldLocator.Discover(null, null);
        if (env is null) return; // Skip gracefully on machines without RimWorld installed

        using var loaded = RimWorldSchemaLoader.Load(env);
        Assert.True(loaded.VanillaDefCount > 100, $"Expected >100 vanilla defs, got {loaded.VanillaDefCount}");

        var analyzer = new DocumentAnalyzer(loaded.Schema);

        // Unrecognized RimWorld XML roots (like translation files) should be ignored with zero diagnostics
        Assert.Empty(analyzer.Diagnose(XmlParser.Parse("<LanguageData><SomeKey>Translated</SomeKey></LanguageData>")));

        // <Defs> completion includes vanilla ThingDef and detects defaults + unknown tags
        var defsDoc = XmlParser.Parse("<Defs>\n  <\n</Defs>");
        Assert.Contains(analyzer.Complete(defsDoc, new TextPosition(1, 3)), c => c.Label == "ThingDef");

        var thingDoc = XmlParser.Parse("""
                                       <Defs>
                                         <ThingDef>
                                           <defName>Test_Item</defName>
                                           <stackLimit>1</stackLimit>
                                           <notARealField>x</notARealField>
                                         </ThingDef>
                                       </Defs>
                                       """);
        var thingDiags = analyzer.Diagnose(thingDoc);
        Assert.Contains(thingDiags, d => d.Code == "PAP020" && d.Message.Contains("stackLimit"));
        Assert.Contains(thingDiags, d => d.Code == "PAP011" && d.Message.Contains("notARealField"));

        // Polymorphic Class="CompProperties_Power" completes a field declared on CompProperties_Power itself
        const string compXml =
            "<Defs><ThingDef><comps><li Class=\"CompProperties_Power\"><</li></comps></ThingDef></Defs>";
        var compDoc = XmlParser.Parse(compXml);
        var compFields = analyzer.Complete(compDoc,
            compDoc.Source.GetPosition(compXml.IndexOf("<</li>", StringComparison.Ordinal) + 1));
        Assert.Contains(compFields, i => i.Label == "basePowerConsumption");

        // Class="..." attribute completion inside <comps><li> suggests CompProperties subclasses
        const string classAttrXml = "<Defs><ThingDef><comps><li Class=\"\"/></comps></ThingDef></Defs>";
        var classDoc = XmlParser.Parse(classAttrXml);
        var classItems = analyzer.Complete(classDoc,
            classDoc.Source.GetPosition(classAttrXml.IndexOf("Class=\"", StringComparison.Ordinal) + 7));
        Assert.Contains(classItems, i => i.Label == "CompProperties_Power");

        // ModMetaData reflection: hides ModMetaDataInternal, formats nested generics, ignores empty-string defaults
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

        var coreAboutPath = Path.Combine(env.RimWorldRoot, "Data", "Core", "About", "About.xml");
        Assert.True(File.Exists(coreAboutPath),
            $"Expected Data/Core/About/About.xml under resolved RimWorldRoot '{env.RimWorldRoot}'.");
        var coreAboutDiags = analyzer.Diagnose(XmlParser.Parse(File.ReadAllText(coreAboutPath)));
        Assert.DoesNotContain(coreAboutDiags, d => d.Severity <= DiagnosticSeverity.Warning);

        // PatchOperation reflection: runtime fields excluded, private enums work, base PatchOperation excluded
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
    }

    [Fact]
    public void ResolvesMultiLevelNamespacedModDefsInheritedModFieldsAndEmptyDefaultOverrides() {
        var tempDir = Path.Combine(Path.GetTempPath(), "papyra-synth-asm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try {
            var vanillaDll = Path.Combine(tempDir, "Assembly-CSharp.dll");
            var modDll = Path.Combine(tempDir, "SyntheticMod.dll");
            BuildSyntheticAssemblies(vanillaDll, modDll);

            var env = new RimWorldEnvironment(tempDir, vanillaDll, "1.7", [modDll]);
            using var loaded = RimWorldSchemaLoader.Load(env);
            var schema = loaded.Schema;

            // 1. Subclass overriding base non-empty string default ("BaseDefault") to "" suppresses stale default
            var specialField = schema.RootType.Fields["MyMod.SpecialDef"];
            var specialType = specialField.Type;
            Assert.Equal("MyMod.BaseCustomDef", specialType.BaseTypeName);
            Assert.Null(specialType.Fields["overriddenText"].DefaultValue);
            Assert.Equal("BaseDefault", schema.RootType.Fields["ThingDef"].Type.Fields["overriddenText"].DefaultValue);

            // 2. Both own mod fields and inherited mod-base fields are marked IsFromMod (vanilla fields are not)
            Assert.True(specialType.Fields["modChildField"].IsFromMod);
            Assert.True(specialType.Fields["modBaseField"].IsFromMod);
            Assert.False(specialType.Fields["vanillaField"].IsFromMod);

            // 3. Multi-level namespaced inheritance chain reaches ThingDef for ParentName completion & FindReferences
            var index = new DefInheritanceIndex();
            const string basesXml = """
                                    <Defs>
                                      <ThingDef Name="VanillaThingBase" Abstract="True"/>
                                      <MyMod.BaseCustomDef Name="ModBase" Abstract="True"/>
                                      <MyMod.SpecialDef ParentName="">
                                        <defName>Special_One</defName>
                                      </MyMod.SpecialDef>
                                      <ThingDef>
                                        <defName>User_One</defName>
                                        <thingRef>Special_One</thingRef>
                                      </ThingDef>
                                    </Defs>
                                    """;
            var doc = XmlParser.Parse(basesXml);
            index.UpdateDocument("file:///mod/Defs/Test.xml", doc);
            var analyzer = new DocumentAnalyzer(schema, inheritanceIndex: index);

            var parentOffset = basesXml.IndexOf("ParentName=\"", StringComparison.Ordinal) + "ParentName=\"".Length;
            var parentLabels = analyzer.Complete(doc, doc.Source.GetPosition(parentOffset))
                .Select(i => i.Label).ToHashSet();
            Assert.Contains("ModBase", parentLabels);
            Assert.Contains("VanillaThingBase", parentLabels);

            var defNameOffset = basesXml.IndexOf("Special_One", StringComparison.Ordinal) + 2;
            var refs = analyzer.FindReferences(doc, doc.Source.GetPosition(defNameOffset), includeDeclaration: false);
            Assert.Single(refs);
        } finally {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    internal static void BuildSyntheticAssemblies(string vanillaPath, string modPath) {
        var coreAsm = typeof(object).Assembly;
        var objCtor = typeof(object).GetConstructor(Type.EmptyTypes)!;

        // 1. Fake vanilla assembly: Verse.Def -> Verse.ThingDef (with overriddenText = "BaseDefault", thingRef)
        var vanillaBuilder = new PersistedAssemblyBuilder(new AssemblyName("Assembly-CSharp"), coreAsm);
        var vanillaMod = vanillaBuilder.DefineDynamicModule("Assembly-CSharp");

        var defType = vanillaMod.DefineType("Verse.Def", TypeAttributes.Public | TypeAttributes.Class);
        defType.DefineField("defName", typeof(string), FieldAttributes.Public);
        var defCtor = EmitDefaultCtor(defType, objCtor);
        var builtDef = defType.CreateType();

        var thingType = vanillaMod.DefineType("Verse.ThingDef", TypeAttributes.Public | TypeAttributes.Class, builtDef);
        var overriddenField = thingType.DefineField("overriddenText", typeof(string), FieldAttributes.Public);
        thingType.DefineField("vanillaField", typeof(int), FieldAttributes.Public);
        thingType.DefineField("thingRef", thingType, FieldAttributes.Public);
        var thingCtor = EmitCtorWithStringInit(thingType, defCtor, overriddenField, "BaseDefault");
        var builtThing = thingType.CreateType();

        vanillaBuilder.Save(vanillaPath);

        // 2. Fake mod assembly: MyMod.BaseCustomDef : Verse.ThingDef -> MyMod.SpecialDef : MyMod.BaseCustomDef
        var modBuilder = new PersistedAssemblyBuilder(new AssemblyName("SyntheticMod"), coreAsm);
        var modMod = modBuilder.DefineDynamicModule("SyntheticMod");

        var baseCustom = modMod.DefineType("MyMod.BaseCustomDef", TypeAttributes.Public | TypeAttributes.Class,
            builtThing);
        baseCustom.DefineField("modBaseField", typeof(string), FieldAttributes.Public);
        // Subclass clears overriddenText to ""
        var baseCustomCtor = EmitCtorWithStringInit(baseCustom, thingCtor, overriddenField, "");
        var builtBaseCustom = baseCustom.CreateType();

        var special = modMod.DefineType("MyMod.SpecialDef", TypeAttributes.Public | TypeAttributes.Class,
            builtBaseCustom);
        special.DefineField("modChildField", typeof(int), FieldAttributes.Public);
        EmitDefaultCtor(special, baseCustomCtor);
        special.CreateType();

        modBuilder.Save(modPath);
    }

    private static ConstructorBuilder EmitDefaultCtor(TypeBuilder type, ConstructorInfo baseCtor) {
        var ctor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, baseCtor);
        il.Emit(OpCodes.Ret);
        return ctor;
    }

    private static ConstructorBuilder EmitCtorWithStringInit(
        TypeBuilder type, ConstructorInfo baseCtor, FieldInfo field, string value) {
        var ctor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, baseCtor);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, value);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        return ctor;
    }
}