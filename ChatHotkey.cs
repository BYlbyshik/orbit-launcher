using System.Windows.Controls;
using System.Windows.Input;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    const int ChatHotkeyRegistration = 2;

    void ConfigureChatHotkey()
    {
        chatHotkey = Register(settings.ChatHotkeyModifiers, settings.ChatHotkey, ChatHotkeyRegistration);
        RefreshChatEntry();
    }

    string ChatHotkeyLabel()
    {
        if (string.IsNullOrEmpty(settings.ChatHotkey)) return "Выключено";
        string text = ShortcutLabel(settings.ChatHotkeyModifiers, settings.ChatHotkey);
        return !preview && dockSource is not null && !chatHotkey ? text + " · недоступно" : text;
    }

    Button ChatHotkeyEditor()
    {
        bool editing = false;
        var button = Button(Label(ChatHotkeyLabel(), 12, Accent, true), null, Chrome(ThemeTone.Control, "#393F5D"));
        button.IsEnabled = !preview;
        void Finish()
        {
            editing = false;
            button.Content = Label(ChatHotkeyLabel(), 12, Accent, true);
        }
        button.Click += (_, _) =>
        {
            editing = true;
            button.Content = Label("Нажмите сочетание", 12, Accent);
            button.Focus();
        };
        button.LostKeyboardFocus += (_, _) => { if (editing) Finish(); };
        button.PreviewKeyDown += (_, args) =>
        {
            if (!editing) return;
            Key key = args.Key == Key.System ? args.SystemKey : args.Key;
            ModifierKeys modifiers = args.KeyboardDevice.Modifiers;
            if (key == Key.Tab) return;
            args.Handled = true;
            if (key == Key.Escape) { Finish(); return; }
            if (args.IsRepeat) return;
            if ((key is Key.Delete or Key.Back) && modifiers == ModifierKeys.None)
            {
                if (SetChatHotkey(0, "")) Report("Горячая клавиша чатов отключена.");
                Finish();
                return;
            }
            if (modifiers == ModifierKeys.None || key is Key.None or Key.LeftCtrl or Key.RightCtrl or
                Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
            if (SetChatHotkey((uint)modifiers, key.ToString())) Report("Горячая клавиша чатов сохранена.");
            else Report("Это сочетание недоступно. Попробуйте другое.");
            Finish();
        };
        return button;
    }

    bool SetChatHotkey(uint modifiers, string key)
    {
        if (dockSource is not { } source) return false;
        string previousKey = settings.ChatHotkey;
        uint previousModifiers = settings.ChatHotkeyModifiers;
        if (chatHotkey && !Native.UnregisterHotKey(source.Handle, ChatHotkeyRegistration)) return false;
        chatHotkey = false;
        if (key.Length > 0 && !Register(modifiers, key, ChatHotkeyRegistration))
        {
            chatHotkey = Register(previousModifiers, previousKey, ChatHotkeyRegistration);
            RefreshChatEntry();
            return false;
        }

        settings.ChatHotkey = key;
        settings.ChatHotkeyModifiers = modifiers;
        chatHotkey = key.Length > 0;
        Save();
        RefreshChatEntry();
        return true;
    }
}
