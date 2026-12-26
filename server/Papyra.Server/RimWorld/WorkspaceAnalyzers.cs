using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Papyra.Server.Analysis;
using Papyra.Server.Xml;

namespace Papyra.Server.RimWorld;

public sealed record ScopedAnalyzer(
    string NormalizedDirectoryPrefix,
    DocumentAnalyzer Analyzer);

public sealed class WorkspaceAnalyzers : IDisposable {
    private readonly IReadOnlyList<IDisposable> _ownedResources;
    private readonly IReadOnlyList<string> _rootDefDirPrefixes;

    public DocumentAnalyzer RootAnalyzer { get; }
    public IReadOnlyList<ScopedAnalyzer> Scopes { get; }
    public IReadOnlyList<string> WatchedAssemblyPaths { get; }

    public WorkspaceAnalyzers(
        DocumentAnalyzer rootAnalyzer,
        IReadOnlyList<ScopedAnalyzer>? scopes = null,
        IReadOnlyList<string>? watchedAssemblyPaths = null,
        IReadOnlyList<IDisposable>? ownedResources = null,
        IReadOnlyList<string>? rootDefDirPrefixes = null) {
        RootAnalyzer = rootAnalyzer;
        Scopes = scopes ?? [];
        WatchedAssemblyPaths = watchedAssemblyPaths ?? [];
        _ownedResources = ownedResources ?? [];
        _rootDefDirPrefixes = rootDefDirPrefixes ?? [];
    }

    public static WorkspaceAnalyzers Load(
        RimWorldEnvironment baseEnv,
        string? workspaceRoot,
        PapyraConfig config,
        AnalyzerOptions? options = null,
        TextWriter? log = null) {
        var (rootPlan, scopePlans, watchedAssemblies) = BuildPlans(baseEnv, config);
        // Share Assembly-CSharp.dll bytes across scopes to save N*15MB without layering schema/index caches (~20ms/scope).
        var sharedBaseBytes = config.Scopes.Count > 0
            ? ImmutableCollectionsMarshal.AsImmutableArray(File.ReadAllBytes(baseEnv.BaseAssemblyPath))
            : (ImmutableArray<byte>?)null;
        var owned = new List<IDisposable>(1 + scopePlans.Count);

        try {
            var rootLoad = RimWorldSchemaLoader.LoadWithInheritance(
                rootPlan.Environment, workspaceRoot, out var rootInheritance, rootPlan.DependencyModDirs,
                sharedBaseAssemblyBytes: sharedBaseBytes);
            owned.Add(rootLoad);

            var rootAnalyzer = new DocumentAnalyzer(rootLoad.Schema, options, rootInheritance);

            if (log is not null) {
                var modNames = rootPlan.Environment.ModAssemblyPaths.Count > 0
                    ? string.Join(", ", rootPlan.Environment.ModAssemblyPaths.Select(Path.GetFileName))
                    : "none";
                var depDlls = rootPlan.Environment.DependencyAssemblyPaths ?? [];
                var depNames = depDlls.Count > 0
                    ? $", deps [{string.Join(", ", depDlls.Select(Path.GetFileName))}]"
                    : "";
                var xmlSource = rootInheritance.UsedVanillaCache ? "cached" : "parsed";
                log.WriteLine(
                    $"[Papyra] Indexed RimWorld {baseEnv.GameVersion ?? "unknown"}: " +
                    $"DLLs in {rootLoad.Elapsed.TotalMilliseconds:F0}ms ({rootLoad.VanillaDefCount} vanilla defs, {rootLoad.ModDefCount} mod defs [{modNames}]{depNames}, {rootLoad.IndexedTypeCount} lazy types); " +
                    $"XML in {rootInheritance.LoadElapsed.TotalMilliseconds:F0}ms ({rootInheritance.VanillaNamedDefCount} vanilla bases, {rootInheritance.VanillaDefCount} vanilla defNames [{xmlSource}]; {rootInheritance.ModNamedDefCount} mod bases, {rootInheritance.ModDefCount} mod defNames).");
            }

            var scopes = new List<ScopedAnalyzer>(scopePlans.Count);
            foreach (var plan in scopePlans) {
                var scopeLoad = RimWorldSchemaLoader.LoadWithInheritance(
                    plan.Environment, workspaceRoot, out var scopeInheritance, plan.DependencyModDirs,
                    plan.ExtraModDefDirs, sharedBaseBytes);
                owned.Add(scopeLoad);

                scopes.Add(new ScopedAnalyzer(
                    plan.Prefix,
                    new DocumentAnalyzer(scopeLoad.Schema, options, scopeInheritance)));

                log?.WriteLine(
                    $"[Papyra] Loaded scope '{plan.RelativePath}' in {scopeLoad.Elapsed.TotalMilliseconds:F0}ms " +
                    $"(+{plan.ScopeModDllCount} mod DLLs, +{plan.ScopeDepCount} dependencies).");
            }

            // Longest directory prefix first so nested scopes win during routing
            scopes.Sort((a, b) => b.NormalizedDirectoryPrefix.Length.CompareTo(a.NormalizedDirectoryPrefix.Length));

            var rootDefPrefixes = workspaceRoot is not null
                ? RimWorldLocator.FindModDefDirs(workspaceRoot, baseEnv.GameVersion)
                    .Select(PapyraConfig.EnsureTrailingSeparator)
                    .ToArray()
                : [];

            return new WorkspaceAnalyzers(rootAnalyzer, scopes, watchedAssemblies, owned, rootDefPrefixes);
        } catch {
            foreach (var res in owned) res.Dispose();
            throw;
        }
    }

