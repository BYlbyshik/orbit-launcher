using System;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    Control StartupControl()
    {
        const string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string entry = "OrbitLauncher";
        string command = "\"" + Path.Combine(AppContext.BaseDirectory, "Orbit.exe") + "\"";
        bool enabled = false;
        try
        {
            if (!preview)
            {
                using var key = Registry.CurrentUser.OpenSubKey(keyPath);
                enabled = string.Equals(key?.GetValue(entry) as string, command, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException) { }

        var toggle = new CheckBox { Content = "Запускать при входе", Foreground = Text, FontSize = 13, IsChecked = enabled,
            IsEnabled = preview || InstalledBySetup, VerticalContentAlignment = VerticalAlignment.Center };
        if (!InstalledBySetup && !preview) toggle.ToolTip = "Доступно после установки через Orbit Setup.";
        bool restoring = false;
        void Set(bool value)
        {
            if (preview || restoring) return;
            try
            {
                using var key = value ? Registry.CurrentUser.CreateSubKey(keyPath) : Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
                if (key is null) { if (value) throw new IOException("Windows Run key unavailable."); return; }
                if (value) key.SetValue(entry, command, RegistryValueKind.String);
                else if (string.Equals(key.GetValue(entry) as string, command, StringComparison.OrdinalIgnoreCase))
                    key.DeleteValue(entry, throwOnMissingValue: false);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
            {
                restoring = true;
                toggle.IsChecked = !value;
                restoring = false;
                Report("Не удалось изменить запись автозапуска Windows.");
            }
        }
        toggle.Checked += (_, _) => Set(true);
        toggle.Unchecked += (_, _) => Set(false);
        return toggle;
    }
}
