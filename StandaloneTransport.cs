using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    Window? transportSettings;

    void StartTransport(bool login)
    {
        // The invisible HWND only receives the messaging shortcut. Do not start
        // shell hooks, desktop widgets, app scans or the taskbar watchdog here.
        _ = new WindowInteropHelper(dock).EnsureHandle();
        tray.Icon = System.Drawing.SystemIcons.Application;
        tray.Text = "Orbit Transport";
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Открыть чаты", null, (_, _) => ChatFromMenu());
        if (TransportWindow.Available) menu.Items.Add("Сети", null, (_, _) => OpenGroupNetwork());
        menu.Items.Add("Настройки Transport", null, (_, _) => OpenTransportSettings());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Выйти из Transport", null, (_, _) => Exit());
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => PresentTransport();
        tray.Visible = true;
        ResumeLocalChat();
        RestoreMobileNetwork();
        RestoreGroupNetwork();
        updateTimer.Start();
        if (!login || settings.OpenLauncherAtLogin) PresentTransport();
    }

    internal void PresentTransport()
    {
        if (exiting || !OrbitComponents.TransportOnly) return;
        ChatHotkeyPressed();
    }

    FrameworkElement TransportSettingsContent()
    {
        var body = new DockPanel { Margin = new Thickness(22) };
        var header = new DockPanel { Margin = new Thickness(2, 0, 0, 18) };
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        var icon = Glyph("\uE713", 20, Accent);
        icon.Margin = new Thickness(0, 0, 11, 0);
        header.Children.Add(icon);
        header.Children.Add(Label("Настройки Transport", 20, Text, true));
        body.Children.Add(SettingsPage());
        return body;
    }

    void OpenTransportSettings()
    {
        if (exiting) return;
        if (!OrbitComponents.TransportOnly) { Open("Настройки"); return; }
        if (transportSettings is { } current)
        {
            if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
            current.Activate();
            return;
        }
        var area = SystemParameters.WorkArea;
        var dialog = transportSettings = new Window
        {
            Title = "Настройки · Orbit Transport", FontFamily = launcher.FontFamily,
            Width = Math.Min(965, area.Width), Height = Math.Min(720, area.Height),
            MinWidth = Math.Min(445, area.Width), MinHeight = Math.Min(355, area.Height),
            WindowStartupLocation = WindowStartupLocation.CenterScreen, UseLayoutRounding = true,
            Background = Chrome(ThemeTone.Window, "#182137"), Foreground = Text
        };
        dialog.SourceInitialized += (_, _) => Native.SetDarkTitle(dialog, !OrbitPalette.IsLight);
        dialog.Closed += (_, _) => transportSettings = null;
        dialog.Content = TransportSettingsContent();
        dialog.Show();
    }
}
