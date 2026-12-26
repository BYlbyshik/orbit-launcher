using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using System.Windows.Automation;

namespace Orbit;

// Called only for a running app, on the activation worker. UIA can stall inside
// Explorer, so the caller also invalidates current() on timeout or a newer click.
static class TrayActivation
{
    // UI Automation can block in each synchronous Invoke for two seconds.
    // Allow one chevron and one icon, with a bounded discovery margin.
    internal const int ShellBudgetMs = 5400;
    const string Bar = "Shell_TrayWnd", Notify = "TrayNotifyWnd", Toolbar = "ToolbarWindow32";
    const string ModernOverflow = "TopLevelWindowForOverflowXamlIsland", ClassicOverflow = "NotifyIconOverflowWindow";
    const string Icon = "SystemTray.NotifyIconView", Chevron = "SystemTray.ChevronIconView";
    static readonly string[] Music = { "Яндекс Музыка", "Яндекс.Музыка", "ЯндексМузыка", "Yandex Music", "Yandex.Music", "YandexMusic" };
    static readonly string[] Separators = { "\r", "\n", " - ", " – ", " — ", ": ", " | ", " • ", ", ", " (", " [" };
    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "application", "electron", "host", "launcher", "helper", "updater", "update", "service",
        "explorer", "shell", "system", "windows", "taskbar", "network", "volume", "sound", "clock", "power",
        "battery", "input indicator", "windows security", "show hidden icons", "notification center",
        "Сеть", "Громкость", "Звук", "Часы", "Питание", "Батарея", "Безопасность Windows",
        "Показать скрытые значки", "Отображать скрытые значки", "Центр уведомлений"
    };

    static HashSet<string> Aliases(string[] names)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in names)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 160 || value.Any(char.IsControl)) continue;
            var name = value.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                name = name[..^4].TrimEnd();
            if (name.Length < 2 || Reserved.Contains(name) || !name.Any(char.IsLetterOrDigit)) continue;
            if (Music.Contains(name, StringComparer.OrdinalIgnoreCase)) aliases.UnionWith(Music);
            else aliases.Add(name);
        }
        return aliases;
    }

    static bool Matches(HashSet<string> aliases, string tooltip)
    {
        if (string.IsNullOrWhiteSpace(tooltip) || tooltip.Length > 1024) return false;
        string label = tooltip.Trim();
        if (aliases.Contains(label)) return true;
        // A notification can append a status or a song title. Never search the
        // body of a notification, where an unrelated app can be mentioned.
        foreach (var alias in aliases)
        {
            if (alias.Length >= label.Length || !label.StartsWith(alias, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var separator in Separators)
                if (label.AsSpan(alias.Length).StartsWith(separator, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    internal static bool Matches(string[] names, string tooltip) => Matches(Aliases(names), tooltip);

    internal static int Select(string[] names, string[] tooltips) => Select(Aliases(names), tooltips, out _);

    static int Select(HashSet<string> names, IEnumerable<string> tooltips, out bool ambiguous)
    {
        ambiguous = false;
        int index = 0, selected = -1;
        foreach (string tooltip in tooltips)
        {
            if (Matches(names, tooltip))
            {
                if (selected >= 0) { ambiguous = true; return -1; }
                selected = index;
            }
            index++;
        }
        return selected;
    }

    internal static bool Invoke(string[] names, Func<bool> current, Func<bool>? stillHidden = null)
    {
        long start = Environment.TickCount64;
        bool Active() => current() && Environment.TickCount64 - start < ShellBudgetMs;
        var aliases = Aliases(names);
        if (aliases.Count == 0 || !Active()) return false;
        try
        {
            nint foreground = GetForegroundWindow(), desktop = GetShellWindow();
            if (foreground == 0 || desktop == 0 || GetWindowThreadProcessId(desktop, out int pid) == 0) return false;
            using var shell = Process.GetProcessById(pid);
            if (!shell.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return false;
            var area = new Area(desktop, pid, aliases, Active, start, stillHidden);
            return area.Open(foreground);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or ElementNotEnabledException or COMException
            or Win32Exception or InvalidOperationException or ArgumentException or UnauthorizedAccessException
            or NotSupportedException or TimeoutException)
        {
            // Explorer may restart or remove an icon during any UIA call.
            return false;
        }
    }

    readonly record struct Root(nint Handle, string Kind);
    sealed record Button(AutomationElement Element, Root Host, Root Scope, string Label, bool IsChevron);

    sealed class Area(nint desktop, int pid, HashSet<string> names, Func<bool> current, long start, Func<bool>? stillHidden)
    {
        readonly Root bar = new(FindWindowEx(0, 0, Bar, null), Bar);

        bool Owned(nint handle) => handle != 0 && GetWindowThreadProcessId(handle, out int owner) != 0 && owner == pid;

        bool Valid(Root root)
        {
            if (!Owned(root.Handle)) return false;
            var kind = new StringBuilder(80);
            return GetClassName(root.Handle, kind, kind.Capacity) != 0 && kind.ToString() == root.Kind;
        }

        bool ValidHost(Root host) => current() && GetShellWindow() == desktop && Owned(desktop) &&
            Valid(bar) && Valid(host) && FindWindowEx(0, 0, host.Kind, null) == host.Handle && IsWindowVisible(host.Handle);

        Root? Overflow()
        {
            Root? found = null;
            foreach (string kind in new[] { ModernOverflow, ClassicOverflow })
            {
                nint handle = FindWindowEx(0, 0, kind, null);
                if (handle == 0 || !IsWindowVisible(handle)) continue;
                var host = new Root(handle, kind);
                if (found.HasValue || !ValidHost(host)) throw new InvalidOperationException();
                found = host;
            }
            return found;
        }

        static Root Child(Root parent, string kind) => new(FindWindowEx(parent.Handle, 0, kind, null), kind);

        // Only the classic shell's notification toolbar is eligible. Other
        // taskbar buttons and sibling system toolbars are deliberately excluded.
        Root? ClassicScope(Root host, bool chevron)
        {
            if (host.Kind == ModernOverflow) return null;
            var parent = host;
            if (host.Kind == Bar)
            {
                var notify = Child(host, Notify);
                if (!Valid(notify)) return null;
                if (chevron) return notify;
                parent = Child(notify, "SysPager");
                if (!Valid(parent)) return null;
            }
            var toolbar = Child(parent, Toolbar);
            return Valid(toolbar) ? toolbar : null;
        }

        List<Button> Read(Root host, bool chevron = false)
        {
            if (!ValidHost(host)) throw new InvalidOperationException();
            var results = new List<Button>();
            var filter = new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, pid),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            if (host.Kind != ClassicOverflow)
                ReadScope(host, TreeScope.Descendants, new AndCondition(filter,
                    new PropertyCondition(AutomationElement.ClassNameProperty, chevron ? Chevron : Icon),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "SystemTrayIcon")));
            if (ClassicScope(host, chevron) is { } classic)
            {
                Condition buttons = chevron ? new AndCondition(filter,
                    new PropertyCondition(AutomationElement.ClassNameProperty, "Button"),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "1502")) : filter;
                ReadScope(classic, TreeScope.Children, buttons);
            }
            return results;

            void ReadScope(Root scope, TreeScope depth, Condition condition)
            {
                if (!current() || !Valid(scope)) throw new InvalidOperationException();
                var root = AutomationElement.FromHandle(scope.Handle);
                if (root.Current.NativeWindowHandle != scope.Handle || root.Current.ProcessId != pid)
                    throw new InvalidOperationException();
                var cache = new CacheRequest();
                cache.Add(AutomationElement.NameProperty);
                if (chevron) cache.Add(AutomationElement.IsOffscreenProperty);
                using (cache.Activate())
                {
                    foreach (AutomationElement element in root.FindAll(depth, condition))
                    {
                        if (chevron && element.Cached.IsOffscreen) continue;
                        results.Add(new(element, host, scope, element.Cached.Name, chevron));
                    }
                }
            }
        }

        bool Safe(nint foreground, Root? popup) => current() && Overflow() == popup && GetForegroundWindow() == foreground;

        bool Press(Button button, nint foreground, Root? popup)
        {
            if (!Safe(foreground, popup) || !ValidHost(button.Host)) return false;
            // Re-find the same UIA runtime identity within the same native scope.
            // A recycled handle, reordered toolbar or changed label fails closed.
            var fresh = button.IsChevron ? Read(bar, chevron: true).SingleOrDefault() : Find(popup, out _);
            if (fresh is null || fresh.Host != button.Host || fresh.Scope != button.Scope ||
                !Automation.Compare(button.Element, fresh.Element) || !button.IsChevron && button.Label != fresh.Label)
                return false;
            var element = fresh.Element;
            if (!element.Current.IsEnabled || element.Current.IsOffscreen || element.Current.ProcessId != pid ||
                !element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) || pattern is not InvokePattern invoke)
                return false;
            // Leave time for discovery and cleanup before opening a hidden flyout.
            if (button.IsChevron && popup is null && Environment.TickCount64 - start > 950) return false;
            // The window can reappear while Explorer resolves an overflow icon.
            // Suppress only the app action so we can still close our own flyout.
            if (!button.IsChevron && stillHidden?.Invoke() == false) return false;
            if (!ValidHost(button.Host) || !Valid(button.Scope) || !Safe(foreground, popup)) return false;
            invoke.Invoke();
            return true;
        }

        Button? Find(Root? popup, out bool ambiguous)
        {
            var icons = Read(bar);
            if (popup.HasValue) icons.AddRange(Read(popup.Value));
            int choice = Select(names, icons.Select(icon => icon.Label), out ambiguous);
            return choice < 0 ? null : icons[choice];
        }

        internal bool Open(nint foreground)
        {
            Root? popup = Overflow();
            if (Find(popup, out bool ambiguous) is { } icon) return Press(icon, foreground, popup);
            if (ambiguous || popup.HasValue || !Safe(foreground, null)) return false;

            var switches = Read(bar, chevron: true);
            if (switches.Count != 1 || !Press(switches[0], foreground, null)) return false;

            // Explorer can transfer focus to its own flyout. Never toggle the
            // chevron again after the user takes focus or closes that flyout.
            bool invoked = false;
            nint owner = 0;
            try
            {
                for (int attempt = 0; attempt < 6 && current(); attempt++)
                {
                    Thread.Sleep(45);
                    var next = Overflow();
                    if (popup.HasValue && popup != next) return false;
                    popup = next;
                    nint focus = GetForegroundWindow();
                    if (focus == 0 || focus != foreground && focus != bar.Handle && focus != popup?.Handle) return false;
                    if (popup is null) continue;
                    if (owner != 0 && owner != focus) return false;
                    owner = focus;
                    var match = Find(popup, out ambiguous);
                    if (ambiguous) return false;
                    if (match is not null) return invoked = Press(match, owner, popup);
                    if (attempt >= 2 || Environment.TickCount64 - start > ShellBudgetMs - 2250) break;
                }
                return false;
            }
            finally
            {
                if (!invoked && owner != 0 && popup.HasValue && Safe(owner, popup))
                    Press(switches[0], owner, popup);
            }
        }
    }

    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, StringBuilder buffer, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowEx(nint parent, nint after, string cls, string? name);
}
