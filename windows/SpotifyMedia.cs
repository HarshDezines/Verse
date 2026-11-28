using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Windows.Media.Control;

namespace Verse;

/// Reads what Spotify is playing through Windows' media session API
/// (the same thing that powers the volume flyout / lock-screen controls).
/// No Spotify login or API key needed.
sealed class SpotifyMedia
{
    public sealed record Track(string Id, string Name, string Artist, string Album, double Duration, string Artwork);

    public sealed class Snapshot
    {
        public string Status;      // ok | idle | not-running | error | pending
        public string Detail = "";
        public Track Track;
        public double Position;
        public bool Playing;
    }

    GlobalSystemMediaTransportControlsSessionManager _mgr;
    Track _current;

    // a new song is held back briefly until Spotify has sent its length and cover
    string _pendingKey;
    readonly Stopwatch _pendingSince = new();

    // local clock between Spotify's (infrequent) timeline updates
    readonly Stopwatch _clock = Stopwatch.StartNew();
    double _anchorPos, _anchorAt;
    bool _anchorPlaying;
    TimeSpan _lastReported = TimeSpan.MinValue;
    DateTimeOffset _lastUpdated;

    public async Task<Snapshot> PollAsync()
    {
        try
        {
            _mgr ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            GlobalSystemMediaTransportControlsSession session = null;
            foreach (var s in _mgr.GetSessions())
                if ((s.SourceAppUserModelId ?? "").Contains("spotify", StringComparison.OrdinalIgnoreCase)) { session = s; break; }

            if (session == null)
            {
                _current = null;
                return new Snapshot { Status = SpotifyRunning() ? "idle" : "not-running" };
            }

            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            bool playing = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            if (props == null || string.IsNullOrWhiteSpace(props.Title))
            {
                _current = null;
                return new Snapshot { Status = "idle" };
            }

            string artist = string.IsNullOrWhiteSpace(props.Artist) ? props.AlbumArtist ?? "" : props.Artist;
            string album = props.AlbumTitle ?? "";
            string key = props.Title + "\u001f" + artist + "\u001f" + album;
            double duration = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds);

            if (_current == null || _current.Id != Hash(key))
            {
                // wait (max 2s) for length + cover, which Spotify fills in a beat after the title
                if (_pendingKey != key) { _pendingKey = key; _pendingSince.Restart(); }
                bool ready = (duration > 1 && props.Thumbnail != null) || _pendingSince.ElapsedMilliseconds > 2000;
                if (!ready) return new Snapshot { Status = "pending" };

                string art = await ReadThumbnail(props.Thumbnail);
                _current = new Track(Hash(key), props.Title.Trim(), artist.Trim(), album.Trim(), duration, art);
                _pendingKey = null;
                _lastReported = TimeSpan.MinValue;
            }

            return new Snapshot
            {
                Status = "ok",
                Track = _current,
                Playing = playing,
                Position = Math.Clamp(EstimatePosition(timeline, playing), 0, _current.Duration > 0 ? _current.Duration : double.MaxValue),
            };
        }
        catch (Exception ex)
        {
            _mgr = null;  // re-acquire next time (e.g. after Explorer restarts)
            Log.Write("Spotify read failed: " + ex.Message);
            return new Snapshot { Status = "error", Detail = ex.Message };
        }
    }

    double EstimatePosition(GlobalSystemMediaTransportControlsSessionTimelineProperties t, bool playing)
    {
        double now = _clock.Elapsed.TotalSeconds;
        bool fresh = t.Position != _lastReported || t.LastUpdatedTime != _lastUpdated;
        if (fresh)
        {
            _lastReported = t.Position;
            _lastUpdated = t.LastUpdatedTime;
            double pos = t.Position.TotalSeconds;
            // Spotify stamps when it reported; add the time since then if it's sane.
            if (playing && t.LastUpdatedTime.Year > 2000)
            {
                double since = (DateTimeOffset.Now - t.LastUpdatedTime).TotalSeconds;
                if (since > 0 && since < 3600) pos += since;
            }
            _anchorPos = pos; _anchorAt = now; _anchorPlaying = playing;
        }
        else if (playing != _anchorPlaying)
        {
            // play/pause flipped without a new timeline: freeze or resume from where we were
            _anchorPos += _anchorPlaying ? now - _anchorAt : 0;
            _anchorAt = now; _anchorPlaying = playing;
        }
        return _anchorPos + (_anchorPlaying ? now - _anchorAt : 0);
    }

    static async Task<string> ReadThumbnail(Windows.Storage.Streams.IRandomAccessStreamReference thumb)
    {
        if (thumb == null) return "";
        try
        {
            using var ras = await thumb.OpenReadAsync();
            using var stream = ras.AsStreamForRead();
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            if (ms.Length == 0) return "";
            var bytes = ms.ToArray();
            string mime = bytes.Length > 3 && bytes[0] == 0x89 && bytes[1] == 0x50 ? "image/png" : "image/jpeg";
            return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
        }
        catch (Exception ex)
        {
            Log.Write("Cover read failed: " + ex.Message);
            return "";
        }
    }

    static bool SpotifyRunning()
    {
        var procs = Process.GetProcessesByName("Spotify");
        bool any = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        return any;
    }

    static string Hash(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();
}
