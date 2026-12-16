using System.Runtime.InteropServices;
using AppleMusicDC.Models;

namespace AppleMusicDC.Services;

public static class AppleMusicDetector
{
    private static readonly Guid SessionManagerStaticsIid = new("2050c4ee-11a0-57de-aed7-c97c70338245");
    private static readonly Guid AsyncInfoIid = new("00000036-0000-0000-c000-000000000046");

    [ThreadStatic]
    private static bool _roInitialized;

    public static async Task<TrackInfo?> GetCurrentTrackAsync(CancellationToken ct = default)
    {
        try
        {
            var smtcTrack = await ReadFromSmtcAsync(ct);
            if (ct.IsCancellationRequested)
                return null;

            return smtcTrack is { HasTrack: true } ? smtcTrack : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<TrackInfo?> ReadFromSmtcAsync(CancellationToken ct)
    {
        EnsureRoInitialized();

        const string className = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
        if (WindowsCreateString(className, (uint)className.Length, out var hClass) != 0 || hClass == IntPtr.Zero)
            return null;

        IntPtr factory = IntPtr.Zero;
        IntPtr requestOp = IntPtr.Zero;
        IntPtr manager = IntPtr.Zero;
        IntPtr sessions = IntPtr.Zero;

        try
        {
            if (RoGetActivationFactory(hClass, in SessionManagerStaticsIid, out factory) != 0 || factory == IntPtr.Zero)
                return null;

            requestOp = CallGetPtr(factory, 6);
            if (requestOp == IntPtr.Zero)
                return null;

            manager = await AwaitWinRtAsync(requestOp, ct);
            if (manager == IntPtr.Zero)
                return null;

            sessions = CallGetPtr(manager, 7);
            if (sessions == IntPtr.Zero)
                return null;

            uint count = CallGetUInt(sessions, 7);
            for (uint i = 0; i < count; i++)
            {
                IntPtr session = CallGetAt(sessions, i);
                if (session == IntPtr.Zero)
                    continue;

                try
                {
                    if (!IsAppleMusicAppId(CallGetString(session, 6)))
                        continue;

                    var track = await ReadSessionAsync(session, ct);
                    if (track is not null)
                        return track;
                }
                finally
                {
                    Marshal.Release(session);
                }
            }

            return null;
        }
        finally
        {
            if (sessions != IntPtr.Zero) Marshal.Release(sessions);
            if (manager != IntPtr.Zero) Marshal.Release(manager);
            if (requestOp != IntPtr.Zero) Marshal.Release(requestOp);
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            _ = WindowsDeleteString(hClass);
        }
    }

    private static async Task<TrackInfo?> ReadSessionAsync(IntPtr session, CancellationToken ct)
    {
        IntPtr playbackInfo = IntPtr.Zero;
        IntPtr propsOp = IntPtr.Zero;
        IntPtr props = IntPtr.Zero;
        IntPtr timeline = IntPtr.Zero;

        try
        {
            playbackInfo = CallGetPtr(session, 9);
            if (playbackInfo == IntPtr.Zero)
                return null;

            int status = CallGetInt(playbackInfo, 7);
            if (status is not 4 and not 5)
                return null;

            bool isPlaying = status == 4;

            propsOp = CallGetPtr(session, 7);
            if (propsOp == IntPtr.Zero)
                return null;

            props = await AwaitWinRtAsync(propsOp, ct);
            if (props == IntPtr.Zero)
                return null;

            var title = CallGetString(props, 6).Trim();
            if (string.IsNullOrWhiteSpace(title))
                return null;

            var albumArtist = CallGetString(props, 8).Trim();
            var artist = CallGetString(props, 9).Trim();
            var album = CallGetString(props, 10).Trim();

            if (!string.IsNullOrWhiteSpace(artist))
            {
                var (splitArtist, splitAlbum) = SplitArtistAndAlbum(artist);
                artist = splitArtist;
                if (string.IsNullOrWhiteSpace(album))
                    album = splitAlbum;
            }

            if (string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(albumArtist))
                artist = albumArtist;

            var duration = TimeSpan.Zero;
            var position = TimeSpan.Zero;

            timeline = CallGetPtr(session, 8);
            if (timeline != IntPtr.Zero)
            {
                long startTicks = CallGetLong(timeline, 6);
                long endTicks = CallGetLong(timeline, 7);
                long posTicks = CallGetLong(timeline, 10);
                long lastUpdatedFileTime = CallGetLong(timeline, 11);

                if (endTicks > startTicks)
                {
                    duration = TimeSpan.FromTicks(endTicks - startTicks);
                    position = TimeSpan.FromTicks(posTicks - startTicks);

                    if (isPlaying && lastUpdatedFileTime > 0)
                    {
                        try
                        {
                            var sinceUpdate = DateTimeOffset.UtcNow - DateTimeOffset.FromFileTime(lastUpdatedFileTime);
                            if (sinceUpdate > TimeSpan.Zero && sinceUpdate < TimeSpan.FromHours(1))
                                position += sinceUpdate;
                        }
                        catch { }
                    }

                    if (position < TimeSpan.Zero) position = TimeSpan.Zero;
                    if (position > duration) position = duration;
                }
            }

            return new TrackInfo
            {
                Title = title,
                Artist = artist,
                Album = album,
                IsPlaying = isPlaying,
                Position = position,
                Duration = duration,
                HasRealTimeline = duration > TimeSpan.Zero,
                CapturedAt = DateTimeOffset.UtcNow
            };
        }
        finally
        {
            if (timeline != IntPtr.Zero) Marshal.Release(timeline);
            if (props != IntPtr.Zero) Marshal.Release(props);
            if (propsOp != IntPtr.Zero) Marshal.Release(propsOp);
            if (playbackInfo != IntPtr.Zero) Marshal.Release(playbackInfo);
        }
    }

    private static void EnsureRoInitialized()
    {
        if (_roInitialized) return;
        _roInitialized = true;
        _ = RoInitialize(1);
    }

    private static async Task<IntPtr> AwaitWinRtAsync(IntPtr asyncOp, CancellationToken ct)
    {
        if (Marshal.QueryInterface(asyncOp, in AsyncInfoIid, out var infoPtr) != 0 || infoPtr == IntPtr.Zero)
            return IntPtr.Zero;

        try
        {
            for (int i = 0; i < 200; i++)
            {
                ct.ThrowIfCancellationRequested();
                int status = CallGetInt(infoPtr, 7);
                if (status == 1)
                    return CallGetPtr(asyncOp, 8);
                if (status != 0)
                    return IntPtr.Zero;
                await Task.Delay(10, ct);
            }
            return IntPtr.Zero;
        }
        finally
        {
            CallVoid(infoPtr, 10);
            Marshal.Release(infoPtr);
        }
    }

    private static unsafe void CallVoid(IntPtr obj, int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)(*(void***)obj)[slot];
        _ = fn(obj);
    }

    private static unsafe IntPtr CallGetPtr(IntPtr obj, int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)(*(void***)obj)[slot];
        IntPtr result = IntPtr.Zero;
        return fn(obj, &result) == 0 ? result : IntPtr.Zero;
    }

