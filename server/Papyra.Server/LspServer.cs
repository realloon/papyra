using System.Text.Json;
using Papyra.Server.Analysis;
using Papyra.Server.Protocol;
using Papyra.Server.Schema;
using Papyra.Server.Xml;

namespace Papyra.Server;

public sealed class LspServer {
    private readonly JsonRpcTransport _transport;
    private readonly Func<string?, string?, DocumentAnalyzer>? _analyzerFactory;
    private readonly Func<string?, string?, SchemaRegistry?>? _schemaReloader;
    private DocumentAnalyzer _analyzer;
    private readonly Dictionary<string, XmlDocument> _documents = new(StringComparer.Ordinal);
    private string? _rimworldPath;
    private string? _workspaceRoot;
    private bool _shutdownRequested;

    public LspServer(JsonRpcTransport transport, DocumentAnalyzer analyzer) {
        _transport = transport;
        _analyzer = analyzer;
    }

    public LspServer(
        JsonRpcTransport transport,
        DocumentAnalyzer fallbackAnalyzer,
        Func<string?, string?, DocumentAnalyzer> analyzerFactory,
        Func<string?, string?, SchemaRegistry?>? schemaReloader = null) {
        _transport = transport;
        _analyzer = fallbackAnalyzer;
        _analyzerFactory = analyzerFactory;
        _schemaReloader = schemaReloader;
    }

    public async Task<int> RunAsync(CancellationToken ct = default) {
        while (!ct.IsCancellationRequested) {
            using var message = await _transport.ReadMessageAsync(ct);
            if (message is null) {
                break;
            }

            var root = message.RootElement;
            if (!root.TryGetProperty("method", out var methodProp)) {
                continue;
            }

            var method = methodProp.GetString() ?? "";
            var hasId = root.TryGetProperty("id", out var idElement);
            var hasParams = root.TryGetProperty("params", out var paramsElement);

            if (method == "exit") {
                return _shutdownRequested ? 0 : 1;
            }

            try {
                await DispatchAsync(method, hasId, idElement, hasParams ? paramsElement : default, ct);
            } catch (Exception ex) {
                await Console.Error.WriteLineAsync($"[Papyra] Error handling '{method}': {ex}");
                if (hasId) {
                    await SendErrorAsync(idElement, -32603, ex.Message, ct);
                }
            }
        }

        return _shutdownRequested ? 0 : 1;
    }

