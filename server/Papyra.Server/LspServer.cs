using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Papyra.Server.Analysis;
using Papyra.Server.Protocol;
using Papyra.Server.RimWorld;
using Papyra.Server.Xml;

namespace Papyra.Server;

public sealed class LspServer {
    internal static readonly string ServerVersion = ResolveServerVersion();

    private readonly JsonRpcTransport _transport;
    private readonly Func<string?, string?, WorkspaceAnalyzers>? _workspaceFactory;
    private readonly Func<string?, string?, bool, WorkspaceAnalyzers, WorkspaceAnalyzers?>? _workspaceReloader;
    private WorkspaceAnalyzers _workspaces;
    private readonly Dictionary<string, XmlDocument> _documents = new(StringComparer.Ordinal);
    private string? _rimworldPath;
    private string? _workspaceRoot;
    private string? _normalizedWorkspaceRoot;
    private string? _rootConfigPath;
    private bool _shutdownRequested;

    public LspServer(
        JsonRpcTransport transport,
        WorkspaceAnalyzers initialWorkspace,
        Func<string?, string?, WorkspaceAnalyzers>? workspaceFactory = null,
        Func<string?, string?, bool, WorkspaceAnalyzers, WorkspaceAnalyzers?>? workspaceReloader = null) {
        _transport = transport;
        _workspaces = initialWorkspace;
        _workspaceFactory = workspaceFactory;
        _workspaceReloader = workspaceReloader;
    }

    public LspServer(
        JsonRpcTransport transport,
        DocumentAnalyzer initialAnalyzer,
        Func<string?, string?, DocumentAnalyzer>? analyzerFactory = null)
        : this(
            transport,
            new WorkspaceAnalyzers(initialAnalyzer),
            analyzerFactory is not null
                ? (rw, ws) => new WorkspaceAnalyzers(analyzerFactory(rw, ws))
                : null) {
    }

    public async Task<int> RunAsync(CancellationToken ct = default) {
        while (!ct.IsCancellationRequested) {
            using var message = await _transport.ReadMessageAsync(ct);
            if (message is null) break;

            var root = message.RootElement;
            if (!root.TryGetProperty("method", out var methodProp)) continue;

            var method = methodProp.GetString() ?? "";
            var hasId = root.TryGetProperty("id", out var idElement);
            var hasParams = root.TryGetProperty("params", out var paramsElement);
            if (method == "exit") return _shutdownRequested ? 0 : 1;

            try {
                await DispatchAsync(method, hasId, idElement, hasParams ? paramsElement : default, ct);
            } catch (Exception ex) {
                await Console.Error.WriteLineAsync($"[Papyra] Error handling '{method}': {ex}");
                if (hasId) await SendErrorAsync(idElement, -32603, ex.Message, ct);
            }
        }

        return _shutdownRequested ? 0 : 1;
    }

