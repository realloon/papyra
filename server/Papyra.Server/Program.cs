using System.Text;
using Papyra.Server;
using Papyra.Server.Analysis;
using Papyra.Server.Protocol;
using Papyra.Server.RimWorld;
using Papyra.Server.Schema;

var transport = new JsonRpcTransport(
    Console.OpenStandardInput(),
    Console.OpenStandardOutput());

var emptyAnalyzer = new DocumentAnalyzer(SchemaRegistry.EmptyDefs());
var loadedResults = new List<RimWorldLoadResult>();
var lastModDllFingerprint = "";

DocumentAnalyzer CreateInitialAnalyzer(string? configuredRimWorldPath, string? workspaceRoot) {
    var env = RimWorldLocator.Discover(configuredRimWorldPath, workspaceRoot);
    if (env is null) {
        Console.Error.WriteLine("[Papyra] RimWorld installation not found. Set 'papyra.rimworldPath' in VS Code settings.");
        return emptyAnalyzer;
    }

    // Load DLL schema and XML inheritance index concurrently
    var schemaTask = Task.Run(() => RimWorldSchemaLoader.Load(env));
    DefInheritanceIndex inheritance;
    RimWorldLoadResult result;
    try {
        inheritance = DefInheritanceIndex.Load(env, workspaceRoot, deferModDefRefs: true);
    } catch {
        // Ensure schemaTask is observed and any loaded PEReader resources are disposed on failure
        try {
            schemaTask.GetAwaiter().GetResult().Dispose();
        } catch {
            // Suppress secondary exception so the primary failure propagates
        }
        throw;
    }

    result = schemaTask.GetAwaiter().GetResult();
    loadedResults.Add(result);
    lastModDllFingerprint = ComputeModDllFingerprint(env.ModAssemblyPaths);
    inheritance.AttachSchemaAndExtractModDefRefs(result.Schema);

    var modNames = env.ModAssemblyPaths.Count > 0
        ? string.Join(", ", env.ModAssemblyPaths.Select(Path.GetFileName))
        : "none";

    var xmlSource = inheritance.UsedVanillaCache ? "cached" : "parsed";
    Console.Error.WriteLine(
        $"[Papyra] Indexed RimWorld {env.GameVersion ?? "unknown"}: " +
        $"DLLs in {result.Elapsed.TotalMilliseconds:F0}ms ({result.VanillaDefCount} vanilla defs, {result.ModDefCount} mod defs [{modNames}], {result.IndexedTypeCount} lazy types); " +
        $"XML in {inheritance.LoadElapsed.TotalMilliseconds:F0}ms ({inheritance.VanillaNamedDefCount} vanilla bases, {inheritance.VanillaDefCount} vanilla defNames [{xmlSource}]; {inheritance.ModNamedDefCount} mod bases, {inheritance.ModDefCount} mod defNames).");

    return new DocumentAnalyzer(result.Schema, inheritanceIndex: inheritance);
}

SchemaRegistry? ReloadSchemaOnDllChange(string? configuredRimWorldPath, string? workspaceRoot) {
    // Brief settle delay so `dotnet build` finishes writing the DLL before we read it
    Thread.Sleep(250);

    var env = RimWorldLocator.Discover(configuredRimWorldPath, workspaceRoot);
    if (env is null) return null;

    var fingerprint = ComputeModDllFingerprint(env.ModAssemblyPaths);
    if (fingerprint == lastModDllFingerprint) {
        return null; // Coalesce duplicate watcher events for the same build
    }

    for (var attempt = 0; attempt < 2; attempt++) {
        try {
            var result = RimWorldSchemaLoader.Load(env);
            lastModDllFingerprint = ComputeModDllFingerprint(env.ModAssemblyPaths);

            // Dispose previous load results now that the new schema is ready
            foreach (var old in loadedResults) {
                old.Dispose();
            }
            loadedResults.Clear();
            loadedResults.Add(result);

            var modNames = env.ModAssemblyPaths.Count > 0
                ? string.Join(", ", env.ModAssemblyPaths.Select(Path.GetFileName))
                : "none";

            Console.Error.WriteLine(
                $"[Papyra] Hot-reloaded DLLs in {result.Elapsed.TotalMilliseconds:F0}ms: " +
                $"{result.VanillaDefCount} vanilla defs, {result.ModDefCount} mod defs [{modNames}].");

            return result.Schema;
        } catch (Exception ex) when (attempt == 0) {
            Console.Error.WriteLine($"[Papyra] Mod DLL reload retry after transient error: {ex.Message}");
            Thread.Sleep(250);
        } catch (Exception ex) {
            Console.Error.WriteLine($"[Papyra] Mod DLL reload failed, keeping previous schema: {ex.Message}");
            return null;
        }
    }

    return null;
}

static string ComputeModDllFingerprint(IReadOnlyList<string> modAssemblyPaths) {
    var sb = new StringBuilder();
    foreach (var path in modAssemblyPaths) {
        try {
            var info = new FileInfo(path);
            sb.Append(path)
                .Append('|')
                .Append(info.Exists ? info.Length : -1)
                .Append('|')
                .Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0)
                .Append(';');
        } catch {
            sb.Append(path).Append("|err;");
        }
    }
    return sb.ToString();
}

var server = new LspServer(transport, emptyAnalyzer, CreateInitialAnalyzer, ReloadSchemaOnDllChange);

try {
    return await server.RunAsync();
} finally {
    foreach (var result in loadedResults) {
        result.Dispose();
    }
}