    private async Task DispatchAsync(
        string method,
        bool hasId,
        JsonElement id,
        JsonElement @params,
        CancellationToken ct) {
        switch (method) {
            case "initialize": {
                InitializeWorkspace(@params);
                await SendResultAsync(id, new {
                    capabilities = new {
                        textDocumentSync = new {
                            openClose = true,
                            change = 1 // Full
                        },
                        hoverProvider = true,
                        definitionProvider = true,
                        referencesProvider = true,
                        completionProvider = new {
                            triggerCharacters = new[] { "<", "\"", " " }
                        },
                        codeActionProvider = new {
                            codeActionKinds = new[] { "quickfix" }
                        }
                    },
                    serverInfo = new {
                        name = "Papyra",
                        version = "0.3.0"
                    }
                }, ct);
                break;
            }

            case "initialized":
                break;

            case "workspace/didChangeConfiguration": {
                ApplyConfiguration(@params);
                await RepublishAllOpenDocumentsAsync(ct);
                break;
            }

            case "workspace/didChangeWatchedFiles": {
                await HandleWatchedFilesChangedAsync(@params, ct);
                break;
            }

            case "shutdown":
                _shutdownRequested = true;
                if (hasId) {
                    await SendResultAsync(id, null, ct);
                }

                break;

            case "textDocument/didOpen": {
                var td = @params.GetProperty("textDocument");
                var uri = td.GetProperty("uri").GetString()!;
                var text = td.GetProperty("text").GetString() ?? "";
                await UpdateAndPublishAsync(uri, text, ct);
                break;
            }

            case "textDocument/didChange": {
                var uri = @params.GetProperty("textDocument").GetProperty("uri").GetString()!;
                var changes = @params.GetProperty("contentChanges");
                if (changes.GetArrayLength() > 0) {
                    var last = changes[changes.GetArrayLength() - 1];
                    var text = last.GetProperty("text").GetString() ?? "";
                    await UpdateAndPublishAsync(uri, text, ct);
                }

                break;
            }

            case "textDocument/didClose": {
                var uri = @params.GetProperty("textDocument").GetProperty("uri").GetString()!;
                _documents.Remove(uri);
                await PublishDiagnosticsAsync(uri, [], ct);
                ReloadClosedDocumentIntoIndex(uri);
                break;
            }

            case "textDocument/definition": {
                var uri = @params.GetProperty("textDocument").GetProperty("uri").GetString()!;
                var pos = ReadPosition(@params.GetProperty("position"));
                LspLocation? result = null;

                if (_documents.TryGetValue(uri, out var doc)) {
                    var def = _analyzer.GoToDefinition(doc, pos.ToCore());
                    if (def is not null) {
                        result = new LspLocation(def.Uri, LspRange.FromCore(def.TargetRange));
                    }
                }

                await SendResultAsync(id, result, ct);
                break;
            }

            case "textDocument/references": {
                var uri = @params.GetProperty("textDocument").GetProperty("uri").GetString()!;
                var pos = ReadPosition(@params.GetProperty("position"));
                var includeDeclaration =
                    !@params.TryGetProperty("context", out var ctx) ||
                    !ctx.TryGetProperty("includeDeclaration", out var incProp) ||
                    incProp.GetBoolean();

                var locations = new List<LspLocation>();
                if (_documents.TryGetValue(uri, out var doc)) {
                    foreach (var reference in _analyzer.FindReferences(doc, pos.ToCore(), includeDeclaration)) {
                        locations.Add(new LspLocation(reference.Uri, LspRange.FromCore(reference.TargetRange)));
                    }
                }

                await SendResultAsync(id, locations, ct);
                break;
            }

            case "textDocument/hover": {
                var uri = @params.GetProperty("textDocument").GetProperty("uri").GetString()!;
                var pos = ReadPosition(@params.GetProperty("position"));
                LspHover? result = null;

                if (_documents.TryGetValue(uri, out var doc)) {
                    var hover = _analyzer.Hover(doc, pos.ToCore());
                    if (hover is not null) {
                        result = new LspHover(
                            new LspMarkupContent("markdown", hover.Markdown),
                            LspRange.FromCore(doc.Source.GetRange(hover.Span)));
                    }
                }

                await SendResultAsync(id, result, ct);
                break;
            }

            case "textDocument/completion": {
                var uri = @params.GetProperty("textDocument").GetProperty("uri").GetString()!;
                var pos = ReadPosition(@params.GetProperty("position"));
                var items = new List<LspCompletionItem>();

                if (_documents.TryGetValue(uri, out var doc)) {
                    foreach (var candidate in _analyzer.Complete(doc, pos.ToCore())) {
                        items.Add(new LspCompletionItem(
                            candidate.Label,
                            (int)candidate.Kind,
                            candidate.Detail,
                            candidate.Documentation is not null
                                ? new LspMarkupContent("markdown", candidate.Documentation)
                                : null,
                            candidate.InsertText,
                            candidate.IsSnippet ? 2 : 1,
                            candidate.SortText,
                            candidate.TriggerSuggest
                                ? new LspCommand("Trigger Suggest", "editor.action.triggerSuggest")
                                : null));
                    }
                }

                await SendResultAsync(id, items, ct);
                break;
            }

            case "textDocument/codeAction": {
                var uri = @params.GetProperty("textDocument").GetProperty("uri").GetString()!;
                var range = ReadRange(@params.GetProperty("range"));
                var actions = new List<LspCodeAction>();

                if (_documents.TryGetValue(uri, out var doc)) {
                    var requestedSpan = doc.Source.GetSpan(range.ToCore());
                    foreach (var action in _analyzer.GetCodeActions(doc, requestedSpan)) {
                        var lspEdits = action.Edits
                            .Select(e => new LspTextEdit(
                                LspRange.FromCore(doc.Source.GetRange(e.Span)),
                                e.NewText))
                            .ToArray();

                        var lspDiags = action.Diagnostics
                            .Select(d => ToLspDiagnostic(doc, d))
                            .ToArray();

                        actions.Add(new LspCodeAction(
                            action.Title,
                            action.Kind,
                            action.IsPreferred,
                            lspDiags,
                            new LspWorkspaceEdit(new Dictionary<string, LspTextEdit[]> {
                                [uri] = lspEdits
                            })));
                    }
                }

                await SendResultAsync(id, actions, ct);
                break;
            }

            default:
                if (hasId) {
                    await SendErrorAsync(id, -32601, $"Method not found: {method}", ct);
                }

                break;
        }
    }

