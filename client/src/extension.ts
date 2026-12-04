import * as path from "path";
import * as vscode from "vscode";
import {
  LanguageClient,
  LanguageClientOptions,
  ServerOptions,
} from "vscode-languageclient/node";

let client: LanguageClient | undefined;

export async function activate(context: vscode.ExtensionContext): Promise<void> {
  const config = vscode.workspace.getConfiguration("papyra");
  const dotnetPath = config.get<string>("dotnetPath") || "dotnet";
  const configuredDll = config.get<string>("serverDll");
  const rimworldPath = config.get<string>("rimworldPath") || "";
  const redundantDefaultSeverity =
    config.get<string>("diagnostics.redundantDefault") || "hint";

  const serverDll =
    configuredDll && configuredDll.trim().length > 0
      ? configuredDll
      : path.resolve(
          context.extensionPath,
          "..",
          "server",
          "Papyra.Server",
          "bin",
          "Debug",
          "net10.0",
          "Papyra.Server.dll"
        );

  const serverOptions: ServerOptions = {
    command: dotnetPath,
    args: [serverDll],
  };

  const clientOptions: LanguageClientOptions = {
    documentSelector: [{ scheme: "file", language: "xml" }],
    outputChannelName: "Papyra Language Server",
    initializationOptions: {
      rimworldPath,
      redundantDefaultSeverity,
    },
  };

  client = new LanguageClient(
    "papyra",
    "Papyra Language Server",
    serverOptions,
    clientOptions
  );

  await client.start();

  context.subscriptions.push(
    vscode.workspace.onDidChangeConfiguration(async (e) => {
      if (!client || !e.affectsConfiguration("papyra.diagnostics.redundantDefault")) {
        return;
      }
      const updated = vscode.workspace
        .getConfiguration("papyra")
        .get<string>("diagnostics.redundantDefault") || "hint";
      await client.sendNotification("workspace/didChangeConfiguration", {
        settings: {
          papyra: {
            diagnostics: {
              redundantDefault: updated,
            },
          },
        },
      });
    })
  );
}

export async function deactivate(): Promise<void> {
  if (client) {
    await client.stop();
  }
}
