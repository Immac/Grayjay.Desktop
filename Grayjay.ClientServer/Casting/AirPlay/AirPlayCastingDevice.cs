using System.Net;
using Grayjay.Desktop.POC;

namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>An AirPlay 2 (video v2) receiver exposed as a Grayjay casting device.</summary>
public sealed class AirPlayCastingDevice : CastingDevice
{
    private readonly AirPlayCredentialStore _credentials;
    private readonly AirPlaySenderIdentity _identity = AirPlaySenderIdentity.CreateDefault();
    private AirPlayConnection? _connection;
    private AirPlaySession? _session;
    private CancellationTokenSource? _connectCts;
    private TaskCompletionSource<string>? _pinTcs;
    private IPEndPoint? _localEndPoint;
    private volatile bool _stopped;
    private bool _disposed;
    private double _lastRate = 1.0;
    private string? _host;
    private int _port;
    private bool _hasLoaded;
    private string? _lastContentId;
    private string? _lastMediaType;
    private string? _lastStreamType;
    private string? _lastTitle;
    private string? _lastThumbnailUrl;
    private double? _lastSpeed;
    private bool _ended;

    /// <summary>Raised when a PIN is shown on the TV; argument is true when a previous PIN was rejected and a new one is shown.</summary>
    public event Action<bool>? PinRequested;
    /// <summary>Raised when the pairing prompt is no longer needed (paired, cancelled or disconnected).</summary>
    public event Action? PinCompleted;

    public AirPlayCastingDevice(CastingDeviceInfo info, AirPlayCredentialStore credentials) : base()
    {
        DeviceInfo = info;
        _credentials = credentials;
    }

    public override bool CanSetVolume => false;
    public override bool CanSetSpeed => true;
    public override bool IsSabrSupported => false;
    public override bool SupportsExternalSubtitles => false;
    public override IPEndPoint? LocalEndPoint => _localEndPoint;

    public override Task<bool> AddSubtitleUrlAsync(string url, string? name) => Task.FromResult(false);
    public override Task<bool> AddSubtitleAsync(byte[] data, string contentType, string? name) => Task.FromResult(false);
    public override Task<bool> DisableSubtitlesAsync() => Task.FromResult(false);

    public bool IsAwaitingPin => _pinTcs != null;

    /// <summary>True once this device has loaded media, so an idle receiver disconnect should keep it selected.</summary>
    public bool HasCastedMedia => _lastContentId != null;

    public bool SubmitPin(string pin)
    {
        var tcs = _pinTcs;
        if (tcs == null) return false;
        _pinTcs = null;
        return tcs.TrySetResult(pin.Trim());
    }

