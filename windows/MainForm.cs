using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Verse;

sealed class MainForm : Form
{
    const string Host = "verse.example";
    static readonly Color Bg = Color.FromArgb(6, 6, 8);
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    readonly string _selfTestDir;
    readonly WebView2 _web = new();
    readonly SpotifyMedia _spotify = new();
    readonly AudioLoopback _audio = new();
    readonly System.Windows.Forms.Timer _pollTimer = new() { Interval = 500 };
    readonly System.Windows.Forms.Timer _audioTimer = new() { Interval = 33 };
    readonly HttpClient _http;
    readonly Settings _settings = Settings.Load();
    readonly ContextMenuStrip _menu = new();
    ToolStripMenuItem _floatItem, _audioItem, _fullItem;

    bool _pageReady, _polling;
    string _lastTrackId, _lastStatus = "";
    bool _fullscreen;
    Rectangle _restoreBounds;
    FormWindowState _restoreState;
    public int ExitCode { get; private set; }

    public MainForm(string selfTestDir)
    {
        _selfTestDir = selfTestDir;
        Text = "Verse";
        BackColor = Bg;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(480, 300);

        var wanted = new Rectangle(_settings.X, _settings.Y, _settings.W, _settings.H);
        if (selfTestDir != null || _settings.W < 200 || !Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(wanted)))
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            int w = Math.Min(1280, wa.Width - 40), h = Math.Min(760, wa.Height - 40);
            if (selfTestDir != null) { w = 1280; h = 760; }
            wanted = new Rectangle(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h);
        }
        Bounds = wanted;
        if (_settings.Maximized && selfTestDir == null) WindowState = FormWindowState.Maximized;
        TopMost = _settings.TopMost && selfTestDir == null;

        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = Bg;
        Controls.Add(_web);

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Verse/1.1 (Windows lyrics viewer)");

        BuildMenu();
        _pollTimer.Tick += async (_, _) => await PollSpotify();
        _audioTimer.Tick += (_, _) => PushAudio();
        _audio.Failed += () => Status("audio-denied");

        Load += async (_, _) => await InitAsync();
        FormClosing += (_, _) => SaveWindow();
        FormClosed += (_, _) => { _pollTimer.Stop(); _audioTimer.Stop(); _audio.Dispose(); };
    }

    // ------------------------------------------------------------------ startup

    async Task InitAsync()
    {
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            var r = MessageBox.Show(this,
                "Verse needs Microsoft Edge WebView2, which is missing on this PC.\n\nOpen the download page now? Install it, then open Verse again.",
                "Verse", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (r == DialogResult.Yes) OpenUrl("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
            ExitCode = 2; Close(); return;
        }

        try
        {
            string webDir = ExtractWeb();
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Log.Dir, "WebView2"),
                new CoreWebView2EnvironmentOptions("--disable-features=msSmartScreenProtection --autoplay-policy=no-user-gesture-required"));
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            var st = core.Settings;
            st.AreDefaultContextMenusEnabled = false;
            st.AreBrowserAcceleratorKeysEnabled = false;   // no F5 / Ctrl+R page reloads, Ctrl+P, etc.
            st.AreDevToolsEnabled = Environment.GetEnvironmentVariable("VERSE_DEVTOOLS") == "1";
            st.IsStatusBarEnabled = false;
            st.IsZoomControlEnabled = false;
            st.IsPinchZoomEnabled = false;
            st.IsSwipeNavigationEnabled = false;
            st.IsGeneralAutofillEnabled = false;
            st.IsPasswordAutosaveEnabled = false;

            core.SetVirtualHostNameToFolderMapping(Host, webDir, CoreWebView2HostResourceAccessKind.Allow);
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith("https://" + Host + "/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
            };
            core.WebMessageReceived += OnWebMessage;
            core.ProcessFailed += (_, e) =>
            {
                Log.Write("WebView2 process failed: " + e.ProcessFailedKind);
                if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                    e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                    BeginInvoke(new Action(() => { _pageReady = false; core.Reload(); }));
            };
            core.NavigationCompleted += (_, e) =>
            {
                _pageReady = e.IsSuccess;
                _lastTrackId = null;
                _lastStatus = "";
                if (!e.IsSuccess) { Log.Write("Page failed to load: " + e.WebErrorStatus); return; }
                if (_selfTestDir != null) return;
                _pollTimer.Start();
                _audioTimer.Start();
                if (_settings.ReactToAudio && !_audio.Running) _audio.Start(this);
                _ = PollSpotify();
            };

            if (_selfTestDir != null) { _ = SelfTest.Run(this, core, _spotify, _audio, _selfTestDir); return; }
            core.Navigate($"https://{Host}/index.html");
        }
        catch (Exception ex)
        {
            Log.Write("Startup failed: " + ex);
            if (_selfTestDir != null) { SelfTest.Fail(_selfTestDir, ex); ExitCode = 1; Close(); return; }
            MessageBox.Show(this, "Verse couldn't start:\n\n" + ex.Message, "Verse", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    /// Unpacks the embedded web engine to %LOCALAPPDATA%\Verse\web (only when it changed).
    static string ExtractWeb()
    {
        var asm = Assembly.GetExecutingAssembly();
        var names = asm.GetManifestResourceNames().Where(n => n.StartsWith("web/") || n.StartsWith("web\\")).OrderBy(n => n).ToArray();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var blobs = new List<(string rel, byte[] data)>();
        foreach (var n in names)
        {
            using var s = asm.GetManifestResourceStream(n);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var data = ms.ToArray();
            var rel = n.Substring(4).Replace('\\', '/');
            sha.AppendData(System.Text.Encoding.UTF8.GetBytes(rel));
            sha.AppendData(data);
            blobs.Add((rel, data));
        }
        string version = Convert.ToHexString(sha.GetHashAndReset())[..16];
        string dir = Path.Combine(Log.Dir, "web");
        string marker = Path.Combine(dir, ".version");
        if (File.Exists(marker) && File.ReadAllText(marker) == version) return dir;
        foreach (var (rel, data) in blobs)
        {
            var path = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, data);
        }
        File.WriteAllText(marker, version);
        return dir;
    }

    // ------------------------------------------------------------------ Spotify → page

    async Task PollSpotify()
    {
        if (_polling || !_pageReady) return;
        _polling = true;
        try
        {
            var snap = await _spotify.PollAsync();
            if (IsDisposed) return;
            switch (snap.Status)
            {
                case "pending": break;
                case "ok":
                    if (snap.Track.Id != _lastTrackId)
                    {
                        _lastTrackId = snap.Track.Id;
                        _lastStatus = "ok";
                        var t = snap.Track;
                        Js("verse.track(" + JsonSerializer.Serialize(new
                        {
                            id = t.Id, name = t.Name, artist = t.Artist, album = t.Album, duration = t.Duration, artwork = t.Artwork,
                        }) + ")");
                    }
                    Js(string.Format(Inv, "verse.position({0:0.###},{1})", snap.Position, snap.Playing ? "true" : "false"));
                    break;
                default:
                    Status(snap.Status, snap.Detail);
                    break;
            }
        }
        finally { _polling = false; }
    }

    void Status(string code, string detail = "")
    {
        string key = code + detail;
        if (key == _lastStatus) return;
        _lastStatus = key;
        if (code != "audio-denied") _lastTrackId = null;
        Js($"verse.status({JsonSerializer.Serialize(code)}, {JsonSerializer.Serialize(detail)})");
    }

    void PushAudio()
    {
        if (!_audio.Running) return;
        var (rms, bass, onset) = _audio.Take();
        Js(string.Format(Inv, "verse.audio({0:0.#####},{1:0.#####},{2})", rms, bass, onset ? 1 : 0));
    }

    internal void Js(string code)
    {
        if (!_pageReady || _web.CoreWebView2 == null) return;
        try { _ = _web.CoreWebView2.ExecuteScriptAsync(code); } catch (Exception ex) { Log.Write("JS call failed: " + ex.Message); }
    }

    // ------------------------------------------------------------------ page → native

    void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var tp) ? tp.GetString() : "";
            switch (type)
            {
                case "net":
                    _ = Fetch(root.GetProperty("id").GetInt32(), root.GetProperty("url").GetString(),
                        root.TryGetProperty("kind", out var k) ? k.GetString() : "text");
                    break;
                case "cmd":
                    Command(root.GetProperty("cmd").GetString());
                    break;
                case "log":
                    Log.Write(root.GetProperty("msg").GetString());
                    break;
            }
        }
        catch (Exception ex) { Log.Write("Bad web message: " + ex.Message); }
    }

    async Task Fetch(int id, string url, string kind)
    {
        string shortUrl = url == null ? "" : url.Length > 140 ? url[..140] + "…" : url;
        var result = new Dictionary<string, object>();
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("only https is allowed");
            using var resp = await _http.GetAsync(uri);
            result["status"] = (int)resp.StatusCode;
            if (resp.IsSuccessStatusCode)
            {
                if (kind == "image")
                {
                    var bytes = await resp.Content.ReadAsByteArrayAsync();
                    var mime = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
                    result["body"] = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
                }
                else result["body"] = await resp.Content.ReadAsStringAsync();
            }
            else Log.Write($"Fetch {shortUrl} -> {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            result["status"] = 0;
            result["error"] = ex is TaskCanceledException ? "timed out" : ex.Message;
            Log.Write($"Fetch {shortUrl} failed: {ex.Message}");
        }
        if (IsDisposed) return;
        BeginInvoke(new Action(() => Js($"verse._net({id},{JsonSerializer.Serialize(new[] { result })})")));
    }

    // ------------------------------------------------------------------ commands, menu, window

    void Command(string cmd)
    {
        switch (cmd)
        {
            case "fullscreen": ToggleFullscreen(); break;
            case "exit-fullscreen": if (_fullscreen) ToggleFullscreen(); break;
            case "float": ToggleFloat(); break;
            case "audio": ToggleAudio(); break;
            case "menu": _menu.Show(Cursor.Position); break;
        }
    }

    void BuildMenu()
    {
        _menu.Renderer = new DarkMenuRenderer();
        _menu.ShowImageMargin = true;
        _menu.Font = new Font("Segoe UI", 9.5f);
        ToolStripMenuItem Item(string text, string keys, Action act)
        {
            var it = new ToolStripMenuItem(text) { ShortcutKeyDisplayString = keys, ForeColor = Color.FromArgb(236, 236, 240) };
            it.Click += (_, _) => act();
            _menu.Items.Add(it);
            return it;
        }
        void Key(string key) => Js($"dispatchEvent(new KeyboardEvent('keydown',{{key:'{key}'}}))");

        _fullItem = Item("Full screen", "F11", ToggleFullscreen);
        _floatItem = Item("Float on top", "Ctrl+T", ToggleFloat);
        _audioItem = Item("React to audio", "Ctrl+Shift+A", ToggleAudio);
        _menu.Items.Add(new ToolStripSeparator());
        Item("Border glow", "G", () => Key("g"));
        Item("Album art background", "B", () => Key("b"));
        Item("Visualiser style", "V", () => Key("v"));
        _menu.Items.Add(new ToolStripSeparator());
        Item("Lyrics earlier", "]", () => Js("verse.nudge(0.1)"));
        Item("Lyrics later", "[", () => Js("verse.nudge(-0.1)"));
        Item("Reset sync", "0", () => Js("verse.nudge(0)"));
        Item("Reload lyrics", "Ctrl+R", () => Js("verse.refetch(true)"));
        _menu.Items.Add(new ToolStripSeparator());
        Item("Quit Verse", "Alt+F4", Close);
        _menu.Opening += (_, _) =>
        {
            _floatItem.Checked = TopMost;
            _audioItem.Checked = _settings.ReactToAudio;
            _fullItem.Checked = _fullscreen;
        };
    }

    void ToggleFloat()
    {
        TopMost = !TopMost;
        _settings.TopMost = TopMost;
        _settings.Save();
        Js($"dispatchEvent(new CustomEvent('verse-toast',{{detail:{(TopMost ? "'Float on top · on'" : "'Float on top · off'")}}}))");
    }

    void ToggleAudio()
    {
        _settings.ReactToAudio = !_settings.ReactToAudio;
        _settings.Save();
        if (_settings.ReactToAudio) { _lastStatus = ""; _audio.Start(this); }
        else { _audio.Stop(); Js("verse.audio(0,0,0)"); }
        Js($"dispatchEvent(new CustomEvent('verse-toast',{{detail:'Beat reaction · {(_settings.ReactToAudio ? "on" : "off")}'}}))");
    }

    void ToggleFullscreen()
    {
        SuspendLayout();
        if (!_fullscreen)
        {
            _restoreState = WindowState;
            if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal;
            _restoreBounds = Bounds;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = Screen.FromControl(this).Bounds;
            _fullscreen = true;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = _restoreBounds;
            WindowState = _restoreState;
            _fullscreen = false;
        }
        ResumeLayout();
    }

    void SaveWindow()
    {
        if (_selfTestDir != null) return;
        var b = _fullscreen ? _restoreBounds : (WindowState == FormWindowState.Normal ? Bounds : RestoreBounds);
        _settings.X = b.X; _settings.Y = b.Y; _settings.W = b.Width; _settings.H = b.Height;
        _settings.Maximized = !_fullscreen ? WindowState == FormWindowState.Maximized : _restoreState == FormWindowState.Maximized;
        _settings.Save();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // dark title bar (Windows 10 20H1+) and matching caption colour (Windows 11)
        int on = 1;
        if (DwmSetWindowAttribute(Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(Handle, 19, ref on, 4);
        int caption = Bg.R | Bg.G << 8 | Bg.B << 16;
        DwmSetWindowAttribute(Handle, 35, ref caption, 4);
    }

    internal static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    internal void Finish(int code) { ExitCode = code; Close(); }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new Colors()) { RoundedEdges = false; }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? Color.White : Color.FromArgb(225, 225, 232);
            if (e.TextFormat.HasFlag(TextFormatFlags.Right)) e.TextColor = Color.FromArgb(130, 130, 140);
            base.OnRenderItemText(e);
        }
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            using var pen = new Pen(Color.FromArgb(255, 64, 110), 2f);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            e.Graphics.DrawLines(pen, new[] { new Point(cx - 5, cy), new Point(cx - 1, cy + 4), new Point(cx + 6, cy - 4) });
        }
        sealed class Colors : ProfessionalColorTable
        {
            static readonly Color Back = Color.FromArgb(24, 24, 30), Hi = Color.FromArgb(48, 46, 60), Line = Color.FromArgb(52, 52, 62);
            public override Color ToolStripDropDownBackground => Back;
            public override Color ImageMarginGradientBegin => Back;
            public override Color ImageMarginGradientMiddle => Back;
            public override Color ImageMarginGradientEnd => Back;
            public override Color MenuBorder => Line;
            public override Color MenuItemBorder => Hi;
            public override Color MenuItemSelected => Hi;
            public override Color MenuItemSelectedGradientBegin => Hi;
            public override Color MenuItemSelectedGradientEnd => Hi;
            public override Color SeparatorDark => Line;
            public override Color SeparatorLight => Back;
            public override Color CheckBackground => Back;
            public override Color CheckSelectedBackground => Hi;
            public override Color CheckPressedBackground => Hi;
        }
    }
}

/// %LOCALAPPDATA%\Verse\settings.json
sealed class Settings
{
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
    public bool Maximized { get; set; }
    public bool TopMost { get; set; }
    public bool ReactToAudio { get; set; } = true;

    static string PathFile => Path.Combine(Log.Dir, "settings.json");

    public static Settings Load()
    {
        try { if (File.Exists(PathFile)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(PathFile)) ?? new Settings(); }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try { Directory.CreateDirectory(Log.Dir); File.WriteAllText(PathFile, JsonSerializer.Serialize(this)); } catch { }
    }
}