    // DLL-only rebuilds reuse existing DefInheritanceIndex instances to avoid re-parsing unchanged XML.
    public static WorkspaceAnalyzers ReloadSchemasOnly(
        RimWorldEnvironment baseEnv,
        PapyraConfig config,
        WorkspaceAnalyzers previous,
        TextWriter? log = null) {
        var (rootPlan, scopePlans, watchedAssemblies) = BuildPlans(baseEnv, config);
        var sharedBaseBytes = scopePlans.Count > 0
            ? ImmutableCollectionsMarshal.AsImmutableArray(File.ReadAllBytes(baseEnv.BaseAssemblyPath))
            : (ImmutableArray<byte>?)null;
        var prevScopesByPrefix = previous.Scopes.ToDictionary(
            s => s.NormalizedDirectoryPrefix, s => s.Analyzer, StringComparer.OrdinalIgnoreCase);
        var owned = new List<IDisposable>(1 + scopePlans.Count);

        try {
            var rootLoad = RimWorldSchemaLoader.Load(rootPlan.Environment, sharedBaseBytes);
            owned.Add(rootLoad);

            var rootAnalyzer = new DocumentAnalyzer(
                rootLoad.Schema, previous.RootAnalyzer.Options, previous.RootAnalyzer.InheritanceIndex);

            var scopes = new List<ScopedAnalyzer>(scopePlans.Count);
            foreach (var plan in scopePlans) {
                var scopeLoad = RimWorldSchemaLoader.Load(plan.Environment, sharedBaseBytes);
                owned.Add(scopeLoad);

                var existingIndex = prevScopesByPrefix.TryGetValue(plan.Prefix, out var prevScope)
                    ? prevScope.InheritanceIndex
                    : previous.RootAnalyzer.InheritanceIndex;
                scopes.Add(new ScopedAnalyzer(
                    plan.Prefix,
                    new DocumentAnalyzer(scopeLoad.Schema, previous.RootAnalyzer.Options, existingIndex)));
            }

            scopes.Sort((a, b) => b.NormalizedDirectoryPrefix.Length.CompareTo(a.NormalizedDirectoryPrefix.Length));

            log?.WriteLine(
                $"[Papyra] Hot-reloaded DLL schemas in {rootLoad.Elapsed.TotalMilliseconds:F0}ms " +
                $"({rootLoad.ModDefCount} root mod defs, {scopes.Count} scopes).");

            return new WorkspaceAnalyzers(rootAnalyzer, scopes, watchedAssemblies, owned, previous._rootDefDirPrefixes);
        } catch {
            foreach (var res in owned) res.Dispose();
            throw;
        }
    }

