using Papyra.Server;
using Papyra.Server.Analysis;
using Papyra.Server.Protocol;
using Papyra.Server.RimWorld;
using Papyra.Server.Schema;

var transport = new JsonRpcTransport(
    Console.OpenStandardInput(),
    Console.OpenStandardOutput());

var emptyAnalyzer = new DocumentAnalyzer(SchemaRegistry.EmptyDefs());

var server = new LspServer(transport, emptyAnalyzer, (configuredRimWorldPath, workspaceRoot) => {
    var env = RimWorldLocator.Discover(configuredRimWorldPath, workspaceRoot);
    if (env is null) {
        Console.Error.WriteLine(
            "[Papyra] RimWorld installation not found. Set 'papyra.rimworldPath' in VS Code settings.");
        return emptyAnalyzer;
    }

    var result = RimWorldSchemaLoader.Load(env);
    var modNames = env.ModAssemblyPaths.Count > 0
        ? string.Join(", ", env.ModAssemblyPaths.Select(Path.GetFileName))
        : "none";

    Console.Error.WriteLine(
        $"[Papyra] Loaded RimWorld {env.GameVersion ?? "unknown"} in {result.Elapsed.TotalMilliseconds:F0}ms: " +
        $"{result.VanillaDefCount} vanilla defs, {result.ModDefCount} mod defs (mod DLLs: {modNames}), " +
        $"{result.RegisteredTypeCount} indexed types.");

    return new DocumentAnalyzer(result.Schema);
});

return await server.RunAsync();