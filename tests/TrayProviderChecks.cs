using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Orbit;

static partial class TrayRestoreChecks
{
    // Enabled last, only after the project copy points all shell lookups at this provider.
    static bool ProviderEnabled => false;
    const string ProviderReady = "tray-provider-ready.txt";
    const string BarClass = "Shell_TrayWnd", PopupClass = "TopLevelWindowForOverflowXamlIsland";
    const string IconClass = "SystemTray.NotifyIconView", ChevronClass = "SystemTray.ChevronIconView";
    const int ProviderMessage = Callback + 1;
    enum Counter { Direct, Chevron, Overflow, Unexpected, Stop }

    static nint providerBar, providerPopup;
    static int providerPid;
    internal static bool IsProvider(int pid) => pid > 0 && pid == providerPid;
    static bool ProviderOwns(nint handle) => handle != 0 && providerPid > 0 &&
        GetWindowThreadProcessId(handle, out uint pid) != 0 && pid == (uint)providerPid;

    // WPF has different HWND class names. Visibility, process ownership, UIA
    // element identity, discovery, comparison and invocation are all real.
    internal static nint ProviderBar() => ProviderOwns(providerBar) ? providerBar : 0;
    internal static nint ProviderForeground() =>
        ProviderOwns(providerPopup) && IsWindowVisible(providerPopup) ? providerPopup : ProviderBar();

    internal static nint ProviderFind(nint parent, nint after, string cls)
    {
        if (parent != 0 || after != 0) return 0;
        if (cls == BarClass) return ProviderBar();
        return cls == PopupClass && ProviderOwns(providerPopup) ? providerPopup : 0;
    }

    internal static int ProviderClass(nint hwnd, StringBuilder buffer)
    {
        if (!ProviderOwns(hwnd)) return 0;
        if (hwnd == providerBar) buffer.Append(BarClass);
        if (hwnd == providerPopup) buffer.Append(PopupClass);
        return buffer.Length;
    }

