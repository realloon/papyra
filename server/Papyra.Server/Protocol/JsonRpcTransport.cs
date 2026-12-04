using System.Text;
using System.Text.Json;

namespace Papyra.Server.Protocol;

public sealed class JsonRpcTransport(Stream input, Stream output) {
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task<JsonDocument?> ReadMessageAsync(CancellationToken ct = default) {
        var contentLength = -1;

        while (true) {
            var line = await ReadHeaderLineAsync(ct);
            if (line is null) {
                return null; // EOF
            }

            if (line.Length == 0) {
                break; // End of headers
            }

            const string prefix = "Content-Length:";
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                var valueStr = line[prefix.Length..].Trim();
                if (int.TryParse(valueStr, out var parsed) && parsed >= 0) {
                    contentLength = parsed;
                }
            }
        }

        if (contentLength < 0) {
            throw new InvalidDataException("Missing or invalid Content-Length header.");
        }

        var buffer = new byte[contentLength];
        var read = 0;
        while (read < contentLength) {
            var n = await input.ReadAsync(buffer.AsMemory(read, contentLength - read), ct);
            if (n == 0) {
                return null;
            }
            read += n;
        }

        return JsonDocument.Parse(buffer);
    }

    public async Task WriteMessageAsync(object payload, JsonSerializerOptions options, CancellationToken ct = default) {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, options);
        var headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {jsonBytes.Length}\r\n\r\n");

        await _writeLock.WaitAsync(ct);
        try {
            await output.WriteAsync(headerBytes, ct);
            await output.WriteAsync(jsonBytes, ct);
            await output.FlushAsync(ct);
        } finally {
            _writeLock.Release();
        }
    }

    private async Task<string?> ReadHeaderLineAsync(CancellationToken ct) {
        var bytes = new List<byte>(64);
        var oneByte = new byte[1];

        while (true) {
            var n = await input.ReadAsync(oneByte.AsMemory(0, 1), ct);
            if (n == 0) {
                return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
            }

            var b = oneByte[0];
            if (b == '\n') {
                if (bytes.Count > 0 && bytes[^1] == '\r') {
                    bytes.RemoveAt(bytes.Count - 1);
                }
                return Encoding.ASCII.GetString(bytes.ToArray());
            }

            bytes.Add(b);
        }
    }
}
