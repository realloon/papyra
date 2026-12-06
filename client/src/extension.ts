import * as fs from "fs";
import * as os from "os";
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
  const configuredDotnet = config.get<string>("dotnetPath") || "dotnet";
  const configuredDll = config.get<string>("serverDll") || "";
  const rimworldPath = config.get<string>("rimworldPath") || "";
  const redundantDefaultSeverity =
    config.get<string>("diagnostics.redundantDefault") || "hint";

  const serverDll = resolveServerDll(context, configuredDll);
  if (!serverDll) {
    void vscode.window.showErrorMessage(
      "Papyra: Could not locate Papyra.Server.dll. Check 'papyra.serverDll' or reinstall the extension."
    );
    return;
  }

  const dotnetPath = resolveDotnetPath(configuredDotnet);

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
      const updated =
        vscode.workspace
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

function resolveServerDll(
  context: vscode.ExtensionContext,
  configuredDll: string
): string | undefined {
  if (configuredDll.trim().length > 0) {
    return fs.existsSync(configuredDll) ? configuredDll : undefined;
  }

  const bundled = path.join(context.extensionPath, "server", "Papyra.Server.dll");
  if (fs.existsSync(bundled)) {
    return bundled;
  }

  const devBuild = path.resolve(
    context.extensionPath,
    "..",
    "server",
    "Papyra.Server",
    "bin",
    "Debug",
    "net10.0",
    "Papyra.Server.dll"
  );
  if (fs.existsSync(devBuild)) {
    return devBuild;
  }

  return undefined;
}

function resolveDotnetPath(configuredDotnet: string): string {
  const trimmed = configuredDotnet.trim();
  if (trimmed.length > 0 && trimmed !== "dotnet") {
    return trimmed;
  }

  const exeName = process.platform === "win32" ? "dotnet.exe" : "dotnet";
  const pathEnv = process.env.PATH || "";
  for (const dir of pathEnv.split(path.delimiter)) {
    if (!dir) continue;
    const candidate = path.join(dir, exeName);
    if (fs.existsSync(candidate)) {
      return candidate;
    }
  }

  const home = os.homedir();
  const fallbacks =
    process.platform === "win32"
      ? [path.join(process.env.ProgramFiles || "C:\\Program Files", "dotnet", "dotnet.exe")]
      : [
          path.join(home, ".local", "bin", "dotnet"),
          path.join(home, ".dotnet", "dotnet"),
          "/usr/local/share/dotnet/dotnet",
          "/usr/local/bin/dotnet",
          "/opt/homebrew/bin/dotnet",
        ];

  for (const candidate of fallbacks) {
    if (fs.existsSync(candidate)) {
      return candidate;
    }
  }

  return "dotnet";
}