    sealed class SampleButton(string role) : Button
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new SamplePeer(this, role);
    }

    // Only the class label differs from a standard WPF button. In particular
    // InvokePattern is provided by ButtonAutomationPeer, not a local test double.
    sealed class SamplePeer(Button owner, string role) : ButtonAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => role;
    }

    static int? ProviderFixture(string[] args)
    {
        if (args is not ["--tray-provider"]) return null;
        Check(ProviderEnabled, "provider requires the isolated tray build");
        PrivateDesktop();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int[] counts = new int[(int)Counter.Stop];
        var barButtons = new StackPanel();
        var popupButtons = new StackPanel();

        static Window Surface(StackPanel content, int top) => new()
        {
            Left = 12, Top = top, Width = 260, SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            ResizeMode = ResizeMode.NoResize, Content = content
        };
        var bar = Surface(barButtons, 12);
        var popup = Surface(popupButtons, 230);
        void Add(StackPanel panel, string label, Counter counter, string role = IconClass, string id = "SystemTrayIcon")
        {
            var button = new SampleButton(role) { Content = label, Height = 26 };
            AutomationProperties.SetAutomationId(button, id);
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) =>
            {
                counts[(int)counter]++;
                if (counter != Counter.Chevron) return;
                if (popup.IsVisible) popup.Hide();
                else { popup.Show(); popup.UpdateLayout(); }
            };
            panel.Children.Add(button);
        }

        Add(barButtons, "TrayStar", Counter.Unexpected, role: "Taskbar.TaskListButton");
        Add(barButtons, "TrayStar", Counter.Unexpected, id: "Unrelated");
        Add(barButtons, "TrayStar Helper", Counter.Unexpected);
        Add(barButtons, "TrayStar — на связи", Counter.Direct);
        Add(barButtons, "Показать скрытые значки", Counter.Chevron, ChevronClass);
        Add(popupButtons, "Яндекс Музыка — тест", Counter.Overflow);
        Add(popupButtons, "TrayStar", Counter.Unexpected);

        bar.Show();
        bar.UpdateLayout();
        var handle = new WindowInteropHelper(bar).Handle;
        var popupHandle = new WindowInteropHelper(popup).EnsureHandle();
        nint Hook(nint _, int message, nint action, nint data, ref bool handled)
        {
            if (message != ProviderMessage) return 0;
            handled = true;
            if (action == (int)Counter.Stop) { app.Dispatcher.BeginInvoke(() => app.Shutdown()); return 1; }
            return action >= 0 && action < counts.Length ? counts[(int)action] : -1;
        }
        HwndSourceHook handler = Hook;
        HwndSource.FromHwnd(handle)!.AddHook(handler);
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(27) };
        timeout.Tick += (_, _) => app.Shutdown(3);
        timeout.Start();
        File.WriteAllLines(ProviderReady + ".tmp", new[] { handle.ToString(), popupHandle.ToString() });
        File.Move(ProviderReady + ".tmp", ProviderReady);
        int result = app.Run();
        GC.KeepAlive(handler);
        return result;
    }

    static int QueryProvider(Counter counter)
    {
        Check(ProviderOwns(providerBar), "unverified provider HWND");
        Check(SendMessageTimeout(providerBar, ProviderMessage, (int)counter, 0, 0x23, 1000, out nint count) != 0,
            "provider did not acknowledge " + counter);
        return (int)count;
    }

    static void CheckProviderButtons()
    {
        var root = AutomationElement.FromHandle(providerBar);
        var buttons = root.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        Check(root.Current.ProcessId == providerPid && buttons.Count == 5,
            $"UIA provider root or buttons unavailable, found {buttons.Count}");
        static bool Open(string name) => TrayActivation.Invoke(new[] { name }, () => true);
        static void Expect(int direct, int chevron, int overflow)
        {
            // WPF InvokePattern posts Click to the provider dispatcher.
            bool arrived = SpinWait.SpinUntil(() => QueryProvider(Counter.Direct) == direct &&
                QueryProvider(Counter.Chevron) == chevron && QueryProvider(Counter.Overflow) == overflow, 1200);
            Check(arrived && QueryProvider(Counter.Unexpected) == 0,
                $"unexpected UIA delivery, wanted bar {direct}, chevron {chevron}, popup {overflow}, " +
                $"received {QueryProvider(Counter.Direct)}, {QueryProvider(Counter.Chevron)}, {QueryProvider(Counter.Overflow)}, " +
                $"unexpected {QueryProvider(Counter.Unexpected)}, popup visible {IsWindowVisible(providerPopup)}");
        }

        Check(Open("TrayStar.exe"), "UIA failed to select the notification over taskbar lookalikes");
        Expect(1, 0, 0);
        Check(!Open("MissingFixture"), "UIA invoked an unrelated notification");
        Expect(1, 2, 0);
        Check(!IsWindowVisible(providerPopup), "UIA left its unmatched overflow open");
        Check(!TrayActivation.Invoke(new[] { "YandexMusic" }, () => true, () => false),
            "UIA clicked an application that was already visible");
        Expect(1, 4, 0);
        Check(!IsWindowVisible(providerPopup), "UIA did not close its own overflow after cancellation");
        Check(Open("YandexMusic"), "UIA did not open overflow and invoke the matching alias");
        Expect(1, 5, 1);
        Check(IsWindowVisible(providerPopup), "fixture overflow not open for ambiguity test");
        Check(!Open("TrayStar"), "UIA accepted duplicate icons across the two roots");
        Check(IsWindowVisible(providerPopup), "UIA closed a pre-existing flyout");
        Expect(1, 5, 1);
    }

    static async Task CheckProvider()
    {
        Check(ProviderEnabled, "UIA shell boundaries were not redirected");
        using var child = Start(Environment.ProcessPath!, "--tray-provider", PrivateDesktop());
        providerPid = child.Id;
        try
        {
            await GameConsoleChecks.Until(() => File.Exists(ProviderReady) || child.HasExited);
            Check(!child.HasExited, "UIA provider exited before publishing its windows");
            var handles = File.ReadAllLines(ProviderReady);
            providerBar = nint.Parse(handles[0]);
            providerPopup = nint.Parse(handles[1]);
            Check(providerBar != providerPopup && ProviderOwns(providerBar) && ProviderOwns(providerPopup),
                "wrong provider owner");
            await Task.Run(CheckProviderButtons).WaitAsync(TimeSpan.FromSeconds(21));
        }
        finally
        {
            if (!child.HasExited && ProviderOwns(providerBar)) QueryProvider(Counter.Stop);
            providerPid = 0;
            providerBar = providerPopup = 0;
            await child.WaitForExitAsync();
        }
        Check(child.ExitCode == 0, "UIA provider failed to close");
    }
}
