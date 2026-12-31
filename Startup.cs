using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    FrameworkElement StartupControl()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Orbit.exe");
        var row = new StackPanel();
        var toggle = new CheckBox { Content = "Запускать при входе", Foreground = Text, FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center };
        bool winOnly = WinOnlyActive;
        var showMenu = Option(OrbitComponents.TransportOnly ? "Открывать чаты сразу" :
            winOnly ? "Меню открывается только по Win" : "Открывать меню Orbit сразу", !winOnly && settings.OpenLauncherAtLogin);
        var detail = Label("", 11, Muted);
        detail.TextWrapping = TextWrapping.Wrap;
        detail.MaxWidth = 250;
        detail.Margin = new Thickness(0, 4, 0, 0);
        var repair = Button(Label("Перенести в Планировщик", 11), null,
            Chrome(ThemeTone.Control, "#39495880"));
        repair.HorizontalAlignment = HorizontalAlignment.Left;
        row.Children.Add(toggle);
        row.Children.Add(showMenu);
        row.Children.Add(detail);
        row.Children.Add(repair);
        bool changing = false;

        void Refresh()
        {
            changing = true;
            try
            {
                repair.Visibility = Visibility.Collapsed;
                toggle.IsEnabled = preview || InstalledBySetup;
                showMenu.IsEnabled = preview && !winOnly;
                if (preview || !InstalledBySetup)
                {
                    if (!preview) detail.Text = "Доступно после установки через Orbit Setup.";
                    return;
                }

                var mode = LoginStartup.Read(path);
                toggle.IsChecked = mode is LoginStartupMode.Scheduled or LoginStartupMode.Legacy;
                showMenu.IsEnabled = !winOnly && mode == LoginStartupMode.Scheduled;
                detail.Text = mode switch
                {
                    LoginStartupMode.Scheduled => "Планировщик Windows · при входе в систему",
                    LoginStartupMode.Legacy => "Используется прежняя запись Windows",
                    LoginStartupMode.Paused => "Автозапуск отключён в Windows",
                    _ => "Автозапуск выключен"
                };
                if (mode == LoginStartupMode.Legacy) repair.Visibility = Visibility.Visible;
            }
            catch (Exception ex) when (LoginStartup.IsUnavailable(ex))
            {
                toggle.IsEnabled = false;
                detail.Text = "Не удалось прочитать состояние Планировщика Windows.";
            }
            finally { changing = false; }
        }

        void Set(bool enabled)
        {
            if (preview || changing) return;
            try { LoginStartup.Set(path, enabled); }
            catch (Exception ex) when (LoginStartup.IsUnavailable(ex))
            {
                Report("Не удалось изменить автозапуск Orbit в Планировщике Windows.");
            }
            Refresh();
        }

        void SetMenu()
        {
            if (winOnly) return;
            settings.OpenLauncherAtLogin = showMenu.IsChecked == true;
            Save();
        }

        showMenu.Checked += (_, _) => SetMenu();
        showMenu.Unchecked += (_, _) => SetMenu();
        repair.Click += (_, _) => Set(true);
        toggle.Checked += (_, _) => Set(true);
        toggle.Unchecked += (_, _) => Set(false);
        Refresh();
        return row;
    }
}
