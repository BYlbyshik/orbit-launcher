using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Orbit;

internal static class ComponentChecks
{
    [STAThread]
    static int Main(string[] args)
    {
        string mode = args.Single();
        try
        {
            string expected = mode switch { "legacy" => "all", "invalid" => "orbit", _ => mode };
            if (OrbitComponents.Mode != expected || OrbitComponents.Desktop != (expected != "transport") ||
                OrbitComponents.Transport != (expected != "orbit") || TransportWindow.Available != OrbitComponents.Transport)
                throw new Exception("Unexpected components");
            string expectedEdition = expected switch { "all" => "Orbit Complete", "transport" => "Orbit Messenger", _ => "Orbit Launcher" };
            if (OrbitComponents.Edition != expectedEdition ||
                OrbitComponents.CanLaunch("--messenger") != OrbitComponents.Transport ||
                OrbitComponents.CanLaunch("--launcher") != OrbitComponents.Desktop ||
                OrbitComponents.CanLaunch("--unknown")) throw new Exception("Unexpected entry point");
            typeof(Catalog).GetProperty("Data", System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static)!.SetValue(null, Path.GetFullPath("fixture-" + mode));
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            System.Threading.SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(app.Dispatcher));
            MenuTheme.Install(app);
            using (var session = new OrbitSession(app, preview:true))
                session.VerifyComponents(mode);
            if (mode == "transport")
            {
                using var background = new OrbitSession(app, preview:false);
                background.VerifyTransportStartup();
            }
            File.WriteAllText(mode + ".txt", "PASS " + mode + " -> " + expected + " UI, settings, widgets, game mode and update guards");
            return 0;
        }
        catch (Exception ex) { File.WriteAllText(mode + ".txt",ex.ToString()); return 1; }
    }
}

sealed partial class OrbitSession
{
    internal void VerifyTransportStartup()
    {
        settings.ChatHotkey = "";
        settings.OpenLauncherAtLogin = settings.AutoCheckUpdates = false;
        Start(null, null, login:true);
        if (!tray.Visible || !updateTimer.IsEnabled || dockSource is null ||
            dock.IsVisible || launcher.IsVisible || desktopReady || monitor.IsEnabled || steamTimer.IsEnabled ||
            proximity.IsEnabled || widgetTimer.IsEnabled || desktopGameShortcut != null ||
            windowsKey != null || hotkeyRegistered || appsLoading || gameConsole != null ||
            chatLoading != null || mobileHost != null)
            throw new Exception("Standalone background login must leave the Windows shell alone");
    }

