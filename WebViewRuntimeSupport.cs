using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using static Orbit.Visuals;

namespace Orbit;

internal static class WebViewRuntimeSupport
{
    const string Download = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
    const string Standalone = "https://developer.microsoft.com/microsoft-edge/webview2/#download";

    // Deliberately omit paths, Windows names, network data and raw exception messages.
    sealed record Diagnosis(string Title, string Advice, string Report, bool Missing);
    static Diagnosis? last;

    static bool LaunchFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        COMException or WebView2RuntimeNotFoundException or DllNotFoundException or BadImageFormatException or
        InvalidOperationException or NotSupportedException or ArgumentException or EntryPointNotFoundException or
        System.ComponentModel.Win32Exception;

    static string DetectedVersion()
    {
        try { return CoreWebView2Environment.GetAvailableBrowserVersionString() ?? ""; }
        catch (Exception ex) when (LaunchFailure(ex)) { return ""; }
    }

    static bool HasOverride(string name) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));

    // Separate the disposable media profile from contacts, messages and settings.
    // Retry once in a clean sibling when the original data directory cannot be
    // created/opened. Never remove an existing profile or override a policy.
    internal static async Task<CoreWebView2Environment> OpenAsync(string directory)
    {
        // A regular file where WebView2 expects a directory may surface as
        // E_UNEXPECTED on some Runtime builds, instead of ERROR_FILE_EXISTS.
        if (File.Exists(directory) && !HasOverride("WEBVIEW2_USER_DATA_FOLDER"))
            return await CoreWebView2Environment.CreateAsync(userDataFolder: directory + "-Recovery");
        try { return await CoreWebView2Environment.CreateAsync(userDataFolder: directory); }
        catch (Exception ex) when (LaunchFailure(ex) &&
            (ex is UnauthorizedAccessException or WebView2RuntimeNotFoundException ||
             ex.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070050) or
                unchecked((int)0x800700B7) or unchecked((int)0x80070003) or unchecked((int)0x8007139F) or
                unchecked((int)0x8000FFFF)) &&
            !HasOverride("WEBVIEW2_USER_DATA_FOLDER") && DetectedVersion().Length > 0)
        {
            return await CoreWebView2Environment.CreateAsync(userDataFolder: directory + "-Recovery");
        }
    }

    internal static string FailureMessage(Exception error)
    {
        var registered = WebViewRegistration.VersionText();
        var detected = DetectedVersion();
        bool browserOverride = HasOverride("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER");
        bool dataOverride = HasOverride("WEBVIEW2_USER_DATA_FOLDER");
        bool missing = registered.Length == 0 && detected.Length == 0 && error is WebView2RuntimeNotFoundException;
        string title = "Не удалось запустить WebView2";
        string advice = "Полностью закройте Orbit через трей и запустите его снова. Если сбой повторится, проверьте доступ к папке данных приложения и установите обновления Windows.";
        if (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            title = "Не удалось загрузить компонент Orbit";
            advice = "Повторно установите Orbit поверх текущей версии. Проверьте, не заблокирован ли WebView2Loader.dll. Не скачивайте отдельные DLL со сторонних сайтов.";
        }
        else if (error is UnauthorizedAccessException || error.HResult == unchecked((int)0x80070005))
        {
            title = "WebView2 не получил доступ";
            advice = "Откройте Orbit под своей обычной учётной записью. Проверьте доступ на запись в %LOCALAPPDATA%\\OrbitLauncher и ограничения запуска WebView2.";
        }
        else if (error.HResult == unchecked((int)0x80070070))
        {
            title = "Недостаточно места для WebView2";
            advice = "Освободите место на диске с профилем Windows и перезапустите Orbit.";
        }
        else if (error is WebView2RuntimeNotFoundException && browserOverride)
        {
            title = "Проверьте путь к WebView2";
            advice = "В Windows задана переменная WEBVIEW2_BROWSER_EXECUTABLE_FOLDER. Проверьте, доступна ли указанная в ней среда. На рабочем компьютере обратитесь к администратору.";
        }
        else if (missing)
        {
            title = "WebView2 не найден";
            advice = "Скачайте и запустите установщик Microsoft под своей учётной записью Windows. Затем полностью закройте Orbit через трей и откройте снова.";
        }
        else if (registered.Length > 0 && detected.Length == 0)
        {
            title = "WebView2 зарегистрирован, но недоступен";
            advice = "Перезагрузите Windows. Если ошибка останется, в параметрах Windows откройте «Приложения» и найдите Microsoft Edge WebView2 Runtime. Если доступно восстановление, запустите его. Также можно воспользоваться автономным установщиком Evergreen x64 от Microsoft.";
        }

        string code = "0x" + error.GetBaseException().HResult.ToString("X8");
        string report = $"Orbit {typeof(WebViewRuntimeSupport).Assembly.GetName().Version?.ToString(3)} · {error.GetType().Name} · {code}\n" +
            $"Регистрация Windows: {(registered.Length > 0 ? registered : "не найдена")}\n" +
            $"Загрузчик WebView2: {(detected.Length > 0 ? detected : "среда недоступна")}" +
            (browserOverride ? "\nЗадан путь к среде" : "") + (dataOverride ? "\nЗадан путь к профилю" : "");
        last = new(title, advice, report, missing && !browserOverride);
        return title + " · " + code;
    }

    internal static void ShowHelp()
    {
        var issue = last;
        if (issue == null) return;
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window
        {
            Title = "Проверка WebView2 · Orbit", Width = 530, MaxWidth = SystemParameters.WorkArea.Width,
            SizeToContent = SizeToContent.Height, MaxHeight = SystemParameters.WorkArea.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Background = Chrome(ThemeTone.Window, "#182137"),
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        dialog.SourceInitialized += (_, _) => Native.SetDarkTitle(dialog, !OrbitPalette.IsLight);
        var title = Label(issue.Title, 19, Text, true);
        title.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(title);
        var advice = Label(issue.Advice, 14, Text);
        advice.TextWrapping = TextWrapping.Wrap;
        advice.Margin = new Thickness(0, 12, 0, 16);
        panel.Children.Add(advice);
        var report = Label(issue.Report, 12, Muted);
        report.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(report);
        var buttons = new WrapPanel { Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(Button(Label(issue.Missing ? "Скачать WebView2" : "Сайт Microsoft", 13, Dark, true), () =>
        {
            var url = issue.Missing ? Download : Standalone;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) when (LaunchFailure(ex)) { report.Text = issue.Report + "\n" + url; }
        }, OrbitPalette.Accent));
        var copy = Button(Label("Копировать диагностику", 13, Text, true), () =>
        {
            try { Clipboard.SetText(issue.Report); report.Text = issue.Report + "\nСкопировано"; }
            catch (COMException) { report.Text = issue.Report + "\nБуфер обмена занят. Повторите попытку."; }
        });
        copy.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(copy);
        panel.Children.Add(buttons);
        dialog.ShowDialog();
    }
}