    private void InitializeWorkspace(JsonElement @params) {
        if (@params.ValueKind != JsonValueKind.Object) return;

        string? workspaceRoot = null;
        if (@params.TryGetProperty("workspaceFolders", out var folders) &&
            folders.ValueKind == JsonValueKind.Array &&
            folders.GetArrayLength() > 0 &&
            folders[0].TryGetProperty("uri", out var folderUri)) {
            workspaceRoot = UriToLocalPath(folderUri.GetString());
        } else if (@params.TryGetProperty("rootUri", out var rootUri) &&
                   rootUri.ValueKind == JsonValueKind.String) {
            workspaceRoot = UriToLocalPath(rootUri.GetString());
        } else if (@params.TryGetProperty("rootPath", out var rootPath) &&
                   rootPath.ValueKind == JsonValueKind.String) {
            workspaceRoot = rootPath.GetString();
        }

        string? rimworldPath = null;
        AnalyzerOptions? initAnalyzerOptions = null;
        if (@params.TryGetProperty("initializationOptions", out var initOpts) &&
            initOpts.ValueKind == JsonValueKind.Object) {
            if (initOpts.TryGetProperty("rimworldPath", out var rwPathProp) &&
                rwPathProp.ValueKind == JsonValueKind.String) {
                rimworldPath = rwPathProp.GetString();
            }

            if (initOpts.TryGetProperty("redundantDefaultSeverity", out var sevProp) &&
                sevProp.ValueKind == JsonValueKind.String) {
                initAnalyzerOptions = new AnalyzerOptions {
                    RedundantDefaultSeverity = ParseSeverity(sevProp.GetString())
                };
            }
        }

        _rimworldPath = rimworldPath;
        _workspaceRoot = workspaceRoot;
        if (_analyzerFactory is not null) {
            _analyzer = _analyzerFactory(rimworldPath, workspaceRoot);
        }

        if (initAnalyzerOptions is not null) {
            _analyzer.Options = initAnalyzerOptions;
        }
    }

    private void ApplyConfiguration(JsonElement @params) {
        if (@params.ValueKind != JsonValueKind.Object ||
            !@params.TryGetProperty("settings", out var settings) ||
            settings.ValueKind != JsonValueKind.Object) {
            return;
        }

        if (settings.TryGetProperty("papyra", out var papyra) &&
            papyra.ValueKind == JsonValueKind.Object &&
            papyra.TryGetProperty("diagnostics", out var diagSettings) &&
            diagSettings.ValueKind == JsonValueKind.Object &&
            diagSettings.TryGetProperty("redundantDefault", out var sevProp) &&
            sevProp.ValueKind == JsonValueKind.String) {
            _analyzer.Options = _analyzer.Options with {
                RedundantDefaultSeverity = ParseSeverity(sevProp.GetString())
            };
        }
    }

    private async Task RepublishAllOpenDocumentsAsync(CancellationToken ct) {
        foreach (var (uri, doc) in _documents) {
            var diagnostics = _analyzer.Diagnose(doc)
                .Select(d => ToLspDiagnostic(doc, d))
                .ToArray();
            await PublishDiagnosticsAsync(uri, diagnostics, ct);
        }
    }

    private static DiagnosticSeverity? ParseSeverity(string? value) =>
        value?.Trim().ToLowerInvariant() switch {
            "warning" => DiagnosticSeverity.Warning,
            "information" or "info" => DiagnosticSeverity.Information,
            "off" or "none" => null,
            _ => DiagnosticSeverity.Hint
        };

    private static string? UriToLocalPath(string? uri) {
        if (string.IsNullOrWhiteSpace(uri)) return null;
        return Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile
            ? parsed.LocalPath
            : uri;
    }

