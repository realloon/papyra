// ReSharper disable NotAccessedPositionalProperty.Global

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Papyra.Server.Text;

namespace Papyra.Server.Protocol;

public static class LspJson {
    public static readonly JsonSerializerOptions Options = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = JsonTypeInfoResolver.Combine(LspJsonContext.Default, new DefaultJsonTypeInfoResolver())
    };
}

public sealed record LspPosition(int Line, int Character) {
    public TextPosition ToCore() => new(Line, Character);
    public static LspPosition FromCore(TextPosition p) => new(p.Line, p.Character);
}

public sealed record LspRange(LspPosition Start, LspPosition End) {
    public TextRange ToCore() => new(Start.ToCore(), End.ToCore());
    public static LspRange FromCore(TextRange r) =>
        new(LspPosition.FromCore(r.Start), LspPosition.FromCore(r.End));
}

public sealed record LspDiagnostic(
    LspRange Range,
    int Severity,
    string Code,
    string Source,
    string Message,
    int[]? Tags = null);

public sealed record LspTextEdit(LspRange Range, string NewText);

public sealed record LspWorkspaceEdit(Dictionary<string, LspTextEdit[]> Changes);

public sealed record LspCodeAction(
    string Title,
    string Kind,
    bool IsPreferred,
    LspDiagnostic[] Diagnostics,
    LspWorkspaceEdit Edit);

public sealed record LspMarkupContent(string Kind, string Value);

public sealed record LspHover(LspMarkupContent Contents, LspRange Range);

public sealed record LspLocation(string Uri, LspRange Range);

public sealed record LspCommand(string Title, string Command);

public sealed record LspCompletionItem(
    string Label,
    int Kind,
    string? Detail,
    LspMarkupContent? Documentation,
    string? InsertText,
    int? InsertTextFormat,
    string? SortText = null,
    LspCommand? Command = null);

public sealed record LspTextDocumentSyncOptions(bool OpenClose, int Change);

public sealed record LspCompletionOptions(string[] TriggerCharacters);

public sealed record LspCodeActionOptions(string[] CodeActionKinds);

public sealed record LspServerCapabilities(
    LspTextDocumentSyncOptions TextDocumentSync,
    bool HoverProvider,
    bool DefinitionProvider,
    bool ReferencesProvider,
    LspCompletionOptions CompletionProvider,
    LspCodeActionOptions CodeActionProvider);

public sealed record LspServerInfo(string Name, string Version);

public sealed record LspInitializeResult(LspServerCapabilities Capabilities, LspServerInfo ServerInfo);

public sealed record LspPublishDiagnosticsParams(string Uri, LspDiagnostic[] Diagnostics);

public sealed record JsonRpcResponse<T>(
    string Jsonrpc,
    JsonElement Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] T Result);

public sealed record JsonRpcResponse(
    string Jsonrpc,
    JsonElement Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] object? Result);

public sealed record JsonRpcErrorObject(int Code, string Message);

public sealed record JsonRpcErrorResponse(
    string Jsonrpc,
    JsonElement Id,
    JsonRpcErrorObject Error);

public sealed record JsonRpcNotification<T>(
    string Jsonrpc,
    string Method,
    T Params);

public sealed record JsonRpcNotification(
    string Jsonrpc,
    string Method,
    object Params);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonRpcResponse<LspInitializeResult>))]
[JsonSerializable(typeof(JsonRpcResponse<LspLocation?>))]
[JsonSerializable(typeof(JsonRpcResponse<List<LspLocation>>))]
[JsonSerializable(typeof(JsonRpcResponse<LspHover?>))]
[JsonSerializable(typeof(JsonRpcResponse<List<LspCompletionItem>>))]
[JsonSerializable(typeof(JsonRpcResponse<List<LspCodeAction>>))]
[JsonSerializable(typeof(JsonRpcResponse<object?>))]
[JsonSerializable(typeof(JsonRpcErrorResponse))]
[JsonSerializable(typeof(JsonRpcNotification<LspPublishDiagnosticsParams>))]
internal sealed partial class LspJsonContext : JsonSerializerContext;
