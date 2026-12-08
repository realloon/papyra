using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Papyra.Server.Protocol;

public sealed class JsonRpcTransport(Stream input, Stream output) {
    private readonly Stream _input = input.CanRead ? new BufferedStream(input, 16384) : input;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ArrayBufferWriter<byte> _jsonBuffer = new(8192);

    public async Task<JsonDocument?> ReadMessageAsync(CancellationToken ct = default) {
        var contentLength = -1;

        while (true) {
            var line = await ReadHeaderLineAsync(ct);
            if (line is null) return null;
            if (line.Length == 0) break;

            const string prefix = "Content-Length:";
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(line[prefix.Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture,
                    out var parsed)) {
                contentLength = parsed;
            }
        }

        if (contentLength < 0) {
            throw new InvalidDataException("Missing or invalid Content-Length header.");
        }

        var body = GC.AllocateUninitializedArray<byte>(contentLength);
        var read = 0;
        while (read < contentLength) {
            var n = await _input.ReadAsync(body.AsMemory(read, contentLength - read), ct);
            if (n == 0) return null;
            read += n;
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

            var header = Encoding.ASCII.GetBytes($"Content-Length: {_jsonBuffer.WrittenCount}\r\n\r\n");
            await output.WriteAsync(header, ct);
            await output.WriteAsync(_jsonBuffer.WrittenMemory, ct);
            await output.FlushAsync(ct);
        } finally {
            _writeLock.Release();
        }
    }

    private async Task<string?> ReadHeaderLineAsync(CancellationToken ct) {
        var bytes = new List<byte>(64);
        var one = new byte[1];
        while (true) {
            if (await _input.ReadAsync(one, ct) == 0) {
                return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
            }

            if (one[0] == '\n') {
                if (bytes.Count > 0 && bytes[^1] == '\r') bytes.RemoveAt(bytes.Count - 1);
                return Encoding.ASCII.GetString(bytes.ToArray());
            }

            bytes.Add(one[0]);
        }
    }
}