    private async Task HandleWatchedFilesChangedAsync(JsonElement @params, CancellationToken ct) {
        if (@params.ValueKind != JsonValueKind.Object ||
            !@params.TryGetProperty("changes", out var changes) ||
            changes.ValueKind != JsonValueKind.Array) {
            return;
        }

        var shouldReloadDlls = false;
        var shouldRepublish = false;
        var index = _analyzer.InheritanceIndex;

        foreach (var change in changes.EnumerateArray()) {
            if (!change.TryGetProperty("uri", out var uriProp) || uriProp.ValueKind != JsonValueKind.String) {
                continue;
            }

            var uri = uriProp.GetString()!;
            if (!IsInsideWorkspace(uri)) continue;

            var changeType = change.TryGetProperty("type", out var typeProp) ? typeProp.GetInt32() : 2;
            var localPath = UriToLocalPath(uri);
            if (localPath is null) continue;

            if (localPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) {
                shouldReloadDlls = true;
            } else if (index is not null && localPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) {
                if (changeType == 3) {
                    // File deleted on disk
                    if (index.RemoveDocument(uri)) {
                        shouldRepublish = true;
                    }
                } else if (!_documents.ContainsKey(uri) && File.Exists(localPath)) {
                    // External creation or modification of an unopened Def XML
                    try {
                        var doc = XmlParser.Parse(await File.ReadAllTextAsync(localPath, ct));
                        if (index.UpdateDocument(uri, doc)) {
                            shouldRepublish = true;
                        }
                    } catch {
                        // Ignore transient read errors
                    }
                }
            }
        }

        if (shouldReloadDlls && _schemaReloader is not null) {
            var reloadedSchema = _schemaReloader(_rimworldPath, _workspaceRoot);
            if (reloadedSchema is not null) {
                _analyzer.InheritanceIndex?.AttachSchema(reloadedSchema);
                _analyzer = new DocumentAnalyzer(reloadedSchema, _analyzer.Options, _analyzer.InheritanceIndex);
                shouldRepublish = true;
            }
        }

        if (shouldRepublish) {
            await RepublishAllOpenDocumentsAsync(ct);
        }
    }

    private async Task UpdateAndPublishAsync(string uri, string text, CancellationToken ct) {
        var doc = XmlParser.Parse(text);
        _documents[uri] = doc;

        var namedDefsChanged = IsInsideWorkspace(uri) &&
            (_analyzer.InheritanceIndex?.UpdateDocument(uri, doc) ?? false);
        if (namedDefsChanged) {
            await RepublishAllOpenDocumentsAsync(ct);
            return;
        }

        var diagnostics = _analyzer.Diagnose(doc)
            .Select(d => ToLspDiagnostic(doc, d))
            .ToArray();

        await PublishDiagnosticsAsync(uri, diagnostics, ct);
    }

    private void ReloadClosedDocumentIntoIndex(string uri) {
        var index = _analyzer.InheritanceIndex;
        if (index is null || !IsInsideWorkspace(uri)) return;

        var localPath = UriToLocalPath(uri);
        if (localPath is not null && File.Exists(localPath)) {
            try {
                var diskDoc = XmlParser.Parse(File.ReadAllText(localPath));
                index.UpdateDocument(uri, diskDoc);
            } catch {
                // Ignore disk read errors on close
            }
        }
    }

    private bool IsInsideWorkspace(string uri) {
        if (string.IsNullOrWhiteSpace(_workspaceRoot)) return true;
        var localPath = UriToLocalPath(uri);
        if (localPath is null) return false;
        var fullRoot = Path.GetFullPath(_workspaceRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(localPath);
        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static LspDiagnostic ToLspDiagnostic(XmlDocument doc, AnalysisDiagnostic d) =>
        new(
            LspRange.FromCore(doc.Source.GetRange(d.Span)),
            (int)d.Severity,
            d.Code,
            "papyra",
            d.Message,
            d.Tags is { Count: > 0 } ? d.Tags.Select(t => (int)t).ToArray() : null);

    private Task PublishDiagnosticsAsync(string uri, LspDiagnostic[] diagnostics, CancellationToken ct) =>
        _transport.WriteMessageAsync(
            new JsonRpcNotification("2.0", "textDocument/publishDiagnostics", new {
                uri,
                diagnostics
            }),
            LspJson.Options,
            ct);

    private Task SendResultAsync(JsonElement id, object? result, CancellationToken ct) =>
        _transport.WriteMessageAsync(
            new JsonRpcResponse("2.0", id.Clone(), result),
            LspJson.Options,
            ct);

    private Task SendErrorAsync(JsonElement id, int code, string message, CancellationToken ct) =>
        _transport.WriteMessageAsync(
            new JsonRpcErrorResponse("2.0", id.Clone(), new JsonRpcErrorObject(code, message)),
            LspJson.Options,
            ct);

    private static LspPosition ReadPosition(JsonElement pos) =>
        new(pos.GetProperty("line").GetInt32(), pos.GetProperty("character").GetInt32());

    private static LspRange ReadRange(JsonElement range) =>
        new(ReadPosition(range.GetProperty("start")), ReadPosition(range.GetProperty("end")));
}