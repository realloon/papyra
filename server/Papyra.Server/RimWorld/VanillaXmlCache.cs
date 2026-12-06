using System.Security.Cryptography;
using System.Text;
using Papyra.Server.Text;
using Papyra.Server.Xml;

namespace Papyra.Server.RimWorld;

internal static class VanillaXmlCache {
    private const string Magic = "PAPYRA_XML";
    private const int FormatVersion = 2;

    public static string GetDefaultCacheDirectory() {
        if (OperatingSystem.IsMacOS()) {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, "Library", "Caches", "Papyra");
        }

        if (OperatingSystem.IsLinux()) {
            var xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            if (!string.IsNullOrWhiteSpace(xdg)) {
                return Path.Combine(xdg, "papyra");
            }
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".cache", "papyra");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Papyra", "Cache");
    }

    public static string BuildCacheKey(string rimWorldRoot, IReadOnlyList<string> expansionNames) {
        var fullRoot = Path.GetFullPath(rimWorldRoot);
        var versionPath = Path.Combine(fullRoot, "Version.txt");
        var versionText = File.Exists(versionPath)
            ? File.ReadAllText(versionPath).Trim()
            : "";

        var expansions = string.Join("|", expansionNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        return $"{fullRoot}\n{versionText}\n{expansions}";
    }

    public static string GetCacheFilePath(string cacheDirectory, string rimWorldRoot) {
        var fullRoot = Path.GetFullPath(rimWorldRoot);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullRoot)))[..12].ToLowerInvariant();
        return Path.Combine(cacheDirectory, $"vanilla-defs-{hash}.bin");
    }

    public static bool TryRead(
        string cacheFilePath,
        string expectedKey,
        out List<NamedDefEntry> namedEntries,
        out List<DefEntry> defEntries) {
        namedEntries = [];
        defEntries = [];
        if (!File.Exists(cacheFilePath)) {
            return false;
        }

        try {
            using var stream = new FileStream(cacheFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);

            if (reader.ReadString() != Magic) return false;
            if (reader.ReadInt32() != FormatVersion) return false;
            if (reader.ReadString() != expectedKey) return false;

            // String tables to avoid duplicating FilePath/Uri/SourceLabel/DefTagName across 13k+ entries
            var fileCount = reader.ReadInt32();
            if (fileCount < 0 || fileCount > 200_000) return false;
            var filePaths = new string[fileCount];
            var fileUris = new string[fileCount];
            for (var i = 0; i < fileCount; i++) {
                filePaths[i] = reader.ReadString();
                fileUris[i] = reader.ReadString();
            }

            var strings = ReadStringTable(reader);

            var namedCount = reader.ReadInt32();
            if (namedCount < 0 || namedCount > 200_000) return false;

            namedEntries = new List<NamedDefEntry>(namedCount);
            for (var i = 0; i < namedCount; i++) {
                namedEntries.Add(ReadNamedDefEntry(reader, filePaths, fileUris, strings));
            }

            var defCount = reader.ReadInt32();
            if (defCount < 0 || defCount > 500_000) return false;

            defEntries = new List<DefEntry>(defCount);
            for (var i = 0; i < defCount; i++) {
                defEntries.Add(ReadDefEntry(reader, filePaths, fileUris, strings));
            }

            return true;
        } catch {
            namedEntries = [];
            defEntries = [];
            return false;
        }
    }

    public static void TryWrite(
        string cacheFilePath,
        string cacheKey,
        IReadOnlyList<NamedDefEntry> namedEntries,
        IReadOnlyList<DefEntry> defEntries) {
        try {
            var dir = Path.GetDirectoryName(cacheFilePath);
            if (!string.IsNullOrWhiteSpace(dir)) {
                Directory.CreateDirectory(dir);
            }

            // Build deduplicated file & string tables
            var fileIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
            var files = new List<(string FilePath, string Uri)>();
            void InternFile(string filePath, string uri) {
                if (fileIndexMap.ContainsKey(filePath)) return;
                fileIndexMap[filePath] = files.Count;
                files.Add((filePath, uri));
            }

            var stringIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
            var strings = new List<string>();
            void InternString(string value) {
                if (stringIndexMap.ContainsKey(value)) return;
                stringIndexMap[value] = strings.Count;
                strings.Add(value);
            }

            foreach (var entry in namedEntries) {
                InternFile(entry.FilePath, entry.Uri);
                InternString(entry.DefTagName);
                InternString(entry.SourceLabel);
            }

            foreach (var def in defEntries) {
                InternFile(def.FilePath, def.Uri);
                InternString(def.DefTagName);
                InternString(def.SourceLabel);
            }

            var tempPath = $"{cacheFilePath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            try {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false)) {
                    writer.Write(Magic);
                    writer.Write(FormatVersion);
                    writer.Write(cacheKey);

                    writer.Write(files.Count);
                    foreach (var (fp, uri) in files) {
                        writer.Write(fp);
                        writer.Write(uri);
                    }

                    writer.Write(strings.Count);
                    foreach (var s in strings) {
                        writer.Write(s);
                    }

                    writer.Write(namedEntries.Count);
                    foreach (var entry in namedEntries) {
                        WriteNamedDefEntry(writer, entry, fileIndexMap[entry.FilePath], stringIndexMap[entry.DefTagName], stringIndexMap[entry.SourceLabel]);
                    }

                    writer.Write(defEntries.Count);
                    foreach (var def in defEntries) {
                        WriteDefEntry(writer, def, fileIndexMap[def.FilePath], stringIndexMap[def.DefTagName], stringIndexMap[def.SourceLabel]);
                    }
                }

                File.Move(tempPath, cacheFilePath, overwrite: true);
            } finally {
                if (File.Exists(tempPath)) {
                    try {
                        File.Delete(tempPath);
                    } catch {
                        // Best-effort temp cleanup
                    }
                }
            }
        } catch {
            // Caching is strictly an optimization; never fail LSP startup on cache write errors
        }
    }

    private static string[] ReadStringTable(BinaryReader reader) {
        var count = reader.ReadInt32();
        if (count < 0 || count > 200_000) throw new InvalidDataException();
        var table = new string[count];
        for (var i = 0; i < count; i++) {
            table[i] = reader.ReadString();
        }
        return table;
    }

    private static void WriteNamedDefEntry(
        BinaryWriter writer,
        NamedDefEntry entry,
        int fileIndex,
        int tagIndex,
        int sourceIndex) {
        writer.Write(entry.Name);
        WriteNullableString(writer, entry.ParentName);
        writer.Write(tagIndex);
        writer.Write(entry.IsAbstract);
        writer.Write(sourceIndex);
        writer.Write(fileIndex);
        WriteRange(writer, entry.NameRange);
        WriteElementTree(writer, entry.Element);
    }

    private static NamedDefEntry ReadNamedDefEntry(
        BinaryReader reader,
        string[] filePaths,
        string[] fileUris,
        string[] strings) {
        var name = reader.ReadString();
        var parentName = ReadNullableString(reader);
        var defTagName = strings[reader.ReadInt32()];
        var isAbstract = reader.ReadBoolean();
        var sourceLabel = strings[reader.ReadInt32()];
        var fileIndex = reader.ReadInt32();
        var nameRange = ReadRange(reader);
        var element = ReadElementTree(reader, parent: null);

        return new NamedDefEntry(
            Name: name,
            ParentName: parentName,
            DefTagName: defTagName,
            IsAbstract: isAbstract,
            IsFromMod: false,
            SourceLabel: sourceLabel,
            Uri: fileUris[fileIndex],
            FilePath: filePaths[fileIndex],
            NameRange: nameRange,
            Element: element);
    }

    private static void WriteDefEntry(
        BinaryWriter writer,
        DefEntry def,
        int fileIndex,
        int tagIndex,
        int sourceIndex) {
        writer.Write(def.DefName);
        writer.Write(tagIndex);
        WriteNullableString(writer, def.Label);
        writer.Write(sourceIndex);
        writer.Write(fileIndex);
        WriteRange(writer, def.DefNameRange);
    }

    private static DefEntry ReadDefEntry(
        BinaryReader reader,
        string[] filePaths,
        string[] fileUris,
        string[] strings) {
        var defName = reader.ReadString();
        var defTagName = strings[reader.ReadInt32()];
        var label = ReadNullableString(reader);
        var sourceLabel = strings[reader.ReadInt32()];
        var fileIndex = reader.ReadInt32();
        var range = ReadRange(reader);

        return new DefEntry(
            DefName: defName,
            DefTagName: defTagName,
            Label: label,
            IsFromMod: false,
            SourceLabel: sourceLabel,
            Uri: fileUris[fileIndex],
            FilePath: filePaths[fileIndex],
            DefNameRange: range);
    }

    private static void WriteRange(BinaryWriter writer, TextRange range) {
        writer.Write(range.Start.Line);
        writer.Write(range.Start.Character);
        writer.Write(range.End.Line);
        writer.Write(range.End.Character);
    }

    private static TextRange ReadRange(BinaryReader reader) =>
        new(
            new TextPosition(reader.ReadInt32(), reader.ReadInt32()),
            new TextPosition(reader.ReadInt32(), reader.ReadInt32()));

    private static void WriteElementTree(BinaryWriter writer, XmlElement element) {
        writer.Write(element.Name);
        writer.Write(element.IsSelfClosing);
        WriteNullableString(writer, element.InnerText);

        var relevantAttrs = element.Attributes
            .Where(a =>
                a.Name.Equals("Inherit", StringComparison.OrdinalIgnoreCase) ||
                a.Name.Equals("IsNull", StringComparison.OrdinalIgnoreCase) ||
                a.Name.Equals("Name", StringComparison.OrdinalIgnoreCase) ||
                a.Name.Equals("ParentName", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        writer.Write(relevantAttrs.Length);
        foreach (var attr in relevantAttrs) {
            writer.Write(attr.Name);
            writer.Write(attr.Value);
        }

        // Skip <li> list subtrees (not used in scalar/object inheritance resolution)
        var relevantChildren = element.Children
            .Where(c => c.IsOpenTagComplete && c.Name != "li")
            .ToArray();

        writer.Write(relevantChildren.Length);
        foreach (var child in relevantChildren) {
            WriteElementTree(writer, child);
        }
    }

    private static XmlElement ReadElementTree(BinaryReader reader, XmlElement? parent) {
        var name = reader.ReadString();
        var isSelfClosing = reader.ReadBoolean();
        var innerText = ReadNullableString(reader);

        var element = new XmlElement {
            Name = name,
            NameSpan = default,
            OpenTagSpan = default,
            IsSelfClosing = isSelfClosing,
            IsOpenTagComplete = true,
            IsClosed = true,
            Parent = parent,
            InnerText = innerText
        };

        var attrCount = reader.ReadInt32();
        for (var i = 0; i < attrCount; i++) {
            var attrName = reader.ReadString();
            var attrValue = reader.ReadString();
            element.Attributes.Add(new XmlAttribute(attrName, default, attrValue, default, default));
        }

        var childCount = reader.ReadInt32();
        for (var i = 0; i < childCount; i++) {
            element.Children.Add(ReadElementTree(reader, element));
        }

        return element;
    }

    private static void WriteNullableString(BinaryWriter writer, string? value) {
        if (value is null) {
            writer.Write(false);
        } else {
            writer.Write(true);
            writer.Write(value);
        }
    }

    private static string? ReadNullableString(BinaryReader reader) =>
        reader.ReadBoolean() ? reader.ReadString() : null;
}