    public override void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AirPlayCastingDevice));
        if (_connectCts != null) return;
        _stopped = false;
        _connectCts = new CancellationTokenSource();
        ConnectionState.SetState(CastConnectionState.Connecting);
        _ = Task.Run(() => ConnectAsync(_connectCts.Token));
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var host = DeviceInfo.IPAddresses.FirstOrDefault()?.ToString();
        int port = DeviceInfo.Port;
        if (string.IsNullOrEmpty(host) || port <= 0)
        {
            Logger.w(nameof(AirPlayCastingDevice), $"AirPlay device {DeviceInfo.Name} has no address");
            ConnectionState.SetState(CastConnectionState.Disconnected);
            return;
        }
        _host = host;
        _port = port;
        try
        {
            var (connection, session) = await EstablishAsync(host, port, ct);
            if (_stopped || ct.IsCancellationRequested)
            {
                await session.DisposeAsync();
                return;
            }
            _connection = connection;
            AttachSession(session);
            _session = session;
            if (IPAddress.TryParse(connection.LocalAddress, out var localIp))
                _localEndPoint = new IPEndPoint(localIp, 0);
            Logger.i(nameof(AirPlayCastingDevice), $"Connected to {DeviceInfo.Name} via AirPlay (local {connection.LocalAddress})");
            ConnectionState.SetState(CastConnectionState.Connected);
        }
        catch (OperationCanceledException)
        {
            if (!_stopped) ConnectionState.SetState(CastConnectionState.Disconnected);
        }
        catch (Exception ex)
        {
            Logger.e(nameof(AirPlayCastingDevice), $"AirPlay connection to {DeviceInfo.Name} failed: {ex.Message}", ex);
            ConnectionState.SetState(CastConnectionState.Disconnected);
        }
    }

    /// <summary>Pairs (transiently or with a PIN) and opens a fresh AirPlay session.</summary>
    private async Task<(AirPlayConnection Connection, AirPlaySession Session)> EstablishAsync(string host, int port, CancellationToken ct)
    {
        var credentials = _credentials.Get(DeviceInfo.Id);
        AirPlayConnection? connection = null;
        if (credentials != null)
        {
            try
            {
                connection = await AirPlayPairing.ConnectVerifiedAsync(host, port, credentials, ct);
            }
            catch (AirPlayPairingException ex) when (ex.CredentialsRejected)
            {
                Logger.i(nameof(AirPlayCastingDevice), $"Receiver rejected stored pairing for {DeviceInfo.Name}, pairing again");
                _credentials.Remove(DeviceInfo.Id);
                credentials = null;
            }
        }
        if (connection == null)
        {
            try
            {
                connection = await AirPlayPairing.ConnectTransientVerifiedAsync(host, port, ct);
            }
            catch (AirPlayPairingException ex)
            {
                Logger.i(nameof(AirPlayCastingDevice), $"Receiver refused transient pairing ({ex.Message}), using PIN pairing");
                credentials = await PairAsync(host, port, ct);
                connection = await AirPlayPairing.ConnectVerifiedAsync(host, port, credentials, ct);
            }
        }
        var session = await AirPlaySession.OpenAsync(connection, host, _identity, ct);
        return (connection, session);
    }

    private void AttachSession(AirPlaySession session)
    {
        session.PlaybackStateChanged += OnSessionPlaybackState;
        session.TimeChanged += OnSessionTime;
        session.DurationChanged += OnSessionDuration;
        session.RateChanged += OnSessionRate;
        session.MediaEnded += OnSessionMediaEnded;
        session.ErrorReceived += msg => Logger.w(nameof(AirPlayCastingDevice), $"AirPlay receiver error: {msg}");
        session.Disconnected += OnSessionDisconnected;
    }

    /// <summary>
    /// The receiver ignores a new play queue item on a session that already played one, so a new
    /// load (a different video, or the same video with different subtitles) gets a fresh session.
    /// </summary>
    private async Task<AirPlaySession> SwapSessionAsync(string host, int port, CancellationToken ct)
    {
        var old = _session;
        _session = null;
        if (old != null)
        {
            try { await old.DisposeAsync(); } catch { }
        }
        var oldConnection = _connection;
        _connection = null;
        try { oldConnection?.Dispose(); } catch { }
        _localEndPoint = null;

        ConnectionState.SetState(CastConnectionState.Connecting);
        var (connection, session) = await EstablishAsync(host, port, ct);
        _connection = connection;
        AttachSession(session);
        if (IPAddress.TryParse(connection.LocalAddress, out var localIp))
            _localEndPoint = new IPEndPoint(localIp, 0);
        _session = session;
        ConnectionState.SetState(CastConnectionState.Connected);
        Logger.i(nameof(AirPlayCastingDevice), $"AirPlay session re-established for {DeviceInfo.Name} (local {connection.LocalAddress})");
        return session;
    }

    private async Task<AirPlayCredentials> PairAsync(string host, int port, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;
            using var pairing = await AirPlayPairing.StartPinPairingAsync(host, port, ct);
            if (_stopped || ct.IsCancellationRequested) throw new OperationCanceledException(ct);

            // Receiver shows a PIN; ask the UI for it.
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pinTcs = tcs;
            PinRequested?.Invoke(attempt > 1);
            string pin;
            using (ct.Register(() => tcs.TrySetCanceled()))
            {
                pin = await tcs.Task;
            }
            try
            {
                var credentials = await pairing.FinishAsync(DeviceInfo.Id, pin, ct);
                _credentials.Save(credentials);
                PinCompleted?.Invoke();
                return credentials;
            }
            catch (AirPlayPairingException ex) when (ex.PinRejected && attempt < 5 && !ct.IsCancellationRequested)
            {
                Logger.i(nameof(AirPlayCastingDevice), "AirPlay PIN rejected, requesting a new one");
                // Loop restarts and calls /pair-pin-start again: the TV shows a fresh PIN.
            }
        }
    }

    private void OnSessionPlaybackState(AirPlayPlaybackState state)
    {
        Logger.i(nameof(AirPlayCastingDevice), $"AirPlay playback state: {state}");
        switch (state)
        {
            case AirPlayPlaybackState.Playing:
                PlaybackState.SetIsPlaying(true);
                break;
            case AirPlayPlaybackState.Loading:
            case AirPlayPlaybackState.Paused:
            case AirPlayPlaybackState.Stopped:
                PlaybackState.SetIsPlaying(false);
                break;
        }
    }

    private void OnSessionTime(TimeSpan time)
    {
        if (_ended && PlaybackState.Duration > TimeSpan.Zero && time < PlaybackState.Duration - TimeSpan.FromSeconds(2))
            _ended = false;
        PlaybackState.SetTime(time);
    }
    private void OnSessionDuration(TimeSpan duration) => PlaybackState.SetDuration(duration);
    private void OnSessionRate(double rate)
    {
        _lastRate = rate;
        Logger.v(nameof(AirPlayCastingDevice), $"AirPlay rate: {rate}");
        PlaybackState.SetSpeed(rate);
    }
    private void OnSessionMediaEnded()
    {
        Logger.i(nameof(AirPlayCastingDevice), "AirPlay media ended");
        _ended = true;
        if (PlaybackState.Duration > TimeSpan.Zero)
            PlaybackState.SetTime(PlaybackState.Duration);
        PlaybackState.SetIsPlaying(false);
        PlaybackState.MediaItemDidEnd();
    }

    private void OnSessionDisconnected(Exception? error)
    {
        if (_stopped) return;
        Logger.i(nameof(AirPlayCastingDevice), error != null ? $"AirPlay session lost: {error.Message}" : "AirPlay session closed by receiver");
        var session = _session;
        _session = null;
        var connection = _connection;
        _connection = null;
        _hasLoaded = false;
        _localEndPoint = null;
        try { _connectCts?.Dispose(); } catch { }
        _connectCts = null;
        ConnectionState.SetState(CastConnectionState.Disconnected);
        if (session != null || connection != null)
        {
            _ = Task.Run(async () =>
            {
                if (session != null)
                {
                    try { await session.DisposeAsync(); } catch { }
                }
                try { connection?.Dispose(); } catch { }
            });
        }
    }

    private async Task<AirPlaySession> EnsureSessionAsync(CancellationToken cancellationToken)
    {
        var session = _session;
        if (session != null && ConnectionState.State == CastConnectionState.Connected)
            return session;
        if (_disposed)
            throw new ObjectDisposedException(nameof(AirPlayCastingDevice));
        var latestHost = DeviceInfo.IPAddresses.FirstOrDefault()?.ToString();
        if (!string.IsNullOrEmpty(latestHost))
            _host = latestHost;
        if (DeviceInfo.Port > 0)
            _port = DeviceInfo.Port;
        if (string.IsNullOrEmpty(_host) || _port <= 0)
            throw new InvalidOperationException("The AirPlay casting device is not connected.");

        Logger.i(nameof(AirPlayCastingDevice), $"Reconnecting to {DeviceInfo.Name} at {_host}:{_port} for AirPlay playback");
        ConnectionState.SetState(CastConnectionState.Connecting);
        var (connection, newSession) = await EstablishAsync(_host, _port, cancellationToken);
        if (_stopped || cancellationToken.IsCancellationRequested)
        {
            await newSession.DisposeAsync();
            connection.Dispose();
            throw new OperationCanceledException(cancellationToken);
        }
        _connection = connection;
        AttachSession(newSession);
        _session = newSession;
        _hasLoaded = false;
        if (IPAddress.TryParse(connection.LocalAddress, out var localIp))
            _localEndPoint = new IPEndPoint(localIp, 0);
        ConnectionState.SetState(CastConnectionState.Connected);
        Logger.i(nameof(AirPlayCastingDevice), $"Reconnected to {DeviceInfo.Name} via AirPlay (local {connection.LocalAddress})");
        return newSession;
    }

    private AirPlaySession RequireSession()
    {
        var session = _session;
        if (session == null || ConnectionState.State != CastConnectionState.Connected)
            throw new InvalidOperationException("The AirPlay casting device is not connected.");
        return session;
    }

    public override async Task MediaLoadAsync(string streamType, string contentType, string contentId, TimeSpan resumePosition, TimeSpan duration, string? title, string thumbnailUrl, double? speed = null, CancellationToken cancellationToken = default)
    {
        var session = await EnsureSessionAsync(cancellationToken);
        var type = contentType ?? "";
        if (type.Contains("dash", StringComparison.OrdinalIgnoreCase))
            throw new AirPlayProtocolException("AirPlay receivers cannot play DASH streams. Choose a source with HLS or a direct video URL.");
        var mediaType = type.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ? "streaming" : "file";
        int subtitleIndex = ParseSubtitleIndex(contentId);
        if (_hasLoaded && _host != null && _port > 0)
            session = await SwapSessionAsync(_host, _port, cancellationToken);
        _ended = false;
        _lastContentId = contentId;
        _lastMediaType = mediaType;
        _lastStreamType = streamType;
        _lastTitle = title;
        _lastThumbnailUrl = thumbnailUrl;
        _lastSpeed = speed;
        await session.LoadAsync(contentId, mediaType, resumePosition, speed ?? 1.0, cancellationToken);
        _hasLoaded = true;
        if (speed.HasValue)
            _lastRate = speed.Value;
        if (mediaType == "streaming")
            _ = Task.Run(() => SyncSubtitleSelectionAsync(session, contentId, subtitleIndex >= 0));
    }

    public override async Task MediaPauseAsync(CancellationToken cancellationToken = default)
    {
        if (_session == null || ConnectionState.State != CastConnectionState.Connected)
            return;
        await _session.SetRateAsync(0.0, cancellationToken);
    }

    public override async Task MediaResumeAsync(CancellationToken cancellationToken = default)
    {
        var disconnected = ConnectionState.State != CastConnectionState.Connected || _session == null;
        var atEnd = _ended
            || (PlaybackState.Duration > TimeSpan.Zero && PlaybackState.Time >= PlaybackState.Duration - TimeSpan.FromSeconds(1));
        if ((atEnd || disconnected) && !string.IsNullOrEmpty(_lastContentId) && !string.IsNullOrEmpty(_lastMediaType) && _host != null && _port > 0)
        {
            var position = atEnd ? TimeSpan.Zero : PlaybackState.Time;
            Logger.i(nameof(AirPlayCastingDevice), disconnected
                ? $"AirPlay session was disconnected; reconnecting and resuming at {position.TotalSeconds:F1}s"
                : "AirPlay media ended; reloading from the beginning");
            await LoadAtAsync(_lastContentId, _lastMediaType, position, cancellationToken);
            return;
        }
        await RequireSession().SetRateAsync(1.0, cancellationToken);
    }

    public override async Task MediaSeekAsync(TimeSpan time, CancellationToken cancellationToken = default)
    {
        var disconnected = ConnectionState.State != CastConnectionState.Connected || _session == null;
        if ((_ended || disconnected) && !string.IsNullOrEmpty(_lastContentId) && !string.IsNullOrEmpty(_lastMediaType) && _host != null && _port > 0)
        {
            // After itemPlayedToEnd (or an idle session drop) the receiver may ignore scrub
            // commands on the finished/missing item; reload it at the requested position.
            Logger.i(nameof(AirPlayCastingDevice), $"AirPlay reload at {time.TotalSeconds:F1}s (ended={_ended}, disconnected={disconnected})");
            await LoadAtAsync(_lastContentId, _lastMediaType, time, cancellationToken);
            return;
        }
        await RequireSession().SeekAsync(time, cancellationToken);
    }

    private async Task LoadAtAsync(string contentId, string mediaType, TimeSpan position, CancellationToken cancellationToken)
    {
        var session = await EnsureSessionAsync(cancellationToken);
        if (_hasLoaded)
            session = await SwapSessionAsync(_host!, _port, cancellationToken);
        _ended = false;
        var rate = _lastRate > 0 ? _lastRate : 1.0;
        await session.LoadAsync(contentId, mediaType, position, rate, cancellationToken);
        _hasLoaded = true;
        if (mediaType == "streaming")
        {
            int subtitleIndex = ParseSubtitleIndex(contentId);
            _ = Task.Run(() => SyncSubtitleSelectionAsync(session, contentId, subtitleIndex >= 0));
        }
    }

    public override async Task MediaStopAsync(CancellationToken cancellationToken = default)
    {
        if (_session == null || ConnectionState.State != CastConnectionState.Connected)
            return;
        await _session.StopAsync(cancellationToken);
    }

    public override async Task ChangeSpeedAsync(double speed, CancellationToken cancellationToken = default)
    {
        _lastRate = speed;
        if (_session == null || ConnectionState.State != CastConnectionState.Connected)
            return;
        await _session.SetRateAsync(speed, cancellationToken);
    }

    public override Task ChangeVolumeAsync(double volume, CancellationToken cancellationToken = default) =>
        Task.CompletedTask; // TV volume cannot be set over AirPlay


    private static int ParseSubtitleIndex(string url)
    {
        try
        {
            int q = url.IndexOf('?');
            if (q < 0) return -1;
            foreach (var part in url[(q + 1)..].Split('&'))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 && kv[0].Equals("subtitleIndex", StringComparison.OrdinalIgnoreCase))
                    return int.TryParse(kv[1], out var idx) ? idx : -1;
            }
        }
        catch { }
        return -1;
    }

    private static bool IsSubtitleTrack(Dictionary<string, object?> track) =>
        track.GetValueOrDefault("MediaSelectionGroupMediaType") is string t && t == "sbtl";

    private static string DescribeTrack(Dictionary<string, object?> track) =>
        string.Join(",", track.Select(kv => $"{kv.Key}={kv.Value}"));

    /// <summary>Fetches the HLS master and counts EXT-X-MEDIA audio/subtitle renditions to find the subtitle's persistent id.</summary>
    private static async Task<long?> ResolveSubtitlePersistentIdAsync(string masterUrl, CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var text = await client.GetStringAsync(masterUrl, ct);
            int index = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)) continue;
                var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var body = line["#EXT-X-MEDIA:".Length..];
                // Split on commas outside quotes.
                var parts = new List<string>();
                var cur = new System.Text.StringBuilder();
                bool inQuotes = false;
                foreach (char ch in body)
                {
                    if (ch == '"') inQuotes = !inQuotes;
                    if (ch == ',' && !inQuotes) { parts.Add(cur.ToString()); cur.Clear(); }
                    else cur.Append(ch);
                }
                if (cur.Length > 0) parts.Add(cur.ToString());
                foreach (var p in parts)
                {
                    int eq = p.IndexOf('=');
                    if (eq > 0) attrs[p[..eq].Trim()] = p[(eq + 1)..].Trim().Trim('"');
                }
                var mediaType = attrs.GetValueOrDefault("TYPE") ?? "";
                if (mediaType != "AUDIO" && mediaType != "SUBTITLES") continue;
                var dedupeKey = mediaType + "|" + (attrs.GetValueOrDefault("URI") ?? attrs.GetValueOrDefault("NAME") ?? "");
                if (!seen.Add(dedupeKey)) continue;
                if (mediaType == "SUBTITLES")
                    return index;
                index++;
            }
        }
        catch (Exception ex)
        {
            Logger.v(nameof(AirPlayCastingDevice), $"Failed to resolve subtitle track id: {ex.Message}");
        }
        return null;
    }

    private async Task SyncSubtitleSelectionAsync(AirPlaySession session, string masterUrl, bool wantSubtitles)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = cts.Token;
            long? persistentId = wantSubtitles ? await ResolveSubtitlePersistentIdAsync(masterUrl, ct) : null;
            if (wantSubtitles && !persistentId.HasValue)
                persistentId = 0; // Grayjay's HLS wrapper adds a single subtitle rendition as the first media entry.
            await Task.Delay(1200, ct);
            if (_stopped || _session != session) return;

            List<Dictionary<string, object?>> tracks = new();
            for (int i = 0; i < 8; i++)
            {
                tracks = await session.GetSelectedMediaAsync(ct);
                if (tracks.Any(IsSubtitleTrack) || wantSubtitles) break;
                await Task.Delay(500, ct);
                if (_stopped || _session != session) return;
            }
            Logger.i(nameof(AirPlayCastingDevice), $"AirPlay selected media: [{string.Join(" | ", tracks.Select(DescribeTrack))}]");

            if (wantSubtitles)
            {
                Logger.i(nameof(AirPlayCastingDevice), $"Selecting AirPlay subtitle track persistentId={persistentId}");
                await session.SelectSubtitleTrackAsync(persistentId, ct);
                await Task.Delay(1000, ct);
                if (!_stopped && _session == session)
                {
                    var after = await session.GetSelectedMediaAsync(ct);
                    Logger.i(nameof(AirPlayCastingDevice), $"AirPlay selected media after subtitle select: [{string.Join(" | ", after.Select(DescribeTrack))}]");
                }
            }
            else if (tracks.Any(IsSubtitleTrack))
            {
                Logger.i(nameof(AirPlayCastingDevice), "Clearing AirPlay subtitle track selection");
                await session.SelectSubtitleTrackAsync(null, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.v(nameof(AirPlayCastingDevice), $"Subtitle selection failed: {ex.Message}");
        }
    }

    public override void Stop()
    {
        _stopped = true;
        _hasLoaded = false;
        _ended = false;
        try { _connectCts?.Cancel(); } catch { }
        _connectCts?.Dispose();
        _connectCts = null;
        _pinTcs?.TrySetCanceled();
        _pinTcs = null;
        var session = _session;
        _session = null;
        if (session != null)
        {
            try { Task.Run(async () => await session.DisposeAsync()).Wait(1500); } catch { }
        }
        var connection = _connection;
        _connection = null;
        try { connection?.Dispose(); } catch { }
        _localEndPoint = null;
        if (ConnectionState.State != CastConnectionState.Disconnected)
            ConnectionState.SetState(CastConnectionState.Disconnected);
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Stop(); } catch { }
    }
}
