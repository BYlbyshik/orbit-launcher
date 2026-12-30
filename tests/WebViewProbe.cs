using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;

namespace Orbit;

// Entry point for the disposable, single-file Messenger test build only.
static class WebViewProbe
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args is not ["--messenger"] || !OrbitComponents.TransportOnly ||
            !Path.GetFileName(Environment.CurrentDirectory).StartsWith("OrbitWebViewTest-", StringComparison.Ordinal)) return 2;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            string result;
            try
            {
                string mode = Environment.GetEnvironmentVariable("ORBIT_WEBVIEW_PROBE") ?? "";
                string profile = Path.Combine(Path.GetTempPath(), Path.GetFileName(Environment.CurrentDirectory), mode == "restored" ? "fresh" : mode);
                Directory.CreateDirectory(profile);
                typeof(Catalog).GetProperty("Data", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, profile);
                MenuTheme.Install(app);
                string browser = Path.Combine(profile, "CallRuntime");
                if (mode == "collision") File.WriteAllText(browser, "do not replace");
                if (mode == "missing") Environment.SetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", Path.Combine(profile, "missing"));
                var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var media = new LocalCallBrowser("Local", "Настройки голоса", _ => { },
                    (msg, runtime) => completion.TrySetResult(runtime ? "WebView " + msg : "failure " + msg), settingsOnly: true);
                media.Ready += () => completion.TrySetResult("ready");
                var window = new Window
                {
                    Width = 680, Height = 650, Opacity = 0, ShowActivated = false,
                    ShowInTaskbar = false, Content = media.View
                };
                window.Show();
                await media.Initialize().WaitAsync(TimeSpan.FromSeconds(25));
                string state = await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
                if (state == "ready" && mode is "fresh" or "restored")
                {
                    async Task CheckSetting(bool enabled)
                    {
                        string expected = enabled ? "true" : "false";
                        for (int attempt = 0; attempt < 80; attempt++)
                        {
                            var match = await media.View.CoreWebView2.ExecuteScriptAsync(
                                "[prefs.overlay, byId('overlay').checked, !byId('overlayOptions').disabled, " +
                                "byId('overlayAction').textContent.startsWith('Скрыть')].every(v => v === " + expected + ")");
                            if (match == "true" && LocalCallBrowser.OverlayEnabled == enabled) return;
                            await Task.Delay(50);
                        }
                        throw new InvalidOperationException("Overlay setting did not synchronize");
                    }
                    await CheckSetting(mode == "fresh");
                    var page = media.View.CoreWebView2;
                    await page.ExecuteScriptAsync("byId('callTabScreen').click()");
                    if (mode == "fresh")
                    {
                        await page.ExecuteScriptAsync("""
                            byId('screenVolume').value = '47';
                            byId('screenVolume').dispatchEvent(new Event('input'));
                            byId('screenVolume').dispatchEvent(new Event('change'));
                            byId('screenBackground').click()
                            """);
                        LocalCallBrowser.ToggleOverlay();
                        await CheckSetting(false);
                        await media.View.CoreWebView2.ExecuteScriptAsync("byId('toggleOverlay').click()");
                        await CheckSetting(true);
                        await media.View.CoreWebView2.ExecuteScriptAsync("byId('toggleOverlay').click()");
                        await CheckSetting(false);
                        var file = Path.Combine(profile, "LocalChat", "call-settings.json");
                        for (int attempt = 0; attempt < 80; attempt++)
                        {
                            if (File.Exists(file) && File.ReadAllText(file).Contains("\"overlay\":false")) break;
                            await Task.Delay(50);
                        }
                    }
                    var mix = await page.ExecuteScriptAsync("""
                        !byId('callSettingsScreen').hidden && byId('screenVolume').value === '47' &&
                        byId('screenBackground').checked && byId('quickScreenValue').textContent === '47%' &&
                        byId('quickScreenBackground').getAttribute('aria-pressed') === 'true'
                        """);
                    if (mix != "true") throw new InvalidOperationException("Screen audio preference mismatch");
                    if (mode == "restored")
                    {
                        await Task.Delay(350);
                        using var preview = File.Create("screen-settings.png");
                        await page.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, preview);
                    }
                }
                window.Close();
                bool ok = mode == "missing" ? state.StartsWith("WebView ") && state.Contains("0x") :
                    state == "ready" && (mode != "collision" || File.ReadAllText(browser) == "do not replace" && Directory.Exists(browser + "-Recovery"));
                result = (ok ? "PASS " : "FAIL ") + OrbitComponents.Edition + " " + mode + " " + state;
            }
            catch (Exception ex) { result = "FAIL " + ex.GetType().Name + " " + ex.HResult.ToString("X8"); }
            File.WriteAllText("result.txt", result);
            app.Shutdown();
        };
        return app.Run();
    }
}
