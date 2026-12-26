using Papyra.Server.Analysis;
using Papyra.Server.RimWorld;
using Papyra.Server.Xml;

namespace Papyra.Server.Cli;

internal sealed record CheckOptions(
    IReadOnlyList<string> Targets,
    string? WorkspaceRoot,
    string? RimWorldPath,
    bool Strict);

public sealed record CheckSummary(
    int CheckedFiles,
    int Errors,
    int Warnings,
    int Hints,
    int ExitCode);

// RimWorld semantic linter ("enhanced xmllint"): skips XML syntax validation (delegated to xmllint),
// exits 1 on Error/Warning to match in-game red/yellow logs, and prints Hints with exit 0 under --strict.
public static class CliRunner {
    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase) {
        ".git", ".vs", ".vscode", ".idea", "bin", "obj", "node_modules", "Source", "Languages"
    };

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr) {
        if (args.Length == 0) {
            WriteUsage(stdout);
            return 0;
        }

        switch (args[0]) {
            case "-h":
            case "--help":
            case "help":
                WriteUsage(stdout);
                return 0;
            case "-v":
            case "--version":
                stdout.WriteLine($"papyra {LspServer.ServerVersion}");
                return 0;
            case "check":
                return RunCheckCommand(args[1..], stdout, stderr);
            default:
                stderr.WriteLine($"Unknown command '{args[0]}'.");
                WriteUsage(stderr);
                return 2;
        }
    }

    internal static CheckOptions? ParseCheckArgs(string[] args, TextWriter stderr, out bool showHelp) {
        showHelp = false;
        var targets = new List<string>();
        string? workspace = null;
        string? rimworld = null;
        var strict = false;

        for (var i = 0; i < args.Length; i++) {
            var arg = args[i];
            switch (arg) {
                case "-h":
                case "--help":
                    showHelp = true;
                    return null;
                case "--strict":
                    strict = true;
                    break;
                case "--workspace":
                case "-w":
                    if (i + 1 >= args.Length) {
                        stderr.WriteLine($"Missing value for '{arg}'.");
                        return null;
                    }

                    workspace = args[++i];
                    break;
                case "--rimworld":
                case "-r":
                    if (i + 1 >= args.Length) {
                        stderr.WriteLine($"Missing value for '{arg}'.");
                        return null;
                    }

                    rimworld = args[++i];
                    break;
                default:
                    if (arg.StartsWith('-')) {
                        stderr.WriteLine($"Unknown option '{arg}'.");
                        return null;
                    }

                    targets.Add(arg);
                    break;
            }
        }

        if (targets.Count == 0) targets.Add(".");
        return new CheckOptions(targets, workspace, rimworld, strict);
    }

    private static int RunCheckCommand(string[] args, TextWriter stdout, TextWriter stderr) {
        var options = ParseCheckArgs(args, stderr, out var showHelp);
        if (showHelp) {
            WriteUsage(stdout);
            return 0;
        }

        if (options is null) return 2;

        if (!string.IsNullOrWhiteSpace(options.WorkspaceRoot) && !Directory.Exists(options.WorkspaceRoot)) {
            stderr.WriteLine($"Workspace directory not found: '{options.WorkspaceRoot}'.");
            return 2;
        }

        if (!TryCollectFiles(options.Targets, stderr, out var files)) return 2;

        var workspaceRoot = ResolveWorkspaceRoot(options.WorkspaceRoot, options.Targets);
        var config = PapyraConfig.Load(workspaceRoot, out var configErrors);
        if (configErrors.Count > 0) {
            foreach (var err in configErrors) stderr.WriteLine(err);
            return 2;
        }

        var env = RimWorldLocator.Discover(options.RimWorldPath, workspaceRoot);
        if (env is null) {
            stderr.WriteLine(string.IsNullOrWhiteSpace(options.RimWorldPath)
                ? "RimWorld installation not found. Pass --rimworld <path> to specify it."
                : $"RimWorld installation not found at '{options.RimWorldPath}'.");
            return 2;
        }

        var analyzerOptions = new AnalyzerOptions {
            RedundantDefaultSeverity = options.Strict ? DiagnosticSeverity.Hint : null
        };

        WorkspaceAnalyzers workspaces;
        try {
            workspaces = WorkspaceAnalyzers.Load(env, workspaceRoot, config, analyzerOptions);
        } catch (Exception ex) {
            stderr.WriteLine($"Failed to load RimWorld metadata: {ex.Message}");
            return 2;
        }

        using (workspaces) {
            var summary = CheckFiles(workspaces, files, Directory.GetCurrentDirectory(), stdout, stderr);
            return summary.ExitCode;
        }
    }

    internal static CheckSummary CheckFiles(
        DocumentAnalyzer analyzer,
        IReadOnlyList<string> files,
        string displayBaseDir,
        TextWriter stdout,
        TextWriter stderr) =>
        CheckFiles(new WorkspaceAnalyzers(analyzer), files, displayBaseDir, stdout, stderr);

    internal static CheckSummary CheckFiles(
        WorkspaceAnalyzers workspaces,
        IReadOnlyList<string> files,
        string displayBaseDir,
        TextWriter stdout,
        TextWriter stderr) {
        var includeHints = workspaces.RootAnalyzer.Options.RedundantDefaultSeverity is not null;
        var parsedDocs = new List<(string FilePath, DocumentAnalyzer Analyzer, XmlDocument Doc)>(files.Count);

        foreach (var file in files) {
            var analyzer = workspaces.GetAnalyzerForPath(file);
            var schema = analyzer.Schema;
            var uri = new Uri(Path.GetFullPath(file)).AbsoluteUri;
            if (analyzer.InheritanceIndex.TryGetModDocument(uri, out var preloaded)) {
                if (preloaded.Root is not null && schema.TryGetRoot(preloaded.Root.Name, out _)) {
                    parsedDocs.Add((file, analyzer, preloaded));
                }

                continue;
            }

            string text;
            try {
                text = File.ReadAllText(file);
            } catch (Exception ex) {
                stderr.WriteLine($"Failed to read '{file}': {ex.Message}");
                return new CheckSummary(0, 0, 0, 0, ExitCode: 2);
            }

            var doc = XmlParser.Parse(text);
            if (doc.Root is null || !schema.TryGetRoot(doc.Root.Name, out _)) continue;

            if (doc.Root.Name == schema.RootElementName) {
                workspaces.UpdateDocument(uri, doc);
            }

            parsedDocs.Add((file, analyzer, doc));
        }

        var errors = 0;
        var warnings = 0;
        var hints = 0;

        foreach (var (file, analyzer, doc) in parsedDocs) {
            var displayPath = FormatDisplayPath(file, displayBaseDir);
            foreach (var diag in analyzer.Diagnose(doc)) {
                switch (diag.Severity) {
                    case DiagnosticSeverity.Error: errors++; break;
                    case DiagnosticSeverity.Warning: warnings++; break;
                    default: hints++; break;
                }

                var pos = doc.Source.GetPosition(diag.Span.Start);
                stdout.WriteLine(
                    $"{displayPath}:{pos.Line + 1}:{pos.Character + 1}: {FormatSeverity(diag.Severity)} {diag.Code}: {diag.Message}");
            }
        }

        var checkedFiles = parsedDocs.Count;
        var summaryLine = includeHints
            ? $"Checked {checkedFiles} {(checkedFiles == 1 ? "file" : "files")}: {CountWord(errors, "error")}, {CountWord(warnings, "warning")}, {CountWord(hints, "hint")}"
            : $"Checked {checkedFiles} {(checkedFiles == 1 ? "file" : "files")}: {CountWord(errors, "error")}, {CountWord(warnings, "warning")}";
        stdout.WriteLine(summaryLine);

        var exitCode = errors > 0 || warnings > 0 ? 1 : 0;
        return new CheckSummary(checkedFiles, errors, warnings, hints, exitCode);
    }

    internal static string ResolveWorkspaceRoot(string? explicitWorkspace, IReadOnlyList<string> targets) {
        if (!string.IsNullOrWhiteSpace(explicitWorkspace)) return Path.GetFullPath(explicitWorkspace);

        foreach (var target in targets) {
            var full = Path.GetFullPath(target);
            var startDir = File.Exists(full) ? Path.GetDirectoryName(full) : full;
            if (startDir is not null && FindNearestModRoot(startDir) is { } found) return found;
        }

        var cwd = Directory.GetCurrentDirectory();
        return FindNearestModRoot(cwd) ?? cwd;
    }

    private static string? FindNearestModRoot(string startDir) {
        var dir = new DirectoryInfo(startDir);
        while (dir is not null) {
            if (File.Exists(Path.Combine(dir.FullName, "About", "About.xml"))) return dir.FullName;
            dir = dir.Parent;
        }

        return null;
    }

    internal static bool TryCollectFiles(IReadOnlyList<string> targets, TextWriter stderr, out List<string> files) {
        files = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var target in targets) {
            var full = Path.GetFullPath(target);
            if (File.Exists(full)) {
                if (seen.Add(full)) files.Add(full);
            } else if (Directory.Exists(full)) {
                CollectXmlFilesInDirectory(full, seen, files);
            } else {
                stderr.WriteLine($"Path not found: '{target}'.");
                return false;
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return true;
    }

    // Intentionally scans all non-ignored subdirs without multi-version filtering until real demand warrants it.
    private static void CollectXmlFilesInDirectory(string rootDir, HashSet<string> seen, List<string> results) {
        var pending = new Stack<string>();
        pending.Push(rootDir);

        while (pending.Count > 0) {
            var dir = pending.Pop();
            IEnumerable<string> entries;
            try {
                entries = Directory.EnumerateFileSystemEntries(dir);
            } catch {
                continue;
            }

            foreach (var entry in entries) {
                if (Directory.Exists(entry)) {
                    var name = Path.GetFileName(entry);
                    if (!SkippedDirectoryNames.Contains(name)) pending.Push(entry);
                } else if (entry.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && seen.Add(entry)) {
                    results.Add(entry);
                }
            }
        }
    }

    private static string FormatDisplayPath(string filePath, string baseDir) {
        var fullFile = Path.GetFullPath(filePath);
        var fullBase = Path.GetFullPath(baseDir);
        var rel = Path.GetRelativePath(fullBase, fullFile);
        return rel.StartsWith("..", StringComparison.Ordinal) ? fullFile : rel;
    }

    private static string FormatSeverity(DiagnosticSeverity severity) => severity switch {
        DiagnosticSeverity.Error => "error",
        DiagnosticSeverity.Warning => "warning",
        DiagnosticSeverity.Information => "info",
        _ => "hint"
    };

    private static string CountWord(int count, string singular) =>
        count == 1 ? $"1 {singular}" : $"{count} {singular}s";

    private static void WriteUsage(TextWriter writer) {
        writer.WriteLine("Usage: papyra check [paths...] [options]");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  -w, --workspace <dir>   Mod workspace root (auto-detected via About/About.xml)");
        writer.WriteLine("  -r, --rimworld <path>   RimWorld installation directory or Assembly-CSharp.dll");
        writer.WriteLine("      --strict            Also report hint diagnostics (e.g. redundant default values)");
        writer.WriteLine("  -v, --version           Print version");
        writer.WriteLine("  -h, --help              Show this help");
    }
}