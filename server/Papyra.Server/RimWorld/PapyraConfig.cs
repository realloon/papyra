using System.Text.Json;

namespace Papyra.Server.RimWorld;

public sealed record DependencySpec(string FullPath, bool IsDll);

public sealed record ScopeConfig(
    string RelativePath,
    string FullDirectoryPath,
    IReadOnlyList<DependencySpec> Dependencies);

// Explicit project-level dependencies (.dll for schema-only, mod dir for schema + read-only Defs).
// Intentionally avoids inferring dependencies from About.xml <loadAfter>/<modDependencies> or LoadFolders.xml.
public sealed record PapyraConfig(
    IReadOnlyList<DependencySpec> Dependencies,
    IReadOnlyList<ScopeConfig> Scopes) {
    public const string FileName = ".papyra.json";
    public static PapyraConfig Empty { get; } = new([], []);

    public static PapyraConfig Load(string? workspaceRoot, out List<string> errors) =>
        Load(workspaceRoot, out errors, out _);

    // Fatal syntax/read errors preserve the running LSP workspace during live edits, whereas CLI fails fast.
    public static PapyraConfig Load(string? workspaceRoot, out List<string> errors, out bool hasFatalError) {
        errors = [];
        hasFatalError = false;
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return Empty;

        var normalizedRoot = NormalizePath(workspaceRoot);
        var configPath = Path.Combine(normalizedRoot, FileName);
        if (!File.Exists(configPath)) return Empty;

        string jsonText;
        try {
            jsonText = File.ReadAllText(configPath);
        } catch (Exception ex) {
            errors.Add($"Failed to read '{configPath}': {ex.Message}");
            hasFatalError = true;
            return Empty;
        }

        JsonDocument doc;
        try {
            doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        } catch (JsonException ex) {
            errors.Add($"Invalid JSON in '{configPath}': {ex.Message}");
            hasFatalError = true;
            return Empty;
        }

        using (doc) {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) {
                errors.Add($"Expected top-level JSON object in '{configPath}'.");
                hasFatalError = true;
                return Empty;
            }

            var rootDeps = doc.RootElement.TryGetProperty("dependencies", out var depsEl)
                ? ParseDependencyArray(depsEl, normalizedRoot, "dependencies", errors)
                : [];
            var scopes = ParseScopes(doc.RootElement, normalizedRoot, errors);
            return new PapyraConfig(rootDeps, scopes);
        }
    }

    private static List<DependencySpec> ParseDependencyArray(
        JsonElement depsEl, string workspaceRoot, string contextLabel, List<string> errors) {
        var results = new List<DependencySpec>();
        if (depsEl.ValueKind != JsonValueKind.Array) {
            errors.Add($"Expected '{contextLabel}' to be an array of paths in {FileName}.");
            return results;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in depsEl.EnumerateArray()) {
            if (item.ValueKind != JsonValueKind.String) {
                errors.Add($"Each entry in '{contextLabel}' must be a string path in {FileName}.");
                continue;
            }

            var raw = item.GetString()?.Trim() ?? "";
            if (raw.Length == 0) continue;

            var fullPath = ResolvePath(workspaceRoot, raw);
            if (!seen.Add(fullPath)) continue;

            if (File.Exists(fullPath)) {
                if (!fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) {
                    errors.Add($"Dependency file '{raw}' must be a .dll file or a mod directory.");
                    continue;
                }

                results.Add(new DependencySpec(fullPath, IsDll: true));
            } else if (Directory.Exists(fullPath)) {
                results.Add(new DependencySpec(fullPath, IsDll: false));
            } else {
                errors.Add($"Dependency path not found: '{raw}' (resolved to '{fullPath}').");
            }
        }

        return results;
    }

    private static List<ScopeConfig> ParseScopes(
        JsonElement root, string workspaceRoot, List<string> errors) {
        var results = new List<ScopeConfig>();
        if (!root.TryGetProperty("scopes", out var scopesEl)) return results;

        if (scopesEl.ValueKind != JsonValueKind.Object) {
            errors.Add($"Expected 'scopes' to be an object mapping relative folders in {FileName}.");
            return results;
        }

        var rootPrefix = EnsureTrailingSeparator(workspaceRoot);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in scopesEl.EnumerateObject()) {
            var relPath = prop.Name.Trim();
            if (relPath.Length == 0) continue;

            var scopeFullDir = ResolvePath(workspaceRoot, relPath);
            if (scopeFullDir.Equals(workspaceRoot, StringComparison.OrdinalIgnoreCase) ||
                !scopeFullDir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) {
                errors.Add($"Scope '{relPath}' must be a subdirectory inside the workspace.");
                continue;
            }

            if (!Directory.Exists(scopeFullDir)) {
                errors.Add($"Scope directory not found: '{relPath}' (resolved to '{scopeFullDir}').");
                continue;
            }

            if (!seen.Add(scopeFullDir)) continue;

            var scopeDeps = ParseDependencyArray(prop.Value, workspaceRoot, $"scopes.{relPath}", errors);
            results.Add(new ScopeConfig(relPath, scopeFullDir, scopeDeps));
        }

        return results;
    }

    internal static string EnsureTrailingSeparator(string normalizedDirPath) =>
        normalizedDirPath.EndsWith(Path.DirectorySeparatorChar) ||
        normalizedDirPath.EndsWith(Path.AltDirectorySeparatorChar)
            ? normalizedDirPath
            : normalizedDirPath + Path.DirectorySeparatorChar;

    private static string ResolvePath(string workspaceRoot, string rawPath) {
        if (rawPath == "~" || rawPath.StartsWith("~/", StringComparison.Ordinal) ||
            rawPath.StartsWith("~\\", StringComparison.Ordinal)) {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            rawPath = rawPath.Length == 1 ? home : Path.Combine(home, rawPath[2..]);
        }

        var combined = Path.IsPathRooted(rawPath) ? rawPath : Path.Combine(workspaceRoot, rawPath);
        return NormalizePath(combined);
    }

    private static string NormalizePath(string path) {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        return root is not null && full.Length > root.Length
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }
}