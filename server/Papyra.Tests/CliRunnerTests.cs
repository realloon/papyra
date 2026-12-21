using Papyra.Server.Analysis;
using Papyra.Server.Cli;
using Papyra.Server.RimWorld;
using Xunit;

namespace Papyra.Tests;

public sealed class CliRunnerTests : IDisposable {
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "papyra-cli-tests-" + Guid.NewGuid().ToString("N"));

    public CliRunnerTests() {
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
    public void ParsesCheckArgumentsAndRejectsInvalidUsage() {
        var stderr = new StringWriter();
        var parsed = CliRunner.ParseCheckArgs(
            ["Defs/Items.xml", "--workspace", "/mod", "-r", "/rw", "--strict"], stderr, out var showHelp);

        Assert.False(showHelp);
        Assert.NotNull(parsed);
        Assert.Equal(["Defs/Items.xml"], parsed.Targets);
        Assert.Equal("/mod", parsed.WorkspaceRoot);
        Assert.Equal("/rw", parsed.RimWorldPath);
        Assert.True(parsed.Strict);

        var defaultOpts = CliRunner.ParseCheckArgs([], new StringWriter(), out showHelp);
        Assert.False(showHelp);
        Assert.NotNull(defaultOpts);
        Assert.Equal(["."], defaultOpts.Targets);
        Assert.False(defaultOpts.Strict);

        Assert.Null(CliRunner.ParseCheckArgs(["--help"], new StringWriter(), out showHelp));
        Assert.True(showHelp);

        var missingValErr = new StringWriter();
        Assert.Null(CliRunner.ParseCheckArgs(["--workspace"], missingValErr, out _));
        Assert.Contains("Missing value", missingValErr.ToString());

        var badFlagErr = new StringWriter();
        Assert.Equal(2, CliRunner.Run(["check", "--bogus-flag"], new StringWriter(), badFlagErr));
        Assert.Contains("Unknown option", badFlagErr.ToString());

        // CliRunner.Run([]) prints usage instead of returning an error
        var bareOut = new StringWriter();
        Assert.Equal(0, CliRunner.Run([], bareOut, new StringWriter()));
        Assert.Contains("papyra check", bareOut.ToString());

        var versionOut = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["-v"], versionOut, new StringWriter()));
        Assert.StartsWith("papyra ", versionOut.ToString());
    }

    [Fact]
    public void CollectsXmlRecursivelyWhileSkippingIgnoredDirectories() {
        var defFile = WriteTempFile("Defs/Items.xml", "<Defs/>");
        var aboutFile = WriteTempFile("About/About.xml", "<ModMetaData/>");
        WriteTempFile("Languages/English/Keyed/Keys.xml", "<LanguageData/>");
        WriteTempFile("Source/MyMod.xml", "<Project/>");
        WriteTempFile(".git/config.xml", "<xml/>");
        WriteTempFile("bin/Debug/out.xml", "<xml/>");
        WriteTempFile("obj/temp.xml", "<xml/>");

        var stderr = new StringWriter();
        Assert.True(CliRunner.TryCollectFiles([_tempDir], stderr, out var files));
        Assert.Equal([aboutFile, defFile], files);

        var missingErr = new StringWriter();
        Assert.False(CliRunner.TryCollectFiles([Path.Combine(_tempDir, "DoesNotExist.xml")], missingErr, out _));
        Assert.Contains("Path not found", missingErr.ToString());
    }

    [Fact]
    public void RunsEndToEndCheckCommandAgainstSyntheticRimWorldAndMod() {
        var rimWorldDir = Path.Combine(_tempDir, "FakeRimWorld");
        var vanillaDll = Path.Combine(rimWorldDir, "Assembly-CSharp.dll");
        var modDir = Path.Combine(_tempDir, "SyntheticMod");
        var modDll = Path.Combine(modDir, "Assemblies", "SyntheticMod.dll");
        Directory.CreateDirectory(rimWorldDir);
        Directory.CreateDirectory(Path.GetDirectoryName(modDll)!);

        RimWorldLoaderTests.BuildSyntheticAssemblies(vanillaDll, modDll);
        File.WriteAllText(Path.Combine(rimWorldDir, "Version.txt"), "1.7.0");
        WriteTempFile("SyntheticMod/About/About.xml", "<ModMetaData><packageId>Test.Synth</packageId></ModMetaData>");
        WriteTempFile("SyntheticMod/Languages/English/Keyed/Keys.xml", "<LanguageData><K>V</K></LanguageData>");
        WriteTempFile("SyntheticMod/Defs/Valid.xml", """
                                                     <Defs>
                                                       <ThingDef>
                                                         <defName>Redundant_Thing</defName>
                                                         <overriddenText>BaseDefault</overriddenText>
                                                       </ThingDef>
                                                       <MyMod.SpecialDef>
                                                         <defName>Mod_Special</defName>
                                                         <modBaseField>hello</modBaseField>
                                                         <modChildField>42</modChildField>
                                                       </MyMod.SpecialDef>
                                                     </Defs>
                                                     """);

        // 1. Default run: 0 errors, 0 warnings, hints suppressed, exit 0; Languages/ skipped
        var defaultOut = new StringWriter();
        var defaultErr = new StringWriter();
        var defaultExit = CliRunner.Run(["check", modDir, "--rimworld", vanillaDll], defaultOut, defaultErr);
        Assert.Equal(0, defaultExit);
        Assert.Equal("", defaultErr.ToString());
        Assert.DoesNotContain("PAP020", defaultOut.ToString());
        Assert.Contains("Checked 1 file: 0 errors, 0 warnings", defaultOut.ToString());

        // 2. --strict run: prints PAP020 hint for overriddenText=BaseDefault, still exits 0
        var strictOut = new StringWriter();
        var strictExit = CliRunner.Run(["check", modDir, "--rimworld", vanillaDll, "--strict"], strictOut,
            new StringWriter());
        Assert.Equal(0, strictExit);
        Assert.Contains("hint PAP020", strictOut.ToString());
        Assert.Contains("Checked 1 file: 0 errors, 0 warnings, 1 hint", strictOut.ToString());

        // 3. Invalid field in Def triggers PAP011 and exit 1
        WriteTempFile("SyntheticMod/Defs/Broken.xml",
            "<Defs><MyMod.SpecialDef><defName>Bad</defName><notReal>1</notReal></MyMod.SpecialDef></Defs>");
        var brokenOut = new StringWriter();
        var brokenExit = CliRunner.Run(["check", modDir, "--rimworld", vanillaDll], brokenOut, new StringWriter());
        Assert.Equal(1, brokenExit);
        Assert.Contains("error PAP011", brokenOut.ToString());
        Assert.Contains("Checked 2 files: 1 error, 0 warnings", brokenOut.ToString());
    }

    [Fact]
    public void SuppressesHintsByDefaultAndPrintsHintsWithZeroExitInStrictMode() {
        var file = WriteTempFile("Defs/Items.xml", """
                                                   <Defs>
                                                     <ThingDef>
                                                       <defName>Redundant_Item</defName>
                                                       <stackLimit>1</stackLimit>
                                                     </ThingDef>
                                                   </Defs>
                                                   """);

        var schema = TestSchemas.CreateMultiRoot();

        // Default analyzer (RedundantDefaultSeverity = null): hints suppressed, exit 0
        var defaultOut = new StringWriter();
        var defaultAnalyzer = new DocumentAnalyzer(schema, new AnalyzerOptions { RedundantDefaultSeverity = null });
        var defaultSummary = CliRunner.CheckFiles(
            defaultAnalyzer, [file], _tempDir, defaultOut, new StringWriter());

        Assert.Equal(0, defaultSummary.ExitCode);
        Assert.Equal(1, defaultSummary.CheckedFiles);
        Assert.Equal(0, defaultSummary.Hints);
        Assert.DoesNotContain("PAP020", defaultOut.ToString());
        Assert.Contains("Checked 1 file: 0 errors, 0 warnings", defaultOut.ToString());

        // Strict analyzer (RedundantDefaultSeverity = Hint): prints PAP020 hint, still exits 0
        var strictOut = new StringWriter();
        var strictAnalyzer =
            new DocumentAnalyzer(schema, new AnalyzerOptions { RedundantDefaultSeverity = DiagnosticSeverity.Hint });
        var strictSummary = CliRunner.CheckFiles(
            strictAnalyzer, [file], _tempDir, strictOut, new StringWriter());

        Assert.Equal(0, strictSummary.ExitCode);
        Assert.Equal(1, strictSummary.Hints);
        Assert.Contains("hint PAP020", strictOut.ToString());
        Assert.Contains("Checked 1 file: 0 errors, 0 warnings, 1 hint", strictOut.ToString());
    }

    [Fact]
    public void ExitsOneOnWarningOrErrorAndResolvesCrossFileInheritanceRegardlessOfOrder() {
        // a.xml inherits from BaseInB defined in b.xml (alphabetically later)
        var fileA = WriteTempFile("a.xml", """
                                           <Defs>
                                             <ThingDef ParentName="BaseInB">
                                               <defName>Child_Item</defName>
                                               <stackLimit>50</stackLimit>
                                               <label>First</label>
                                               <label>Duplicate</label>
                                             </ThingDef>
                                           </Defs>
                                           """);
        var fileB = WriteTempFile("b.xml", """
                                           <Defs>
                                             <ThingDef Name="BaseInB" Abstract="True">
                                               <stackLimit>50</stackLimit>
                                             </ThingDef>
                                           </Defs>
                                           """);
        var langFile = WriteTempFile("Languages/English/Keyed/Keys.xml", "<LanguageData><Foo>Bar</Foo></LanguageData>");

        var schema = TestSchemas.CreateMultiRoot();
        var analyzer = new DocumentAnalyzer(
            schema,
            new AnalyzerOptions { RedundantDefaultSeverity = DiagnosticSeverity.Hint },
            new DefInheritanceIndex());

        var stdout = new StringWriter();
        var summary = CliRunner.CheckFiles(
            analyzer, [fileA, fileB, langFile], _tempDir, stdout, new StringWriter());

        // Warning (duplicate <label>) triggers exit 1; <LanguageData> is skipped from CheckedFiles count
        Assert.Equal(1, summary.ExitCode);
        Assert.Equal(2, summary.CheckedFiles);
        Assert.Equal(0, summary.Errors);
        Assert.Equal(1, summary.Warnings);
        // PAP021 proves cross-file inheritance from b.xml resolved before diagnosing a.xml
        Assert.Equal(1, summary.Hints);
        Assert.Contains("warning PAP012", stdout.ToString());
        Assert.Contains("hint PAP021", stdout.ToString());
    }

    [Fact]
    public void AutoDiscoversModRootAndRejectsInvalidExplicitPaths() {
        WriteTempFile("MyMod/About/About.xml", "<ModMetaData><packageId>Test.Mod</packageId></ModMetaData>");
        var nestedDef = WriteTempFile("MyMod/1.6/Defs/Weapon.xml", "<Defs/>");

        var resolvedRoot = CliRunner.ResolveWorkspaceRoot(null, [nestedDef]);
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempDir, "MyMod")), resolvedRoot);

        // Non-existent explicit --workspace exits 2
        var badWsErr = new StringWriter();
        Assert.Equal(2,
            CliRunner.Run(["check", nestedDef, "--workspace", Path.Combine(_tempDir, "NoSuchWorkspace")],
                new StringWriter(), badWsErr));
        Assert.Contains("Workspace directory not found", badWsErr.ToString());

        // Non-existent explicit --rimworld exits 2 (does not silently fall back to system RimWorld install)
        var badRwErr = new StringWriter();
        Assert.Equal(2,
            CliRunner.Run(["check", nestedDef, "--rimworld", Path.Combine(_tempDir, "NoSuchRimWorld")],
                new StringWriter(), badRwErr));
        Assert.Contains("RimWorld installation not found", badRwErr.ToString());
    }

    private string WriteTempFile(string relativePath, string content) {
        var full = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }
}