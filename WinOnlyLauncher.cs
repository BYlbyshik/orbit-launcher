using System;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    const string WinOnlyTitle = "Только клавиша Win";

    // Keep the user's previous key binding and login preference while testing.
    bool WinOnlyActive => OrbitComponents.Desktop && !desktopPreview && settings.WinOnlyLauncher &&
        (preview || windowsKey?.Active == true);
    bool ShowLauncherShortcut => !WinOnlyActive && (!settings.UseWindowsKey || !preview && windowsKey?.Active != true);

    bool CanShowLauncher(string tab, bool fromWin, bool alreadyOpen) =>
        !WinOnlyActive || fromWin || alreadyOpen || tab == "Настройки";

    Button WinOnlyControl()
    {
        bool on = WinOnlyActive;
        var toggle = Button(Label(on ? "Выключить" : "Попробовать", 12, on ? Dark : Text, true),
            () => ChangeWinOnly(!on, ConfirmWinOnly), on ? Accent : Chrome(ThemeTone.Control, "#393F5D"),
            new Thickness(12, 6, 12, 6));
        System.Windows.Automation.AutomationProperties.SetName(toggle, on ?
            "Выключить режим «Только клавиша Win»" : "Попробовать режим «Только клавиша Win»");
        return toggle;
    }

    void ChangeWinOnly(bool enable, Func<bool> confirm)
    {
        if (!OrbitComponents.Desktop || desktopPreview || (enable && !confirm())) return;
        settings.WinOnlyLauncher = enable;
        ConfigureLauncherKey();
        Save();
        BuildDock();
        BuildLauncher();
    }

    bool ConfirmWinOnly()
    {
        var (dialog, body) = CreateEditor("Открывать меню только по Win?", 475);
        void Line(string text, bool hint = false)
        {
            var line = Label(text, 14, hint ? Muted : Text);
            line.TextWrapping = TextWrapping.Wrap;
            line.Margin = new Thickness(0, 0, 0, 12);
            body.Children.Add(line);
        }
        Line("Это экспериментальный режим. Одно нажатие левой или правой Win откроет Orbit вместо «Пуска». Сочетания Windows сохранятся.");
        Line("Клик и жест на доке, запуск меню из трея, ярлык и показ при входе перестанут открывать меню. Приложения в доке продолжат работать.");
        Line("Чтобы вернуть прежнее управление, нажмите правой кнопкой на док или значок Orbit в трее и выберите «Настройки Orbit» → «Меню».", true);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Button(Label("Отмена", 13, Text), () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        var accept = Button(Label("Включить", 13, Dark, true), () => dialog.DialogResult = true, Accent);
        accept.Margin = new Thickness(8, 0, 0, 0);
        row.Children.Add(cancel);
        row.Children.Add(accept);
        body.Children.Add(row);
        return ShowEditor(dialog, cancel);
    }
}
