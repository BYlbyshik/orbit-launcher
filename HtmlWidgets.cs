using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    string? ImportHtmlWidget()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Автономный HTML (*.html;*.htm)|*.html;*.htm",
            CheckFileExists = true
        };
        bool wasModal = modal;
        modal = true;
        try
        {
            if (dialog.ShowDialog(launcher.IsVisible ? launcher : dock) != true) return null;
            return HtmlWidgetView.Import(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Report(ex is InvalidDataException ? ex.Message : "Не удалось импортировать HTML-виджет.");
            return null;
        }
        finally { modal = wasModal; }
    }
}

sealed class HtmlWidgetView : Grid
{
    const int MaxBytes = 512 * 1024;
    const string Origin = "https://orbit-widget.invalid/widget";
    const string ContentPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
        "img-src data: blob:; media-src data: blob:; frame-src about:; connect-src 'none'; " +
        "font-src data:; object-src 'none'; base-uri 'none'; form-action 'none'";
    static readonly string Folder = Path.Combine(Catalog.Data, "HtmlWidgets");
    static readonly string BrowserData = Path.Combine(Catalog.Data, "HtmlRuntime");
    static Task<CoreWebView2Environment>? environment;
    readonly string source;
    readonly TextBlock status = Label("Открываем HTML…", 12, Muted);
    WebView2CompositionControl? receiver;

    internal HtmlWidgetView(string source)
    {
        this.source = source;
        ClipToBounds = true;
        Children.Add(status);
        Loaded += async (_, _) => await Load();
        Unloaded += (_, _) => Release();
        IsVisibleChanged += async (_, _) => await SyncBrowserVisibility();
    }

    async Task SyncBrowserVisibility()
    {
        if (receiver?.CoreWebView2 is not { } browser) return;
        try
        {
            if (IsVisible) browser.Resume();
            else await browser.TrySuspendAsync();
            if (IsVisible && receiver?.CoreWebView2 == browser) browser.Resume();
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
    }

    internal static string Import(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaxBytes)
            throw new InvalidDataException("Выберите непустой HTML-файл размером до 512 КБ.");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        Directory.CreateDirectory(Folder);
        if ((File.GetAttributes(Folder) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Папка HTML-виджетов перенаправлена.");
        string id = Guid.NewGuid().ToString("N");
        using var target = new FileStream(Path.Combine(Folder, id + ".html"), FileMode.CreateNew);
        target.Write(bytes);
        return id;
    }

    static async Task<string?> ReadPage(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var key)) return null;
        string path = Path.Combine(Folder, key.ToString("N") + ".html");
        if ((File.GetAttributes(Folder) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
        await using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaxBytes) return null;
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes);
        return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
    }

    internal static string Wrap(string page) =>
        "<!doctype html><meta charset=utf-8><style>html,body,iframe{border:0;margin:0;width:100%;height:100%;" +
        "display:block;overflow:hidden;background:transparent}</style><iframe title=\"HTML widget\" sandbox=\"allow-scripts\"" +
        " srcdoc=\"" + WebUtility.HtmlEncode(page) + "\"></iframe>";

    async Task Load()
    {
        if (receiver is not null) return;
        var view = new WebView2CompositionControl { DefaultBackgroundColor = System.Drawing.Color.Transparent };
        receiver = view;
        status.Visibility = Visibility.Visible;
        Children.Add(view);
        try
        {
            string? html = await ReadPage(source);
            if (receiver != view) return;
            if (html is null) { Fail("Файл HTML-виджета недоступен."); return; }

            environment ??= CoreWebView2Environment.CreateAsync(userDataFolder: BrowserData);
            var browserEnvironment = await environment;
            if (receiver != view) return;
            await view.EnsureCoreWebView2Async(browserEnvironment);
            if (receiver != view) return;
            var browser = view.CoreWebView2;
            var settings = browser.Settings;
            settings.AreHostObjectsAllowed = false;
            settings.IsWebMessageEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsStatusBarEnabled = false;
            browser.NavigationStarting += (_, e) => e.Cancel = e.Uri != Origin;
            browser.FrameNavigationStarting += (_, e) => e.Cancel = e.Uri is not ("about:srcdoc" or "about:blank");
            browser.NewWindowRequested += (_, e) => e.Handled = true;
            browser.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
            browser.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            browser.DownloadStarting += (_, e) => e.Cancel = true;

            byte[] document = Encoding.UTF8.GetBytes(Wrap(html));
            browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            browser.WebResourceRequested += (_, e) =>
            {
                e.Response = e.Request.Uri == Origin && e.ResourceContext == CoreWebView2WebResourceContext.Document
                    ? browserEnvironment.CreateWebResourceResponse(new MemoryStream(document, writable: false), 200, "OK",
                        "Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: " + ContentPolicy)
                    : browserEnvironment.CreateWebResourceResponse(Stream.Null, 403, "Blocked", "");
            };
            browser.Navigate(Origin);
            status.Visibility = Visibility.Collapsed;
            if (!IsVisible) await SyncBrowserVisibility();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            COMException or WebView2RuntimeNotFoundException or DllNotFoundException)
        {
            if (environment?.IsFaulted == true) environment = null;
            if (receiver == view)
                Fail(ex is WebView2RuntimeNotFoundException ? "Для HTML-виджетов нужен Microsoft Edge WebView2 Runtime."
                    : "Не удалось открыть HTML-виджет.");
        }
    }

    void Fail(string message)
    {
        Release();
        status.Text = message;
        status.TextWrapping = TextWrapping.Wrap;
        status.Visibility = Visibility.Visible;
    }

    void Release()
    {
        if (receiver is not { } view) return;
        receiver = null;
        Children.Remove(view);
        view.Dispose();
    }
}
