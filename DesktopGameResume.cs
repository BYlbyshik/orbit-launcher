using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    // Keep the confirmed process and pack identity across a trip to Windows.
    // Focus, performance settings and in-flight launches belong to the old run.
    sealed class DesktopGame(GameConsoleEntry entry, RunningWindow window, Guid? confirmedPack = null)
    {
        internal GameConsoleEntry Entry { get; } = entry;
        internal RunningWindow Window { get; set; } = window;
        internal Guid? ConfirmedPack { get; } = confirmedPack;
    }
    DesktopGame? desktopGame;
    Button? desktopResume;
    TextBlock? desktopResumeTitle;

    void KeepGameOnDesktop()
    {
        if (exiting || !desktopReady || gameRun is not { Window: { } window } run ||
            !RunningApps.GameProcessStillRunning(window)) return;
        desktopGame = new(run.Entry, window, run.ConfirmedPack);
        PaintDesktopResume();
    }

    void CheckDesktopGame()
    {
        // A live process may close its last HWND to the tray or change display modes.
        if (desktopGame is not { } target || RunningApps.GameProcessStillRunning(target.Window)) return;
        ForgetDesktopGame();
    }

    void ForgetDesktopGame()
    {
        desktopGame = null;
        PaintDesktopResume();
        PublishMobileGame();
    }

    void ReattachDesktopGame()
    {
        if (desktopGame is null) return;
        CheckDesktopGame();
        if (desktopGame is not { } target) return;
        desktopGame = null;
        gameRun = GameConsoleRun.Reattach(target.Entry, GameLaunchProfile.For(settings, target.Entry),
            target.Window, target.ConfirmedPack);
        PaintDesktopResume();
        UpdateConsoleRun();
    }

    void AddDesktopResume(StackPanel status)
    {
        var row = new DockPanel();
        var arrow = Glyph("\uE768", 11, Accent);
        arrow.Margin = new Thickness(0, 0, 6, 0);
        row.Children.Add(arrow);
        desktopResumeTitle = Label("", 11.5, Accent, true);
        desktopResumeTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        row.Children.Add(desktopResumeTitle);
        desktopResume = Button(row, null, Chrome(ThemeTone.Control, "#393F5D"), new Thickness(9, 3, 10, 3));
        desktopResume.Name = "ContinueDesktopGame";
        desktopResume.HorizontalAlignment = HorizontalAlignment.Left;
        desktopResume.Click += async (_, _) =>
        {
            if (desktopGame is not { } target) return;
            var result = await ResumeDesktopGame(target);
            if (result == MobileLaunchOutcome.Accepted && ReferenceEquals(desktopGame, target)) HideLauncherImmediately();
            else if (ReferenceEquals(desktopGame, target))
                Report(Ui("Окно игры пока недоступно.", "Game window is currently unavailable."));
        };
        status.Children.Add(desktopResume);
        PaintDesktopResume();
    }

    void PaintDesktopResume()
    {
        if (desktopResume is null || desktopResumeTitle is null || feedback is null) return;
        var target = desktopGame;
        desktopResume.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        feedback.Visibility = target is null || notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (target is null) return;
        string title = Ui("Продолжить", "Resume") + "  ·  " + target.Entry.Name;
        desktopResumeTitle.Text = title;
        desktopResume.ToolTip = title;
        AutomationProperties.SetName(desktopResume, title);
    }

    async Task<MobileLaunchOutcome> ResumeDesktopGame(DesktopGame target, Func<bool>? allowed = null)
    {
        if (restoringConsoleGame) return MobileLaunchOutcome.Busy;
        if (allowed?.Invoke() == false) return MobileLaunchOutcome.Forbidden;
        int activation = Interlocked.Increment(ref appActivation);
        bool Current() => !Volatile.Read(ref exiting) && Volatile.Read(ref appActivation) == activation &&
            ReferenceEquals(Volatile.Read(ref desktopGame), target) &&
            (allowed is null || allowed());
        if (!Current()) return MobileLaunchOutcome.Forbidden;
        restoringConsoleGame = true;
        try
        {
            var (result, window) = await Task.Run(() => RunningApps.ResumeConfirmed(target.Entry, target.Window,
                Current, () => PrepareNotificationArea(Current)));
            if (!Current()) return allowed?.Invoke() == false ? MobileLaunchOutcome.Forbidden : MobileLaunchOutcome.Unavailable;
            if (window != null) target.Window = window;
            if (result == WindowActivation.Foreground)
            {
                RefreshFullscreen();
                return MobileLaunchOutcome.Accepted;
            }
            if (result == WindowActivation.Busy) return MobileLaunchOutcome.Busy;
            CheckDesktopGame();
            return MobileLaunchOutcome.Unavailable;
        }
        finally { restoringConsoleGame = false; }
    }
}
