using System.Security.Cryptography;
using System.Text;
using Papyra.Server.Text;
using Papyra.Server.Xml;

namespace Papyra.Server.RimWorld;

internal static class VanillaXmlCache {
    private const string Magic = "PAPYRA_XML";
    private const int FormatVersion = 6;
    private const int ChecksumLength = 8;

    public static string GetDefaultCacheDirectory() {
        if (OperatingSystem.IsMacOS()) {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches",
                "Papyra");
        }

        if (OperatingSystem.IsLinux()) {
            var xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            return !string.IsNullOrWhiteSpace(xdg)
                ? Path.Combine(xdg, "papyra")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "papyra");
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Papyra",
            "Cache");
    }

    public static string BuildCacheKey(string fullRimWorldRoot, IReadOnlyList<string> expansionNames) {
        var versionPath = Path.Combine(fullRimWorldRoot, "Version.txt");
        var version = File.Exists(versionPath) ? File.ReadAllText(versionPath).Trim() : "";
        var expansions = string.Join("|", expansionNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        return $"{fullRimWorldRoot}\n{version}\n{expansions}";
    }

    public static string GetCacheFilePath(string cacheDirectory, string fullRimWorldRoot) {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullRimWorldRoot)))[..12]
            .ToLowerInvariant();
        return Path.Combine(cacheDirectory, $"vanilla-defs-{hash}.bin");
    }

    public static bool TryRead(
        string cacheFilePath,
        string expectedKey,
        out List<NamedDefEntry> namedEntries,
        out List<DefEntry> defEntries) {
        namedEntries = [];
        defEntries = [];
        if (!File.Exists(cacheFilePath)) return false;

        try {
            var data = File.ReadAllBytes(cacheFilePath);
            if (data.Length <= ChecksumLength) return false;

            var payloadLen = data.Length - ChecksumLength;
            Span<byte> actualHash = stackalloc byte[32];
            SHA256.HashData(data.AsSpan(0, payloadLen), actualHash);
            if (!actualHash[..ChecksumLength].SequenceEqual(data.AsSpan(payloadLen, ChecksumLength))) return false;

            using var ms = new MemoryStream(data, 0, payloadLen, writable: false);
            using var reader = new BinaryReader(ms, Encoding.UTF8);

            if (reader.ReadString() != Magic || reader.ReadInt32() != FormatVersion ||
                reader.ReadString() != expectedKey) {
                return false;
            }

            var fileCount = reader.Read7BitEncodedInt();
            if ((uint)fileCount > 200_000) return false;
            var files = new (string Path, string Uri, string FileName)[fileCount];
            for (var i = 0; i < fileCount; i++) {
                var path = reader.ReadString();
                files[i] = (path, reader.ReadString(), Path.GetFileName(path));
            }

            var stringCount = reader.Read7BitEncodedInt();
            if ((uint)stringCount > 500_000) return false;
            var strings = new string[stringCount];
            for (var i = 0; i < stringCount; i++) strings[i] = reader.ReadString();

            var namedCount = reader.Read7BitEncodedInt();
            if ((uint)namedCount > 200_000) return false;
            namedEntries = new List<NamedDefEntry>(namedCount);
            for (var i = 0; i < namedCount; i++) {
                var name = reader.ReadString();
                var parentName = ReadNullableString(reader);
                var defTagName = strings[reader.Read7BitEncodedInt()];
                var isAbstract = reader.ReadBoolean();
                var sourceLabel = strings[reader.Read7BitEncodedInt()];
                var file = files[reader.Read7BitEncodedInt()];
                var range = ReadRange(reader);
                var treeLen = reader.Read7BitEncodedInt();
                var treeOffset = (int)ms.Position;
                if (treeLen < 0 || treeOffset + treeLen > payloadLen) return false;
                ms.Position = treeOffset + treeLen;

                namedEntries.Add(new NamedDefEntry(
                    name, parentName, defTagName, isAbstract, isFromMod: false,
                    sourceLabel, file.Uri, file.Path, file.FileName, range,
                    new LazyElementSlice(data, treeOffset, treeLen, strings)));
            }

            var defCount = reader.Read7BitEncodedInt();
            if ((uint)defCount > 500_000) return false;
            defEntries = new List<DefEntry>(defCount);
            for (var i = 0; i < defCount; i++) {
                var defName = reader.ReadString();
                var defTagName = strings[reader.Read7BitEncodedInt()];
                var label = ReadNullableString(reader);
                var sourceLabel = strings[reader.Read7BitEncodedInt()];
                var file = files[reader.Read7BitEncodedInt()];
                var range = ReadRange(reader);

                defEntries.Add(new DefEntry(
                    defName, defTagName, label, IsFromMod: false,
                    sourceLabel, file.Uri, file.Path, file.FileName, range));
            }

            if (ms.Position != payloadLen) {
                namedEntries = [];
                defEntries = [];
                return false;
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
            if (Path.GetDirectoryName(cacheFilePath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);

            var fileIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            var files = new List<(string Path, string Uri)>(512);

            void InternFile(string path, string uri) {
                if (fileIndex.TryAdd(path, files.Count)) files.Add((path, uri));
            }

            var strIndex = new Dictionary<string, int>(2048, StringComparer.Ordinal);
            var strings = new List<string>(2048);

            void InternStr(string s) {
                if (strIndex.TryAdd(s, strings.Count)) strings.Add(s);
            }

            void InternTree(XmlElement el) {
                InternStr(el.Name);
                if (el.HasAttributes)
                    foreach (var a in el.Attributes)
                        InternStr(a.Name);
                if (el.HasChildren)
                    foreach (var c in el.Children)
                        InternTree(c);
            }

            foreach (var e in namedEntries) {
                InternFile(e.FilePath, e.Uri);
                InternStr(e.DefTagName);
                InternStr(e.SourceLabel);
                InternTree(e.Element);
            }

            foreach (var d in defEntries) {
                InternFile(d.FilePath, d.Uri);
                InternStr(d.DefTagName);
                InternStr(d.SourceLabel);
            }

            using var ms = new MemoryStream(512 * 1024);
            using var treeMs = new MemoryStream(4096);
            using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            using var treeWriter = new BinaryWriter(treeMs, Encoding.UTF8, leaveOpen: true);

            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(cacheKey);

            writer.Write7BitEncodedInt(files.Count);
            foreach (var (fp, uri) in files) {
                writer.Write(fp);
                writer.Write(uri);
            }

            writer.Write7BitEncodedInt(strings.Count);
            foreach (var s in strings) writer.Write(s);

            writer.Write7BitEncodedInt(namedEntries.Count);
            foreach (var e in namedEntries) {
                writer.Write(e.Name);
                WriteNullableString(writer, e.ParentName);
                writer.Write7BitEncodedInt(strIndex[e.DefTagName]);
                writer.Write(e.IsAbstract);
                writer.Write7BitEncodedInt(strIndex[e.SourceLabel]);
                writer.Write7BitEncodedInt(fileIndex[e.FilePath]);
                WriteRange(writer, e.NameRange);

                treeMs.SetLength(0);
                WriteElementTree(treeWriter, e.Element, strIndex);
                treeWriter.Flush();
                writer.Write7BitEncodedInt((int)treeMs.Length);
                writer.Write(treeMs.GetBuffer().AsSpan(0, (int)treeMs.Length));
            }

            writer.Write7BitEncodedInt(defEntries.Count);
            foreach (var d in defEntries) {
                writer.Write(d.DefName);
                writer.Write7BitEncodedInt(strIndex[d.DefTagName]);
                WriteNullableString(writer, d.Label);
                writer.Write7BitEncodedInt(strIndex[d.SourceLabel]);
                writer.Write7BitEncodedInt(fileIndex[d.FilePath]);
                WriteRange(writer, d.DefNameRange);
            }

            writer.Flush();
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(ms.GetBuffer().AsSpan(0, (int)ms.Length), hash);
            writer.Write(hash[..ChecksumLength]);
            writer.Flush();

            var tempPath = $"{cacheFilePath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            try {
                using (var fs = File.Create(tempPath)) fs.Write(ms.GetBuffer().AsSpan(0, (int)ms.Length));
                File.Move(tempPath, cacheFilePath, overwrite: true);
            } finally {
                if (File.Exists(tempPath)) {
                    try {
                        File.Delete(tempPath);
                    } catch {
                        /* best-effort */
                    }
                }
            }
        } catch {
            // Caching is strictly an optimization
        }
    }

    internal static XmlElement DeserializeElementTree(LazyElementSlice slice) {
        using var ms = new MemoryStream(slice.Data, slice.Offset, slice.Length, writable: false);
        using var reader = new BinaryReader(ms, Encoding.UTF8);
        return ReadElementTree(reader, parent: null, slice.Strings);
    }

    private static void WriteNullableString(BinaryWriter w, string? value) {
        w.Write(value is not null);
        if (value is not null) w.Write(value);
    }

    private static string? ReadNullableString(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

    private static void WriteRange(BinaryWriter w, TextRange r) {
        w.Write7BitEncodedInt(r.Start.Line);
        w.Write7BitEncodedInt(r.Start.Character);
        w.Write7BitEncodedInt(r.End.Line);
        w.Write7BitEncodedInt(r.End.Character);
    }

    private static TextRange ReadRange(BinaryReader r) => new(
        new TextPosition(r.Read7BitEncodedInt(), r.Read7BitEncodedInt()),
        new TextPosition(r.Read7BitEncodedInt(), r.Read7BitEncodedInt()));

    private static void WriteElementTree(BinaryWriter w, XmlElement el, Dictionary<string, int> strIndex) {
        w.Write7BitEncodedInt(strIndex[el.Name]);
        var flags = (byte)((el.IsSelfClosing ? 1 : 0) | (el.InnerText is not null ? 2 : 0) |
                           (el.HasOmittedChildren ? 4 : 0));
        w.Write(flags);
        if (el.InnerText is not null) w.Write(el.InnerText);

        var attrCount = el.HasAttributes ? el.Attributes.Count : 0;
        w.Write7BitEncodedInt(attrCount);
        if (attrCount > 0) {
            foreach (var a in el.Attributes) {
                w.Write7BitEncodedInt(strIndex[a.Name]);
                w.Write(a.Value);
            }
        }

        var childCount = el.HasChildren ? el.Children.Count : 0;
        w.Write7BitEncodedInt(childCount);
        if (childCount > 0) {
            foreach (var c in el.Children) WriteElementTree(w, c, strIndex);
        }
    }

    private static XmlElement ReadElementTree(BinaryReader r, XmlElement? parent, string[] strings) {
        var name = strings[r.Read7BitEncodedInt()];
        var flags = r.ReadByte();
        var el = new XmlElement {
            Name = name,
            NameSpan = default,
            OpenTagSpan = default,
            IsSelfClosing = (flags & 1) != 0,
            InnerText = (flags & 2) != 0 ? r.ReadString() : null,
            HasOmittedChildren = (flags & 4) != 0,
            IsOpenTagComplete = true,
            IsClosed = true,
            Parent = parent
        };

        var attrCount = r.Read7BitEncodedInt();
        for (var i = 0; i < attrCount; i++) {
            el.Attributes.Add(new XmlAttribute(strings[r.Read7BitEncodedInt()], default, r.ReadString(), default,
                default));
        }

        var childCount = r.Read7BitEncodedInt();
        for (var i = 0; i < childCount; i++) {
            el.Children.Add(ReadElementTree(r, el, strings));
        }

        return el;
    }
}