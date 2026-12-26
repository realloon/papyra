using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using Papyra.Server;
using Papyra.Server.Analysis;
using Papyra.Server.Cli;
using Papyra.Server.Protocol;
using Papyra.Server.RimWorld;
using Papyra.Server.Schema;
using Papyra.Server.Text;
using Papyra.Server.Xml;
using Xunit;

namespace Papyra.Tests;

public sealed class DependencyAndScopeTests : IDisposable {
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "papyra-dep-tests-" + Guid.NewGuid().ToString("N"));

    public DependencyAndScopeTests() {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose() {
        try {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        } catch {
            /* best-effort cleanup */
        }
    }

    [Fact]
    public void IsolatesScopedDllDependenciesAndScopeAssembliesFromRootDefs() {
        var rimWorldDir = Path.Combine(_tempDir, "RimWorld");
        var vanillaDll = Path.Combine(rimWorldDir, "Assembly-CSharp.dll");
        var modDir = Path.Combine(_tempDir, "MyMod");
        var depDll = Path.Combine(modDir, "Source", "References", "ExternalDep.dll");
        var scopeDll = Path.Combine(modDir, "Compat", "Dep", "Assemblies", "CompatMod.dll");
        Directory.CreateDirectory(rimWorldDir);
        Directory.CreateDirectory(Path.GetDirectoryName(depDll)!);
        Directory.CreateDirectory(Path.GetDirectoryName(scopeDll)!);

        BuildScopedSyntheticAssemblies(vanillaDll, depDll, scopeDll);
        File.WriteAllText(Path.Combine(rimWorldDir, "Version.txt"), "1.7.0");
        WriteFile("MyMod/About/About.xml", "<ModMetaData><packageId>Test.MyMod</packageId></ModMetaData>");
        WriteFile("MyMod/.papyra.json", """
                                        {
                                          // Scope only applies under Compat/Dep
                                          "scopes": {
                                            "Compat/Dep": [
                                              "Source/References/ExternalDep.dll",
                                            ],
                                          },
                                        }
                                        """);
        WriteFile("MyMod/Defs/Base.xml", """
                                         <Defs>
                                           <ThingDef Name="RootBase" Abstract="True">
                                             <stackLimit>25</stackLimit>
                                           </ThingDef>
                                         </Defs>
                                         """);
        var scopedDefPath = WriteFile("MyMod/Compat/Dep/Defs/Compat.xml", """
                                                                          <Defs>
                                                                            <ThingDef ParentName="RootBase">
                                                                              <defName>Compat_Thing</defName>
                                                                              <stackLimit>25</stackLimit>
                                                                              <modExtensions>
                                                                                <li Class="DepMod.DepExtension">
                                                                                  <depFlag>true</depFlag>
                                                                                </li>
                                                                                <li Class="CompatMod.CompatExtension">
                                                                                  <compatLevel>3</compatLevel>
                                                                                </li>
                                                                              </modExtensions>
                                                                            </ThingDef>
                                                                          </Defs>
                                                                          """);

        // 1. CLI check passes cleanly with 0 errors/warnings; --strict detects PAP021 inherited from root Base.xml
        var cliOut = new StringWriter();
        var cliErr = new StringWriter();
        var exit = CliRunner.Run(["check", modDir, "--rimworld", vanillaDll, "--strict"], cliOut, cliErr);
        Assert.Equal(0, exit);
        Assert.Equal("", cliErr.ToString());
        Assert.Contains("hint PAP021", cliOut.ToString());
        Assert.Contains("Checked 2 files: 0 errors, 0 warnings, 1 hint", cliOut.ToString());

        // 2. Scope isolation: root Defs cannot resolve ExternalDep or CompatMod classes (produces PAP016)
        var config = PapyraConfig.Load(modDir, out var configErrors);
        Assert.Empty(configErrors);
        var env = RimWorldLocator.Discover(vanillaDll, modDir)!;
        using var workspaces = WorkspaceAnalyzers.Load(env, modDir, config);

        var rootLeakDoc = XmlParser.Parse("""
                                          <Defs>
                                            <ThingDef>
                                              <defName>Leak_Test</defName>
                                              <modExtensions>
                                                <li Class="DepMod.DepExtension"/>
                                                <li Class="CompatMod.CompatExtension"/>
                                              </modExtensions>
                                            </ThingDef>
                                          </Defs>
                                          """);
        var rootDiags = workspaces.GetAnalyzerForPath(Path.Combine(modDir, "Defs", "Leak.xml")).Diagnose(rootLeakDoc);
        Assert.Equal(2, rootDiags.Count(d => d.Code == "PAP016"));

        // Inside Compat/Dep, both classes resolve cleanly
        Assert.Empty(workspaces.GetAnalyzerForPath(scopedDefPath).Diagnose(rootLeakDoc));
    }

    [Fact]
    public void LoadsDependencyModDirectoryForSchemaInheritanceDefRefsAndReadOnlyProtection() {
        var rimWorldDir = Path.Combine(_tempDir, "RimWorld");
        var vanillaDll = Path.Combine(rimWorldDir, "Assembly-CSharp.dll");
        var depModDir = Path.Combine(_tempDir, "DepFramework");
        var depDll = Path.Combine(depModDir, "Assemblies", "DepFramework.dll");
        var modDir = Path.Combine(_tempDir, "ContentPack");
        var modDll = Path.Combine(modDir, "Assemblies", "ContentPack.dll");
        Directory.CreateDirectory(rimWorldDir);
        Directory.CreateDirectory(Path.GetDirectoryName(depDll)!);
        Directory.CreateDirectory(Path.GetDirectoryName(modDll)!);

        BuildModDirectorySyntheticAssemblies(vanillaDll, depDll, modDll);
        File.WriteAllText(Path.Combine(rimWorldDir, "Version.txt"), "1.7.0");

        // Vanilla Core Def overridden by DepFramework to verify override semantics and VanillaDefCount accuracy
        WriteFile("RimWorld/Data/Core/Defs/CoreAmmo.xml", """
                                                          <Defs>
                                                            <ThingDef>
                                                              <defName>Dep_Ammo</defName>
                                                              <label>vanilla ammo</label>
                                                            </ThingDef>
                                                          </Defs>
                                                          """);

        // Dependency Mod: About.xml + Defs with abstract base and concrete Def (overriding vanilla Dep_Ammo)
        WriteFile("DepFramework/About/About.xml", """
                                                  <ModMetaData>
                                                    <packageId>Author.DepFramework</packageId>
                                                    <name>Dep Framework</name>
                                                  </ModMetaData>
                                                  """);
        var depXmlPath = WriteFile("DepFramework/Defs/DepDefs.xml", """
                                                                    <Defs>
                                                                      <DepMod.FrameworkDef Name="DepFrameworkBase" Abstract="True">
                                                                        <frameworkPower>42</frameworkPower>
                                                                      </DepMod.FrameworkDef>
                                                                      <ThingDef>
                                                                        <defName>Dep_Ammo</defName>
                                                                        <label>dep ammo</label>
                                                                      </ThingDef>
                                                                    </Defs>
                                                                    """);

        // Current Mod pointing at ../DepFramework (twice with trailing slash to test path deduplication)
        WriteFile("ContentPack/About/About.xml", "<ModMetaData><packageId>Author.Pack</packageId></ModMetaData>");
        WriteFile("ContentPack/.papyra.json", """
                                              {
                                                "dependencies": ["../DepFramework", "../DepFramework/"]
                                              }
                                              """);
        const string packXml = """
                               <Defs>
                                 <DepMod.FrameworkDef ParentName="DepFrameworkBase">
                                   <defName>Pack_Weapon</defName>
                                   <frameworkPower>42</frameworkPower>
                                   <linkedThing>Dep_Ammo</linkedThing>
                                 </DepMod.FrameworkDef>
                               </Defs>
                               """;
        WriteFile("ContentPack/Defs/Pack.xml", packXml);

        var config = PapyraConfig.Load(modDir, out var configErrors);
        Assert.Empty(configErrors);
        Assert.Single(config.Dependencies);
        var env = RimWorldLocator.Discover(vanillaDll, modDir)!;
        using var workspaces = WorkspaceAnalyzers.Load(env, modDir, config);
        var analyzer = workspaces.RootAnalyzer;
        var doc = XmlParser.Parse(packXml);

        // 1. Inherits frameworkPower=42 from DepFrameworkBase (PAP021), no unknown element errors
        var diags = analyzer.Diagnose(doc);
        Assert.DoesNotContain(diags, d => d.Severity <= DiagnosticSeverity.Warning);
        Assert.Contains(diags, d => d.Code == "PAP021" && d.Message.Contains("DepFrameworkBase"));

        // 2. Hover & GoToDefinition on ParentName resolve to DepFramework with its About.xml <name>
        var parentOffset = packXml.IndexOf("DepFrameworkBase", StringComparison.Ordinal) + 2;
        var hover = analyzer.Hover(doc, doc.Source.GetPosition(parentOffset));
        Assert.NotNull(hover);
        Assert.Contains("Defined in Dep Framework (`DepDefs.xml:", hover.Markdown);

        var parentJump = analyzer.GoToDefinition(doc, doc.Source.GetPosition(parentOffset));
        Assert.NotNull(parentJump);
        Assert.Equal(new Uri(depXmlPath).AbsoluteUri, parentJump.Uri);

        // 3. DefRef GoToDefinition resolves Dep_Ammo overridden by dependency Mod (not vanilla) & count stays 1
        var refOffset = packXml.IndexOf("Dep_Ammo", StringComparison.Ordinal) + 2;
        var defJump = analyzer.GoToDefinition(doc, doc.Source.GetPosition(refOffset));
        Assert.NotNull(defJump);
        Assert.Equal(new Uri(depXmlPath).AbsoluteUri, defJump.Uri);
        Assert.Equal(1, analyzer.InheritanceIndex.VanillaDefCount);

        // 4. Current Mod Def sorts before dependency Mod Def
        var defsComplete = analyzer.Complete(XmlParser.Parse("<Defs>\n  <\n</Defs>"), new TextPosition(1, 3));
        var ownDef = Assert.Single(defsComplete, c => c.Label == "PackMod.PackDef");
        var depDef = Assert.Single(defsComplete, c => c.Label == "DepMod.FrameworkDef");
        Assert.True(string.CompareOrdinal(ownDef.SortText, depDef.SortText) < 0);

        // 5. Opening dependency XML via UpdateDocument does not re-tag it as Current Mod (read-only guard)
        var depUri = new Uri(depXmlPath).AbsoluteUri;
        Assert.False(analyzer.InheritanceIndex.UpdateDocument(depUri, XmlParser.Parse(File.ReadAllText(depXmlPath))));
        Assert.False(analyzer.InheritanceIndex.FindByName("DepFrameworkBase")!.IsFromMod);
    }

    [Fact]
    public void NestedScopesInheritParentScopeAndPropagateLiveUpdatesAndDllOnlyReload() {
        var rimWorldDir = Path.Combine(_tempDir, "RimWorldNested");
        var vanillaDll = Path.Combine(rimWorldDir, "Assembly-CSharp.dll");
        var modDir = Path.Combine(_tempDir, "NestedMod");
        var depDll = Path.Combine(modDir, "Source", "References", "ExternalDep.dll");
        var childDll = Path.Combine(modDir, "Compat", "Sub", "Assemblies", "CompatMod.dll");
        Directory.CreateDirectory(rimWorldDir);
        Directory.CreateDirectory(Path.GetDirectoryName(depDll)!);
        Directory.CreateDirectory(Path.GetDirectoryName(childDll)!);

        BuildScopedSyntheticAssemblies(vanillaDll, depDll, childDll);
        File.WriteAllText(Path.Combine(rimWorldDir, "Version.txt"), "1.7.0");
        WriteFile("NestedMod/About/About.xml", "<ModMetaData><packageId>Test.Nested</packageId></ModMetaData>");
        WriteFile("NestedMod/.papyra.json", """
                                            {
                                              "scopes": {
                                                "Compat": ["Source/References/ExternalDep.dll"],
                                                "Compat/Sub": []
                                              }
                                            }
                                            """);
        var parentDefPath = WriteFile("NestedMod/Compat/Defs/ParentBase.xml", """
                                                                              <Defs>
                                                                                <ThingDef Name="ParentScopeBase" Abstract="True">
                                                                                  <stackLimit>10</stackLimit>
                                                                                </ThingDef>
                                                                              </Defs>
                                                                              """);
        var childDefPath = WriteFile("NestedMod/Compat/Sub/Defs/Child.xml", """
                                                                            <Defs>
                                                                              <ThingDef ParentName="ParentScopeBase">
                                                                                <defName>Sub_Item</defName>
                                                                                <stackLimit>99</stackLimit>
                                                                                <modExtensions>
                                                                                  <li Class="DepMod.DepExtension"><depFlag>true</depFlag></li>
                                                                                  <li Class="CompatMod.CompatExtension"><compatLevel>2</compatLevel></li>
                                                                                </modExtensions>
                                                                              </ThingDef>
                                                                            </Defs>
                                                                            """);

        var config = PapyraConfig.Load(modDir, out var errors);
        Assert.Empty(errors);
        var env = RimWorldLocator.Discover(vanillaDll, modDir)!;
        using var workspaces = WorkspaceAnalyzers.Load(env, modDir, config);

        // Child scope Compat/Sub inherits parent scope Compat's ExternalDep.dll and ParentScopeBase
        var childAnalyzer = workspaces.GetAnalyzerForPath(childDefPath);
        var childDoc = XmlParser.Parse(File.ReadAllText(childDefPath));
        Assert.Empty(childAnalyzer.Diagnose(childDoc));

        // Live edit in parent scope Compat/Defs/ParentBase.xml propagates to nested child scope Compat/Sub
        var parentUri = new Uri(parentDefPath).AbsoluteUri;
        workspaces.UpdateDocument(parentUri, XmlParser.Parse("""
                                                             <Defs>
                                                               <ThingDef Name="ParentScopeBase" Abstract="True">
                                                                 <stackLimit>99</stackLimit>
                                                               </ThingDef>
                                                             </Defs>
                                                             """));
        Assert.Contains(childAnalyzer.Diagnose(childDoc),
            d => d.Code == "PAP021" && d.Message.Contains("ParentScopeBase"));

        // DLL-only reload preserves existing DefInheritanceIndex (including live edits!)
        using var schemaReloaded = WorkspaceAnalyzers.ReloadSchemasOnly(env, config, workspaces);
        var reloadedChildAnalyzer = schemaReloaded.GetAnalyzerForPath(childDefPath);
        Assert.Same(childAnalyzer.InheritanceIndex, reloadedChildAnalyzer.InheritanceIndex);
        Assert.Contains(reloadedChildAnalyzer.Diagnose(childDoc),
            d => d.Code == "PAP021" && d.Message.Contains("ParentScopeBase"));
    }

    [Fact]
    public void FailsFastInCliWhenPapyraConfigIsInvalidOrHasMissingPaths() {
        var modDir = Path.Combine(_tempDir, "BrokenMod");
        WriteFile("BrokenMod/About/About.xml", "<ModMetaData><packageId>Test.Broken</packageId></ModMetaData>");
        WriteFile("BrokenMod/Defs/A.xml", "<Defs/>");
        WriteFile("BrokenMod/not-a-dll.txt", "hello");
        WriteFile("BrokenMod/.papyra.json", """
                                            {
                                              "dependencies": ["missing.dll", "not-a-dll.txt"],
                                              "scopes": {
                                                ".": [],
                                                "../Outside": [],
                                                "NoSuchScope": []
                                              }
                                            }
                                            """);

        PapyraConfig.Load(modDir, out var nonFatalErrors, out var hasFatal);
        Assert.False(hasFatal);
        Assert.NotEmpty(nonFatalErrors);

        var stderr = new StringWriter();
        var exit = CliRunner.Run(["check", modDir], new StringWriter(), stderr);
        Assert.Equal(2, exit);
        var errText = stderr.ToString();
        Assert.Contains("Dependency path not found", errText);
        Assert.Contains("must be a .dll file or a mod directory", errText);
        Assert.Contains("must be a subdirectory inside the workspace", errText);
        Assert.Contains("Scope directory not found", errText);

        // Invalid JSON syntax marks fatal error (so LSP preserves previous workspace) and CLI exits 2
        WriteFile("BrokenMod/.papyra.json", "{ not valid json");
        PapyraConfig.Load(modDir, out _, out var syntaxFatal);
        Assert.True(syntaxFatal);
        var jsonErr = new StringWriter();
        Assert.Equal(2, CliRunner.Run(["check", modDir], new StringWriter(), jsonErr));
        Assert.Contains("Invalid JSON", jsonErr.ToString());
    }

    [Fact]
    public async Task LspServerRoutesScopedFilesAndReloadsOnlyOnRootPapyraConfigChange() {
        var modDir = Path.Combine(_tempDir, "LspScopedMod");
        var rootXmlPath = WriteFile("LspScopedMod/Defs/Root.xml",
            "<Defs><ThingDef><defName>A</defName><compatOnly>1</compatOnly></ThingDef></Defs>");
        var scopedXmlPath = WriteFile("LspScopedMod/Compat/Defs/Scoped.xml",
            "<Defs><ThingDef><defName>B</defName><compatOnly>1</compatOnly></ThingDef></Defs>");
        var rootConfigPath = WriteFile("LspScopedMod/.papyra.json", "{}");
        var nestedConfigPath = WriteFile("LspScopedMod/Compat/.papyra.json", "{}");

        var rootSchema = TestSchemas.CreateMinimalDefs();
        var scopedSchema = TestSchemas.CreateMinimalDefs();
        scopedSchema.RootType.Fields["ThingDef"].Type.WithField("compatOnly", SchemaType.Int);

        var initialWorkspaces = new WorkspaceAnalyzers(new DocumentAnalyzer(rootSchema));
        var reloadedPrefix = Path.GetFullPath(Path.Combine(modDir, "Compat")) + Path.DirectorySeparatorChar;
        var reloadedWorkspaces = new WorkspaceAnalyzers(
            new DocumentAnalyzer(rootSchema),
            [new ScopedAnalyzer(reloadedPrefix, new DocumentAnalyzer(scopedSchema))]);

        var rootUri = new Uri(modDir).AbsoluteUri;
        var rootFileUri = new Uri(rootXmlPath).AbsoluteUri;
        var scopedFileUri = new Uri(scopedXmlPath).AbsoluteUri;
        var rootConfigUri = new Uri(rootConfigPath).AbsoluteUri;
        var nestedConfigUri = new Uri(nestedConfigPath).AbsoluteUri;

        var inputStream = new MemoryStream();
        WriteFrame(inputStream, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { rootUri } });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            method = "textDocument/didOpen",
            @params = new { textDocument = new { uri = scopedFileUri, text = File.ReadAllText(scopedXmlPath) } }
        });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            method = "textDocument/didOpen",
            @params = new { textDocument = new { uri = rootFileUri, text = File.ReadAllText(rootXmlPath) } }
        });
        // Nested Compat/.papyra.json must NOT trigger reload
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            method = "workspace/didChangeWatchedFiles",
            @params = new { changes = new[] { new { uri = nestedConfigUri, type = 2 } } }
        });
        // Root .papyra.json triggers config reload
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            method = "workspace/didChangeWatchedFiles",
            @params = new { changes = new[] { new { uri = rootConfigUri, type = 2 } } }
        });
        WriteFrame(inputStream, new { jsonrpc = "2.0", id = 2, method = "shutdown" });
        WriteFrame(inputStream, new { jsonrpc = "2.0", method = "exit" });
        inputStream.Position = 0;

        var reloadCount = 0;
        var forceReloadObserved = false;
        var outputStream = new MemoryStream();
        var server = new LspServer(
            new JsonRpcTransport(inputStream, outputStream),
            initialWorkspaces,
            (_, _) => initialWorkspaces,
            (_, _, forceReload, _) => {
                reloadCount++;
                forceReloadObserved = forceReload;
                return reloadedWorkspaces;
            });

        Assert.Equal(0, await server.RunAsync());
        Assert.Equal(1, reloadCount);
        Assert.True(forceReloadObserved);

        outputStream.Position = 0;
        var reader = new JsonRpcTransport(outputStream, Stream.Null);
        var rootDiags = new List<List<string>>();
        var scopedDiags = new List<List<string>>();
        while (await reader.ReadMessageAsync() is { } msg) {
            using (msg) {
                if (msg.RootElement.TryGetProperty("method", out var m) &&
                    m.GetString() == "textDocument/publishDiagnostics") {
                    var p = msg.RootElement.GetProperty("params");
                    var uri = p.GetProperty("uri").GetString();
                    var codes = p.GetProperty("diagnostics").EnumerateArray()
                        .Select(d => d.GetProperty("code").GetString()!).ToList();
                    if (uri == scopedFileUri) scopedDiags.Add(codes);
                    else if (uri == rootFileUri) rootDiags.Add(codes);
                }
            }
        }

        // Scoped.xml clears PAP011 after reload, while Root.xml stays isolated on RootAnalyzer and keeps PAP011
        Assert.True(scopedDiags.Count >= 2);
        Assert.Contains("PAP011", scopedDiags[0]);
        Assert.Empty(scopedDiags[^1]);

        Assert.True(rootDiags.Count >= 2);
        Assert.Contains("PAP011", rootDiags[0]);
        Assert.Contains("PAP011", rootDiags[^1]);
    }

    private string WriteFile(string relativePath, string content) {
        var full = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    private static void WriteFrame(Stream stream, object payload) {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n");
        stream.Write(header);
        stream.Write(bytes);
    }

    private static void BuildScopedSyntheticAssemblies(string vanillaPath, string depPath, string scopePath) {
        var coreAsm = typeof(object).Assembly;
        var vanillaBuilder = new PersistedAssemblyBuilder(new AssemblyName("Assembly-CSharp"), coreAsm);
        var vanillaMod = vanillaBuilder.DefineDynamicModule("Assembly-CSharp");

        var extType = vanillaMod.DefineType("Verse.DefModExtension", TypeAttributes.Public | TypeAttributes.Class);
        var builtExt = extType.CreateType();

        var defType = vanillaMod.DefineType("Verse.Def", TypeAttributes.Public | TypeAttributes.Class);
        defType.DefineField("defName", typeof(string), FieldAttributes.Public);
        defType.DefineField("modExtensions", typeof(List<>).MakeGenericType(builtExt), FieldAttributes.Public);
        var builtDef = defType.CreateType();

        var thingType = vanillaMod.DefineType("Verse.ThingDef", TypeAttributes.Public | TypeAttributes.Class, builtDef);
        thingType.DefineField("stackLimit", typeof(int), FieldAttributes.Public);
        thingType.CreateType();
        vanillaBuilder.Save(vanillaPath);

        var depBuilder = new PersistedAssemblyBuilder(new AssemblyName("ExternalDep"), coreAsm);
        var depMod = depBuilder.DefineDynamicModule("ExternalDep");
        var depExt = depMod.DefineType("DepMod.DepExtension", TypeAttributes.Public | TypeAttributes.Class, builtExt);
        depExt.DefineField("depFlag", typeof(bool), FieldAttributes.Public);
        depExt.CreateType();
        depBuilder.Save(depPath);

        var scopeBuilder = new PersistedAssemblyBuilder(new AssemblyName("CompatMod"), coreAsm);
        var scopeMod = scopeBuilder.DefineDynamicModule("CompatMod");
        var compatExt = scopeMod.DefineType("CompatMod.CompatExtension", TypeAttributes.Public | TypeAttributes.Class,
            builtExt);
        compatExt.DefineField("compatLevel", typeof(int), FieldAttributes.Public);
        compatExt.CreateType();
        scopeBuilder.Save(scopePath);
    }

    private static void BuildModDirectorySyntheticAssemblies(string vanillaPath, string depPath, string modPath) {
        var coreAsm = typeof(object).Assembly;
        var vanillaBuilder = new PersistedAssemblyBuilder(new AssemblyName("Assembly-CSharp"), coreAsm);
        var vanillaMod = vanillaBuilder.DefineDynamicModule("Assembly-CSharp");

        var defType = vanillaMod.DefineType("Verse.Def", TypeAttributes.Public | TypeAttributes.Class);
        defType.DefineField("defName", typeof(string), FieldAttributes.Public);
        defType.DefineField("label", typeof(string), FieldAttributes.Public);
        var builtDef = defType.CreateType();

        var thingType = vanillaMod.DefineType("Verse.ThingDef", TypeAttributes.Public | TypeAttributes.Class, builtDef);
        var builtThing = thingType.CreateType();
        vanillaBuilder.Save(vanillaPath);

        var depBuilder = new PersistedAssemblyBuilder(new AssemblyName("DepFramework"), coreAsm);
        var depMod = depBuilder.DefineDynamicModule("DepFramework");
        var frameworkDef = depMod.DefineType("DepMod.FrameworkDef", TypeAttributes.Public | TypeAttributes.Class,
            builtDef);
        frameworkDef.DefineField("frameworkPower", typeof(int), FieldAttributes.Public);
        frameworkDef.DefineField("linkedThing", builtThing, FieldAttributes.Public);
        frameworkDef.CreateType();
        depBuilder.Save(depPath);

        var modBuilder = new PersistedAssemblyBuilder(new AssemblyName("ContentPack"), coreAsm);
        var packMod = modBuilder.DefineDynamicModule("ContentPack");
        var packDef = packMod.DefineType("PackMod.PackDef", TypeAttributes.Public | TypeAttributes.Class, builtDef);
        packDef.CreateType();
        modBuilder.Save(modPath);
    }
}