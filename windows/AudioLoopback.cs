using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Verse;

/// Listens to whatever the PC is playing (WASAPI loopback, no permission prompt on Windows)
/// and boils it down to loudness, bass and kick onsets, exactly like the Mac AudioTap.
sealed class AudioLoopback : IDisposable
{
    public bool Running { get; private set; }
    public event Action Failed;

    readonly object _gate = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    WasapiLoopbackCapture _capture;
    MMDeviceEnumerator _enum;
    DeviceWatcher _watcher;
    Control _ui;

    float _lp1, _lp2, _bassAvg, _prevBass, _a = 0.0194f;
    double _lastOnset;
    // accumulated between 30 Hz sends
    float _maxRms, _maxBass;
    bool _onset;
    long _lastDataTicks;

    bool _wanted;

    public void Start(Control ui)
    {
        _ui = ui;
        _wanted = true;
        if (Running) return;
        try
        {
            _enum ??= new MMDeviceEnumerator();
            if (_watcher == null)
            {
                _watcher = new DeviceWatcher(() => { try { _ui?.BeginInvoke(new Action(Restart)); } catch { } });
                _enum.RegisterEndpointNotificationCallback(_watcher);
            }
            var cap = new WasapiLoopbackCapture();
            var fmt = cap.WaveFormat;
            _a = (float)(1 - Math.Exp(-2 * Math.PI * 150.0 / fmt.SampleRate));  // ~150 Hz low-pass, same as Mac at 48k
            cap.DataAvailable += OnData;
            cap.RecordingStopped += (_, e) =>
            {
                if (e.Exception == null) return;
                Log.Write("Audio stopped: " + e.Exception.Message);
                try { _ui?.BeginInvoke(new Action(() => { if (_wanted) { StopCapture(); Running = false; RestartLater(); } })); } catch { }
            };
            cap.StartRecording();
            _capture = cap;
            Running = true;
            Log.Write($"Audio: {fmt.SampleRate} Hz, {fmt.Channels} ch, {fmt.BitsPerSample}-bit {fmt.Encoding}");
        }
        catch (Exception ex)
        {
            Log.Write("Audio capture failed: " + ex.Message);
            StopCapture();
            Running = false;
            Failed?.Invoke();
        }
    }

    public void Stop()
    {
        _wanted = false;
        Running = false;
        StopCapture();
    }

    void StopCapture()
    {
        var c = _capture;
        _capture = null;
        if (c == null) return;
        try { c.DataAvailable -= OnData; c.StopRecording(); } catch { }
        try { c.Dispose(); } catch { }
    }

    void Restart()
    {
        if (!_wanted) return;
        StopCapture();
        Running = false;
        Start(_ui);
    }

    async void RestartLater()
    {
        await Task.Delay(2000);
        if (_wanted && _capture == null) { Running = false; Start(_ui); }
    }

    /// Called at 30 Hz from the UI thread. Returns the peak levels since last call
    /// (zeros when nothing is playing, since Windows sends no audio packets then).
    public (float rms, float bass, bool onset) Take()
    {
        lock (_gate)
        {
            bool stale = _clock.ElapsedTicks - _lastDataTicks > Stopwatch.Frequency / 5;
            var r = stale ? (0f, 0f, false) : (_maxRms, _maxBass, _onset);
            _maxRms = 0; _maxBass = 0; _onset = false;
            return r;
        }
    }

    void OnData(object sender, WaveInEventArgs e)
    {
        var fmt = _capture?.WaveFormat;
        if (fmt == null || e.BytesRecorded <= 0) return;
        int ch = Math.Max(1, fmt.Channels);
        int bytesPer = fmt.BitsPerSample / 8;
        int frames = e.BytesRecorded / (bytesPer * ch);
        if (frames <= 0) return;
        var buf = e.Buffer;
        bool isFloat = fmt.BitsPerSample == 32 && fmt.Encoding != WaveFormatEncoding.Pcm;

        float sum = 0, bsum = 0;
        for (int i = 0; i < frames; i++)
        {
            int o = i * ch * bytesPer;
            float l = Sample(buf, o, bytesPer, isFloat);
            float x = ch >= 2 ? 0.5f * (l + Sample(buf, o + bytesPer, bytesPer, isFloat)) : l;
            sum += x * x;
            _lp1 += _a * (x - _lp1);
            _lp2 += _a * (_lp1 - _lp2);
            bsum += _lp2 * _lp2;
        }
        float rms = MathF.Sqrt(sum / frames);
        float bass = MathF.Sqrt(bsum / frames);
        double now = _clock.Elapsed.TotalSeconds;

        lock (_gate)
        {
            if (bass > _bassAvg * 1.45f && bass > _prevBass * 1.08f && bass > 0.008f && now - _lastOnset > 0.2)
            {
                _lastOnset = now;
                _onset = true;
            }
            _bassAvg += (bass - _bassAvg) * 0.08f;
            _prevBass = bass;
            _maxRms = Math.Max(_maxRms, rms);
            _maxBass = Math.Max(_maxBass, bass);
            _lastDataTicks = _clock.ElapsedTicks;
        }
    }

    static float Sample(byte[] b, int o, int bytes, bool isFloat)
    {
        if (isFloat) return BitConverter.ToSingle(b, o);
        return bytes switch
        {
            2 => BitConverter.ToInt16(b, o) / 32768f,
            3 => ((b[o] << 8 | b[o + 1] << 16 | b[o + 2] << 24) >> 8) / 8388608f,
            4 => BitConverter.ToInt32(b, o) / 2147483648f,
            _ => 0f,
        };
    }

    public void Dispose()
    {
        Stop();
        try { if (_watcher != null) _enum?.UnregisterEndpointNotificationCallback(_watcher); } catch { }
        _enum?.Dispose();
    }

    /// Restarts capture when the default output changes (e.g. headphones plugged in).
    sealed class DeviceWatcher : IMMNotificationClient
    {
        readonly Action _changed;
        public DeviceWatcher(Action changed) => _changed = changed;
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string id)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia) _changed();
        }
        public void OnDeviceStateChanged(string id, DeviceState state) { }
        public void OnDeviceAdded(string id) { }
        public void OnDeviceRemoved(string id) { }
        public void OnPropertyValueChanged(string id, PropertyKey key) { }
    }
}
