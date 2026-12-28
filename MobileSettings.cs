using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    enum PhonePage { Connection, Panel, Style }
    PhonePage phonePage;
    bool phoneLandscape = true;
    MobileHost? mobileHost;
    readonly MobileImLaunches mobileImLaunches = new();
    event Action? MobileOptionsChanged;
    bool mobileStarting;
    int mobileEnableRevision;
    bool mobileNetworkWatching;
    DispatcherTimer? mobileNetworkTimer;
    bool mobilePreviewActive;
    int mobilePanelVersion;
    string mobileStatus = "";
    string mobileCallStatus = "Нет звонка";
    // Switching editions must not turn a previously paired phone into a
    // messaging client. Launcher starts with its remote switched off.
    bool PhoneRemoteEnabled
    {
        get => OrbitComponents.Transport ? settings.MobileEnabled : settings.LauncherPhoneEnabled;
        set
        {
            if (OrbitComponents.Transport) settings.MobileEnabled = value;
            else settings.LauncherPhoneEnabled = value;
        }
    }

    string MobileFolder => Path.Combine(Catalog.Data, "Mobile");

    void OpenPhoneSettings()
    {
        bool rebuild = builtPage == "Настройки" && settingsGroup != SettingsGroup.Mobile;
        settingsGroup = SettingsGroup.Mobile;
        if (rebuild) BuildLauncher();
        Open("Настройки");
    }

    void ConfigurePhoneEntry(Button button, TextBlock icon, TextBlock caption, GameConsoleWindow? console = null)
    {
        var clock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        void Paint()
        {
            var host = mobileHost;
            bool pending = host?.Pending is not null;
            int online = host?.Devices.Count(device => host.PhoneOnline(device.Id)) ?? 0;
            string state = pending ? Ui("Ожидает подтверждения", "Awaiting confirmation") :
                online > 0 ? Ui("На связи", "Online") + $" · {online}" :
                host is null ? Ui("Сеть выключена", "Network off") : Ui("Нет связи с телефоном", "No phone online");
            if (console is null) icon.Foreground = online > 0 || pending ? Accent : Muted;
            else icon.SetResourceReference(TextBlock.ForegroundProperty, online > 0 || pending ? "ConsoleAccent" : "ConsoleMuted");
            caption.Text = pending ? Ui("Подтвердить", "Confirm") :
                Ui("Телефон", "Phone") + (online > 0 ? $" · {online}" : "");
            button.ToolTip = Ui("Подключение телефона", "Phone connection") + " · " + state + (console is null ? "" : " · Ctrl+P");
            System.Windows.Automation.AutomationProperties.SetName(button, (string)button.ToolTip);
        }

        void Watch()
        {
            if (button.IsLoaded && button.IsVisible && mobileHost is not null && console?.IsConsoleForeground != false) clock.Start();
            else clock.Stop();
            Paint();
        }
        clock.Tick += (_, _) => Paint();
        button.IsVisibleChanged += (_, _) => Watch();
        void Activity(bool active) => Watch();
        button.Loaded += (_, _) =>
        {
            MobileOptionsChanged += Watch;
            if (console is not null) console.ForegroundChanged += Activity;
            Watch();
        };
        button.Unloaded += (_, _) =>
        {
            MobileOptionsChanged -= Watch;
            if (console is not null) console.ForegroundChanged -= Activity;
            clock.Stop();
        };
        Paint();
    }

    internal void StartMobilePreview()
    {
        mobilePreviewActive = true;
        settings.Steam = true;
        var control = new ScrollViewer
        {
            Content = MobileOptions(),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        control.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        var body = new DockPanel { Margin = new Thickness(18) };
        var title = Label("Orbit Mobile", 25, Text, true);
        title.Margin = new Thickness(0, 0, 0, 12);
        DockPanel.SetDock(title, Dock.Top);
        body.Children.Add(title);
        body.Children.Add(control);
        var window = new Window
        {
            Title = "Orbit Mobile · тест Windows", Width = 564, Height = 680, MinWidth = 380, MinHeight = 440,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, FontFamily = launcher.FontFamily,
            Background = Chrome(ThemeTone.Window, "#182137"), Foreground = Text, Content = body
        };
        window.SourceInitialized += (_, _) => Native.SetDarkTitle(window, !OrbitPalette.IsLight);
        window.Loaded += async (_, _) =>
        {
            await LoadApps();
            if (!exiting) await LoadSteam();
        };
        window.Closed += (_, _) => RequestExit();
        window.Show();
        ResumeLocalChat();
        RestoreMobileNetwork();
    }

    void RestoreMobileNetwork()
    {
        if (!PhoneRemoteEnabled || preview || exiting) return;
        WatchMobileNetwork(true);
        var route = FindMobileRoute(ChatIdentity.LocalInterfaceAddresses(), settings.MobileAddress, settings.MobileAdapter);
        if (route is { } current) _ = EnableMobile(current.Address.ToString());
        else mobileStatus = "Ожидаем подключения выбранного сетевого адаптера.";
    }

    internal static (string Adapter, IPAddress Address)? FindMobileRoute(
        (string Adapter, IPAddress Address)[] routes, string selected, string adapter)
    {
        bool saved = IPAddress.TryParse(selected, out var previous);
        if (saved)
        {
            foreach (var route in routes)
                if (route.Address.Equals(previous) && (adapter.Length == 0 || route.Adapter == adapter)) return route;
        }
        if (adapter.Length == 0) return null;
        foreach (var route in routes)
            if (route.Adapter == adapter) return route;
        return null;
    }

    void WatchMobileNetwork(bool enabled)
    {
        if (mobileNetworkWatching == enabled) return;
        mobileNetworkWatching = enabled;
        if (enabled)
        {
            mobileNetworkTimer ??= new DispatcherTimer(DispatcherPriority.Background, app.Dispatcher)
                { Interval = TimeSpan.FromMilliseconds(800) };
            mobileNetworkTimer.Tick += RebindMobile;
            NetworkChange.NetworkAddressChanged += OnMobileAddressesChanged;
        }
        else
        {
            NetworkChange.NetworkAddressChanged -= OnMobileAddressesChanged;
            if (mobileNetworkTimer is not null)
            {
                mobileNetworkTimer.Stop();
                mobileNetworkTimer.Tick -= RebindMobile;
            }
        }
    }

    void OnMobileAddressesChanged(object? sender, EventArgs args)
    {
        if (app.Dispatcher.HasShutdownStarted) return;
        _ = app.Dispatcher.InvokeAsync(() =>
        {
            if (!PhoneRemoteEnabled || !mobileNetworkWatching || exiting || mobileNetworkTimer is null) return;
            mobileNetworkTimer.Stop();
            mobileNetworkTimer.Start();
        }, DispatcherPriority.Background);
    }

    void RebindMobile(object? sender, EventArgs args)
    {
        mobileNetworkTimer?.Stop();
        if (exiting || !PhoneRemoteEnabled) return;
        if (mobileStarting) { mobileNetworkTimer?.Start(); return; }
        try
        {
            var route = FindMobileRoute(ChatIdentity.LocalInterfaceAddresses(), settings.MobileAddress, settings.MobileAdapter);
            if (route is not { } current)
            {
                mobileStatus = "Ожидаем подключения выбранного сетевого адаптера.";
                return;
            }
            if (mobileHost is not { } host)
            {
                _ = EnableMobile(current.Address.ToString());
                return;
            }

            host.Rebind(current.Address);
            string address = current.Address.ToString();
            if (settings.MobileAddress != address || settings.MobileAdapter != current.Adapter)
            {
                settings.MobileAddress = address;
                settings.MobileAdapter = current.Adapter;
                Save();
            }
            mobileStatus = "";
        }
        catch (Exception ex) when (ChatError(ex) || ex is SocketException)
        {
            mobileStatus = "Не удалось восстановить подключение на выбранном адаптере.";
            mobileNetworkTimer?.Stop();
        }
        finally { MobileOptionsChanged?.Invoke(); }
    }

    async Task EnableMobile(string selectedAddress)
    {
        if (preview || exiting || mobileHost is not null || mobileStarting) return;
        int revision = ++mobileEnableRevision;
        mobileStarting = true;
        mobileStatus = "Открываем подключение…";
        MobileOptionsChanged?.Invoke();
        try
        {
            var opened = await Task.Run(() =>
            {
                var route = FindMobileRoute(ChatIdentity.LocalInterfaceAddresses(), selectedAddress, "");
                if (route is not { } current)
                    throw new InvalidOperationException("Выберите доступный адрес локальной сети или VPN.");
                var player = new AuraMusicBridge();
                var created = new MobileHost(MobileFolder, current.Address, DispatchMobileLaunch, readStatus: kind => kind switch
                {
                    MobileStatusWidget.Aura => player.PlaybackSummary(),
                    MobileStatusWidget.Call when OrbitComponents.Transport => Volatile.Read(ref mobileCallStatus),
                    _ => null
                }, openChat: OrbitComponents.Transport ? ResolveMobileChat : null,
                    dispatchCall: OrbitComponents.Transport ? DispatchMobileCall : null,
                    dispatchVoice: OrbitComponents.Transport ? DispatchMobileVoice : null);
                return (Host: created, current.Adapter);
            });
            var (host, adapter) = opened;
            if (exiting || revision != mobileEnableRevision)
            {
                host.Dispose();
                return;
            }

            mobileHost = host;
            if (OrbitComponents.Transport) PublishMobileIncomingCall();
            PublishMobileGame();
            var look = PhoneLook();
            host.UpdateAppearance(look, MobileWallpaperFor(look), settings.MobileUiScale);
            PublishMobileShortcuts(host);
            host.Changed += OnMobileHostChanged;
            PhoneRemoteEnabled = true;
            settings.MobileAddress = host.Address.Address.ToString();
            settings.MobileAdapter = adapter;
            WatchMobileNetwork(true);
            Save();
            mobileStatus = "";
        }
        catch (Exception ex) when (ChatError(ex) || ex is SocketException or CryptographicException)
        {
            if (revision == mobileEnableRevision)
                mobileStatus = ex is SocketException ? "Не удалось открыть выбранный адрес. Проверьте сеть и порт." : ex.Message;
        }
        finally
        {
            mobileStarting = false;
            if (!exiting) MobileOptionsChanged?.Invoke();
        }
    }

    async Task<LocalMessenger?> ResolveMobileChat(MobileHost host, CancellationToken token)
    {
        if (app.Dispatcher.HasShutdownStarted) return null;
        return await app.Dispatcher.InvokeAsync(async () =>
        {
            if (exiting || !ReferenceEquals(mobileHost, host) || token.IsCancellationRequested) return null;
            return await GetLocalChat();
        }, DispatcherPriority.Background, token).Task.Unwrap().ConfigureAwait(false);
    }

    void DisableMobile()
    {
        mobileEnableRevision++;
        var host = mobileHost;
        mobileHost = null;
        if (host is not null)
        {
            host.Changed -= OnMobileHostChanged;
            host.Dispose();
        }
        PhoneRemoteEnabled = false;
        WatchMobileNetwork(false);
        mobileStatus = "";
        Save();
        MobileOptionsChanged?.Invoke();
    }

    void OnMobileHostChanged()
    {
        if (app.Dispatcher.HasShutdownStarted) return;
        if (app.Dispatcher.CheckAccess()) MobileOptionsChanged?.Invoke();
        else _ = app.Dispatcher.InvokeAsync(() => MobileOptionsChanged?.Invoke(), DispatcherPriority.Background);
    }

    async Task<MobileLaunchOutcome> DispatchMobileLaunch(MobileHost host, MobileLaunchRequest request, CancellationToken token)
    {
        var item = host.ResolveLaunch(request);
        if (item == null) return MobileLaunchOutcome.Forbidden;
        // Can be called while the activation worker looks for a window or waits
        // for the notification area. Keep UI-only checks on the dispatcher.
        bool Allowed() => !token.IsCancellationRequested && !Volatile.Read(ref exiting) &&
            ReferenceEquals(Volatile.Read(ref mobileHost), host) && host.ResolveLaunch(request) == item;
        bool resumeOnly = request.ResumeRevision is not null;
        bool im = MobileImLauncher.Reserved(item);
        // All command arguments come from the PC's current catalog. Recheck permission and
        // the shortcut identity after the read, including when a device has been unpaired.
        var catalog = im && !resumeOnly ? await Task.Run(ImLauncherIntegration.Read, token).ConfigureAwait(false) : null;
        var target = im ? MobileImLauncher.Resolve(item, catalog) : null;
        Task<MobileLaunchOutcome>? pending = null;
        var result = await app.Dispatcher.InvokeAsync<MobileLaunchOutcome?>(() =>
        {
            if (!Allowed() || Hidden(item)) return MobileLaunchOutcome.Forbidden;
            if (im && !resumeOnly && target == null) return MobileLaunchOutcome.Unavailable;
            if (im && !resumeOnly && mobileImLaunches.Pending(item.Target)) return MobileLaunchOutcome.Busy;
            if (gameConsole is null && desktopGame is { } saved && GameConsoleWindow.MatchesPhoneGame(saved.Entry, item))
            {
                pending = ResumeDesktopGame(saved, Allowed);
                return null;
            }
            if (target is not null && target.LinkedPackId != item.ImLauncherPackId &&
                !GameConsoleWindow.MatchesPhoneGame(gameRun?.Entry, item))
            {
                mobileStatus = ChangedImBinding;
                MobileOptionsChanged?.Invoke();
                return MobileLaunchOutcome.Unavailable;
            }
            pending = gameConsole?.TryPhoneLaunch(item, resumeOnly, target, Allowed);
            if (pending != null) return null;
            if (resumeOnly) return MobileLaunchOutcome.Forbidden;
            if (!im) pending = ActivateMobileApp(item, Allowed);
            return null;
        }, DispatcherPriority.Input, token).Task.ConfigureAwait(false);
        if (result.HasValue) return result.Value;
        if (pending is not null) return await pending.ConfigureAwait(false);
        if (target == null || catalog == null || target.LinkedPackId != item.ImLauncherPackId)
            return MobileLaunchOutcome.Unavailable;
        return await mobileImLaunches.Start(item.Target, Allowed, () =>
        {
            using var process = System.Diagnostics.Process.Start(ImLauncherIntegration.Command(catalog, target));
            return process != null;
        }, () =>
        {
            if (!app.Dispatcher.HasShutdownStarted)
                _ = app.Dispatcher.InvokeAsync(() => Report($"ImLauncher не смог запустить «{target.Name}»."));
        }, token).ConfigureAwait(false);
    }

    async Task<MobileLaunchOutcome> ActivateMobileApp(Item item, Func<bool> allowed)
    {
        var outcome = await ActivateApp(item, allowed: allowed, launchError: message =>
        {
            mobileStatus = message;
            MobileOptionsChanged?.Invoke();
        });
        if (!allowed()) return MobileLaunchOutcome.Forbidden;
        return outcome switch
        {
            WindowActivation.Foreground => MobileLaunchOutcome.Accepted,
            WindowActivation.Busy => MobileLaunchOutcome.Busy,
            _ => MobileLaunchOutcome.Unavailable
        };
    }

    const string ChangedImBinding = "У сервера другая сборка. Откройте список плиток и нажмите «Обновить» рядом с сервером.";

    async void PublishMobileShortcuts(MobileHost host)
    {
        int version = ++mobilePanelVersion;
        if (mobileStatus == ChangedImBinding) mobileStatus = "";
        var selected = settings.MobileShortcuts.Where(tile => !Hidden(tile.App)).Take(MobileHost.ShortcutLimit).ToArray();
        host.UpdateShortcuts(selected, portraitLayout: settings.MobilePortrait, landscapeLayout: settings.MobileLandscape, scale: settings.MobileUiScale);
        if (selected.Any(tile => MobileImLauncher.LegacyJoin(tile.App)))
        {
            var catalog = await Task.Run(ImLauncherIntegration.Read);
            if (exiting || !ReferenceEquals(mobileHost, host) || version != mobilePanelVersion) return;
            if (catalog != null && MobileImLauncher.BindLegacyJoins(settings.MobileShortcuts, catalog))
            {
                Save();
                selected = settings.MobileShortcuts.Where(tile => !Hidden(tile.App)).Take(MobileHost.ShortcutLimit).ToArray();
                host.UpdateShortcuts(selected, portraitLayout: settings.MobilePortrait, landscapeLayout: settings.MobileLandscape, scale: settings.MobileUiScale);
            }
        }
        var icons = new Dictionary<Guid, string>();
        foreach (var tile in selected)
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (exiting || !ReferenceEquals(mobileHost, host) || version != mobilePanelVersion) return;
            try
            {
                if (MobileImLauncher.Icon(tile.App) is not { Width: > 0, Height: > 0 } source) continue;
                const int size = 32;
                double ratio = size / Math.Max(source.Width, source.Height);
                var rect = new Rect((size - source.Width * ratio) / 2, (size - source.Height * ratio) / 2,
                    source.Width * ratio, source.Height * ratio);
                var visual = new DrawingVisual();
                using (var draw = visual.RenderOpen()) draw.DrawImage(source, rect);
                var image = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
                image.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var buffer = new MemoryStream();
                encoder.Save(buffer);
                if (buffer.Length <= MobileHost.MaximumIconBytes) icons.Add(tile.Id, Convert.ToBase64String(buffer.ToArray()));
            }
            catch (Exception ex) when (ChatError(ex) || ex is NotSupportedException or ArgumentException) { }
        }
        static List<MobilePanelCell>? Available(List<MobilePanelCell>? tiles) => OrbitComponents.Transport ? tiles :
            tiles?.Where(tile => tile.Status != MobileStatusWidget.Call).ToList();
        host.UpdateShortcuts(selected, icons, Available(settings.MobilePortrait), Available(settings.MobileLandscape), settings.MobileUiScale);
    }

    FrameworkElement MobileOptions(GameConsoleWindow? console = null)
    {
        var root = new StackPanel();
        var connection = new StackPanel();
        root.Children.Add(connection);
        var network = new StackPanel();
        if (!OrbitComponents.Transport)
        {
            var remoteHint = Label("По желанию включите доступ для телефона. Работают запуск приложений, показатели и музыка. Чаты и звонки отключены.",12,Muted);
            remoteHint.TextWrapping = TextWrapping.Wrap;
            remoteHint.Margin = new Thickness(0,0,0,8);
            network.Children.Add(remoteHint);
        }
        var addresses = ChatIdentity.LocalAddresses().Select(address => (Value: address.ToString(), Label: address.ToString()))
            .DefaultIfEmpty(("", "Нет адреса локальной сети или VPN")).ToArray();
        var picker = new MonitorPicker<string>(addresses, settings.MobileAddress);
        network.Children.Add(picker.Control);

        var actions = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
        network.Children.Add(actions);
        var turnOn = Button(Label("Включить и привязать", 12, Dark, true), async () =>
        {
            await EnableMobile(picker.Value);
            if (!exiting && mobileHost is { } host && host.Devices.Length == 0 && !host.HasInvitation)
                host.NewInvitation();
        }, Accent);
        var turnOff = Button(Label("Отключить", 12), DisableMobile, Chrome(ThemeTone.Control, "#50476285"));
        var pair = Button(Label("Привязать телефон", 12, Dark, true), null, Accent);
        foreach (var action in new[] { turnOn, turnOff, pair })
        {
            action.Margin = new Thickness(0, 0, 6, 4);
            actions.Children.Add(action);
        }
        var state = Label("", 11.5, Muted);
        state.TextWrapping = TextWrapping.Wrap;
        state.Margin = new Thickness(0, 4, 0, 0);
        network.Children.Add(state);
        connection.Children.Add(Card("Подключение в LAN или VPN", network));

        var grant = new StackPanel();
        var guide = Label("Откройте «Сканировать QR» в Orbit Mobile. После сканирования сверьте шесть цифр на обоих устройствах.",
            11.5, Muted);
        guide.TextWrapping = TextWrapping.Wrap;
        grant.Children.Add(guide);
        var qr = new Image
        {
            Width = 222, Height = 222, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(qr, "QR-код привязки Orbit");
        RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
        var qrCard = Panel(Brushes.White, 12, new Thickness(8));
        qrCard.HorizontalAlignment = HorizontalAlignment.Center;
        qrCard.Margin = new Thickness(0, 10, 0, 6);
        qrCard.Child = qr;
        grant.Children.Add(qrCard);
        var codeBox = Input(out var inviteInput, "Код подключения", Accent, "");
        inviteInput.IsReadOnly = true;
        codeBox.Margin = new Thickness(0, 6, 0, 6);
        grant.Children.Add(codeBox);
        string code = "", renderedCode = "";
        var grantActions = new WrapPanel();
        grant.Children.Add(grantActions);
        var copied = Label("", 11.5, Muted);
        copied.Margin = new Thickness(0, 4, 0, 0);
        grant.Children.Add(copied);
        var copy = Button(Label("Копировать", 12), () =>
        {
            if (code.Length == 0) return;
            try { Clipboard.SetText(code); copied.Text = "Код скопирован."; }
            catch (System.Runtime.InteropServices.ExternalException) { copied.Text = "Выделите код и скопируйте вручную."; }
        }, Chrome(ThemeTone.Control, "#50476285"));
        var cancel = Button(Label("Отменить привязку", 12), () =>
        {
            code = "";
            mobileHost?.CancelInvitation();
        }, Chrome(ThemeTone.Control, "#50476285"));
        copy.Margin = new Thickness(0, 0, 5, 0);
        grantActions.Children.Add(copy);
        grantActions.Children.Add(cancel);
        var grantCard = Card("Код действует 2 минуты", grant);
        connection.Children.Add(grantCard);

        var confirmation = new StackPanel();
        var confirm = Label("", 16, Text, true);
        confirm.TextWrapping = TextWrapping.Wrap;
        confirmation.Children.Add(confirm);
        var consent = Option("Разрешить запуск выбранных приложений", false);
        confirmation.Children.Add(consent);
        var metricsConsent = Option("Показывать показатели и состояние ПК", false);
        confirmation.Children.Add(metricsConsent);
        var chatConsent = Option("Разрешить чтение, отправку и удаление в чатах", false);
        if (OrbitComponents.Transport) confirmation.Children.Add(chatConsent);
        var callConsent = Option("Управлять звонками и микрофоном ПК", false);
        if (OrbitComponents.Transport) confirmation.Children.Add(callConsent);
        var voiceConsent = Option("Переносить звук звонка на телефон", false);
        if (OrbitComponents.Transport) confirmation.Children.Add(voiceConsent);
        var videoConsent = Option("Камера телефона и видео звонка", false);
        if (OrbitComponents.Transport) confirmation.Children.Add(videoConsent);
        var screenConsent = Option("Разрешить показ экрана телефона", false);
        if (OrbitComponents.Transport) confirmation.Children.Add(screenConsent);
        var musicConsent = Option("Управлять музыкой на ПК", false);
        confirmation.Children.Add(musicConsent);
        var choices = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
        confirmation.Children.Add(choices);
        Guid pendingId = Guid.Empty;
        var approve = Button(Label("Подтвердить", 12, Dark, true), null, Accent);
        approve.Margin = new Thickness(0, 0, 6, 0);
        choices.Children.Add(approve);
        choices.Children.Add(Button(Label("Отклонить", 12), () =>
        {
            code = "";
            mobileHost?.CancelInvitation();
        }, Chrome(ThemeTone.Control, "#50476285")));
        var confirmationCard = Card("Подтверждение на ПК", confirmation);
        connection.Children.Add(confirmationCard);

        var roster = new StackPanel();
        connection.Children.Add(Card("Привязанные устройства", roster));
        var shortcutBody = new StackPanel();
        var boardTitle = Label("Панель запуска", 14, Text, true);
        boardTitle.Margin = new Thickness(0, 0, 0, 5);
        shortcutBody.Children.Add(boardTitle);
        var selectedCount = Label("", 11.5, Muted);
        selectedCount.TextWrapping = TextWrapping.Wrap;
        shortcutBody.Children.Add(selectedCount);
        var previewOrientation = new MonitorPicker<bool>(new[] { (false, "Вертикальная"), (true, "Горизонтальная") },
            console is not null || phoneLandscape);
        previewOrientation.Control.Margin = new Thickness(0, 7, 0, 6);
        var boardPreview = new MobileBoardPreview(390);
        Action? refreshPick = null;
        Border? picked = null;
        bool Styling() => console is null && phonePage == PhonePage.Style;
        var syncLabel = Label("", 12, Text, true);
        void PreviewLayout()
        {
            if (console is null && phonePage == PhonePage.Connection) return;
            var apps = PhonePreviewCatalog();
            var cells = MobilePanelCell.Normalize(previewOrientation.Value ? settings.MobileLandscape : settings.MobilePortrait, apps.Keys);
            var look = PhoneLook();
            boardPreview.Render(previewOrientation.Value, cells, apps, settings.MobileUiScale, look, MobileWallpaperFor(look)?.Preview);
            if (console is null)
            {
                double width = boardPreview.ActualWidth > 0 ? boardPreview.ActualWidth : 640;
                boardPreview.Height = previewOrientation.Value ? Math.Clamp(width * .52 + 39, 224, 462) : 480;
            }
            refreshPick?.Invoke();
            int widgets = cells.Count(tile => tile.IsWidget);
            syncLabel.Text = PhoneFollowsTheme ? "Своя палитра" : "Использовать цвета Orbit";
            selectedCount.Text = Styling()
                ? (PhoneFollowsTheme ? "Цвета Orbit" : "Своя палитра") +
                    $"  ·  Непрозрачность {look.Opacity}%  ·  Масштаб {settings.MobileUiScale}%\nНа телефоне выберите «С компьютера», чтобы видеть изменения."
                : cells.Length == 0 ? "Выберите приложения или добавьте виджет в редакторе раскладки."
                : $"Приложения · {cells.Length - widgets}     Виджеты · {widgets}     Масштаб · {settings.MobileUiScale}%";
        }
        BindMobilePreview(boardPreview, PreviewLayout);
        previewOrientation.Changed += () =>
        {
            if (console is null) phoneLandscape = previewOrientation.Value;
            PreviewLayout();
        };
        if (console is null)
            boardPreview.SizeChanged += (_, e) =>
            {
                if (e.WidthChanged && previewOrientation.Value)
                    boardPreview.Height = Math.Clamp(e.NewSize.Width * .52 + 39, 224, 462);
            };
        else boardPreview.Loaded += (_, _) => PreviewLayout();
        var choose = Button(Label("Выбрать плитки", 12, Accent, true), null,
            Chrome(ThemeTone.Control, "#50476285"));
        var layoutActions = new WrapPanel();
        var layouts = Button(Label("Раскладка и виджеты", 12, Dark, true),
            () => { EditMobileLayouts(previewOrientation.Value); PreviewLayout(); }, Accent);
        var appearance = Button(Label(console is null ? "Палитра и обои" : "Оформление телефона", 12, Dark, true),
            () => { EditMobileAppearance(previewOrientation.Value); PreviewLayout(); }, Accent);
        var sync = Button(syncLabel, () => { TogglePhoneColors(); PreviewLayout(); }, Chrome(ThemeTone.Control, "#50476285"));
        sync.ToolTip = "Переключить между сохранёнными цветами телефона и темой Orbit. Обои и раскладка сохранятся.";
        foreach (var button in new[] { choose, layouts, appearance, sync })
        {
            button.Margin = new Thickness(0, 7, 6, 0);
            layoutActions.Children.Add(button);
        }
        sync.Visibility = Visibility.Collapsed;
        shortcutBody.Children.Add(layoutActions);
        shortcutBody.Children.Add(previewOrientation.Control);
        shortcutBody.Children.Add(boardPreview);
        var panelCard = Card("", shortcutBody);
        Action<PhonePage>? markPage = null;
        void SelectPhonePage(PhonePage page)
        {
            phonePage = page;
            markPage?.Invoke(page);
            connection.Visibility = page == PhonePage.Connection ? Visibility.Visible : Visibility.Collapsed;
            panelCard.Visibility = page == PhonePage.Connection ? Visibility.Collapsed : Visibility.Visible;
            boardTitle.Text = Styling() ? "Оформление телефона" : "Панель запуска";
            choose.Visibility = layouts.Visibility = Styling() ? Visibility.Collapsed : Visibility.Visible;
            sync.Visibility = appearance.Visibility = Styling() ? Visibility.Visible : Visibility.Collapsed;
            PreviewLayout();
        }
        if (console is null)
        {
            root.Children.Insert(0, SettingsTabs(new[] {
                (PhonePage.Connection, "Подключение"), (PhonePage.Panel, "Панель"), (PhonePage.Style, "Оформление")
            }, phonePage, SelectPhonePage, out markPage));
            root.Children.Add(panelCard);
            var chats = Button(Label("Открыть чаты на ПК", 12, Accent, true), ChatFromMenu,
                Chrome(ThemeTone.Control, "#50476285"));
            chats.HorizontalAlignment = HorizontalAlignment.Left;
            connection.Children.Add(chats);
            SelectPhonePage(phonePage);
        }

        var expiration = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        MobileDevice[] drawn = Array.Empty<MobileDevice>();
        bool? drawnAvailable = null;
        var phoneStatuses = new Dictionary<Guid, TextBlock>();
        expiration.Tick += (_, _) => Refresh();
        approve.Click += (_, _) => Perform(() =>
        {
            if (mobileHost?.Approve(pendingId, consent.IsChecked == true, metricsConsent.IsChecked == true,
                chatConsent.IsChecked == true, callConsent.IsChecked == true, voiceConsent.IsChecked == true,
                videoConsent.IsChecked == true, screenConsent.IsChecked == true, musicConsent.IsChecked == true) != true)
                mobileStatus = "Код истёк. Создайте новый.";
        });
        choose.Click += (_, _) => { EditMobileShortcuts(); PreviewLayout(); Refresh(); };
        pair.Click += (_, _) =>
        {
            if (mobileHost is not { } host) return;
            Perform(() =>
            {
                host.NewInvitation();
                copied.Text = "";
            });
        };

        void Refresh(bool redraw = false)
        {
            var host = mobileHost;
            var pending = host?.Pending;
            bool available = host is not null;
            picker.Control.IsEnabled = !available && !mobileStarting;
            turnOn.IsEnabled = picker.Value.Length > 0 && !mobileStarting && !preview;
            turnOn.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
            turnOff.Visibility = available || PhoneRemoteEnabled ? Visibility.Visible : Visibility.Collapsed;
            pair.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            state.Text = mobileStatus.Length > 0 ? mobileStatus :
                host is not null ? $"Доступно по адресу {host.Address}" : "Приём подключений выключен.";
            code = host?.InvitationCode ?? "";
            bool showCode = code.Length > 0;
            grantCard.Visibility = showCode && pending is null ? Visibility.Visible : Visibility.Collapsed;
            if (inviteInput.Text != code) inviteInput.Text = code;
            string visibleCode = showCode && pending is null ? code : "";
            if (renderedCode != visibleCode)
            {
                renderedCode = visibleCode;
                qr.Source = visibleCode.Length == 0 ? null : MobilePairQr.Render(visibleCode);
            }
            confirmationCard.Visibility = pending is null ? Visibility.Collapsed : Visibility.Visible;
            if ((pending?.Id ?? Guid.Empty) != pendingId)
            {
                if (pending is not null && console is null) SelectPhonePage(PhonePage.Connection);
                pendingId = pending?.Id ?? Guid.Empty;
                consent.IsChecked = false;
                metricsConsent.IsChecked = false;
                chatConsent.IsChecked = false;
                callConsent.IsChecked = false;
                voiceConsent.IsChecked = false;
                videoConsent.IsChecked = false;
                screenConsent.IsChecked = false;
                musicConsent.IsChecked = false;
            }
            if (pending is not null) confirm.Text = pending.Name + "  ·  " + pending.Comparison;
            if (available && connection.IsVisible && console?.IsConsoleForeground != false) expiration.Start();
            else expiration.Stop();

            var devices = host?.Devices ?? Array.Empty<MobileDevice>();
            if (redraw || drawnAvailable != available || !drawn.SequenceEqual(devices))
            {
                drawn = devices;
                drawnAvailable = available;
                roster.Children.Clear();
                phoneStatuses.Clear();
                if (devices.Length == 0)
                    roster.Children.Add(Label(available ? "Пока нет привязанных телефонов." :
                        "Включите подключение, чтобы управлять устройствами.", 11.5, Muted));
                foreach (var device in devices)
                {
                    var entry = new StackPanel { Margin = new Thickness(0, 7, 0, 2) };
                    entry.Children.Add(Label(device.Name, 13, Text, true));
                    var deviceStatus = Label("", 11.5, Muted);
                    phoneStatuses[device.Id] = deviceStatus;
                    entry.Children.Add(deviceStatus);
                    var permission = Option("Разрешить запуск приложений", device.CanLaunch);
                    permission.Checked += (_, _) => Perform(() => mobileHost?.SetLaunchPermission(device.Id, true));
                    permission.Unchecked += (_, _) => Perform(() => mobileHost?.SetLaunchPermission(device.Id, false));
                    entry.Children.Add(permission);
                    var metrics = Option("Показывать показатели и состояние ПК", device.CanReadMetrics);
                    metrics.Checked += (_, _) => Perform(() => mobileHost?.SetMetricsPermission(device.Id, true));
                    metrics.Unchecked += (_, _) => Perform(() => mobileHost?.SetMetricsPermission(device.Id, false));
                    entry.Children.Add(metrics);
                    if (OrbitComponents.Transport)
                    {
                        var chat = Option("Разрешить чтение, отправку и удаление в чатах", device.CanUseChats);
                        chat.Checked += (_, _) => Perform(() => mobileHost?.SetChatPermission(device.Id, true));
                        chat.Unchecked += (_, _) => Perform(() => mobileHost?.SetChatPermission(device.Id, false));
                        entry.Children.Add(chat);
                        var calls = Option("Управлять звонками и микрофоном ПК", device.CanControlCalls);
                        calls.Checked += (_, _) => Perform(() => mobileHost?.SetCallPermission(device.Id, true));
                        calls.Unchecked += (_, _) => Perform(() => mobileHost?.SetCallPermission(device.Id, false));
                        entry.Children.Add(calls);
                        var voice = Option("Переносить звук звонка на телефон", device.CanUseCallAudio);
                        voice.Checked += (_, _) => Perform(() => mobileHost?.SetVoicePermission(device.Id, true));
                        voice.Unchecked += (_, _) => Perform(() => mobileHost?.SetVoicePermission(device.Id, false));
                        entry.Children.Add(voice);
                        var video = Option("Камера телефона и видео звонка", device.CanUseCallVideo);
                        video.Checked += (_, _) => Perform(() => mobileHost?.SetVideoPermission(device.Id, true));
                        video.Unchecked += (_, _) => Perform(() => mobileHost?.SetVideoPermission(device.Id, false));
                        entry.Children.Add(video);
                        var screen = Option("Разрешить показ экрана телефона", device.CanShareCallScreen);
                        screen.Checked += (_, _) => Perform(() => mobileHost?.SetCallScreenPermission(device.Id, true));
                        screen.Unchecked += (_, _) => Perform(() => mobileHost?.SetCallScreenPermission(device.Id, false));
                        entry.Children.Add(screen);
                    }
                    var music = Option("Управлять музыкой на ПК", device.CanControlMusic);
                    music.Checked += (_, _) => Perform(() => mobileHost?.SetMusicPermission(device.Id, true));
                    music.Unchecked += (_, _) => Perform(() => mobileHost?.SetMusicPermission(device.Id, false));
                    entry.Children.Add(music);
                    var revoke = Button(Label("Отвязать", 11.5, Text), () => Perform(() => mobileHost?.Revoke(device.Id)),
                        Chrome(ThemeTone.Control, "#50476285"));
                    revoke.HorizontalAlignment = HorizontalAlignment.Left;
                    entry.Children.Add(revoke);
                    roster.Children.Add(entry);
                }
            }
            foreach (var (id, label) in phoneStatuses)
            {
                bool online = host?.PhoneOnline(id) == true;
                label.Text = online ? "На связи" : "Сейчас вне сети";
                label.Foreground = online ? Accent : Muted;
            }
        }

        void Perform(Action action)
        {
            try { mobileStatus = ""; action(); Refresh(); }
            catch (Exception ex) when (ChatError(ex))
            {
                mobileStatus = ex.Message;
                Refresh(redraw: true);
            }
        }

        void Update() => Refresh();
        void Activity(bool active) => Update();
        picker.Changed += Update;
        root.Loaded += (_, _) =>
        {
            MobileOptionsChanged += Update;
            if (console is not null) console.ForegroundChanged += Activity;
            Refresh(true);
        };
        root.Unloaded += (_, _) =>
        {
            MobileOptionsChanged -= Update;
            if (console is not null) console.ForegroundChanged -= Activity;
            expiration.Stop();
        };
        connection.IsVisibleChanged += (_, _) => { if (!connection.IsVisible) expiration.Stop(); else Refresh(); };
        Refresh();
        if (console is null) return root;

        if (console.Library.SelectedItem is GameConsoleEntry { PhoneTile: { } selection } && !Hidden(selection))
        {
            picked = PhonePick(console, selection, PreviewLayout, out refreshPick);
            root.Children.Add(picked);
        }
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(root);
        grid.Children.Add(panelCard);
        panelCard.VerticalAlignment = VerticalAlignment.Top;
        void FitPanel()
        {
            bool wide = grid.ActualWidth >= 720;
            grid.ColumnDefinitions[1].Width = new GridLength(wide ? 1.4 : 0, GridUnitType.Star);
            Grid.SetColumn(panelCard, wide ? 1 : 0);
            Grid.SetRow(panelCard, wide ? 0 : 1);
            panelCard.Margin = new Thickness(wide ? 10 : 0, 0, 4, 7);
            double height = Math.Clamp(console.ActualHeight - 325, 210, 510);
            boardPreview.Height = height;
            if (picked is not null) picked.MinHeight = wide ? Math.Max(170, height - 79) : 180;
        }
        grid.SizeChanged += (_, _) => FitPanel();
        void Resized(object sender, SizeChangedEventArgs args) => FitPanel();
        grid.Loaded += (_, _) => console.SizeChanged += Resized;
        grid.Unloaded += (_, _) => console.SizeChanged -= Resized;
        grid.Loaded += (_, _) => FitPanel();
        return grid;

        static Border Card(string title, FrameworkElement body)
        {
            var surface = Panel(Chrome(ThemeTone.Surface, "#A72C3B55"), 13,
                new Thickness(14, 11, 14, 11), Chrome(ThemeTone.Edge, "#334F6483"));
            surface.Margin = new Thickness(0, 0, 4, 7);
            var contents = new StackPanel();
            if (title.Length > 0)
            {
                var heading = Label(title, 14, Text, true);
                heading.Margin = new Thickness(0, 0, 0, 6);
                contents.Children.Add(heading);
            }
            contents.Children.Add(body);
            surface.Child = contents;
            return surface;
        }
    }

    void EditMobileShortcuts()
    {
        var selected = settings.MobileShortcuts.Where(tile => !Hidden(tile.App))
            .DistinctBy(tile => tile.App.Target, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(tile => tile.App.Target, StringComparer.OrdinalIgnoreCase);
        Item[] ReadItems() => favorites.Concat(settings.Pins).Concat(apps).Concat(games).Concat(consoleSteam)
            .Where(item => !Hidden(item) && !string.IsNullOrWhiteSpace(item.Target))
            .DistinctBy(item => item.Target, StringComparer.OrdinalIgnoreCase).ToArray();
        var items = ReadItems();
        var packs = consolePacks;
        var (dialog, body) = CreateEditor("Плитки на телефоне", 510);
        var input = Input(out var search, "Программа, сборка или сервер", Accent, "");
        body.Children.Add(input);
        var filters = new WrapPanel { Margin = new Thickness(0, 7, 0, 6) };
        body.Children.Add(filters);
        string filter = "";
        var categories = new Dictionary<Button, string>();
        foreach (var (key, name) in new[] { ("", "Все"), ("launch", "Сборки"), ("join", "Вход"), ("host", "Свои серверы") })
        {
            var option = Button(Label(name, 12, Text, true), null, padding: new Thickness(11, 6, 11, 6));
            option.Margin = new Thickness(0,0,4,0);
            categories[option] = key;
            filters.Children.Add(option);
        }
        var rows = new StackPanel();
        var list = new ScrollViewer
        {
            Content = rows, Height = Math.Min(360, SystemParameters.WorkArea.Height * .46),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        list.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        body.Children.Add(list);
        var hint = Label("", 11.5, Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(hint);
        var apply = Button(Label("Сохранить", 12, Dark, true), () => dialog.DialogResult = true, Accent);
        apply.IsDefault = true;
        apply.HorizontalAlignment = HorizontalAlignment.Right;
        apply.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(apply);

        void Refresh()
        {
            rows.Children.Clear();
            list.ScrollToTop();
            string query = search.Text.Trim();
            foreach (var (button, key) in categories) button.BorderBrush = key == filter ? Accent : Brushes.Transparent;
            var library = packs.Select(MobileImLauncher.Tile).Where(item => !Hidden(item))
                .Concat(items).Concat(selected.Values.Select(tile => tile.App))
                .DistinctBy(item => item.Target, StringComparer.OrdinalIgnoreCase);
            foreach (var item in library.Where(item => (filter.Length == 0 || MobileImLauncher.ActionOf(item) == filter) &&
                    item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                .OrderBy(item => !selected.ContainsKey(item.Target)).Take(65))
            {
                bool available = !MobileImLauncher.Reserved(item) || packs.Any(t => MobileImLauncher.Key(t) == item.Target);
                var check = Option(available ? item.Name : item.Name + "  ·  недоступно", selected.ContainsKey(item.Target));
                check.ToolTip = packs.FirstOrDefault(t => MobileImLauncher.Key(t) == item.Target)?.Detail ?? item.Name;
                check.Checked += (_, _) =>
                {
                    if (selected.Count >= MobileHost.ShortcutLimit)
                    {
                        check.IsChecked = false;
                        hint.Text = $"На панели помещается до {MobileHost.ShortcutLimit} плиток.";
                        return;
                    }
                    selected[item.Target] = new MobileShortcut(Guid.NewGuid(), item);
                    hint.Text = $"Выбрано {selected.Count} из {MobileHost.ShortcutLimit}";
                };
                check.Unchecked += (_, _) =>
                {
                    selected.Remove(item.Target);
                    hint.Text = $"Выбрано {selected.Count} из {MobileHost.ShortcutLimit}";
                };
                rows.Children.Add(check);
                if (item.ImLauncherPackId is not null && selected.TryGetValue(item.Target, out var saved) &&
                    saved.App.ImLauncherPackId != item.ImLauncherPackId)
                {
                    var warning = new DockPanel { Margin = new Thickness(23, 0, 0, 7) };
                    var update = Button(Label("Обновить", 12, Accent, true), () =>
                    {
                        if (!selected.TryGetValue(item.Target, out var previous)) return;
                        selected[item.Target] = previous with { App = item };
                        Refresh();
                    }, padding: new Thickness(10, 5, 10, 5));
                    DockPanel.SetDock(update, Dock.Right);
                    warning.Children.Add(update);
                    var message = Label("Сборка изменилась. " + check.ToolTip, 11.5, Muted);
                    message.TextWrapping = TextWrapping.Wrap;
                    warning.Children.Add(message);
                    check.Unchecked += (_, _) => warning.Visibility = Visibility.Collapsed;
                    rows.Children.Add(warning);
                }
            }
            if (rows.Children.Count == 0) rows.Children.Add(Label(filter.Length == 0 ? "Ничего не найдено." :
                "Нет подходящих действий. Проверьте библиотеку ImLauncher.", 12, Muted));
            hint.Text = $"Выбрано {selected.Count} из {MobileHost.ShortcutLimit}";
        }

        foreach (var (button, key) in categories)
            button.Click += (_, _) => { filter = key; Refresh(); };
        dialog.Loaded += async (_, _) =>
        {
            if (OrbitComponents.TransportOnly)
            {
                // Only enumerate programs if the user opens the phone tile editor.
                await Task.WhenAll(LoadApps(), LoadSteam());
                if (!dialog.IsVisible) return;
                items = ReadItems();
                Refresh();
            }
            var catalog = await Task.Run(ImLauncherIntegration.Read);
            if (!dialog.IsVisible) return;
            packs = catalog == null ? Array.Empty<ImLauncherTarget>() : ImLauncherIntegration.Targets(catalog).ToArray();
            foreach (var current in packs.Select(MobileImLauncher.Tile))
                if (selected.TryGetValue(current.Target, out var saved) &&
                    (saved.App.ImLauncherPackId == null || saved.App.ImLauncherPackId == current.ImLauncherPackId))
                    selected[current.Target] = saved with { App = current };
            Refresh();
        };
        search.TextChanged += (_, _) => Refresh();
        Refresh();
        if (!ShowEditor(dialog, search)) return;
        var before = settings.MobileShortcuts.Select(tile => tile.Id).ToHashSet();
        settings.MobileShortcuts = selected.Values.ToList();
        var ids = settings.MobileShortcuts.Select(tile => tile.Id).ToArray();
        var added = ids.Where(id => !before.Contains(id)).Select(id => new MobilePanelCell(id)).ToArray();
        if (settings.MobilePortrait is { } first)
            settings.MobilePortrait = MobilePanelCell.Normalize(first.Concat(added), ids).ToList();
        if (settings.MobileLandscape is { } second)
            settings.MobileLandscape = MobilePanelCell.Normalize(second.Concat(added), ids).ToList();
        if (mobileHost is { } host) PublishMobileShortcuts(host);
        Save();
    }
}
