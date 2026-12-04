using System.Text;
using System.Text.Json;
using Papyra.Core.Analysis;
using Papyra.Server;
using Papyra.Server.Protocol;
using Xunit;

namespace Papyra.Tests;

public sealed class LspServerTests {
    [Fact]
    public async Task HandlesInitializeDidOpenHoverCompletionCodeActionShutdownExit() {
        var inputStream = new MemoryStream();
        var outputStream = new MemoryStream();

        const string xml = "<Defs>\n  <ThingDef>\n    <stackLimit>1</stackLimit>\n    <\n  </ThingDef>\n</Defs>\n";

        WriteFrame(inputStream, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { } });
        WriteFrame(inputStream, new { jsonrpc = "2.0", method = "initialized", @params = new { } });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            method = "textDocument/didOpen",
            @params = new {
                textDocument = new {
                    uri = "file:///test.xml",
                    languageId = "xml",
                    version = 1,
                    text = xml
                }
            }
        });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            id = 2,
            method = "textDocument/hover",
            @params = new {
                textDocument = new { uri = "file:///test.xml" },
                position = new { line = 2, character = 8 }
            }
        });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            id = 3,
            method = "textDocument/completion",
            @params = new {
                textDocument = new { uri = "file:///test.xml" },
                position = new { line = 3, character = 5 }
            }
        });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            id = 4,
            method = "textDocument/codeAction",
            @params = new {
                textDocument = new { uri = "file:///test.xml" },
                range = new {
                    start = new { line = 2, character = 4 },
                    end = new { line = 2, character = 16 }
                },
                context = new { diagnostics = Array.Empty<object>() }
            }
        });
        WriteFrame(inputStream, new { jsonrpc = "2.0", id = 5, method = "shutdown" });
        WriteFrame(inputStream, new { jsonrpc = "2.0", method = "exit" });

        inputStream.Position = 0;

        var transport = new JsonRpcTransport(inputStream, outputStream);
        var server = new LspServer(transport, new DocumentAnalyzer(TestSchemas.CreateMinimalDefs()));
        var exitCode = await server.RunAsync();

        Assert.Equal(0, exitCode);

        outputStream.Position = 0;
        var reader = new JsonRpcTransport(outputStream, Stream.Null);

        using var initResp = await reader.ReadMessageAsync();
        Assert.Equal(1, initResp!.RootElement.GetProperty("id").GetInt32());
        Assert.True(initResp.RootElement.GetProperty("result").GetProperty("capabilities")
            .TryGetProperty("codeActionProvider", out _));

        using var diagNotif = await reader.ReadMessageAsync();
        Assert.Equal("textDocument/publishDiagnostics", diagNotif!.RootElement.GetProperty("method").GetString());
        var diagnostics = diagNotif.RootElement.GetProperty("params").GetProperty("diagnostics");
        Assert.True(diagnostics.GetArrayLength() >= 1);

        using var hoverResp = await reader.ReadMessageAsync();
        Assert.Equal(2, hoverResp!.RootElement.GetProperty("id").GetInt32());
        Assert.Contains("int stackLimit",
            hoverResp.RootElement.GetProperty("result").GetProperty("contents").GetProperty("value").GetString());

        using var compResp = await reader.ReadMessageAsync();
        Assert.Equal(3, compResp!.RootElement.GetProperty("id").GetInt32());
        var labels = compResp.RootElement.GetProperty("result").EnumerateArray()
            .Select(e => e.GetProperty("label").GetString()).ToList();
        Assert.Contains("label", labels);
        Assert.DoesNotContain("stackLimit", labels);

        using var codeActionResp = await reader.ReadMessageAsync();
        Assert.Equal(4, codeActionResp!.RootElement.GetProperty("id").GetInt32());
        var actions = codeActionResp.RootElement.GetProperty("result");
        Assert.Equal(1, actions.GetArrayLength());
        var firstAction = actions[0];
        Assert.Equal("Remove redundant '<stackLimit>'", firstAction.GetProperty("title").GetString());
        Assert.Equal("quickfix", firstAction.GetProperty("kind").GetString());
        Assert.True(firstAction.GetProperty("isPreferred").GetBoolean());
        var edits = firstAction.GetProperty("edit").GetProperty("changes").GetProperty("file:///test.xml");
        Assert.Equal(1, edits.GetArrayLength());
        Assert.Equal(2, edits[0].GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
        Assert.Equal(0, edits[0].GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
        Assert.Equal(3, edits[0].GetProperty("range").GetProperty("end").GetProperty("line").GetInt32());
        Assert.Equal(0, edits[0].GetProperty("range").GetProperty("end").GetProperty("character").GetInt32());

        using var shutdownResp = await reader.ReadMessageAsync();
        Assert.Equal(5, shutdownResp!.RootElement.GetProperty("id").GetInt32());
        Assert.True(shutdownResp.RootElement.TryGetProperty("result", out var res));
        Assert.Equal(JsonValueKind.Null, res.ValueKind);
    }

    [Fact]
    public async Task RepublishesDiagnosticsWhenRedundantDefaultSeverityChanges() {
        var inputStream = new MemoryStream();
        var outputStream = new MemoryStream();

        const string xml = "<Defs><ThingDef><stackLimit>1</stackLimit></ThingDef></Defs>";

        WriteFrame(inputStream, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { } });
        WriteFrame(inputStream, new { jsonrpc = "2.0", method = "initialized", @params = new { } });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            method = "textDocument/didOpen",
            @params = new {
                textDocument = new { uri = "file:///test.xml", languageId = "xml", version = 1, text = xml }
            }
        });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            method = "workspace/didChangeConfiguration",
            @params = new {
                settings = new {
                    papyra = new {
                        diagnostics = new { redundantDefault = "warning" }
                    }
                }
            }
        });
        WriteFrame(inputStream, new { jsonrpc = "2.0", id = 2, method = "shutdown" });
        WriteFrame(inputStream, new { jsonrpc = "2.0", method = "exit" });

        inputStream.Position = 0;

        var transport = new JsonRpcTransport(inputStream, outputStream);
        var server = new LspServer(transport, new DocumentAnalyzer(TestSchemas.CreateMinimalDefs()));
        Assert.Equal(0, await server.RunAsync());

        outputStream.Position = 0;
        var reader = new JsonRpcTransport(outputStream, Stream.Null);

        using var _init = await reader.ReadMessageAsync();
        using var firstDiag = await reader.ReadMessageAsync();
        Assert.Equal(4,
            firstDiag!.RootElement.GetProperty("params").GetProperty("diagnostics")[0].GetProperty("severity")
                .GetInt32()); // Hint

        using var secondDiag = await reader.ReadMessageAsync();
        Assert.Equal(2,
            secondDiag!.RootElement.GetProperty("params").GetProperty("diagnostics")[0].GetProperty("severity")
                .GetInt32()); // Warning
    }

    private static void WriteFrame(Stream stream, object payload) {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n");
        stream.Write(header);
        stream.Write(bytes);
    }
}