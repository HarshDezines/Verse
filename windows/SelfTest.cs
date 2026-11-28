using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Verse;

/// `Verse.exe --selftest <dir>`: runs the real app through its paces on a Windows machine
/// (used by CI) and writes screenshots + selftest.json. Exit code 0 = everything passed.
static class SelfTest
{
    public static async Task Run(MainForm form, CoreWebView2 core, SpotifyMedia spotify, AudioLoopback audio, string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new Dictionary<string, object>();
        var jsErrors = new List<string>();
        var failures = new List<string>();
        Log.Tap = m => { if (m.StartsWith("JS ")) lock (jsErrors) jsErrors.Add(m); };

        try
        {
            report["os"] = Environment.OSVersion.VersionString;
            report["webview2"] = CoreWebView2Environment.GetAvailableBrowserVersionString();

            var snap = await spotify.PollAsync();
            report["spotify_api"] = snap.Status + (snap.Detail != "" ? " (" + snap.Detail + ")" : "");
            if (snap.Status == "error") failures.Add("media session API: " + snap.Detail);

            audio.Start(form);
            await Task.Delay(600);
            report["audio_capture"] = audio.Running ? "started" : "unavailable (no output device?)";
            audio.Stop();

            // let tests force a style via the URL
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                "(()=>{const p=new URLSearchParams(location.search);if(p.get('style'))window.__style=p.get('style');if(p.get('mode'))window.__mode=p.get('mode');})()");

            // 1) Real page + native bridge: a made-up song goes through the lyrics lookup over HTTPS
            await Navigate(core, "index.html");
            form.Js("verse.track(" + JsonSerializer.Serialize(new
            {
                id = "selftest", name = "Verse Selftest Track 7Q", artist = "Nobody In Particular", album = "", duration = 181.0, artwork = TestCover(),
            }) + "); verse.position(2, true);");
            string lyrics = "";
            JsonElement dbg = default;
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(500);
                dbg = await Eval(core, "verse._debug()");
                lyrics = dbg.ValueKind == JsonValueKind.Object ? dbg.GetProperty("lyrics").GetString() : "";
                if (lyrics != "loading" && lyrics != "none" && lyrics != "") break;
            }
            report["bridge_lyrics_state"] = lyrics;
            report["webgl_point_cloud"] = dbg.ValueKind == JsonValueKind.Object && dbg.TryGetProperty("webgl", out var wg) ? wg.ToString() : "?";
            report["bridge_net_error"] = dbg.ValueKind == JsonValueKind.Object ? dbg.GetProperty("net").GetString() : "?";
            if (lyrics is not ("missing" or "ok" or "instrumental")) failures.Add("lyrics lookup through native bridge: " + lyrics);
            if (report["bridge_net_error"] as string != "") failures.Add("network: " + report["bridge_net_error"]);
            await Task.Delay(2500);
            await Shot(core, dir, "01-no-lyrics-visualiser");
            form.Js("dispatchEvent(new KeyboardEvent('keydown',{key:'v'}))");
            await Task.Delay(6000);
            await Shot(core, dir, "02-point-cloud");
            // count lit pixels in the WebGL canvas, read inside a frame (screenshots can miss GPU canvases)
            await core.ExecuteScriptAsync(
                "window.__cloudPx=null;requestAnimationFrame(()=>{const c=document.querySelector('#cloud');const t=document.createElement('canvas');t.width=160;t.height=90;" +
                "const g=t.getContext('2d');g.drawImage(c,0,0,160,90);const d=g.getImageData(0,0,160,90).data;let n=0;for(let i=3;i<d.length;i+=4)if(d[i]>20)n++;" +
                "window.__cloudPx={litPixels:n,of:160*90,canvas:c.width+'x'+c.height,opacity:getComputedStyle(c).opacity,parentOpacity:getComputedStyle(c.parentElement).opacity};})");
            await Task.Delay(500);
            report["point_cloud_pixels"] = (await Eval(core, "window.__cloudPx")).ToString();
            form.Js("dispatchEvent(new KeyboardEvent('keydown',{key:'v'}));dispatchEvent(new KeyboardEvent('keydown',{key:'b'}))");
            await Task.Delay(2500);
            await Shot(core, dir, "03-card-with-cover-bg");

