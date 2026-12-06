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

var server = new LspServer(transport, emptyAnalyzer, (configuredRimWorldPath, workspaceRoot) => {
    var env = RimWorldLocator.Discover(configuredRimWorldPath, workspaceRoot);
    if (env is null) {
        Console.Error.WriteLine("[Papyra] RimWorld installation not found. Set 'papyra.rimworldPath' in VS Code settings.");
        return emptyAnalyzer;
    }

    var result = RimWorldSchemaLoader.Load(env);
    loadedResults.Add(result);

    var inheritance = DefInheritanceIndex.Load(env, workspaceRoot);

    var modNames = env.ModAssemblyPaths.Count > 0
        ? string.Join(", ", env.ModAssemblyPaths.Select(Path.GetFileName))
        : "none";

    Console.Error.WriteLine(
        $"[Papyra] Indexed RimWorld {env.GameVersion ?? "unknown"}: " +
        $"DLLs in {result.Elapsed.TotalMilliseconds:F0}ms ({result.VanillaDefCount} vanilla defs, {result.ModDefCount} mod defs [{modNames}], {result.IndexedTypeCount} lazy types); " +
        $"XML inheritance in {inheritance.LoadElapsed.TotalMilliseconds:F0}ms ({inheritance.VanillaNamedDefCount} vanilla/DLC bases, {inheritance.ModNamedDefCount} mod bases).");

    return new DocumentAnalyzer(result.Schema, inheritanceIndex: inheritance);
});

try {
    return await server.RunAsync();
} finally {
    foreach (var result in loadedResults) {
        result.Dispose();
    }
}
