using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Papyra.Server.Text;
using Papyra.Server.Xml;

namespace Papyra.Server.RimWorld;

internal static class VanillaXmlCache {
    private const string Magic = "PAPYRA_XML";
    private const int FormatVersion = 4;
    private const int ChecksumLength = 8;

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
            var data = File.ReadAllBytes(cacheFilePath);
            if (data.Length <= ChecksumLength) return false;

            // Verify 8-byte SHA-256 integrity trailer so any corruption (including inside lazy subtrees)
            // cleanly triggers fallback to XML re-scanning instead of throwing later during hover/diagnose.
            var payloadLen = data.Length - ChecksumLength;
            Span<byte> actualHash = stackalloc byte[32];
            SHA256.HashData(data.AsSpan(0, payloadLen), actualHash);
            if (!actualHash[..ChecksumLength].SequenceEqual(data.AsSpan(payloadLen, ChecksumLength))) {
                return false;
            }

            var reader = new SpanReader(data.AsSpan(0, payloadLen));

            if (reader.ReadString() != Magic) return false;
            if (reader.ReadInt32() != FormatVersion) return false;
            if (reader.ReadString() != expectedKey) return false;

            var fileCount = reader.ReadVarInt();
            if (fileCount < 0 || fileCount > 200_000) return false;
            var filePaths = new string[fileCount];
            var fileUris = new string[fileCount];
            var fileNames = new string[fileCount];
            for (var i = 0; i < fileCount; i++) {
                var fp = reader.ReadString();
                filePaths[i] = fp;
                fileUris[i] = reader.ReadString();
                fileNames[i] = Path.GetFileName(fp);
            }

            var stringCount = reader.ReadVarInt();
            if (stringCount < 0 || stringCount > 500_000) return false;
            var strings = new string[stringCount];
            for (var i = 0; i < stringCount; i++) {
                strings[i] = reader.ReadString();
            }

            var namedCount = reader.ReadVarInt();
            if (namedCount < 0 || namedCount > 200_000) return false;

            namedEntries = new List<NamedDefEntry>(namedCount);
            for (var i = 0; i < namedCount; i++) {
                namedEntries.Add(ReadNamedDefEntry(ref reader, data, filePaths, fileUris, fileNames, strings));
            }

            var defCount = reader.ReadVarInt();
            if (defCount < 0 || defCount > 500_000) return false;

            defEntries = new List<DefEntry>(defCount);
            for (var i = 0; i < defCount; i++) {
                defEntries.Add(ReadDefEntry(ref reader, filePaths, fileUris, fileNames, strings));
            }

