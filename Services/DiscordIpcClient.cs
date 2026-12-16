using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AppleMusicDC.Models;

namespace AppleMusicDC.Services;

public sealed class DiscordIpcClient : IDisposable
{
    private const string ClientId = "1582104036545396788";

    private const int OpHandshake = 0;
    private const int OpFrame = 1;
    private const int OpClose = 2;
    private const int OpPing = 3;
    private const int OpPong = 4;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Func<IEnumerable<string>> _pipeNameProvider;
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readerCts;
    private volatile string _lastStatus = "Bağlı değil";

    public DiscordIpcClient() : this(null) { }

    internal DiscordIpcClient(Func<IEnumerable<string>>? pipeNameProvider)
    {
        _pipeNameProvider = pipeNameProvider ?? GetAvailableDiscordPipeNames;
    }

    public bool IsConnected => _pipe is { IsConnected: true };
    public string LastStatus => _lastStatus;

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            if (_pipe is { IsConnected: true })
                return true;

            DisconnectInternal();

            NamedPipeClientStream? connectedPipe = null;
            foreach (var pipeName in _pipeNameProvider())
            {
                var candidate = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await candidate.ConnectAsync(500, ct);
                    connectedPipe = candidate;
                    break;
                }
                catch
                {
                    candidate.Dispose();
                }
            }

            if (connectedPipe is null)
            {
                _lastStatus = "Discord bekleniyor";
                return false;
            }

            var pipe = connectedPipe;
            _pipe = pipe;

            await WriteFrameInternalAsync(OpHandshake, new { v = 1, client_id = ClientId }, ct);

            using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeTimeout.CancelAfter(3000);
            var frame = await ReadFrameInternalAsync(pipe, handshakeTimeout.Token);
            if (frame is null || frame.Value.Opcode == OpClose)
            {
                _lastStatus = "Bağlantı reddedildi";
                DisconnectInternal();
                return false;
            }

            var username = TryExtractUsername(frame.Value.Payload);
            _lastStatus = string.IsNullOrWhiteSpace(username)
                ? "Discord'a bağlandı"
                : $"Bağlandı ({username})";

            _readerCts = new CancellationTokenSource();
            var readerToken = _readerCts.Token;
            _ = Task.Run(() => BackgroundReadLoopAsync(pipe, readerToken), CancellationToken.None);

            return true;
        }
        catch
        {
            _lastStatus = "Bağlantı hatası";
            DisconnectInternal();
            return false;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<bool> SetListeningActivityAsync(TrackInfo track, CancellationToken ct = default)
    {
        if (!IsConnected)
            return false;

        var details = ClampDiscordText(track.Title, "Bilinmeyen Şarkı");
        var stateRaw = string.IsNullOrWhiteSpace(track.Artist)
            ? (string.IsNullOrWhiteSpace(track.Album) ? "Apple Music" : track.Album)
            : track.Artist;
        var state = ClampDiscordText(stateRaw, "Apple Music");

        object? timestamps = null;
        if (track.Duration > TimeSpan.Zero)
        {
            var now = DateTimeOffset.UtcNow;
            var pos = track.EstimatedPosition;
            timestamps = new
            {
                start = (now - pos).ToUnixTimeSeconds(),
                end = (now - pos + track.Duration).ToUnixTimeSeconds()
            };
        }

        object? assets = null;
        if (!string.IsNullOrWhiteSpace(track.ArtworkUrl))
        {
            assets = new
            {
                large_image = track.ArtworkUrl,
                large_text = ClampDiscordText(
                    string.IsNullOrWhiteSpace(track.Album) ? track.Title : track.Album,
                    "Apple Music")
            };
        }

        var payload = new
        {
            cmd = "SET_ACTIVITY",
            args = new
            {
                pid = Environment.ProcessId,
                activity = new
                {
                    type = 2,
                    details,
                    state,
                    timestamps,
                    assets
                }
            },
            nonce = Guid.NewGuid().ToString("N")
        };

        return await SendFrameSafeAsync(OpFrame, payload, ct);
    }

    public async Task<bool> ClearActivityAsync(CancellationToken ct = default)
    {
        if (!IsConnected)
            return false;

        var payload = new
        {
            cmd = "SET_ACTIVITY",
            args = new
            {
                pid = Environment.ProcessId,
                activity = (object?)null
            },
            nonce = Guid.NewGuid().ToString("N")
        };

        return await SendFrameSafeAsync(OpFrame, payload, ct);
    }

    public async Task DisconnectAsync()
    {
        await _ioLock.WaitAsync();
        try
        {
            DisconnectInternal();
            _lastStatus = "Bağlantı kesildi";
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<bool> SendFrameSafeAsync(int opcode, object payload, CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            if (_pipe is not { IsConnected: true })
                return false;

            await WriteFrameInternalAsync(opcode, payload, ct);
            return true;
        }
        catch
        {
            DisconnectInternal();
            _lastStatus = "Bağlantı koptu";
            return false;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task WriteFrameInternalAsync(int opcode, object payload, CancellationToken ct)
    {
        if (_pipe is null) return;

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var buffer = new byte[8 + jsonBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), jsonBytes.Length);
        Buffer.BlockCopy(jsonBytes, 0, buffer, 8, jsonBytes.Length);

        await _pipe.WriteAsync(buffer, ct);
        await _pipe.FlushAsync(ct);
    }

    private static async Task<(int Opcode, string Payload)?> ReadFrameInternalAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        if (!pipe.IsConnected)
            return null;

        var header = new byte[8];
        if (!await ReadExactAsync(pipe, header, ct))
            return null;

        var opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (length < 0 || length > 1024 * 1024)
            return null;

        var body = new byte[length];
        if (length > 0 && !await ReadExactAsync(pipe, body, ct))
            return null;

        return (opcode, Encoding.UTF8.GetString(body));
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    private async Task BackgroundReadLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var frame = await ReadFrameInternalAsync(pipe, ct);
                if (frame is null || frame.Value.Opcode == OpClose)
                {
                    await MarkPipeClosedAsync(pipe);
                    break;
                }

                if (frame.Value.Opcode == OpPing)
                {
                    await SendFrameSafeAsync(OpPong, new { }, ct);
                }
                else if (frame.Value.Opcode == OpFrame)
                {
                    TryCaptureDiscordError(frame.Value.Payload);
                }
            }
            catch when (!ct.IsCancellationRequested)
            {
                await MarkPipeClosedAsync(pipe);
                break;
            }
            catch
            {
                break;
            }
        }
    }

    private async Task MarkPipeClosedAsync(NamedPipeClientStream pipe)
    {
        await _ioLock.WaitAsync();
        try
        {
            if (ReferenceEquals(_pipe, pipe))
            {
                DisconnectInternal();
                _lastStatus = "Discord kapandı";
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static IEnumerable<string> GetAvailableDiscordPipeNames()
    {
        try
        {
            return Directory.GetFiles(@"\\.\pipe\", "discord-ipc-*")
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .OrderBy(name => name, StringComparer.Ordinal)!;
        }
        catch
        {
            return Enumerable.Range(0, 10).Select(i => $"discord-ipc-{i}");
        }
    }

    private void TryCaptureDiscordError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("evt", out var evt)
                && string.Equals(evt.GetString(), "ERROR", StringComparison.OrdinalIgnoreCase)
                && doc.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("message", out var msgProp)
                && msgProp.ValueKind == JsonValueKind.String)
            {
                _lastStatus = $"Discord: {msgProp.GetString()}";
            }
        }
        catch { }
    }

    internal static string? TryExtractUsername(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("user", out var user))
            {
                if (user.TryGetProperty("global_name", out var globalName) && globalName.ValueKind == JsonValueKind.String)
                {
                    var gn = globalName.GetString();
                    if (!string.IsNullOrWhiteSpace(gn))
                        return gn;
                }

                if (user.TryGetProperty("username", out var username) && username.ValueKind == JsonValueKind.String)
                {
                    var un = username.GetString();
                    if (!string.IsNullOrWhiteSpace(un))
                        return un;
                }
            }
        }
        catch { }

        return null;
    }

    private void DisconnectInternal()
    {
        try { _readerCts?.Cancel(); } catch { }
        try { _readerCts?.Dispose(); } catch { }
        _readerCts = null;

        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
    }

    internal static string ClampDiscordText(string? value, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        if (text.Length == 1)
            text += " ";
        if (text.Length > 128)
        {
            int cut = 127;
            if (char.IsHighSurrogate(text[cut - 1]))
                cut--;
            text = text[..cut] + "…";
        }
        return text;
    }

    public void Dispose()
    {
        DisconnectInternal();
        _ioLock.Dispose();
    }
}
