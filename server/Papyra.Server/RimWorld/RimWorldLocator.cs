using System.Text.RegularExpressions;

namespace Papyra.Server.RimWorld;

public sealed record RimWorldEnvironment(
    string RimWorldRoot,
    string BaseAssemblyPath,
    string? GameVersion,
    IReadOnlyList<string> ModAssemblyPaths);

public static partial class RimWorldLocator {
    private static readonly HashSet<string> SkippedLibraryNames = new(StringComparer.OrdinalIgnoreCase) {
        "0Harmony.dll",
        "HarmonyMod.dll",
        "Mono.Cecil.dll",
        "MonoMod.Common.dll",
        "Newtonsoft.Json.dll"
    };

    public static RimWorldEnvironment? Discover(string? configuredRimWorldPath, string? workspaceRoot) {
        var baseAssembly = FindBaseAssembly(configuredRimWorldPath, out var rimWorldRoot);
        if (baseAssembly is null || rimWorldRoot is null) {
            return null;
        }

        var gameVersion = ReadMajorMinorVersion(rimWorldRoot);
        var modAssemblies = workspaceRoot is not null
            ? FindWorkspaceModAssemblies(workspaceRoot, gameVersion)
            : [];

        return new RimWorldEnvironment(rimWorldRoot, baseAssembly, gameVersion, modAssemblies);
    }

    private static string? FindBaseAssembly(string? configuredPath, out string? rimWorldRoot) {
        rimWorldRoot = null;

        if (!string.IsNullOrWhiteSpace(configuredPath)) {
            var resolved = ResolveBaseAssemblyFromCandidate(configuredPath, out rimWorldRoot);
            if (resolved is not null) return resolved;
        }

        foreach (var candidateRoot in GetDefaultInstallCandidates()) {
            var resolved = ResolveBaseAssemblyFromCandidate(candidateRoot, out rimWorldRoot);
            if (resolved is not null) return resolved;
        }

        return null;
    }

    private static IReadOnlyList<string> FindWorkspaceModAssemblies(string workspaceRoot, string? gameMajorMinor) {
        if (!Directory.Exists(workspaceRoot)) return [];

        var results = new List<string>();
        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectFromDir(string assembliesDir) {
            if (!Directory.Exists(assembliesDir)) return;
            foreach (var dll in Directory.EnumerateFiles(assembliesDir, "*.dll", SearchOption.TopDirectoryOnly)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) {
                var fileName = Path.GetFileName(dll);
                if (IsSkippedLibrary(fileName)) continue;
                if (seenFileNames.Add(fileName)) {
                    results.Add(dll);
                }
            }
        }

        // 1. Version-specific Assemblies/ (matching game version if present, else highest x.y version dir)
        var versionedAssembliesDir = FindBestVersionedSubdir(workspaceRoot, gameMajorMinor, "Assemblies", "*.dll");
        if (versionedAssembliesDir is not null) {
            CollectFromDir(versionedAssembliesDir);
        }

        // 2. Cross-version root Assemblies/ and Common/Assemblies/
        CollectFromDir(Path.Combine(workspaceRoot, "Assemblies"));
        CollectFromDir(Path.Combine(workspaceRoot, "Common", "Assemblies"));

        return results;
    }

    internal static string? FindBestVersionedSubdir(
        string workspaceRoot,
        string? gameMajorMinor,
        string subDirName,
        string? requiredFilePattern = null) {
        bool IsValidDir(string dir) =>
            Directory.Exists(dir) &&
            (requiredFilePattern is null || Directory.EnumerateFiles(dir, requiredFilePattern).Any());

        if (!string.IsNullOrWhiteSpace(gameMajorMinor)) {
            var exact = Path.Combine(workspaceRoot, gameMajorMinor, subDirName);
            if (IsValidDir(exact)) return exact;
        }

        return Directory.EnumerateDirectories(workspaceRoot)
            .Select(dir => (Name: Path.GetFileName(dir), SubDir: Path.Combine(dir, subDirName)))
            .Where(x => VersionFolderRegex().IsMatch(x.Name) && Version.TryParse(x.Name, out _) && IsValidDir(x.SubDir))
            .OrderByDescending(x => Version.Parse(x.Name))
            .Select(x => x.SubDir)
            .FirstOrDefault();
    }

    private static string? ResolveBaseAssemblyFromCandidate(string path, out string? rimWorldRoot) {
        rimWorldRoot = null;
        if (File.Exists(path) &&
            Path.GetFileName(path).Equals("Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase)) {
            rimWorldRoot = InferRimWorldRoot(Path.GetDirectoryName(path)!);
            return path;
        }

        if (!Directory.Exists(path)) return null;

        var directDll = Path.Combine(path, "Assembly-CSharp.dll");
        if (File.Exists(directDll)) {
            rimWorldRoot = InferRimWorldRoot(path);
            return directDll;
        }

        string[] relativeCandidates = [
            Path.Combine("RimWorld.app", "Contents", "MacOS", "Assembly-CSharp.dll"),
            Path.Combine("Contents", "MacOS", "Assembly-CSharp.dll"),
            Path.Combine("RimWorldMac.app", "Contents", "Resources", "Data", "Managed", "Assembly-CSharp.dll"),
            Path.Combine("RimWorldWin64_Data", "Managed", "Assembly-CSharp.dll"),
            Path.Combine("RimWorldLinux_Data", "Managed", "Assembly-CSharp.dll"),
            Path.Combine("Data", "Managed", "Assembly-CSharp.dll")
        ];

        foreach (var rel in relativeCandidates) {
            var full = Path.Combine(path, rel);
            if (File.Exists(full)) {
                rimWorldRoot = InferRimWorldRoot(Path.GetDirectoryName(full)!, fallback: path);
                return full;
            }
        }

        return null;
    }

    private static string InferRimWorldRoot(string assemblyDir, string? fallback = null) {
        var dir = new DirectoryInfo(assemblyDir);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent) {
            if (File.Exists(Path.Combine(dir.FullName, "Version.txt")) ||
                Directory.Exists(Path.Combine(dir.FullName, "Data", "Core"))) {
                return dir.FullName;
            }
        }

        return fallback ?? assemblyDir;
    }

    private static string? ReadMajorMinorVersion(string rimWorldRoot) {
        var versionFile = Path.Combine(rimWorldRoot, "Version.txt");
        if (!File.Exists(versionFile)) return null;

        var text = File.ReadAllText(versionFile).Trim();
        var match = MajorMinorRegex().Match(text);
        return match.Success ? match.Value : null;
    }

    private static IEnumerable<string> GetDefaultInstallCandidates() {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS()) {
            yield return Path.Combine(home, "Library", "Application Support", "Steam", "steamapps", "common",
                "RimWorld");
        } else if (OperatingSystem.IsWindows()) {
            yield return @"C:\Program Files (x86)\Steam\steamapps\common\RimWorld";
            yield return @"C:\Program Files\Steam\steamapps\common\RimWorld";
        } else if (OperatingSystem.IsLinux()) {
            yield return Path.Combine(home, ".local", "share", "Steam", "steamapps", "common", "RimWorld");
            yield return Path.Combine(home, ".steam", "steam", "steamapps", "common", "RimWorld");
        }
    }

    private static bool IsSkippedLibrary(string fileName) =>
        SkippedLibraryNames.Contains(fileName) ||
        fileName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        fileName.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase) ||
        fileName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\d+\.\d+$")]
    private static partial Regex VersionFolderRegex();

    [GeneratedRegex(@"^\d+\.\d+")]
    private static partial Regex MajorMinorRegex();
}