    private static unsafe IntPtr CallGetAt(IntPtr obj, uint index)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(void***)obj)[6];
        IntPtr result = IntPtr.Zero;
        return fn(obj, index, &result) == 0 ? result : IntPtr.Zero;
    }

    private static unsafe uint CallGetUInt(IntPtr obj, int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)(*(void***)obj)[slot];
        uint result = 0;
        return fn(obj, &result) == 0 ? result : 0;
    }

    private static unsafe int CallGetInt(IntPtr obj, int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)(*(void***)obj)[slot];
        int result = -1;
        return fn(obj, &result) == 0 ? result : -1;
    }

    private static unsafe long CallGetLong(IntPtr obj, int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, long*, int>)(*(void***)obj)[slot];
        long result = 0;
        return fn(obj, &result) == 0 ? result : 0;
    }

    private static string CallGetString(IntPtr obj, int slot)
    {
        IntPtr hstr = CallGetPtr(obj, slot);
        if (hstr == IntPtr.Zero)
            return string.Empty;

        try
        {
            IntPtr raw = WindowsGetStringRawBuffer(hstr, out uint len);
            return raw == IntPtr.Zero || len == 0
                ? string.Empty
                : Marshal.PtrToStringUni(raw, (int)len) ?? string.Empty;
        }
        finally
        {
            _ = WindowsDeleteString(hstr);
        }
    }

    [DllImport("combase.dll")]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, in Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    private static bool IsAppleMusicAppId(string appId) =>
        appId.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase)
        || appId.Contains("iTunes", StringComparison.OrdinalIgnoreCase);

    private static (string Artist, string Album) SplitArtistAndAlbum(string combined)
    {
        string[] separators = [" — ", " – "];
        foreach (var sep in separators)
        {
            var idx = combined.IndexOf(sep, StringComparison.Ordinal);
            if (idx > 0)
                return (combined[..idx].Trim(), combined[(idx + sep.Length)..].Trim());
        }

        return (combined, string.Empty);
    }
}
