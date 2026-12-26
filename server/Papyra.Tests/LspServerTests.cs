using System.Text;
using System.Text.Json;
using Papyra.Server;
using Papyra.Server.Analysis;
using Papyra.Server.Protocol;
using Papyra.Server.RimWorld;
using Papyra.Server.Schema;
using Papyra.Server.Xml;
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

        using var _ = await reader.ReadMessageAsync();
        using var firstDiag = await reader.ReadMessageAsync();
        Assert.Equal(4,
            firstDiag!.RootElement.GetProperty("params").GetProperty("diagnostics")[0].GetProperty("severity")
                .GetInt32()); // Hint

        using var secondDiag = await reader.ReadMessageAsync();
        Assert.Equal(2,
            secondDiag!.RootElement.GetProperty("params").GetProperty("diagnostics")[0].GetProperty("severity")
                .GetInt32()); // Warning
    }

    [Fact]
    public async Task HotReloadsSchemaOnModDllChangeAndUpdatesOnExternalXmlDelete() {
        var inputStream = new MemoryStream();
        var outputStream = new MemoryStream();

        var initialSchema = TestSchemas.CreateMinimalDefs();
        var updatedSchema = TestSchemas.CreateMinimalDefs();
        updatedSchema.RootType.Fields["ThingDef"].Type.WithField("newModField", SchemaType.Int);

        var inheritance = new DefInheritanceIndex();
        inheritance.UpdateDocument(
            "file:///mod/Defs/Base.xml",
            XmlParser.Parse(
                "<Defs><ThingDef Name=\"ModBase\" Abstract=\"True\"><stackLimit>10</stackLimit></ThingDef></Defs>"));

        const string childXml =
            "<Defs><ThingDef ParentName=\"ModBase\"><stackLimit>10</stackLimit><newModField>42</newModField></ThingDef></Defs>";

        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new { rootUri = "file:///mod" }
        });
        WriteFrame(inputStream, new { jsonrpc = "2.0", method = "initialized", @params = new { } });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            method = "textDocument/didOpen",
            @params = new {
                textDocument = new
                    { uri = "file:///mod/Defs/Child.xml", languageId = "xml", version = 1, text = childXml }
            }
        });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            method = "workspace/didChangeWatchedFiles",
            @params = new {
                changes = new[] {
                    new { uri = "file:///mod/Assemblies/MyMod.dll", type = 2 }
                }
            }
        });
        WriteFrame(inputStream, new {
            jsonrpc = "2.0",
            method = "workspace/didChangeWatchedFiles",
            @params = new {
                changes = new[] {
                    new { uri = "file:///mod/Defs/Base.xml", type = 3 }
                }
            }
        });
        WriteFrame(inputStream, new { jsonrpc = "2.0", id = 2, method = "shutdown" });
        WriteFrame(inputStream, new { jsonrpc = "2.0", method = "exit" });

        inputStream.Position = 0;

        var transport = new JsonRpcTransport(inputStream, outputStream);
        var initialWorkspaces =
            new WorkspaceAnalyzers(new DocumentAnalyzer(initialSchema, inheritanceIndex: inheritance));
        var observedConfigChanged = true;
        var server = new LspServer(
            transport,
            initialWorkspaces,
            (_, _) => initialWorkspaces,
            (_, _, configChanged, previous) => {
                observedConfigChanged = configChanged;
                return new WorkspaceAnalyzers(new DocumentAnalyzer(
                    updatedSchema, previous.RootAnalyzer.Options, previous.RootAnalyzer.InheritanceIndex));
            });

        Assert.Equal(0, await server.RunAsync());
        Assert.False(observedConfigChanged);

        outputStream.Position = 0;
        var reader = new JsonRpcTransport(outputStream, Stream.Null);

        using var _ = await reader.ReadMessageAsync();

        // 1. Initial open: newModField is unknown (PAP011), stackLimit=10 is redundant inherited (PAP021)
        using var diag1 = await reader.ReadMessageAsync();
        var codes1 = diag1!.RootElement.GetProperty("params").GetProperty("diagnostics")
            .EnumerateArray().Select(d => d.GetProperty("code").GetString()).ToList();
        Assert.Contains("PAP011", codes1);
        Assert.Contains("PAP021", codes1);

        // 2. After Mod DLL hot-reload: PAP011 disappears, inheritance index preserved so PAP021 remains!
        using var diag2 = await reader.ReadMessageAsync();
        var codes2 = diag2!.RootElement.GetProperty("params").GetProperty("diagnostics")
            .EnumerateArray().Select(d => d.GetProperty("code").GetString()).ToList();
        Assert.DoesNotContain("PAP011", codes2);
        Assert.Contains("PAP021", codes2);

        // 3. After external Base.xml deletion: ModBase removed, PAP021 clears
        using var diag3 = await reader.ReadMessageAsync();
        var codes3 = diag3!.RootElement.GetProperty("params").GetProperty("diagnostics")
            .EnumerateArray().Select(d => d.GetProperty("code").GetString()).ToList();
        Assert.Empty(codes3);
    }

    [Fact]
    public async Task DidCloseRevertsUnsavedBaseEditsAndRemovesDeletedBaseFilesFromOpenChildren() {
        var tempDir = Path.Combine(Path.GetTempPath(), "papyra-lsp-close-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try {
            var basePath = Path.Combine(tempDir, "Base.xml");
            var childPath = Path.Combine(tempDir, "Child.xml");
            var baseUri = new Uri(basePath).AbsoluteUri;
            var childUri = new Uri(childPath).AbsoluteUri;
            var rootUri = new Uri(tempDir).AbsoluteUri;

            const string diskBaseXml =
                "<Defs><ThingDef Name=\"CloseBase\" Abstract=\"True\"><stackLimit>10</stackLimit></ThingDef></Defs>";
            const string editedBaseXml =
                "<Defs><ThingDef Name=\"CloseBase\" Abstract=\"True\"><stackLimit>50</stackLimit></ThingDef></Defs>";
            const string childXml =
                "<Defs><ThingDef ParentName=\"CloseBase\"><defName>Child</defName><stackLimit>50</stackLimit></ThingDef></Defs>";

            File.WriteAllText(basePath, diskBaseXml);
            File.WriteAllText(childPath, childXml);

            var inheritance = new DefInheritanceIndex();
            inheritance.UpdateDocument(baseUri, XmlParser.Parse(diskBaseXml));

            var inputStream = new MemoryStream();
            WriteFrame(inputStream, new {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new { rootUri }
            });
            WriteFrame(inputStream, new {
                jsonrpc = "2.0",
                method = "textDocument/didOpen",
                @params = new { textDocument = new { uri = childUri, text = childXml } }
            });
            // Unsaved edit changes CloseBase.stackLimit to 50 -> Child gets PAP021
            WriteFrame(inputStream, new {
                jsonrpc = "2.0",
                method = "textDocument/didOpen",
                @params = new { textDocument = new { uri = baseUri, text = editedBaseXml } }
            });
            // Closing Base.xml without saving reverts to disk (10) -> Child's PAP021 clears
            WriteFrame(inputStream, new {
                jsonrpc = "2.0",
                method = "textDocument/didClose",
                @params = new { textDocument = new { uri = baseUri } }
            });
            // Open a non-existent base file in memory (simulating deleted file) and then close it
            var deletedPath = Path.Combine(tempDir, "DeletedBase.xml");
            var deletedUri = new Uri(deletedPath).AbsoluteUri;
            var deletedChildPath = Path.Combine(tempDir, "DeletedChild.xml");
            var deletedChildUri = new Uri(deletedChildPath).AbsoluteUri;
            const string deletedBaseXml =
                "<Defs><ThingDef Name=\"DeletedOnlyBase\" Abstract=\"True\"><stackLimit>50</stackLimit></ThingDef></Defs>";
            const string deletedChildXml =
                "<Defs><ThingDef ParentName=\"DeletedOnlyBase\"><defName>Child2</defName><stackLimit>50</stackLimit></ThingDef></Defs>";
            WriteFrame(inputStream, new {
                jsonrpc = "2.0",
                method = "textDocument/didOpen",
                @params = new { textDocument = new { uri = deletedUri, text = deletedBaseXml } }
            });
            WriteFrame(inputStream, new {
                jsonrpc = "2.0",
                method = "textDocument/didOpen",
                @params = new { textDocument = new { uri = deletedChildUri, text = deletedChildXml } }
            });
            WriteFrame(inputStream, new {
                jsonrpc = "2.0",
                method = "textDocument/didClose",
                @params = new { textDocument = new { uri = deletedUri } }
            });
            WriteFrame(inputStream, new { jsonrpc = "2.0", id = 2, method = "shutdown" });
            WriteFrame(inputStream, new { jsonrpc = "2.0", method = "exit" });
            inputStream.Position = 0;

            var outputStream = new MemoryStream();
            var analyzer = new DocumentAnalyzer(TestSchemas.CreateMinimalDefs(), inheritanceIndex: inheritance);
            var server = new LspServer(new JsonRpcTransport(inputStream, outputStream), analyzer, (_, _) => analyzer);

            Assert.Equal(0, await server.RunAsync());

            outputStream.Position = 0;
            var reader = new JsonRpcTransport(outputStream, Stream.Null);
            var childDiags = new List<List<string>>();
            var deletedChildDiags = new List<List<string>>();
            while (await reader.ReadMessageAsync() is { } msg) {
                using (msg) {
                    if (msg.RootElement.TryGetProperty("method", out var m) &&
                        m.GetString() == "textDocument/publishDiagnostics") {
                        var p = msg.RootElement.GetProperty("params");
                        var diagUri = p.GetProperty("uri").GetString();
                        var codes = p.GetProperty("diagnostics").EnumerateArray()
                            .Select(d => d.GetProperty("code").GetString()!).ToList();
                        if (diagUri == childUri) childDiags.Add(codes);
                        else if (diagUri == deletedChildUri) deletedChildDiags.Add(codes);
                    }
                }
            }

            // Child.xml: disk base=10 (clean) -> unsaved edit base=50 (PAP021) -> base closed/reverted to 10 (clean)
            Assert.True(childDiags.Count >= 3);
            Assert.Empty(childDiags[0]);
            Assert.Contains("PAP021", childDiags[1]);
            Assert.Empty(childDiags[2]);

            // DeletedChild.xml: while DeletedBase open (PAP021) -> DeletedBase closed & missing on disk (clean + removed)
            Assert.True(deletedChildDiags.Count >= 2);
            Assert.Contains("PAP021", deletedChildDiags[0]);
            Assert.Empty(deletedChildDiags[^1]);
            Assert.Null(inheritance.FindByName("DeletedOnlyBase"));
        } finally {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void WriteFrame(Stream stream, object payload) {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n");
        stream.Write(header);
        stream.Write(bytes);
    }
}