    internal void VerifyComponents(string mode)
    {
        static void Check(bool value, string name) { if (!value) throw new Exception(name); }
        static void Capture(FrameworkElement element, string name, int width, int height)
        {
            var size = new Size(width, height);
            element.Measure(size);
            element.Arrange(new Rect(size));
            element.UpdateLayout();
            SavePreview(element, name + ".png", width, height);
        }
        bool network = OrbitComponents.Transport;
        settings.UseWindowsAccent = false;
        if (OrbitComponents.Desktop)
        {
            var folder = Directory.CreateDirectory(Path.Combine(Catalog.Data, "Тест, пробелы")).FullName;
            var path = Path.Combine(folder, "файл, 1.txt");
            File.WriteAllText(path, "fixture");
            var file = new Item("Local", path);
            var web = new Item("Web", "https://example.invalid/");
            Check(ItemMenu(file).Items.OfType<MenuItem>().Any(i => i.Header as string == "Показать в проводнике") &&
                !ItemMenu(web).Items.OfType<MenuItem>().Any(i => i.Header as string == "Показать в проводнике"), "Explorer action visibility");
            var reveal = RunningApps.ExplorerLocation(file);
            Check(reveal != null && !reveal.UseShellExecute && Path.GetFileName(reveal.FileName) == "explorer.exe" &&
                reveal.Arguments == "/select,\"" + path + "\"", "select local file, never execute it");
            Check(RunningApps.ExplorerLocation(web) == null && RunningApps.ExplorerLocation(file with { Target = path + ".missing" }) == null &&
                RunningApps.ExplorerLocation(new Item("Game", "steam://rungameid/999999999") { SteamInstallDirectory = folder })?.ArgumentList.Single() == folder,
                "virtual, missing and Steam locations");
            Check(!settings.WinOnlyLauncher && CanShowLauncher(FavoritesPage, false, false), "opt-in only");
            bool original = settings.UseWindowsKey;
            settings.UseWindowsKey = false;
            bool login = settings.OpenLauncherAtLogin;
            int prompts = 0;
            ChangeWinOnly(true, () => { prompts++; return false; });
            Check(prompts == 1 && !WinOnlyActive && ShowLauncherShortcut, "cancel left the old binding active");
            settingsGroup = SettingsGroup.Window;
            ChangeWinOnly(true, () => { prompts++; return true; });
            Check(prompts == 2 && WinOnlyActive && !ShowLauncherShortcut, "confirmation activates Win alone");
            Check(!CanShowLauncher(FavoritesPage, false, false) && !CanShowLauncher("Steam", false, false) &&
                CanShowLauncher(FavoritesPage, true, false) && CanShowLauncher("Steam", false, true) &&
                CanShowLauncher("Настройки", false, false), "launcher entry and escape hatch");
            PresentLauncher();
            Toggle();
            Open(pullDistance: 30);
            Check(!launcher.IsVisible && !settings.UseWindowsKey && login == settings.OpenLauncherAtLogin,
                "non-Win entry or preference lost");
            Check(SettingsIndex().Any(x => x.Title == WinOnlyTitle) &&
                !SettingsIndex().Any(x => x.Title == "Горячая клавиша"), "Win-only search index");
            if (mode == "all")
            {
                Capture(new Border { Background=Visuals.Chrome(ThemeTone.Window, "#182137"),
                    Padding=new Thickness(18), Child=SettingsPage() }, "win-only", 950, 690);
                // Render the actual editor from a disposable profile, without
                // opening a native window, microphone or photo picker.
                using var input = typeof(OrbitSession).Assembly.GetManifestResourceStream("Orbit.Gateway.png")!;
                var sample = new ChatAvatarCrop(ChatAvatarCrop.Load(input));
                sample.Update(1);
                ChatAvatars.SaveOwn(ChatAvatars.Encode(sample.Render()));
                var (editor, body) = CreateEditor("Фото профиля", 420);
                BuildChatAvatarEditor(editor, body, Accent);
                editor.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                var deadline = Environment.TickCount64 + 4000;
                while (!body.IsEnabled && Environment.TickCount64 < deadline)
                {
                    editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    System.Threading.Thread.Sleep(5);
                }
                var scale = body.Children.OfType<DockPanel>().Single().Children.OfType<Slider>().Single();
                Check(body.IsEnabled && scale.IsEnabled, "profile photo read");
                scale.Value = 1.4;
                var content = (FrameworkElement)editor.Content;
                editor.Content = null;
                Capture(new Border { Background=editor.Background, Child=content }, "avatar-editor", 420, 510);
                editor.Close();
                ChatAvatars.SaveOwn(null);
            }
            ChangeWinOnly(false, () => throw new Exception("Disabling must not require confirmation"));
            Check(!WinOnlyActive && ShowLauncherShortcut && !settings.UseWindowsKey &&
                login == settings.OpenLauncherAtLogin, "Win-only rollback");
            settings.UseWindowsKey = original;
        }
        else
        {
            ChangeWinOnly(true, () => throw new Exception("Messenger has no launcher"));
            Check(!WinOnlyActive, "Win-only mode in Messenger");
        }
        settings.FavoriteWidgets.Add(new MenuWidget {Kind=MenuWidgetKind.LocalChat});
        settings.IslandWidgets.Add(new MenuWidget {Kind=MenuWidgetKind.LocalCall});
        Check(MenuTabs().Any(tab => tab.Id == LocalChatPage) == network,"chat tab");
        Check(IslandTabs().Any(tab => tab.Key == "chats") == network,"island chat");
        Check(IslandTabs().Any(tab => tab.Widget?.Kind == MenuWidgetKind.LocalCall) == network,"island call");
        Check(SettingsIndex().Any(setting => setting.Title == "Горячая клавиша чатов") == network,"chat shortcut");
        Check(settings.IslandWidgets.Count == 1 && settings.FavoriteWidgets.Count == 1,"widgets retained");
        if (!network)
        {
            settings.MobileEnabled = true;
            Check(!PhoneRemoteEnabled, "Launcher must not restore phone access inherited from another edition");
            PhoneRemoteEnabled = true;
            Check(settings.LauncherPhoneEnabled, "Phone remote consent must be per edition");
            PhoneRemoteEnabled = false;
            Check(settings.MobileEnabled, "Switching off the remote must not rewrite the Messenger preference");
            ResumeLocalChat();
            RestoreMobileNetwork();
            RestoreGroupNetwork();
            Check(!mobileNetworkWatching && !mobileStarting && mobileHost == null && chatLoading == null &&
                localChat == null && transportWindow == null, "desktop started a communication service");
        }
        if (OrbitComponents.Desktop)
        {
            var game = new GameConsoleWindow(0,settings,(_,_)=>throw new Exception("unexpected launch"),
                _=>throw new Exception("unexpected chat"),()=>{},()=>{});
            Check((game.ChatButton.Visibility == Visibility.Visible) == network &&
                (game.QuickChat.Visibility == Visibility.Visible) == network, "game chat buttons");
            game.Close();
        }
        if (mode is "all" or "orbit" or "transport")
        {
            settingsGroup = SettingsGroup.System;
            var frame = new Border { Background=Visuals.Chrome(ThemeTone.Window, "#182137"),
                Padding=new Thickness(18), Child=SettingsPage() };
            Capture(frame,mode+"-settings",955,645);
            Capture(frame,mode+"-compact",468,528);
        }
        if (network)
        {
            var host = new TransportWindow(launcher.FontFamily,()=>{});
            var panel = host.EnsureNetwork();
            panel.VerifyUpdateGuards();
            host.Close();
        }
    }
}

internal sealed partial class GroupNetworkWindow
{
    internal void VerifyUpdateGuards()
    {
        mesh = new GroupStatus { Active=true };
        if (!Host.BusyForUpdate) throw new Exception("VPN must defer automatic installation");
        mesh = new GroupStatus { Starting=true };
        if (!Host.BusyForUpdate) throw new Exception("VPN startup must defer automatic installation");
        mesh = new GroupStatus();
        if (Host.BusyForUpdate) throw new Exception("Idle transport must allow updates");
    }
}
