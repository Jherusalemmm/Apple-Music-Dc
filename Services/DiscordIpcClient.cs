using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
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

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Func<IEnumerable<string>> _pipeNameProvider;
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readerCts;
    private CancellationTokenSource? _connectionCts;
    private volatile bool _disposed;
    private volatile string _lastStatus = "Bağlı değil";

    internal TimeSpan WriteTimeout { get; set; } = TimeSpan.FromSeconds(2);

    public DiscordIpcClient() : this(null) { }

    internal DiscordIpcClient(Func<IEnumerable<string>>? pipeNameProvider)
    {
        _pipeNameProvider = pipeNameProvider ?? GetAvailableDiscordPipeNames;
    }

    public bool IsConnected => !_disposed && _pipe is { IsConnected: true };
    public string LastStatus => _lastStatus;

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        if (_disposed)
            return false;

        bool lockAcquired = false;
        try
        {
            await _ioLock.WaitAsync(ct);
            lockAcquired = true;

            if (_disposed)
                return false;

            if (_pipe is { IsConnected: true })
                return true;

            DisconnectInternal();

            NamedPipeClientStream? connectedPipe = null;
            foreach (var pipeName in _pipeNameProvider())
            {
                if (_disposed || ct.IsCancellationRequested)
                    return false;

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
            var connCts = new CancellationTokenSource();
            _pipe = pipe;
            _connectionCts = connCts;

            await WriteFrameInternalAsync(
                pipe,
                OpHandshake,
                new DiscordHandshakePayload(1, ClientId),
                DiscordIpcJsonContext.Default.DiscordHandshakePayload,
                ct);

            using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, connCts.Token);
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
        {
            DisconnectInternal();
            return false;
        }
        catch
        {
            _lastStatus = "Bağlantı hatası";
            DisconnectInternal();
            return false;
        }
        finally
        {
            if (lockAcquired)
            {
                try { _ioLock.Release(); } catch (ObjectDisposedException) { }
            }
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

        DiscordTimestamps? timestamps = null;
        if (track.Duration > TimeSpan.Zero)
        {
            var now = DateTimeOffset.UtcNow;
            var pos = track.EstimatedPosition;
            timestamps = new DiscordTimestamps(
                (now - pos).ToUnixTimeSeconds(),
                (now - pos + track.Duration).ToUnixTimeSeconds());
        }

        DiscordAssets? assets = null;
        if (!string.IsNullOrWhiteSpace(track.ArtworkUrl))
        {
            assets = new DiscordAssets(
                track.ArtworkUrl,
                ClampDiscordText(
                    string.IsNullOrWhiteSpace(track.Album) ? track.Title : track.Album,
                    "Apple Music"));
        }

        var payload = new DiscordSetActivityPayload(
            "SET_ACTIVITY",
            new DiscordSetActivityArgs(
                Environment.ProcessId,
                new DiscordActivity(2, details, state, timestamps, assets)),
            Guid.NewGuid().ToString("N"));

        return await SendFrameSafeAsync(
            OpFrame,
            payload,
            DiscordIpcJsonContext.Default.DiscordSetActivityPayload,
            ct);
    }

    public async Task<bool> ClearActivityAsync(CancellationToken ct = default)
    {
        if (!IsConnected)
            return false;

        var payload = new DiscordClearActivityPayload(
            "SET_ACTIVITY",
            new DiscordClearActivityArgs(Environment.ProcessId, null),
            Guid.NewGuid().ToString("N"));

        return await SendFrameSafeAsync(
            OpFrame,
            payload,
            DiscordClearJsonContext.Default.DiscordClearActivityPayload,
            ct);
    }

    public Task DisconnectAsync() => DisconnectAsync(TimeSpan.FromMilliseconds(500));

    public async Task DisconnectAsync(TimeSpan? lockTimeout)
    {
        var timeout = lockTimeout ?? TimeSpan.FromMilliseconds(500);
        AbortActiveConnection();

        bool lockAcquired = false;
        try
        {
            lockAcquired = await _ioLock.WaitAsync(timeout);
            DisconnectInternal();
            _lastStatus = "Bağlantı kesildi";
        }
        catch (ObjectDisposedException)
        {
            DisconnectInternal();
        }
        finally
        {
            if (lockAcquired)
            {
                try { _ioLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<bool> SendFrameSafeAsync<T>(int opcode, T payload, JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct)
    {
        if (_disposed)
            return false;

        using var writeTimeoutCts = new CancellationTokenSource(WriteTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, writeTimeoutCts.Token);

        bool lockAcquired = false;
        try
        {
            await _ioLock.WaitAsync(linkedCts.Token);
            lockAcquired = true;

            if (_disposed || _pipe is not { IsConnected: true } pipe)
                return false;

            var connCts = Volatile.Read(ref _connectionCts);
            using var frameCts = connCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token, connCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);

            await WriteFrameInternalAsync(pipe, opcode, payload, jsonTypeInfo, frameCts.Token);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch
        {
            DisconnectInternal();
            _lastStatus = "Bağlantı koptu";
            return false;
        }
        finally
        {
            if (lockAcquired)
            {
                try { _ioLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task WriteFrameInternalAsync<T>(NamedPipeClientStream pipe, int opcode, T payload, JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, jsonTypeInfo);
        var buffer = new byte[8 + jsonBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), jsonBytes.Length);
        Buffer.BlockCopy(jsonBytes, 0, buffer, 8, jsonBytes.Length);

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writeTask = pipe.WriteAsync(buffer, ct).AsTask();
        var writeDelay = Task.Delay(WriteTimeout, delayCts.Token);
        if (await Task.WhenAny(writeTask, writeDelay) != writeTask)
        {
            _ = writeTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            AbortActiveConnection();
            throw new TimeoutException("Discord IPC write timed out.");
        }
        delayCts.Cancel();
        await writeTask;

        using var flushDelayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var flushTask = pipe.FlushAsync(ct);
        var flushDelay = Task.Delay(WriteTimeout, flushDelayCts.Token);
        if (await Task.WhenAny(flushTask, flushDelay) != flushTask)
        {
            _ = flushTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            AbortActiveConnection();
            throw new TimeoutException("Discord IPC flush timed out.");
        }
        flushDelayCts.Cancel();
        await flushTask;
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
                    await SendFrameSafeAsync(OpPong, new DiscordEmptyPayload(), DiscordIpcJsonContext.Default.DiscordEmptyPayload, ct);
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
        if (_disposed)
            return;

        bool lockAcquired = false;
        try
        {
            lockAcquired = await _ioLock.WaitAsync(TimeSpan.FromMilliseconds(250));
            if (ReferenceEquals(_pipe, pipe))
            {
                DisconnectInternal();
                _lastStatus = "Discord kapandı";
            }
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (lockAcquired)
            {
                try { _ioLock.Release(); } catch (ObjectDisposedException) { }
            }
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

    private void AbortActiveConnection()
    {
        var connCts = Interlocked.Exchange(ref _connectionCts, null);
        if (connCts is not null)
        {
            try { connCts.Cancel(); } catch { }
            try { connCts.Dispose(); } catch { }
        }

        var readerCts = Interlocked.Exchange(ref _readerCts, null);
        if (readerCts is not null)
        {
            try { readerCts.Cancel(); } catch { }
            try { readerCts.Dispose(); } catch { }
        }

        var pipe = Interlocked.Exchange(ref _pipe, null);
        if (pipe is not null)
        {
            try { pipe.Dispose(); } catch { }
        }
    }

    private void DisconnectInternal() => AbortActiveConnection();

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
        if (_disposed)
            return;

        _disposed = true;
        AbortActiveConnection();
        if (_ioLock.Wait(TimeSpan.FromMilliseconds(250)))
        {
            _ioLock.Dispose();
        }
    }
}