    public static IReadOnlyList<string> CollectCandidateAssemblies(RimWorldEnvironment baseEnv, PapyraConfig config) =>
        BuildPlans(baseEnv, config).WatchedAssemblies;

    public DocumentAnalyzer GetAnalyzerForPath(string? localPath) {
        if (localPath is not null && Scopes.Count > 0) {
            var full = Path.GetFullPath(localPath);
            foreach (var scope in Scopes) {
                if (full.StartsWith(scope.NormalizedDirectoryPrefix, StringComparison.OrdinalIgnoreCase)) {
                    return scope.Analyzer;
                }
            }
        }

        return RootAnalyzer;
    }

    public DocumentAnalyzer GetAnalyzerForUri(string uri) =>
        GetAnalyzerForPath(DefInheritanceIndex.TryUriToLocalPath(uri));

    public bool UpdateDocument(string uri, XmlDocument document) =>
        ApplyDocumentMutation(uri, index => index.UpdateDocument(uri, document));

    public bool RemoveDocument(string uri) =>
        ApplyDocumentMutation(uri, index => index.RemoveDocument(uri));

    public void SetOptions(AnalyzerOptions options) {
        RootAnalyzer.Options = options;
        foreach (var scope in Scopes) scope.Analyzer.Options = options;
    }

    public void Dispose() {
        foreach (var resource in _ownedResources) resource.Dispose();
    }

    private bool ApplyDocumentMutation(string uri, Func<DefInheritanceIndex, bool> mutate) {
        if (Scopes.Count == 0) return mutate(RootAnalyzer.InheritanceIndex);

        var localPath = DefInheritanceIndex.TryUriToLocalPath(uri);
        if (localPath is null) return mutate(RootAnalyzer.InheritanceIndex);

        var full = Path.GetFullPath(localPath);
        var matchedScope = FindMostSpecificScope(full);

        if (matchedScope is null) {
            var changed = mutate(RootAnalyzer.InheritanceIndex);
            foreach (var scope in Scopes) {
                if (mutate(scope.Analyzer.InheritanceIndex)) changed = true;
            }

            return changed;
        }

        // Propagate to the matched scope and any child scopes nested under it
        var anyChanged = false;
        foreach (var scope in Scopes) {
            if (scope.NormalizedDirectoryPrefix.StartsWith(
                    matchedScope.NormalizedDirectoryPrefix, StringComparison.OrdinalIgnoreCase)) {
                if (mutate(scope.Analyzer.InheritanceIndex)) anyChanged = true;
            }
        }

        // If the scope lives inside a root Defs/ directory, RootAnalyzer also indexed this file
        if (IsInsideRootDefDirs(full) && mutate(RootAnalyzer.InheritanceIndex)) anyChanged = true;
        return anyChanged;
    }

    private ScopedAnalyzer? FindMostSpecificScope(string fullPath) {
        foreach (var scope in Scopes) {
            if (fullPath.StartsWith(scope.NormalizedDirectoryPrefix, StringComparison.OrdinalIgnoreCase)) {
                return scope;
            }
        }

        return null;
    }