    private static string ResolveServerVersion() {
        var info = typeof(LspServer).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info)) {
            var plus = info.IndexOf('+');
            return plus >= 0 ? info[..plus] : info;
        }

        return typeof(LspServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    private async Task DispatchAsync(string method, bool hasId, JsonElement id, JsonElement @params,
        CancellationToken ct) {
        switch (method) {
            case "initialize":
                InitializeWorkspace(@params);
                await WriteResultAsync(id, new LspInitializeResult(
                        new LspServerCapabilities(
                            new LspTextDocumentSyncOptions(OpenClose: true, Change: 1),
                            HoverProvider: true, DefinitionProvider: true, ReferencesProvider: true,
                            new LspCompletionOptions(["<", "\"", " "]),
                            new LspCodeActionOptions(["quickfix"])),
                        new LspServerInfo("Papyra", ServerVersion)),
                    LspJsonContext.Default.JsonRpcResponseLspInitializeResult, ct);
                break;

            case "initialized":
                break;

            case "workspace/didChangeConfiguration":
                ApplyConfiguration(@params);
                await RepublishAllOpenDocumentsAsync(ct);
                break;

            case "workspace/didChangeWatchedFiles":
                await HandleWatchedFilesChangedAsync(@params, ct);
                break;

            case "shutdown":
                _shutdownRequested = true;
                if (hasId) await WriteResultAsync(id, null, LspJsonContext.Default.JsonRpcResponseObject, ct);
                break;

            case "textDocument/didOpen": {
                var td = @params.GetProperty("textDocument");
                await UpdateAndPublishAsync(td.GetProperty("uri").GetString()!,
                    td.GetProperty("text").GetString() ?? "", ct);
                break;
            }

            case "textDocument/didChange": {
                var changes = @params.GetProperty("contentChanges");
                if (changes.GetArrayLength() > 0) {
                    var text = changes[changes.GetArrayLength() - 1].GetProperty("text").GetString() ?? "";
                    await UpdateAndPublishAsync(GetDocUri(@params), text, ct);
                }

                break;
            }

            case "textDocument/didClose": {
                var uri = GetDocUri(@params);
                _documents.Remove(uri);
                await PublishDiagnosticsAsync(uri, [], ct);
                await ReloadClosedDocumentIntoIndexAsync(uri, ct);
                break;
            }

            case "textDocument/definition": {
                var uri = GetDocUri(@params);
                var result = _documents.TryGetValue(uri, out var doc) &&
                             _workspaces.GetAnalyzerForUri(uri).GoToDefinition(doc,
                                 ReadPosition(@params.GetProperty("position")).ToCore()) is { } def
                    ? new LspLocation(def.Uri, LspRange.FromCore(def.TargetRange))
                    : null;
                await WriteResultAsync(id, result, LspJsonContext.Default.JsonRpcResponseLspLocation, ct);
                break;
            }

            case "textDocument/references": {
                var uri = GetDocUri(@params);
                var includeDecl = !@params.TryGetProperty("context", out var ctx) ||
                                  !ctx.TryGetProperty("includeDeclaration", out var incProp) || incProp.GetBoolean();
                var locations = _documents.TryGetValue(uri, out var doc)
                    ? _workspaces.GetAnalyzerForUri(uri)
                        .FindReferences(doc, ReadPosition(@params.GetProperty("position")).ToCore(), includeDecl)
                        .Select(r => new LspLocation(r.Uri, LspRange.FromCore(r.TargetRange))).ToList()
                    : [];
                await WriteResultAsync(id, locations, LspJsonContext.Default.JsonRpcResponseListLspLocation, ct);
                break;
            }

            case "textDocument/hover": {
                var uri = GetDocUri(@params);
                var result = _documents.TryGetValue(uri, out var doc) &&
                             _workspaces.GetAnalyzerForUri(uri)
                                 .Hover(doc, ReadPosition(@params.GetProperty("position")).ToCore()) is { } hover
                    ? new LspHover(new LspMarkupContent("markdown", hover.Markdown),
                        LspRange.FromCore(doc.Source.GetRange(hover.Span)))
                    : null;
                await WriteResultAsync(id, result, LspJsonContext.Default.JsonRpcResponseLspHover, ct);
                break;
            }

            case "textDocument/completion": {
                var uri = GetDocUri(@params);
                var items = _documents.TryGetValue(uri, out var doc)
                    ? _workspaces.GetAnalyzerForUri(uri)
                        .Complete(doc, ReadPosition(@params.GetProperty("position")).ToCore())
                        .Select(c => new LspCompletionItem(
                            c.Label, (int)c.Kind, c.Detail,
                            c.Documentation is not null ? new LspMarkupContent("markdown", c.Documentation) : null,
                            c.InsertText, c.IsSnippet ? 2 : 1, c.SortText,
                            c.TriggerSuggest
                                ? new LspCommand("Trigger Suggest", "editor.action.triggerSuggest")
                                : null))
                        .ToList()
                    : [];
                await WriteResultAsync(id, items, LspJsonContext.Default.JsonRpcResponseListLspCompletionItem, ct);
                break;
            }

            case "textDocument/codeAction": {
                var uri = GetDocUri(@params);
                var actions = _documents.TryGetValue(uri, out var doc)
                    ? _workspaces.GetAnalyzerForUri(uri).GetCodeActions(doc,
                            doc.Source.GetSpan(ReadRange(@params.GetProperty("range")).ToCore()))
                        .Select(a => new LspCodeAction(
                            a.Title, a.Kind, a.IsPreferred,
                            a.Diagnostics.Select(d => ToLspDiagnostic(doc, d)).ToArray(),
                            new LspWorkspaceEdit(new Dictionary<string, LspTextEdit[]> {
                                [uri] = a.Edits.Select(e =>
                                        new LspTextEdit(LspRange.FromCore(doc.Source.GetRange(e.Span)), e.NewText))
                                    .ToArray()
                            })))
                        .ToList()
                    : [];
                await WriteResultAsync(id, actions, LspJsonContext.Default.JsonRpcResponseListLspCodeAction, ct);
                break;
            }

            default:
                if (hasId) await SendErrorAsync(id, -32601, $"Method not found: {method}", ct);
                break;
        }
    }

    private void InitializeWorkspace(JsonElement @params) {
        if (@params.ValueKind != JsonValueKind.Object) return;

        string? workspaceRoot = null;
        if (@params.TryGetProperty("workspaceFolders", out var folders) &&
            folders.ValueKind == JsonValueKind.Array && folders.GetArrayLength() > 0 &&
            folders[0].TryGetProperty("uri", out var folderUri)) {
            workspaceRoot = UriToLocalPath(folderUri.GetString());
        } else if (@params.TryGetProperty("rootUri", out var rootUri) && rootUri.ValueKind == JsonValueKind.String) {
            workspaceRoot = UriToLocalPath(rootUri.GetString());
        } else if (@params.TryGetProperty("rootPath", out var rootPath) && rootPath.ValueKind == JsonValueKind.String) {
            workspaceRoot = rootPath.GetString();
        }

        string? rimworldPath = null;
        AnalyzerOptions? initOpts = null;
        if (@params.TryGetProperty("initializationOptions", out var opts) && opts.ValueKind == JsonValueKind.Object) {
            if (opts.TryGetProperty("rimworldPath", out var rw) && rw.ValueKind == JsonValueKind.String)
                rimworldPath = rw.GetString();
            if (opts.TryGetProperty("redundantDefaultSeverity", out var sev) && sev.ValueKind == JsonValueKind.String) {
                initOpts = new AnalyzerOptions { RedundantDefaultSeverity = ParseSeverity(sev.GetString()) };
            }
        }

        _rimworldPath = rimworldPath;
        _workspaceRoot = workspaceRoot;
        _normalizedWorkspaceRoot = !string.IsNullOrWhiteSpace(workspaceRoot)
            ? PapyraConfig.EnsureTrailingSeparator(Path.GetFullPath(workspaceRoot))
            : null;
        _rootConfigPath = _normalizedWorkspaceRoot is not null
            ? Path.Combine(_normalizedWorkspaceRoot, PapyraConfig.FileName)
            : null;

        if (_workspaceFactory is not null) _workspaces = _workspaceFactory(rimworldPath, workspaceRoot);
        if (initOpts is not null) _workspaces.SetOptions(initOpts);
    }

    private void ApplyConfiguration(JsonElement @params) {
        if (@params.ValueKind == JsonValueKind.Object &&
            @params.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object &&
            settings.TryGetProperty("papyra", out var papyra) && papyra.ValueKind == JsonValueKind.Object &&
            papyra.TryGetProperty("diagnostics", out var diag) && diag.ValueKind == JsonValueKind.Object &&
            diag.TryGetProperty("redundantDefault", out var sev) && sev.ValueKind == JsonValueKind.String) {
            var updated = _workspaces.RootAnalyzer.Options with {
                RedundantDefaultSeverity = ParseSeverity(sev.GetString())
            };
            _workspaces.SetOptions(updated);
        }
    }

    private async Task HandleWatchedFilesChangedAsync(JsonElement @params, CancellationToken ct) {
        if (@params.ValueKind != JsonValueKind.Object ||
            !@params.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array) {
            return;
        }

        bool shouldReloadConfig = false, shouldReloadDlls = false, shouldRepublish = false;

        foreach (var change in changes.EnumerateArray()) {
            if (!change.TryGetProperty("uri", out var uriProp) || uriProp.ValueKind != JsonValueKind.String) continue;
            var uri = uriProp.GetString()!;
            if (!IsInsideWorkspace(uri)) continue;

            var localPath = UriToLocalPath(uri);
            if (localPath is null) continue;
            var changeType = change.TryGetProperty("type", out var typeProp) ? typeProp.GetInt32() : 2;

            if (_rootConfigPath is not null &&
                Path.GetFullPath(localPath).Equals(_rootConfigPath, StringComparison.OrdinalIgnoreCase)) {
                shouldReloadConfig = true;
            } else if (localPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) {
                shouldReloadDlls = true;
            } else if (localPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) {
                if (changeType == 3) {
                    if (_workspaces.RemoveDocument(uri)) shouldRepublish = true;
                } else if (!_documents.ContainsKey(uri) && File.Exists(localPath)) {
                    try {
                        var doc = XmlParser.Parse(await File.ReadAllTextAsync(localPath, ct));
                        if (_workspaces.UpdateDocument(uri, doc)) shouldRepublish = true;
                    } catch {
                        /* ignore transient read errors */
                    }
                }
            }
        }

        if ((shouldReloadConfig || shouldReloadDlls) &&
            _workspaceReloader?.Invoke(_rimworldPath, _workspaceRoot, shouldReloadConfig, _workspaces) is
                { } reloaded) {
            reloaded.SetOptions(_workspaces.RootAnalyzer.Options);
            if (shouldReloadConfig) {
                foreach (var (uri, doc) in _documents) {
                    if (IsInsideWorkspace(uri)) reloaded.UpdateDocument(uri, doc);
                }
            }

            _workspaces = reloaded;
            shouldRepublish = true;
        }

        if (shouldRepublish) await RepublishAllOpenDocumentsAsync(ct);
    }

    private async Task UpdateAndPublishAsync(string uri, string text, CancellationToken ct) {
        var doc = XmlParser.Parse(text);
        _documents[uri] = doc;

        if (IsInsideWorkspace(uri) && _workspaces.UpdateDocument(uri, doc)) {
            await RepublishAllOpenDocumentsAsync(ct);
            return;
        }

        var analyzer = _workspaces.GetAnalyzerForUri(uri);
        await PublishDiagnosticsAsync(uri, ConvertDiagnostics(doc, analyzer.Diagnose(doc)), ct);
    }

    private async Task RepublishAllOpenDocumentsAsync(CancellationToken ct) {
        foreach (var (uri, doc) in _documents) {
            var analyzer = _workspaces.GetAnalyzerForUri(uri);
            await PublishDiagnosticsAsync(uri, ConvertDiagnostics(doc, analyzer.Diagnose(doc)), ct);
        }
    }

    private async Task ReloadClosedDocumentIntoIndexAsync(string uri, CancellationToken ct) {
        if (!IsInsideWorkspace(uri)) return;
        var localPath = UriToLocalPath(uri);
        if (localPath is null) return;

        var changed = false;
        if (File.Exists(localPath)) {
            try {
                changed = _workspaces.UpdateDocument(
                    uri, XmlParser.Parse(await File.ReadAllTextAsync(localPath, ct)));
            } catch {
                /* ignore disk read errors */
            }
        } else {
            changed = _workspaces.RemoveDocument(uri);
        }

        if (changed) await RepublishAllOpenDocumentsAsync(ct);
    }

    private bool IsInsideWorkspace(string uri) =>
        _normalizedWorkspaceRoot is null ||
        (UriToLocalPath(uri) is { } path && Path.GetFullPath(path)
            .StartsWith(_normalizedWorkspaceRoot, StringComparison.OrdinalIgnoreCase));

    private static DiagnosticSeverity? ParseSeverity(string? value) => value?.Trim().ToLowerInvariant() switch {
        "warning" => DiagnosticSeverity.Warning,
        "information" or "info" => DiagnosticSeverity.Information,
        "off" or "none" => null,
        _ => DiagnosticSeverity.Hint
    };

    private static string? UriToLocalPath(string? uri) => DefInheritanceIndex.TryUriToLocalPath(uri);

    private static LspDiagnostic[] ConvertDiagnostics(XmlDocument doc, IReadOnlyList<AnalysisDiagnostic> diagnostics) =>
        diagnostics.Count == 0 ? [] : diagnostics.Select(d => ToLspDiagnostic(doc, d)).ToArray();

    private static LspDiagnostic ToLspDiagnostic(XmlDocument doc, AnalysisDiagnostic d) => new(
        LspRange.FromCore(doc.Source.GetRange(d.Span)),
        (int)d.Severity, d.Code, "papyra", d.Message,
        d.Tags.Count > 0 ? d.Tags.Select(t => (int)t).ToArray() : null);

    private Task WriteResultAsync<T>(JsonElement id, T result, JsonTypeInfo<JsonRpcResponse<T>> typeInfo,
        CancellationToken ct) =>
        _transport.WriteMessageAsync(new JsonRpcResponse<T>("2.0", id.Clone(), result), typeInfo, ct);

    private Task PublishDiagnosticsAsync(string uri, LspDiagnostic[] diagnostics, CancellationToken ct) =>
        _transport.WriteMessageAsync(
            new JsonRpcNotification<LspPublishDiagnosticsParams>("2.0", "textDocument/publishDiagnostics",
                new(uri, diagnostics)),
            LspJsonContext.Default.JsonRpcNotificationLspPublishDiagnosticsParams, ct);

    private Task SendErrorAsync(JsonElement id, int code, string message, CancellationToken ct) =>
        _transport.WriteMessageAsync(
            new JsonRpcErrorResponse("2.0", id.Clone(), new JsonRpcErrorObject(code, message)),
            LspJsonContext.Default.JsonRpcErrorResponse, ct);

    private static string GetDocUri(JsonElement @params) =>
        @params.GetProperty("textDocument").GetProperty("uri").GetString()!;

    private static LspPosition ReadPosition(JsonElement pos) =>
        new(pos.GetProperty("line").GetInt32(), pos.GetProperty("character").GetInt32());

    private static LspRange ReadRange(JsonElement range) =>
        new(ReadPosition(range.GetProperty("start")), ReadPosition(range.GetProperty("end")));
}