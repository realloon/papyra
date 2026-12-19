import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import * as vscode from "vscode";
import {
  LanguageClient,
  LanguageClientOptions,
  ServerOptions,
} from "vscode-languageclient/node";

const RIMWORLD_ROOT_TAGS = new Set(["Defs", "ModMetaData", "Patch"]);

let client: LanguageClient | undefined;
let startPromise: Promise<void> | undefined;

export async function activate(context: vscode.ExtensionContext): Promise<void> {
  const preStartDisposables: vscode.Disposable[] = [];
  const disposePreStartListeners = () => {
    while (preStartDisposables.length > 0) {
      preStartDisposables.pop()?.dispose();
    }
  };
  context.subscriptions.push({ dispose: disposePreStartListeners });

  const ensureStarted = (): Promise<void> => {
    if (startPromise) {
      return startPromise;
    }
    disposePreStartListeners();
    startPromise = startLanguageClient(context).catch((err) => {
      startPromise = undefined;
      throw err;
    });
    return startPromise;
  };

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

  if (
    hasRimWorldWorkspace() ||
    vscode.workspace.textDocuments.some(isRimWorldXmlDocument)
  ) {
    await ensureStarted();
    return;
  }

  preStartDisposables.push(
    vscode.workspace.onDidOpenTextDocument((doc) => {
      if (isRimWorldXmlDocument(doc)) {
        void ensureStarted().catch(() => {});
      }
    }),
    vscode.workspace.onDidChangeTextDocument((e) => {
      if (e.contentChanges.length > 0 && isRimWorldXmlDocument(e.document)) {
        void ensureStarted().catch(() => {});
      }
    }),
    vscode.workspace.onDidChangeWorkspaceFolders(() => {
      if (hasRimWorldWorkspace()) {
        void ensureStarted().catch(() => {});
      }
    })
  );
}

async function startLanguageClient(
  context: vscode.ExtensionContext
): Promise<void> {
  const config = vscode.workspace.getConfiguration("papyra");
  const configuredDotnet = config.get<string>("dotnetPath") || "";
  const rimworldPath = config.get<string>("rimworldPath") || "";
  const redundantDefaultSeverity =
    config.get<string>("diagnostics.redundantDefault") || "hint";

  const serverDll = resolveServerDll(context);
  if (!serverDll) {
    void vscode.window.showErrorMessage(
      "Papyra: Could not locate Papyra.Server.dll. Try reinstalling the extension."
    );
    return;
  }

  const dotnetPath = resolveDotnetPath(configuredDotnet);

  const serverOptions: ServerOptions = {
    command: dotnetPath,
    args: [serverDll],
  };

  const dllWatcher = vscode.workspace.createFileSystemWatcher("**/Assemblies/*.dll");
  const xmlWatcher = vscode.workspace.createFileSystemWatcher("**/Defs/**/*.xml");
  context.subscriptions.push(dllWatcher, xmlWatcher);

  const clientOptions: LanguageClientOptions = {
    documentSelector: [{ scheme: "file", language: "xml" }],
    outputChannelName: "Papyra Language Server",
    initializationOptions: {
      rimworldPath,
      redundantDefaultSeverity,
    },
    synchronize: {
      fileEvents: [dllWatcher, xmlWatcher],
    },
  };

  const created = new LanguageClient(
    "papyra",
    "Papyra Language Server",
    serverOptions,
    clientOptions
  );

  await created.start();
  client = created;
}

export async function deactivate(): Promise<void> {
  const running = client;
  client = undefined;
  startPromise = undefined;
  if (running) {
    await running.stop();
  }
}

function hasRimWorldWorkspace(): boolean {
  const folders = vscode.workspace.workspaceFolders;
  if (!folders) return false;
  return folders.some((f) => isRimWorldFolder(f.uri.fsPath));
}

function isRimWorldFolder(root: string): boolean {
  return (
    fs.existsSync(path.join(root, "About", "About.xml")) ||
    fs.existsSync(path.join(root, "Data", "Core", "About", "About.xml")) ||
    fs.existsSync(
      path.join(root, "RimWorld.app", "Data", "Core", "About", "About.xml")
    )
  );
}

function isRimWorldXmlDocument(doc: vscode.TextDocument): boolean {
  if (doc.uri.scheme !== "file" || doc.languageId !== "xml" || doc.lineCount === 0) {
    return false;
  }
  const endPos =
    doc.lineCount > 128
      ? new vscode.Position(128, 0)
      : doc.lineAt(doc.lineCount - 1).range.end;
  const head = doc.getText(new vscode.Range(new vscode.Position(0, 0), endPos));
  return hasRimWorldRootTag(head);
}

function hasRimWorldRootTag(text: string): boolean {
  let i = text.startsWith("\uFEFF") ? 1 : 0;
  const len = text.length;

  while (i < len) {
    while (i < len && isWhitespace(text.charCodeAt(i))) i++;
    if (i >= len || text.charCodeAt(i) !== 60 /* < */) return false;

    if (text.startsWith("<!--", i)) {
      const end = text.indexOf("-->", i + 4);
      if (end < 0) return false;
      i = end + 3;
      continue;
    }

    if (text.startsWith("<?", i)) {
      const end = text.indexOf("?>", i + 2);
      if (end < 0) return false;
      i = end + 2;
      continue;
    }

    if (text.startsWith("<!", i)) {
      const end = text.indexOf(">", i + 2);
      if (end < 0) return false;
      i = end + 1;
      continue;
    }

    const nameStart = i + 1;
    let nameEnd = nameStart;
    while (nameEnd < len && isTagNameChar(text.charCodeAt(nameEnd))) nameEnd++;
    if (nameEnd === nameStart || nameEnd >= len) return false;

    const next = text.charCodeAt(nameEnd);
    if (!isWhitespace(next) && next !== 62 /* > */ && next !== 47 /* / */) {
      return false;
    }

    return RIMWORLD_ROOT_TAGS.has(text.slice(nameStart, nameEnd));
  }

  return false;
}

function isWhitespace(code: number): boolean {
  return code === 32 || code === 9 || code === 10 || code === 13;
}

function isTagNameChar(code: number): boolean {
  return (
    (code >= 65 && code <= 90) ||
    (code >= 97 && code <= 122) ||
    (code >= 48 && code <= 57) ||
    code === 95 ||
    code === 45 ||
    code === 46 ||
    code === 58
  );
}

function resolveServerDll(context: vscode.ExtensionContext): string | undefined {
  const bundled = path.join(context.extensionPath, "server", "Papyra.Server.dll");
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

  const candidates =
    context.extensionMode === vscode.ExtensionMode.Development
      ? [devBuild, bundled]
      : [bundled, devBuild];

  return candidates.find((p) => fs.existsSync(p));
}

function resolveDotnetPath(configuredDotnet: string): string {
  const trimmed = configuredDotnet.trim();
  if (trimmed.length > 0) {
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