    private bool IsInsideRootDefDirs(string fullPath) {
        foreach (var prefix in _rootDefDirPrefixes) {
            if (fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private sealed record RootPlan(
        RimWorldEnvironment Environment,
        IReadOnlyList<string> DependencyModDirs);

    private sealed record ScopePlan(
        string RelativePath,
        string Prefix,
        RimWorldEnvironment Environment,
        IReadOnlyList<string> DependencyModDirs,
        IReadOnlyList<string> ExtraModDefDirs,
        int ScopeModDllCount,
        int ScopeDepCount);

    private static (RootPlan Root, List<ScopePlan> Scopes, List<string> WatchedAssemblies) BuildPlans(
        RimWorldEnvironment baseEnv, PapyraConfig config) {
        var watched = new List<string>();
        var seenWatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Track(IEnumerable<string> paths) {
            foreach (var p in paths) {
                var full = Path.GetFullPath(p);
                if (seenWatched.Add(full)) watched.Add(full);
            }
        }

        var (rootDepDlls, rootDepModDirs) = ResolveDependencies(config.Dependencies, baseEnv.GameVersion);
        var rootEnv = baseEnv with { DependencyAssemblyPaths = rootDepDlls };
        Track(rootEnv.ModAssemblyPaths);
        Track(rootDepDlls);

        // Sort scopes ascending by directory prefix so parent scopes precede nested child scopes
        var orderedScopes = config.Scopes
            .Select(s => (Config: s, Prefix: PapyraConfig.EnsureTrailingSeparator(s.FullDirectoryPath)))
            .OrderBy(s => s.Prefix.Length)
            .ThenBy(s => s.Prefix, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var scopePlans = new List<ScopePlan>(orderedScopes.Count);
        foreach (var (scopeCfg, prefix) in orderedScopes) {
            var ancestors = orderedScopes
                .Where(other => other.Prefix.Length < prefix.Length &&
                                prefix.StartsWith(other.Prefix, StringComparison.OrdinalIgnoreCase))
                .Select(other => other.Config)
                .ToList();

            var combinedDeps = new List<DependencySpec>(config.Dependencies);
            var combinedModDlls = new List<string>(baseEnv.ModAssemblyPaths);
            var extraModDefDirs = new List<string>();

            foreach (var ancestor in ancestors) {
                combinedDeps.AddRange(ancestor.Dependencies);
                combinedModDlls.AddRange(
                    RimWorldLocator.FindModAssembliesInDir(ancestor.FullDirectoryPath, baseEnv.GameVersion));
                extraModDefDirs.AddRange(
                    RimWorldLocator.FindModDefDirs(ancestor.FullDirectoryPath, baseEnv.GameVersion));
            }

            combinedDeps.AddRange(scopeCfg.Dependencies);
            var scopeOwnDlls = RimWorldLocator.FindModAssembliesInDir(scopeCfg.FullDirectoryPath, baseEnv.GameVersion);
            combinedModDlls.AddRange(scopeOwnDlls);
            extraModDefDirs.AddRange(RimWorldLocator.FindModDefDirs(scopeCfg.FullDirectoryPath, baseEnv.GameVersion));

            var (scopeDepDlls, scopeDepModDirs) = ResolveDependencies(combinedDeps, baseEnv.GameVersion);
            Track(scopeOwnDlls);
            Track(scopeDepDlls);

            var scopeEnv = baseEnv with {
                ModAssemblyPaths = combinedModDlls,
                DependencyAssemblyPaths = scopeDepDlls
            };
            scopePlans.Add(new ScopePlan(
                scopeCfg.RelativePath,
                prefix,
                scopeEnv,
                scopeDepModDirs,
                extraModDefDirs,
                scopeOwnDlls.Count,
                scopeCfg.Dependencies.Count));
        }

        return (new RootPlan(rootEnv, rootDepModDirs), scopePlans, watched);
    }

    private static (List<string> DllPaths, List<string> ModDirs) ResolveDependencies(
        IReadOnlyList<DependencySpec> dependencies, string? gameVersion) {
        var dllPaths = new List<string>();
        var modDirs = new List<string>();
        var seenDlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dep in dependencies) {
            if (dep.IsDll) {
                if (seenDlls.Add(dep.FullPath)) dllPaths.Add(dep.FullPath);
            } else if (seenDirs.Add(dep.FullPath)) {
                modDirs.Add(dep.FullPath);
                foreach (var dll in RimWorldLocator.FindModAssembliesInDir(dep.FullPath, gameVersion)) {
                    if (seenDlls.Add(dll)) dllPaths.Add(dll);
                }
            }
        }

        return (dllPaths, modDirs);
    }
}