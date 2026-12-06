using BatteryMonitor.Shared;
using Microsoft.Web.WebView2.Core;

namespace BatteryMonitor.Tray;

/// <summary>
/// Verification hook: <c>BatteryMonitor.Tray.exe --dashboard-shot DIR [--view statement|apps|sleep|health|charging|storage|rules|startup|reports]</c>.
/// Opens the dashboard at 1440 x 900 CSS pixels (--width N changes the width), waits for each view to finish loading, writes
/// DIR\VIEW.png with CapturePreviewAsync and exits. Without --view it shoots all of them.
/// </summary>
internal static class DashboardShot
{
    private static readonly string[] AllViews = ["statement", "apps", "sleep", "health", "charging", "storage", "rules", "startup", "reports"];

    public static int Run(string[] args)
    {
        string? dir = ArgValue(args, "--dashboard-shot");
        if (string.IsNullOrWhiteSpace(dir))
        {
            Console.Error.WriteLine("--dashboard-shot needs a folder.");
            return 2;
        }
        var view = ArgValue(args, "--view");
        var views = view is null ? AllViews : [view];
        if (views.Any(v => !AllViews.Contains(v)))
        {
            Console.Error.WriteLine("--view must be statement, apps, sleep, health, charging, storage, rules, startup or reports.");
            return 2;
        }

        Directory.CreateDirectory(dir);
        ApplicationConfiguration.Initialize();
        using var form = new DashboardForm(new PipeClient(), screenshotMode: true);
        int exit = 1;
        form.Shown += async (_, _) =>
        {
            try { exit = await CaptureAsync(form, dir, views, args); }
            catch (Exception ex) { Console.Error.WriteLine("Screenshot failed: " + ex); }
            finally { form.Close(); }
        };
        Application.Run(form);
        return exit;
    }

    private static async Task<int> CaptureAsync(DashboardForm form, string dir, string[] views, string[] args)
    {
        // N x 900 CSS pixels (default 1440) regardless of display scaling: size the window in device pixels and
        // zoom the page out by the same factor so the layout sees 1440 CSS pixels.
        int width = int.TryParse(ArgValue(args, "--width"), out var wv) && wv is >= 400 and <= 3000 ? wv : 1440;
        form.ClientSize = new Size(width, 900);
        await form.Ready;
        var core = form.Web.CoreWebView2;
        if (core is null) return 1;
        form.Web.ZoomFactor = 96.0 / form.DeviceDpi;
        await Task.Delay(400);
        // --theme dark|light forces the theme, as the Theme button does.
        if (ArgValue(args, "--theme") is "dark" or "light")
            await core.ExecuteScriptAsync($"document.documentElement.dataset.theme='{ArgValue(args, "--theme")}'");
        bool full = args.Contains("--full");

        int failures = 0;
        foreach (var v in views)
        {
            await core.ExecuteScriptAsync($"bm.show('{v}')");
            bool ready = false;
            for (int i = 0; i < 120 && !ready; i++)
            {
                ready = await core.ExecuteScriptAsync($"bm.ready('{v}')") == "true";
                if (!ready) await Task.Delay(250);
            }
            if (!ready) Console.Error.WriteLine($"View {v} was not ready after 30 s; capturing anyway.");
            // --eval JS: run a script after the view is ready (for example bm.select to itemise a span), then let it load.
            if (ArgValue(args, "--eval") is { Length: > 0 } js) { await core.ExecuteScriptAsync(js); await Task.Delay(2500); }
            if (int.TryParse(ArgValue(args, "--wait"), out var ws) && ws is > 0 and <= 120) await Task.Delay(ws * 1000);
            if (int.TryParse(ArgValue(args, "--scroll"), out var sy) && sy > 0) await core.ExecuteScriptAsync($"window.scrollTo(0,{sy})");
            await Task.Delay(600); // let layout and fonts settle
            if (full)
            {
                // --full: grow the window to the page height (capped) so the capture shows the whole view.
                form.ClientSize = new Size(width, 900);
                await Task.Delay(200);
                var h = await core.ExecuteScriptAsync("document.documentElement.scrollHeight");
                if (int.TryParse(h, out var css) && css > 900)
                {
                    form.ClientSize = new Size(form.ClientSize.Width, Math.Min(css, 4000)); // zoom makes 1 device px = 1 CSS px
                    await Task.Delay(700);
                }
            }

            var file = Path.Combine(dir, v + (ArgValue(args, "--theme") == "dark" ? "-dark" : "") + ".png");
            await using (var fs = File.Create(file))
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
            var len = new FileInfo(file).Length;
            Console.WriteLine($"{file} {len} bytes");
            if (len < 1000) failures++;
        }
        return failures == 0 ? 0 : 1;
    }

    private static string? ArgValue(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
