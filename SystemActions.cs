using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32.SafeHandles;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    bool powerActionPending;

    FrameworkElement SystemActionsBar()
    {
        var surface = Panel(Chrome(ThemeTone.Inset, "#47324765"), 13,
            new Thickness(5, 3, 5, 3), Chrome(ThemeTone.Edge, "#42577598"));
        var row = new DockPanel();
        surface.Child = row;

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        var captions = new List<TextBlock>();
        (Button Button, TextBlock Icon, TextBlock Caption) AddAction(string symbol, string caption, string title, Action run, bool danger = false)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var ink = danger ? Chrome(ThemeTone.Danger, "#FFC1C7") : Text;
            var icon = Glyph(symbol, 14, ink);
            content.Children.Add(icon);
            var label = Label(caption, 11.5, ink, true);
            label.Margin = new Thickness(7, 0, 0, 0);
            label.Visibility = Visibility.Collapsed;
            captions.Add(label);
            content.Children.Add(label);

            var button = Button(content, run, Chrome(ThemeTone.Control, "#3D4F6F94"), new Thickness(8, 6, 8, 6));
            button.MinWidth = 31;
            button.MinHeight = 29;
            button.Margin = new Thickness(4, 0, 0, 0);
            button.ToolTip = title;
            System.Windows.Automation.AutomationProperties.SetName(button, title);
            actions.Children.Add(button);
            return (button, icon, label);
        }

        if (OrbitComponents.Transport)
        {
            var chat = AddAction("\uE8BD", Ui("Чаты", "Chats"), Ui("Открыть чаты", "Open chats"), OpenChatsOrCall);
            ConfigureChatEntry(chat.Button, chat.Icon, chat.Caption);
        }
        if (OrbitComponents.Desktop)
        {
            var phone = AddAction("\uE8EA", Ui("Телефон", "Phone"), Ui("Подключение телефона", "Phone connection"), OpenPhoneSettings);
            ConfigurePhoneEntry(phone.Button, phone.Icon, phone.Caption);
        }
        AddAction("\uE7FC", Ui("Игры", "Games"), Ui("Игровой режим · Бета", "Game mode · Beta") +
            (desktopGameShortcut is null ? "" : " · " + desktopGameShortcut), OpenGameConsole);
        AddAction("\uE713", "Windows", Ui("Открыть настройки Windows", "Open Windows Settings"),
            () => OpenWindowsSettings("Настройки Windows", "ms-settings:"));
        AddAction("\uE708", Ui("Сон", "Sleep"), Ui("Перевести компьютер в спящий режим", "Put the computer to sleep"),
            () => RequestPowerAction(shutdown: false));
        AddAction("\uE7E8", Ui("Выключить", "Shut down"), Ui("Выключить компьютер", "Shut down the computer"),
            () => RequestPowerAction(shutdown: true), danger: true);

        string user = preview ? "Demo User" : Environment.UserName;
        var accountRow = new DockPanel();
        var symbol = Glyph("\uE77B", 15, Accent);
        symbol.Margin = new Thickness(0, 0, 8, 0);
        accountRow.Children.Add(symbol);
        var name = Label(user, 12, Text, true);
        name.VerticalAlignment = VerticalAlignment.Center;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        accountRow.Children.Add(name);
        string accountTitle = Ui("Учётная запись Windows", "Windows account") + ": " + user;
        var account = Button(accountRow, () => OpenWindowsSettings("Учётная запись Windows", "ms-settings:yourinfo"),
            padding: new Thickness(7, 5, 7, 5));
        account.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        account.HorizontalAlignment = HorizontalAlignment.Left;
        account.ToolTip = accountTitle;
        System.Windows.Automation.AutomationProperties.SetName(account, accountTitle);
        row.Children.Add(account);

        surface.SizeChanged += (_, e) =>
        {
            foreach (var caption in captions)
                caption.Visibility = e.NewSize.Width >= (OrbitComponents.Transport ? 620 : 470) ? Visibility.Visible : Visibility.Collapsed;
        };
        return surface;
    }

    void OpenWindowsSettings(string title, string target)
    {
        if (!preview) Launch(new Item(title, target));
    }

    async void RequestPowerAction(bool shutdown)
    {
        if (preview || exiting || powerActionPending) return;
        powerActionPending = true;
        try
        {
            if (shutdown)
            {
                bool wasModal = modal;
                modal = true;
                try
                {
                    if (MessageBox.Show(launcher, "Выключить компьютер? Сохрани открытые документы перед выключением.",
                        "Выключение Windows", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                        return;
                }
                finally { modal = wasModal; }

                await Task.Run(WindowsPower.Shutdown);
            }
            else
            {
                await Task.Run(WindowsPower.Sleep);
                if (!exiting) HideLauncher();
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException or SecurityException)
        {
            if (!exiting) Report(shutdown ? "Windows не приняла запрос на выключение."
                : "Windows не смогла перейти в спящий режим.");
        }
        finally { powerActionPending = false; }
    }
}

static class WindowsPower
{
    internal static void Shutdown()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("/s");
        start.ArgumentList.Add("/t");
        start.ArgumentList.Add("0");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows shutdown could not start.");
        process.WaitForExit();
        if (process.ExitCode != 0) throw new Win32Exception(process.ExitCode);
    }

    internal static void Sleep()
    {
        const uint privilegeEnabled = 2;
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.AdjustPrivileges);
        var token = identity.AccessToken;
        if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out var id)) throw new Win32Exception();

        var requested = new TokenPrivileges { Count = 1, Privilege = id, Attributes = privilegeEnabled };
        bool adjusted = AdjustTokenPrivileges(token, false, ref requested, Marshal.SizeOf<TokenPrivileges>(), out var previous, out _);
        int status = Marshal.GetLastWin32Error();
        if (!adjusted || status != 0) throw new Win32Exception(status);
        try
        {
            if (!SetSuspendState(0, 0, 0)) throw new Win32Exception();
        }
        finally
        {
            if (previous.Count != 0)
                AdjustTokenPrivileges(token, false, ref previous, Marshal.SizeOf<TokenPrivileges>(), out _, out _);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TokenPrivileges
    {
        public uint Count;
        public Luid Privilege;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LookupPrivilegeValue(string? system, string name, out Luid privilege);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll,
        ref TokenPrivileges requested, int bufferLength, out TokenPrivileges previous, out int returnLength);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool SetSuspendState(byte hibernate, byte force, byte disableWakeEvents);
}
