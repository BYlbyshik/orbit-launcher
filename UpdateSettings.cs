using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NuGet.Versioning;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    static readonly SemanticVersion InstalledVersion = ReadInstalledVersion();
    readonly CancellationTokenSource updateLifetime = new();
    readonly DispatcherTimer updateTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
    DateTime nextUpdateCheck = DateTime.UtcNow;
    DateTime nextAutomaticInstall = DateTime.UtcNow;
    bool updating, installerStarted;
    OrbitRelease? availableUpdate;
    string updateMessage = "Проверка обновлений ещё не выполнялась.";
    TextBlock? updateStatus;
    Button? checkUpdateButton, installUpdateButton;

    static SemanticVersion ReadInstalledVersion()
    {
        var assembly = typeof(OrbitSession).Assembly;
        var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (informationalVersion is not null && SemanticVersion.TryParse(informationalVersion, out var version)) return version;
        var number = assembly.GetName().Version!;
        return new SemanticVersion(number.Major, number.Minor, number.Build);
    }

    static bool InstalledBySetup => OrbitInstallation.IsCurrent();

    // Checked before the download and again just before starting setup.
    // A hidden window can still own a call, file transfer or VPN adapter.
    bool BusyWithMenu => DesktopWorkPaused || launcher.IsVisible || modal || dragging is not null ||
        draggingWidget is not null || MenuTheme.IsMenuOpen || transportSettings?.IsVisible == true ||
        localCall != null || localChat?.Transferring == true || transportWindow?.BusyForUpdate == true ||
        chatWindow is { IsVisible:true, WindowState:not WindowState.Minimized };

    async void UpdateTick()
    {
        if (exiting || DesktopWorkPaused || updating || installerStarted) return;
        var now = DateTime.UtcNow;
        if (availableUpdate is not null && settings.AutoInstallUpdates && InstalledBySetup &&
            now >= nextAutomaticInstall && !BusyWithMenu)
        {
            await InstallUpdate(automatic: true);
        }
        else if (settings.AutoCheckUpdates && now >= nextUpdateCheck)
        {
            await CheckUpdates();
        }
    }

    async Task CheckUpdates()
    {
        if (updating || exiting || installerStarted) return;
        updating = true;
        OrbitDiagnostics.Record("update","check","start");
        SetUpdateMessage("Проверяем GitHub Releases…");
        try
        {
            availableUpdate = await GitHubUpdates.FindLatest(InstalledVersion, updateLifetime.Token);
            OrbitDiagnostics.Record("update","check",availableUpdate == null ? "current" : "available");
            if (exiting) return;
            nextUpdateCheck = DateTime.UtcNow.AddHours(6);
            nextAutomaticInstall = DateTime.UtcNow;
            SetUpdateMessage(availableUpdate is { } release ? $"Доступна версия {release.Version.ToNormalizedString()}." : "Доступных обновлений нет.");
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or InvalidOperationException
            or System.Collections.Generic.KeyNotFoundException or OperationCanceledException)
        {
            if (exiting) return;
            OrbitDiagnostics.Failure("update","check",ex);
            nextUpdateCheck = DateTime.UtcNow.AddMinutes(30);
            SetUpdateMessage(ex is InvalidDataException ? ex.Message : "Не удалось проверить обновления. Попробуйте позже.");
        }
        finally
        {
            updating = false;
            if (!exiting) UpdateButtons();
        }
    }

    async Task InstallUpdate(bool automatic = false)
    {
        if (availableUpdate is not { } release || updating || exiting || installerStarted) return;
        updating = true;
        string version = release.Version.ToNormalizedString();
        OrbitDiagnostics.Record("update","download",automatic ? "auto" : "manual");
        SetUpdateMessage($"Скачиваем Orbit {version}…");
        try
        {
            var path = await GitHubUpdates.Download(release, Path.Combine(Catalog.Data, "Updates"), updateLifetime.Token);
            OrbitDiagnostics.Record("update","download","verified");
            if (exiting) return;
            if (automatic && (!settings.AutoInstallUpdates || !InstalledBySetup || BusyWithMenu))
            {
                SetUpdateMessage($"Orbit {version} скачан и проверен.");
                return;
            }
            SetUpdateMessage("Проверяем установщик перед запуском…");
            Process process;
            bool applyInstalled;
            using (var installer = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!await GitHubUpdates.Matches(installer, release, updateLifetime.Token))
                    throw new InvalidDataException("Проверка SHA-256 не пройдена. Установщик не запущен.");
                applyInstalled = InstalledBySetup;
                if (exiting || automatic && (!settings.AutoInstallUpdates || !applyInstalled || BusyWithMenu)) return;
                var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true };
                if (applyInstalled) start.ArgumentList.Add("--update");
                if (automatic) start.ArgumentList.Add("--quiet");
                process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить установщик.");
            }

            using (process)
            {
                installerStarted = applyInstalled;
                SetUpdateMessage(installerStarted ? "Orbit перезапустится после установки." : "Установщик открыт.");
                if (applyInstalled)
                {
                    await process.WaitForExitAsync(updateLifetime.Token);
                    if (exiting) return;
                    installerStarted = false;
                    throw new InvalidOperationException("Установщик завершился до перезапуска Orbit.");
                }
            }


        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or Win32Exception or OperationCanceledException)
        {
            if (exiting) return;
            OrbitDiagnostics.Failure("update","install",ex);
            nextAutomaticInstall = DateTime.UtcNow.AddHours(1);
            SetUpdateMessage(ex is InvalidDataException ? ex.Message : "Не удалось установить обновление. Попробуйте ещё раз.");
        }
        finally
        {
            updating = false;
            if (!exiting) UpdateButtons();
        }
    }

    void SetUpdateMessage(string message)
    {
        updateMessage = message;
        UpdateButtons();
    }

    void UpdateButtons()
    {
        if (updateStatus is not null) updateStatus.Text = updateMessage;
        if (checkUpdateButton is not null) checkUpdateButton.IsEnabled = !updating && !installerStarted;
        if (installUpdateButton is not null)
        {
            installUpdateButton.Visibility = availableUpdate is null ? Visibility.Collapsed : Visibility.Visible;
            installUpdateButton.IsEnabled = !updating && !installerStarted;
        }
    }

    StackPanel UpdatePage()
    {
        var list = new StackPanel();
        var summary = Panel(Chrome(ThemeTone.Surface, "#CC293653"), 15, new Thickness(15), Line);
        var body = new StackPanel();
        var version = Label($"Orbit {InstalledVersion.ToNormalizedString()}", 22, bold: true);
        body.Children.Add(version);
        body.Children.Add(Label("Стабильные и предварительные версии", 12, Muted));
        updateStatus = Label(updateMessage, 13, Muted);
        updateStatus.TextWrapping = TextWrapping.Wrap;
        updateStatus.Margin = new Thickness(0, 6, 0, 12);
        body.Children.Add(updateStatus);

        var actions = new WrapPanel();
        checkUpdateButton = Button(Label("Проверить сейчас", 13, Text, true), async () => await CheckUpdates(), Chrome(ThemeTone.Control, "#494F6D"));
        checkUpdateButton.Margin = new Thickness(0, 0, 7, 5);
        actions.Children.Add(checkUpdateButton);
        installUpdateButton = Button(Label("Установить обновление", 13, Dark, true), async () => await InstallUpdate(), Accent);
        installUpdateButton.Margin = new Thickness(0, 0, 7, 5);
        actions.Children.Add(installUpdateButton);
        actions.Children.Add(Button(Label("Релизы на GitHub", 13, Muted),
            () => Launch(new Item("GitHub Releases", GitHubUpdates.Repository + "/releases"))));
        actions.Children.Add(Button(Label("Сообщить об ошибке", 13, Muted),
            () => Launch(new Item("Orbit · GitHub Issues", GitHubUpdates.Repository + "/issues/new?template=bug.yml"))));
        body.Children.Add(actions);
        summary.Child = body;
        summary.Margin = new Thickness(0, 0, 0, 10);
        list.Children.Add(summary);

        CheckBox Option(string label, bool enabled, Action<bool> set)
        {
            var option = new CheckBox { Content = label, Foreground = Text, FontSize = 14, IsChecked = enabled,
                Margin = new Thickness(12, 7, 0, 7), VerticalContentAlignment = VerticalAlignment.Center };
            option.Checked += (_, _) => { set(true); Save(); };
            option.Unchecked += (_, _) => { set(false); Save(); };
            return option;
        }

        list.Children.Add(Option("Автоматически проверять обновления", settings.AutoCheckUpdates,
            enabled => { settings.AutoCheckUpdates = enabled; if (enabled) nextUpdateCheck = DateTime.UtcNow; }));
        var automatic = Option("Автоматически устанавливать обновления", settings.AutoInstallUpdates,
            enabled => { settings.AutoInstallUpdates = enabled; if (enabled) nextAutomaticInstall = DateTime.UtcNow; });
        automatic.IsEnabled = InstalledBySetup;
        list.Children.Add(automatic);
        var help = Label(InstalledBySetup
            ? OrbitComponents.Transport
                ? "Автоустановка подождёт, пока вы закроете меню и свернёте чаты, завершатся звонки и передачи файлов и отключится VPN. Выбор компонентов сохранится."
                : "Обновление установится при закрытом меню. Настройки и выбор компонентов сохранятся."
            : "Автоустановка доступна после установки Orbit через Orbit Setup.", 12, Muted);
        help.Margin = new Thickness(12, 3, 0, 0);
        help.TextWrapping = TextWrapping.Wrap;
        list.Children.Add(help);
        UpdateButtons();
        return list;
    }
}

sealed partial class TransportWindow
{
    internal bool BusyForUpdate => IsVisible && WindowState != WindowState.Minimized ||
        DisplayState.HasCall || network?.BusyForUpdate == true;
}

internal sealed partial class GroupNetworkWindow
{
    internal bool BusyForUpdate => !meshClosed && (mesh.Active || mesh.Starting || mesh.Joining ||
        mesh.Pending != null || manualBusy || coordinator?.Busy == true);
}
