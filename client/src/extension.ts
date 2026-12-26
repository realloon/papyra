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
const MANAGED_CLI_MARKER = "Managed by Papyra";

let client: LanguageClient | undefined;
let startPromise: Promise<void> | undefined;

export async function activate(context: vscode.ExtensionContext): Promise<void> {
  refreshManagedCliIfInstalled(context);

  context.subscriptions.push(
    vscode.commands.registerCommand("papyra.installCli", () =>
      installCliCommand(context)
    )
  );

  const preStartDisposables: vscode.Disposable[] = [];
  const disposePreStartListeners = () => {
    while (preStartDisposables.length > 0) {
      preStartDisposables.pop()?.dispose();
    }
  };
  context.subscriptions.push({ dispose: disposePreStartListeners });

  // Stop retrying on every keystroke after a startup failure until dotnetPath/rimworldPath changes.
  let startFailed = false;
  let startFailureNotified = false;
  const ensureStarted = (): Promise<void> => {
    if (startPromise) {
      return startPromise;
    }
    if (startFailed) {
      return Promise.resolve();
    }
    startPromise = startLanguageClient(context)
      .then(() => {
        disposePreStartListeners();
        startFailed = false;
        startFailureNotified = false;
      })
      .catch((err) => {
        startPromise = undefined;
        startFailed = true;
        if (!startFailureNotified) {
          startFailureNotified = true;
          const detail = err instanceof Error ? err.message : String(err);
          void vscode.window.showErrorMessage(
            `Papyra: Failed to start language server (${detail}).`
          );
        }
        throw err;
      });
    return startPromise;
  };

  const triggerLazyStart = () => {
    void ensureStarted().catch(() => {});
  };

  context.subscriptions.push(
    vscode.workspace.onDidChangeConfiguration(async (e) => {
      if (
        !client &&
        startFailed &&
        (e.affectsConfiguration("papyra.dotnetPath") ||
          e.affectsConfiguration("papyra.rimworldPath"))
      ) {
        startFailed = false;
        startFailureNotified = false;
        if (
          hasRimWorldWorkspace() ||
          vscode.workspace.textDocuments.some(isRimWorldXmlDocument)
        ) {
          triggerLazyStart();
        }
        return;
      }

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
        triggerLazyStart();
      }
    }),
    vscode.workspace.onDidChangeTextDocument((e) => {
      if (e.contentChanges.length > 0 && isRimWorldXmlDocument(e.document)) {
        triggerLazyStart();
      }
    }),
    vscode.workspace.onDidChangeWorkspaceFolders(() => {
      if (hasRimWorldWorkspace()) {
        triggerLazyStart();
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
    args: [serverDll, "--stdio"],
  };

  const dllWatcher = vscode.workspace.createFileSystemWatcher("**/Assemblies/*.dll");
  const xmlWatcher = vscode.workspace.createFileSystemWatcher("**/Defs/**/*.xml");
  const configWatcher = vscode.workspace.createFileSystemWatcher("**/.papyra.json");

  const clientOptions: LanguageClientOptions = {
    documentSelector: [{ scheme: "file", language: "xml" }],
    outputChannelName: "Papyra Language Server",
    initializationOptions: {
      rimworldPath,
      redundantDefaultSeverity,
    },
    synchronize: {
      fileEvents: [dllWatcher, xmlWatcher, configWatcher],
    },
  };

  const created = new LanguageClient(
    "papyra",
    "Papyra Language Server",
    serverOptions,
    clientOptions
  );

  try {
    await created.start();
  } catch (err) {
    dllWatcher.dispose();
    xmlWatcher.dispose();
    configWatcher.dispose();
    throw err;
  }

  context.subscriptions.push(dllWatcher, xmlWatcher, configWatcher);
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

// Lazy-start only on standard About.xml workspaces or RimWorld XML root tags so non-RimWorld XML
// (.csproj, pom.xml, etc.) never spawns dotnet. Generic Defs/Patches folder names are not matched.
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

function getCliShimPath(): string {
  if (process.platform === "win32") {
    const localAppData =
      process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local");
    return path.join(localAppData, "Papyra", "bin", "papyra.cmd");
  }
  return path.join(os.homedir(), ".local", "bin", "papyra");
}

function buildCliShimContent(dotnetPath: string, serverDll: string): string {
  if (process.platform === "win32") {
    return `@echo off\r\nREM ${MANAGED_CLI_MARKER}\r\n"${dotnetPath}" "${serverDll}" %*\r\n`;
  }
  const esc = (s: string) => s.replace(/'/g, "'\\''");
  return `#!/bin/sh\n# ${MANAGED_CLI_MARKER}\nexec '${esc(dotnetPath)}' '${esc(serverDll)}' "$@"\n`;
}

function writeCliShim(shimPath: string, content: string): void {
  fs.mkdirSync(path.dirname(shimPath), { recursive: true });
  fs.writeFileSync(shimPath, content, "utf8");
  if (process.platform !== "win32") {
    fs.chmodSync(shimPath, 0o755);
  }
}

type CliShimSyncResult =
  | { status: "ok"; shimPath: string }
  | { status: "skipped" }
  | { status: "error"; message: string };

function syncManagedCliShim(
  context: vscode.ExtensionContext,
  createIfMissing: boolean
): CliShimSyncResult {
  const shimPath = getCliShimPath();
  const exists = fs.existsSync(shimPath);
  if (!exists && !createIfMissing) {
    return { status: "skipped" };
  }

  let existing: string | undefined;
  if (exists) {
    try {
      existing = fs.readFileSync(shimPath, "utf8");
    } catch (err) {
      return {
        status: "error",
        message: `Papyra: Failed to read '${shimPath}': ${err instanceof Error ? err.message : String(err)}`,
      };
    }

    if (!existing.includes(MANAGED_CLI_MARKER)) {
      return createIfMissing
        ? {
            status: "error",
            message: `Papyra: Existing file at '${shimPath}' is not managed by Papyra and was not overwritten.`,
          }
        : { status: "skipped" };
    }
  }

  const serverDll = resolveServerDll(context);
  if (!serverDll) {
    return {
      status: "error",
      message:
        "Papyra: Could not locate Papyra.Server.dll. Try reinstalling the extension.",
    };
  }

  const configuredDotnet =
    vscode.workspace.getConfiguration("papyra").get<string>("dotnetPath") || "";
  const expected = buildCliShimContent(
    resolveDotnetPath(configuredDotnet),
    serverDll
  );

  if (existing !== expected) {
    try {
      writeCliShim(shimPath, expected);
    } catch (err) {
      return {
        status: "error",
        message: `Papyra: Failed to install CLI at '${shimPath}': ${err instanceof Error ? err.message : String(err)}`,
      };
    }
  }

  return { status: "ok", shimPath };
}

// Only refresh in Production so F5 dev sessions do not overwrite the installed CLI shim.
function refreshManagedCliIfInstalled(context: vscode.ExtensionContext): void {
  if (context.extensionMode !== vscode.ExtensionMode.Production) return;
  syncManagedCliShim(context, false);
}

function installCliCommand(context: vscode.ExtensionContext): void {
  const result = syncManagedCliShim(context, true);
  if (result.status === "error") {
    void vscode.window.showErrorMessage(result.message);
    return;
  }
  if (result.status !== "ok") return;

  const shimDir = path.dirname(result.shimPath);
  if (isDirectoryInPath(shimDir)) {
    void vscode.window.showInformationMessage(
      `Papyra CLI installed at ${result.shimPath}.`
    );
  } else {
    void vscode.window.showInformationMessage(
      `Papyra CLI installed at ${result.shimPath}. Add '${shimDir}' to your PATH to run 'papyra' from any terminal.`
    );
  }
}

function isDirectoryInPath(targetDir: string): boolean {
  const normalize = (p: string) => {
    const resolved = path.resolve(p).replace(/[\\/]+$/, "");
    return process.platform === "win32" ? resolved.toLowerCase() : resolved;
  };
  const target = normalize(targetDir);
  return (process.env.PATH || "")
    .split(path.delimiter)
    .some((entry) => entry.length > 0 && normalize(entry) === target);
}
