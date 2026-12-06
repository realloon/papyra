using System.Security.Cryptography;
using System.Text;
using Papyra.Server.Text;
using Papyra.Server.Xml;

namespace Papyra.Server.RimWorld;

internal static class VanillaXmlCache {
    private const string Magic = "PAPYRA_XML";
    private const int FormatVersion = 1;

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
        out List<NamedDefEntry> entries) {
        entries = [];
        if (!File.Exists(cacheFilePath)) {
            return false;
        }

        try {
            using var stream = new FileStream(cacheFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);

            if (reader.ReadString() != Magic) return false;
            if (reader.ReadInt32() != FormatVersion) return false;
            if (reader.ReadString() != expectedKey) return false;

            var count = reader.ReadInt32();
            if (count < 0 || count > 200_000) return false;

            entries = new List<NamedDefEntry>(count);
            for (var i = 0; i < count; i++) {
                entries.Add(ReadNamedDefEntry(reader));
            }

            return true;
        } catch {
            entries = [];
            return false;
        }
    }

    public static void TryWrite(
        string cacheFilePath,
        string cacheKey,
        IReadOnlyList<NamedDefEntry> entries) {
        try {
            var dir = Path.GetDirectoryName(cacheFilePath);
            if (!string.IsNullOrWhiteSpace(dir)) {
                Directory.CreateDirectory(dir);
            }

            var tempPath = $"{cacheFilePath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            try {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false)) {
                    writer.Write(Magic);
                    writer.Write(FormatVersion);
                    writer.Write(cacheKey);
                    writer.Write(entries.Count);

                    foreach (var entry in entries) {
                        WriteNamedDefEntry(writer, entry);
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

    private static void WriteNamedDefEntry(BinaryWriter writer, NamedDefEntry entry) {
        writer.Write(entry.Name);
        WriteNullableString(writer, entry.ParentName);
        writer.Write(entry.DefTagName);
        writer.Write(entry.IsAbstract);
        writer.Write(entry.SourceLabel);
        writer.Write(entry.Uri);
        writer.Write(entry.FilePath);
        writer.Write(entry.NameRange.Start.Line);
        writer.Write(entry.NameRange.Start.Character);
        writer.Write(entry.NameRange.End.Line);
        writer.Write(entry.NameRange.End.Character);
        WriteElementTree(writer, entry.Element);
    }

    private static NamedDefEntry ReadNamedDefEntry(BinaryReader reader) {
        var name = reader.ReadString();
        var parentName = ReadNullableString(reader);
        var defTagName = reader.ReadString();
        var isAbstract = reader.ReadBoolean();
        var sourceLabel = reader.ReadString();
        var uri = reader.ReadString();
        var filePath = reader.ReadString();
        var startLine = reader.ReadInt32();
        var startChar = reader.ReadInt32();
        var endLine = reader.ReadInt32();
        var endChar = reader.ReadInt32();
        var element = ReadElementTree(reader, parent: null);

        return new NamedDefEntry(
            Name: name,
            ParentName: parentName,
            DefTagName: defTagName,
            IsAbstract: isAbstract,
            IsFromMod: false,
            SourceLabel: sourceLabel,
            Uri: uri,
            FilePath: filePath,
            NameRange: new TextRange(new TextPosition(startLine, startChar), new TextPosition(endLine, endChar)),
            Element: element);
    }

    private static void WriteElementTree(BinaryWriter writer, XmlElement element) {
        writer.Write(element.Name);
        writer.Write(element.IsSelfClosing);
        WriteNullableString(writer, element.InnerText);

        // Only serialize attributes relevant to inheritance resolution (Inherit / IsNull / Name / ParentName)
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