            // Verify exact consumption up to checksum trailer
            if (reader.Position != payloadLen) {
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
            var dir = Path.GetDirectoryName(cacheFilePath);
            if (!string.IsNullOrWhiteSpace(dir)) {
                Directory.CreateDirectory(dir);
            }

            // Build deduplicated file & string tables (including XML element/attribute names!)
            var fileIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
            var files = new List<(string FilePath, string Uri)>(512);
            int InternFile(string filePath, string uri) {
                if (fileIndexMap.TryGetValue(filePath, out var existing)) return existing;
                var idx = files.Count;
                fileIndexMap[filePath] = idx;
                files.Add((filePath, uri));
                return idx;
            }

            var stringIndexMap = new Dictionary<string, int>(2048, StringComparer.Ordinal);
            var strings = new List<string>(2048);
            int InternString(string value) {
                if (stringIndexMap.TryGetValue(value, out var existing)) return existing;
                var idx = strings.Count;
                stringIndexMap[value] = idx;
                strings.Add(value);
                return idx;
            }

            void InternElementStrings(XmlElement el) {
                InternString(el.Name);
                if (el.HasAttributes) {
                    foreach (var attr in el.Attributes) {
                        if (IsRelevantAttrName(attr.Name)) {
                            InternString(attr.Name);
                        }
                    }
                }
                if (el.HasChildren) {
                    foreach (var child in el.Children) {
                        if (child.IsOpenTagComplete && child.Name != "li") {
                            InternElementStrings(child);
                        }
                    }
                }
            }

            foreach (var entry in namedEntries) {
                InternFile(entry.FilePath, entry.Uri);
                InternString(entry.DefTagName);
                InternString(entry.SourceLabel);
                InternElementStrings(entry.Element);
            }

            foreach (var def in defEntries) {
                InternFile(def.FilePath, def.Uri);
                InternString(def.DefTagName);
                InternString(def.SourceLabel);
            }

            var mainBuf = new ArrayBufferWriter<byte>(512 * 1024);
            var treeBuf = new ArrayBufferWriter<byte>(4096);
            var writer = new SpanWriter(mainBuf);

            writer.WriteString(Magic);
            writer.WriteInt32(FormatVersion);
            writer.WriteString(cacheKey);

            writer.WriteVarInt(files.Count);
            foreach (var (fp, uri) in files) {
                writer.WriteString(fp);
                writer.WriteString(uri);
            }

            writer.WriteVarInt(strings.Count);
            foreach (var s in strings) {
                writer.WriteString(s);
            }

            writer.WriteVarInt(namedEntries.Count);
            foreach (var entry in namedEntries) {
                WriteNamedDefEntry(
                    ref writer,
                    treeBuf,
                    entry,
                    fileIndexMap[entry.FilePath],
                    stringIndexMap[entry.DefTagName],
                    stringIndexMap[entry.SourceLabel],
                    stringIndexMap);
            }

            writer.WriteVarInt(defEntries.Count);
            foreach (var def in defEntries) {
                WriteDefEntry(
                    ref writer,
                    def,
                    fileIndexMap[def.FilePath],
                    stringIndexMap[def.DefTagName],
                    stringIndexMap[def.SourceLabel]);
            }

            // Append 8-byte SHA-256 integrity trailer over the entire payload
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(mainBuf.WrittenSpan, hash);
            writer.WriteRawBytes(hash[..ChecksumLength]);

            var tempPath = $"{cacheFilePath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            try {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None)) {
                    fs.Write(mainBuf.WrittenSpan);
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

    internal static XmlElement DeserializeElementTree(byte[] data, int offset, int length, string[] strings) {
        var reader = new SpanReader(data.AsSpan(offset, length));
        return ReadElementTree(ref reader, parent: null, strings);
    }

    private static bool IsRelevantAttrName(string name) =>
        name.Equals("Inherit", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("IsNull", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Name", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ParentName", StringComparison.OrdinalIgnoreCase);

    private static void WriteNamedDefEntry(
        ref SpanWriter writer,
        ArrayBufferWriter<byte> treeBuf,
        NamedDefEntry entry,
        int fileIndex,
        int tagIndex,
        int sourceIndex,
        Dictionary<string, int> stringIndexMap) {
        writer.WriteString(entry.Name);
        writer.WriteNullableString(entry.ParentName);
        writer.WriteVarInt(tagIndex);
        writer.WriteBool(entry.IsAbstract);
        writer.WriteVarInt(sourceIndex);
        writer.WriteVarInt(fileIndex);
        WriteRange(ref writer, entry.NameRange);

        // Serialize element tree into temporary buffer so we can prefix its byte length for lazy deserialization
        treeBuf.ResetWrittenCount();
        var treeWriter = new SpanWriter(treeBuf);
        WriteElementTree(ref treeWriter, entry.Element, stringIndexMap);
        writer.WriteVarInt(treeBuf.WrittenCount);
        writer.WriteRawBytes(treeBuf.WrittenSpan);
    }

    private static NamedDefEntry ReadNamedDefEntry(
        ref SpanReader reader,
        byte[] backingBuffer,
        string[] filePaths,
        string[] fileUris,
        string[] fileNames,
        string[] strings) {
        var name = reader.ReadString();
        var parentName = reader.ReadNullableString();
        var defTagName = strings[reader.ReadVarInt()];
        var isAbstract = reader.ReadBool();
        var sourceLabel = strings[reader.ReadVarInt()];
        var fileIndex = reader.ReadVarInt();
        var nameRange = ReadRange(ref reader);

        var treeLen = reader.ReadVarInt();
        var treeOffset = reader.Position;
        reader.Skip(treeLen);

        return NamedDefEntry.CreateLazy(
            name: name,
            parentName: parentName,
            defTagName: defTagName,
            isAbstract: isAbstract,
            isFromMod: false,
            sourceLabel: sourceLabel,
            uri: fileUris[fileIndex],
            filePath: filePaths[fileIndex],
            fileName: fileNames[fileIndex],
            nameRange: nameRange,
            cacheBuffer: backingBuffer,
            treeOffset: treeOffset,
            treeLength: treeLen,
            stringTable: strings);
    }

    private static void WriteDefEntry(
        ref SpanWriter writer,
        DefEntry def,
        int fileIndex,
        int tagIndex,
        int sourceIndex) {
        writer.WriteString(def.DefName);
        writer.WriteVarInt(tagIndex);
        writer.WriteNullableString(def.Label);
        writer.WriteVarInt(sourceIndex);
        writer.WriteVarInt(fileIndex);
        WriteRange(ref writer, def.DefNameRange);
    }

    private static DefEntry ReadDefEntry(
        ref SpanReader reader,
        string[] filePaths,
        string[] fileUris,
        string[] fileNames,
        string[] strings) {
        var defName = reader.ReadString();
        var defTagName = strings[reader.ReadVarInt()];
        var label = reader.ReadNullableString();
        var sourceLabel = strings[reader.ReadVarInt()];
        var fileIndex = reader.ReadVarInt();
        var range = ReadRange(ref reader);

        return new DefEntry(
            DefName: defName,
            DefTagName: defTagName,
            Label: label,
            IsFromMod: false,
            SourceLabel: sourceLabel,
            Uri: fileUris[fileIndex],
            FilePath: filePaths[fileIndex],
            DefNameRange: range) {
            CachedFileName = fileNames[fileIndex]
        };
    }

    private static void WriteRange(ref SpanWriter writer, TextRange range) {
        writer.WriteVarInt(range.Start.Line);
        writer.WriteVarInt(range.Start.Character);
        writer.WriteVarInt(range.End.Line);
        writer.WriteVarInt(range.End.Character);
    }

    private static TextRange ReadRange(ref SpanReader reader) =>
        new(
            new TextPosition(reader.ReadVarInt(), reader.ReadVarInt()),
            new TextPosition(reader.ReadVarInt(), reader.ReadVarInt()));

    private static void WriteElementTree(
        ref SpanWriter writer,
        XmlElement element,
        Dictionary<string, int> stringIndexMap) {
        writer.WriteVarInt(stringIndexMap[element.Name]);

        var hasOmitted = element.HasOmittedChildren;
        var childCount = 0;
        if (element.HasChildren) {
            foreach (var c in element.Children) {
                if (!c.IsOpenTagComplete) continue;
                if (c.Name == "li") {
                    hasOmitted = true;
                } else {
                    childCount++;
                }
            }
        }

        var flags = (byte)(
            (element.IsSelfClosing ? 1 : 0) |
            (element.InnerText is not null ? 2 : 0) |
            (hasOmitted ? 4 : 0));
        writer.WriteByte(flags);
        if (element.InnerText is not null) {
            writer.WriteString(element.InnerText);
        }

        // Count relevant attrs without LINQ allocations
        var attrCount = 0;
        if (element.HasAttributes) {
            foreach (var a in element.Attributes) {
                if (IsRelevantAttrName(a.Name)) attrCount++;
            }
        }
        writer.WriteVarInt(attrCount);
        if (attrCount > 0) {
            foreach (var a in element.Attributes) {
                if (!IsRelevantAttrName(a.Name)) continue;
                writer.WriteVarInt(stringIndexMap[a.Name]);
                writer.WriteString(a.Value);
            }
        }

        writer.WriteVarInt(childCount);
        if (childCount > 0) {
            foreach (var c in element.Children) {
                if (c.IsOpenTagComplete && c.Name != "li") {
                    WriteElementTree(ref writer, c, stringIndexMap);
                }
            }
        }
    }

    private static XmlElement ReadElementTree(ref SpanReader reader, XmlElement? parent, string[] strings) {
        var name = strings[reader.ReadVarInt()];
        var flags = reader.ReadByte();
        var isSelfClosing = (flags & 1) != 0;
        var innerText = (flags & 2) != 0 ? reader.ReadString() : null;
        var hasOmittedChildren = (flags & 4) != 0;

        var element = new XmlElement {
            Name = name,
            NameSpan = default,
            OpenTagSpan = default,
            IsSelfClosing = isSelfClosing,
            IsOpenTagComplete = true,
            IsClosed = true,
            HasOmittedChildren = hasOmittedChildren,
            Parent = parent,
            InnerText = innerText
        };

        var attrCount = reader.ReadVarInt();
        if (attrCount > 0) {
            element.Attributes.Capacity = attrCount;
            for (var i = 0; i < attrCount; i++) {
                var attrName = strings[reader.ReadVarInt()];
                var attrValue = reader.ReadString();
                element.Attributes.Add(new XmlAttribute(attrName, default, attrValue, default, default));
            }
        }

        var childCount = reader.ReadVarInt();
        if (childCount > 0) {
            element.Children.Capacity = childCount;
            for (var i = 0; i < childCount; i++) {
                element.Children.Add(ReadElementTree(ref reader, element, strings));
            }
        }

        return element;
    }

    private ref struct SpanReader(ReadOnlySpan<byte> data) {
        private readonly ReadOnlySpan<byte> _data = data;
        public int Position { get; private set; }

        public byte ReadByte() {
            if (Position >= _data.Length) throw new EndOfStreamException();
            return _data[Position++];
        }

        public bool ReadBool() => ReadByte() != 0;

        public int ReadInt32() {
            if (Position + 4 > _data.Length) throw new EndOfStreamException();
            var val = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(Position, 4));
            Position += 4;
            return val;
        }

        public int ReadVarInt() {
            uint result = 0;
            var shift = 0;
            while (true) {
                var b = ReadByte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return (int)result;
                shift += 7;
                if (shift >= 35) throw new InvalidDataException("Invalid varint.");
            }
        }

        public string ReadString() {
            var len = ReadVarInt();
            if (len == 0) return "";
            if (len < 0 || Position + len > _data.Length) throw new InvalidDataException("Invalid string length.");
            var s = Encoding.UTF8.GetString(_data.Slice(Position, len));
            Position += len;
            return s;
        }

        public string? ReadNullableString() => ReadBool() ? ReadString() : null;

        public void Skip(int count) {
            if (count < 0 || Position + count > _data.Length) throw new EndOfStreamException();
            Position += count;
        }
    }

    private ref struct SpanWriter(ArrayBufferWriter<byte> buffer) {
        private readonly ArrayBufferWriter<byte> _buffer = buffer;

        public void WriteByte(byte value) {
            var span = _buffer.GetSpan(1);
            span[0] = value;
            _buffer.Advance(1);
        }

        public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

        public void WriteInt32(int value) {
            var span = _buffer.GetSpan(4);
            BinaryPrimitives.WriteInt32LittleEndian(span, value);
            _buffer.Advance(4);
        }

        public void WriteVarInt(int value) {
            var v = (uint)value;
            var span = _buffer.GetSpan(5);
            var i = 0;
            while (v >= 0x80) {
                span[i++] = (byte)(v | 0x80);
                v >>= 7;
            }
            span[i++] = (byte)v;
            _buffer.Advance(i);
        }

        public void WriteString(string value) {
            if (value.Length == 0) {
                WriteByte(0);
                return;
            }

            var byteCount = Encoding.UTF8.GetByteCount(value);
            WriteVarInt(byteCount);
            var span = _buffer.GetSpan(byteCount);
            Encoding.UTF8.GetBytes(value, span);
            _buffer.Advance(byteCount);
        }

        public void WriteNullableString(string? value) {
            if (value is null) {
                WriteByte(0);
            } else {
                WriteByte(1);
                WriteString(value);
            }
        }

        public void WriteRawBytes(scoped ReadOnlySpan<byte> bytes) {
            var span = _buffer.GetSpan(bytes.Length);
            bytes.CopyTo(span);
            _buffer.Advance(bytes.Length);
        }
    }
}
