using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Papyra.Server.Protocol;

public sealed class JsonRpcTransport(Stream input, Stream output) {
    private static readonly byte[] HeaderPrefix = "Content-Length: "u8.ToArray();
    private static readonly byte[] HeaderSuffix = "\r\n\r\n"u8.ToArray();

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _readBuffer = new byte[16384];
    private int _readOffset;
    private int _readCount;

    private readonly ArrayBufferWriter<byte> _jsonBuffer = new(8192);
    private readonly byte[] _headerWriteBuffer = new byte[48];
    private byte[] _headerLineBuffer = new byte[128];

    public async Task<JsonDocument?> ReadMessageAsync(CancellationToken ct = default) {
        var contentLength = -1;

        while (true) {
            var lineLen = await ReadHeaderLineBytesAsync(ct);
            if (lineLen < 0) {
                return null; // EOF
            }

            if (lineLen == 0) {
                break; // End of headers
            }

            if (TryParseContentLength(_headerLineBuffer.AsSpan(0, lineLen), out var parsed)) {
                contentLength = parsed;
            }
        }

        if (contentLength < 0) {
            throw new InvalidDataException("Missing or invalid Content-Length header.");
        }

        // JsonDocument.Parse(ReadOnlyMemory<byte>) retains a reference to the backing memory
        // until JsonDocument.Dispose(), so allocate an owned buffer to prevent aliasing or use-after-return.
        var body = GC.AllocateUninitializedArray<byte>(contentLength);
        var copied = 0;

        var available = _readCount - _readOffset;
        if (available > 0) {
            var take = Math.Min(available, contentLength);
            Buffer.BlockCopy(_readBuffer, _readOffset, body, 0, take);
            _readOffset += take;
            copied = take;
            if (_readOffset == _readCount) {
                _readOffset = 0;
                _readCount = 0;
            }
        }

        while (copied < contentLength) {
            var n = await input.ReadAsync(body.AsMemory(copied, contentLength - copied), ct);
            if (n == 0) {
                return null;
            }
            copied += n;
        }

        return JsonDocument.Parse(body);
    }

    public async Task WriteMessageAsync<T>(T payload, JsonTypeInfo<T> typeInfo, CancellationToken ct = default) {
        await _writeLock.WaitAsync(ct);
        try {
            _jsonBuffer.ResetWrittenCount();
            using (var writer = new Utf8JsonWriter(_jsonBuffer)) {
                JsonSerializer.Serialize(writer, payload, typeInfo);
            }

            await WriteFramedBufferLockedAsync(_jsonBuffer.WrittenMemory, ct);
        } finally {
            _writeLock.Release();
        }
    }

    public async Task WriteMessageAsync(object payload, JsonSerializerOptions options, CancellationToken ct = default) {
        await _writeLock.WaitAsync(ct);
        try {
            _jsonBuffer.ResetWrittenCount();
            using (var writer = new Utf8JsonWriter(_jsonBuffer)) {
                JsonSerializer.Serialize(writer, payload, payload.GetType(), options);
            }

            await WriteFramedBufferLockedAsync(_jsonBuffer.WrittenMemory, ct);
        } finally {
            _writeLock.Release();
        }
    }

    private async Task WriteFramedBufferLockedAsync(ReadOnlyMemory<byte> jsonBody, CancellationToken ct) {
        var bodyLen = jsonBody.Length;

        HeaderPrefix.CopyTo(_headerWriteBuffer, 0);
        Utf8Formatter.TryFormat(bodyLen, _headerWriteBuffer.AsSpan(HeaderPrefix.Length), out var digits);
        HeaderSuffix.CopyTo(_headerWriteBuffer, HeaderPrefix.Length + digits);
        var headerLen = HeaderPrefix.Length + digits + HeaderSuffix.Length;

        await output.WriteAsync(_headerWriteBuffer.AsMemory(0, headerLen), ct);
        await output.WriteAsync(jsonBody, ct);
        await output.FlushAsync(ct);
    }

    private async Task<int> ReadHeaderLineBytesAsync(CancellationToken ct) {
        var lineLen = 0;

        while (true) {
            if (_readOffset >= _readCount) {
                _readOffset = 0;
                _readCount = await input.ReadAsync(_readBuffer, ct);
                if (_readCount == 0) {
                    return lineLen == 0 ? -1 : lineLen;
                }
            }

            var available = _readBuffer.AsSpan(_readOffset, _readCount - _readOffset);
            var nl = available.IndexOf((byte)'\n');
            if (nl >= 0) {
                var chunkLen = nl;
                if (chunkLen > 0) {
                    EnsureHeaderCapacity(lineLen + chunkLen);
                    available[..chunkLen].CopyTo(_headerLineBuffer.AsSpan(lineLen));
                    lineLen += chunkLen;
                }
                _readOffset += nl + 1;
                if (_readOffset == _readCount) {
                    _readOffset = 0;
                    _readCount = 0;
                }

                if (lineLen > 0 && _headerLineBuffer[lineLen - 1] == (byte)'\r') {
                    lineLen--;
                }
                return lineLen;
            }

            // No newline in current buffer chunk; copy entire available chunk and refill
            EnsureHeaderCapacity(lineLen + available.Length);
            available.CopyTo(_headerLineBuffer.AsSpan(lineLen));
            lineLen += available.Length;
            _readOffset = 0;
            _readCount = 0;
        }
    }

    private void EnsureHeaderCapacity(int required) {
        if (required <= _headerLineBuffer.Length) return;
        var nextSize = Math.Max(required, _headerLineBuffer.Length * 2);
        Array.Resize(ref _headerLineBuffer, nextSize);
    }

    private static bool TryParseContentLength(ReadOnlySpan<byte> line, out int contentLength) {
        contentLength = -1;
        ReadOnlySpan<byte> prefix = "content-length:"u8;
        if (line.Length <= prefix.Length) return false;

        for (var i = 0; i < prefix.Length; i++) {
            var b = line[i];
            if (b >= (byte)'A' && b <= (byte)'Z') b = (byte)(b | 0x20);
            if (b != prefix[i]) return false;
        }

        var valueSpan = line[prefix.Length..];
        while (valueSpan.Length > 0 && (valueSpan[0] == (byte)' ' || valueSpan[0] == (byte)'\t')) {
            valueSpan = valueSpan[1..];
        }

        if (!Utf8Parser.TryParse(valueSpan, out contentLength, out var consumed) || contentLength < 0) {
            return false;
        }

        // Reject trailing non-whitespace characters (e.g. "Content-Length: 100abc")
        for (var i = consumed; i < valueSpan.Length; i++) {
            if (valueSpan[i] != (byte)' ' && valueSpan[i] != (byte)'\t') {
                contentLength = -1;
                return false;
            }
        }

        return true;
    }
}