            // 2) Every text style, frozen at a moment in the demo song
            var cases = new (string name, string q)[]
            {
                ("10-calm-rise", "t=4.3&mode=calm&style=rise"),
                ("11-calm-serif", "t=5.6&mode=calm&style=serif&border=fog"),
                ("12-calm-type", "t=4.6&mode=calm&style=type"),
                ("13-mid-mask", "t=21.6&mode=mid&style=mask"),
                ("14-mid-flip", "t=22.4&mode=mid&style=flip&border=strip"),
                ("15-mid-slide", "t=21.6&mode=mid&style=slide"),
                ("16-high-slam", "t=30.9&mode=high&style=slam&border=strip"),
                ("17-high-zoom", "t=32.6&mode=high&style=zoom"),
                ("18-high-split", "t=30.6&mode=high&style=split&border=fog"),
            };
            foreach (var (name, q) in cases)
            {
                await Navigate(core, "index.html?demo&" + q);
                await Task.Delay(1400);
                await Shot(core, dir, name);
            }

            // 3) Smoothness: frames per second while the demo plays with smoke glow + cover
            await Navigate(core, "index.html?demo&border=fog");
            await Task.Delay(1500);
            await core.ExecuteScriptAsync(
                "window.__fps=null;(()=>{let n=0,worst=0,last=performance.now();const t0=last;function f(now){n++;worst=Math.max(worst,now-last);last=now;" +
                "if(now-t0<5000)requestAnimationFrame(f);else window.__fps={fps:Math.round(n*1000/(now-t0)),worstFrameMs:Math.round(worst)};}requestAnimationFrame(f);})()");
            await Task.Delay(5600);
            report["demo_playback"] = (await Eval(core, "window.__fps")).ToString();
            await Shot(core, dir, "20-demo-playing");
        }
        catch (Exception ex)
        {
            failures.Add("exception: " + ex);
        }

        lock (jsErrors) { report["js_errors"] = jsErrors.ToArray(); if (jsErrors.Count > 0) failures.Add(jsErrors.Count + " JS error(s)"); }
        report["failures"] = failures.ToArray();
        report["passed"] = failures.Count == 0;
        File.WriteAllText(Path.Combine(dir, "selftest.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        var log = Path.Combine(Log.Dir, "verse.log");
        if (File.Exists(log)) File.Copy(log, Path.Combine(dir, "verse.log"), true);
        form.Finish(failures.Count == 0 ? 0 : 1);
    }

    public static void Fail(string dir, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "selftest.json"),
                JsonSerializer.Serialize(new { passed = false, failures = new[] { "startup: " + ex } }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    static Task Navigate(CoreWebView2 core, string path)
    {
        var tcs = new TaskCompletionSource<bool>();
        void Done(object s, CoreWebView2NavigationCompletedEventArgs e)
        {
            core.NavigationCompleted -= Done;
            if (e.IsSuccess) tcs.TrySetResult(true);
            else tcs.TrySetException(new Exception("navigation failed: " + e.WebErrorStatus));
        }
        core.NavigationCompleted += Done;
        core.Navigate("https://verse.example/" + path);
        return tcs.Task;
    }

    static async Task<JsonElement> Eval(CoreWebView2 core, string expr)
    {
        var json = await core.ExecuteScriptAsync(expr);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    static async Task Shot(CoreWebView2 core, string dir, string name)
    {
        using var fs = File.Create(Path.Combine(dir, name + ".png"));
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
    }

    /// A made-up album cover so the artwork path (palette, blurred bg, 3D card) gets exercised.
    static string TestCover()
    {
        using var bmp = new Bitmap(300, 300);
        using (var g = Graphics.FromImage(bmp))
        {
            using var bg = new LinearGradientBrush(new Rectangle(0, 0, 300, 300), Color.FromArgb(255, 70, 120), Color.FromArgb(40, 30, 140), 45f);
            g.FillRectangle(bg, 0, 0, 300, 300);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var sun = new SolidBrush(Color.FromArgb(255, 200, 90));
            g.FillEllipse(sun, 90, 60, 120, 120);
            using var ground = new SolidBrush(Color.FromArgb(20, 16, 40));
            g.FillRectangle(ground, 0, 200, 300, 100);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Jpeg);
        return "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
    }
}
