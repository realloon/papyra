using System.Text;
using Papyra.Server;
using Papyra.Server.Analysis;
using Papyra.Server.Cli;
using Papyra.Server.Protocol;
using Papyra.Server.RimWorld;
using Papyra.Server.Schema;

// Require explicit --stdio for LSP so bare `papyra` prints usage instead of hanging on piped/interactive stdin.
if (args is not ["--stdio"]) {
    return CliRunner.Run(args, Console.Out, Console.Error);
}

var transport = new JsonRpcTransport(Console.OpenStandardInput(), Console.OpenStandardOutput());
var emptyWorkspace = new WorkspaceAnalyzers(new DocumentAnalyzer(SchemaRegistry.EmptyDefs()));
var workspaceState = new WorkspaceAnalyzers?[1];
var lastDllFingerprint = "";

void ReplaceWorkspace(WorkspaceAnalyzers? next) => Interlocked.Exchange(ref workspaceState[0], next)?.Dispose();

WorkspaceAnalyzers CreateInitialWorkspace(string? configuredRimWorldPath, string? workspaceRoot) {
    var env = RimWorldLocator.Discover(configuredRimWorldPath, workspaceRoot);
    if (env is null) {
        Console.Error.WriteLine(
            "[Papyra] RimWorld installation not found. Set 'papyra.rimworldPath' in VS Code settings.");
        return emptyWorkspace;
    }

    var config = PapyraConfig.Load(workspaceRoot, out var configErrors);
    foreach (var err in configErrors) Console.Error.WriteLine($"[Papyra] Config warning: {err}");

    var workspaces = WorkspaceAnalyzers.Load(env, workspaceRoot, config, log: Console.Error);
    ReplaceWorkspace(workspaces);
    lastDllFingerprint = ComputeAssemblyFingerprint(workspaces.WatchedAssemblyPaths);
    return workspaces;
}

WorkspaceAnalyzers? ReloadWorkspace(
    string? configuredRimWorldPath, string? workspaceRoot, bool configChanged, WorkspaceAnalyzers previous) {
    // Brief settle delay so builds or editor saves finish flushing to disk before we read
    Thread.Sleep(250);

    var env = RimWorldLocator.Discover(configuredRimWorldPath, workspaceRoot);
    if (env is null) return null;

    var config = PapyraConfig.Load(workspaceRoot, out var configErrors, out var hasFatalConfigError);
    foreach (var err in configErrors) Console.Error.WriteLine($"[Papyra] Config warning: {err}");
    if (hasFatalConfigError) {
        Console.Error.WriteLine("[Papyra] Keeping previous workspace until .papyra.json is valid.");
        return null;
    }

    if (!configChanged) {
        var candidateDlls = WorkspaceAnalyzers.CollectCandidateAssemblies(env, config);
        if (ComputeAssemblyFingerprint(candidateDlls) == lastDllFingerprint) return null;
    }

    for (var attempt = 0; attempt < 2; attempt++) {
        try {
            var reloaded = configChanged
                ? WorkspaceAnalyzers.Load(env, workspaceRoot, config, log: Console.Error)
                : WorkspaceAnalyzers.ReloadSchemasOnly(env, config, previous, Console.Error);
            lastDllFingerprint = ComputeAssemblyFingerprint(reloaded.WatchedAssemblyPaths);
            ReplaceWorkspace(reloaded);
            return reloaded;
        } catch (Exception ex) when (attempt == 0) {
            Console.Error.WriteLine($"[Papyra] Workspace reload retry after transient error: {ex.Message}");
            Thread.Sleep(250);
        } catch (Exception ex) {
            Console.Error.WriteLine($"[Papyra] Workspace reload failed, keeping previous state: {ex.Message}");
            return null;
        }
    }

    return null;
}

static string ComputeAssemblyFingerprint(IReadOnlyList<string> assemblyPaths) {
    var sb = new StringBuilder();
    foreach (var path in assemblyPaths) {
        try {
            var info = new FileInfo(path);
            sb.Append(path).Append('|')
                .Append(info.Exists ? info.Length : -1).Append('|')
                .Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0).Append(';');
        } catch {
            sb.Append(path).Append("|err;");
        }
    }

    return sb.ToString();
}

var server = new LspServer(transport, emptyWorkspace, CreateInitialWorkspace, ReloadWorkspace);
try {
    return await server.RunAsync();
} finally {
    ReplaceWorkspace(null);
}