using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    string? captionKey;
    bool CanMoveHero => IsConsoleForeground && HeroCard.IsVisible && !QuickOpen &&
        ConsoleMotion && !SystemParameters.HighContrast;

    CancellationToken BeginHeroRead()
    {
        heroPending = true;
        heroRequest = new CancellationTokenSource();
        return heroRequest.Token;
    }

    // Keep the committed cover (and its sampled accent) during a short cache miss.
    // A cold disk must not leave the wrong game's cover on screen indefinitely.
    async void HoldHeroUntilReady(CancellationToken token)
    {
        if (!heroPending || HeroArtwork.Background == null) return;
        if (CanMoveHero) await Task.Delay(135);
        if (!token.IsCancellationRequested && heroPending) SetHeroArtwork(null);
    }

    void CompleteHeroRead(ImageSource? image, bool launcher = false)
    {
        heroPending = false;
        SetHeroArtwork(image, launcher);
    }

    void SetHeroArtwork(ImageSource? image, bool launcher = false)
    {
        var current = HeroArtwork.Background as ImageBrush;
        if (ReferenceEquals(current?.ImageSource, image)) return;

        // During rapid navigation the outgoing image can still fill most of the
        // card. Keep the more visible layer and never build a chain of brushes.
        var outgoing = HeroPrevious.Background != null && HeroPrevious.Opacity > .5
            ? HeroPrevious.Background : current;
        transitions.Finish(HeroPrevious);
        transitions.Finish(HeroArtwork);
        transitions.Finish(HeroReflection);
        HeroArtwork.Background = image == null ? null : Frozen(new ImageBrush(image)
        {
            Stretch = Stretch.UniformToFill,
            AlignmentX = launcher ? AlignmentX.Right : AlignmentX.Center,
            AlignmentY = launcher ? AlignmentY.Center : AlignmentY.Top
        });
        SetHeroBitmap(image as BitmapSource);
        if (!CanMoveHero) return;
        if (outgoing != null && (outgoing as ImageBrush)?.ImageSource != image)
        {
            HeroPrevious.Background = outgoing;
            transitions.Start(HeroPrevious, 225, left => HeroPrevious.Opacity = left,
                quadratic: true, completed: () => HeroPrevious.Background = null);
        }
        else if (image != null && outgoing == null)
            transitions.Fade(HeroArtwork, .35, 185);
        if (image != null && LiquidEnabled && appearance.Glow > 0) SweepHeroGlass();
    }

    void AnimateHeroCaption(string? key)
    {
        if (captionKey == key) return;
        captionKey = key;
        transitions.Finish(HeroCaption);
        if (key == null || !CanMoveHero) return;
        var slide = new TranslateTransform();
        HeroCaption.RenderTransform = slide;
        transitions.Start(HeroCaption, 195, left =>
        {
            slide.Y = 8 * left;
            HeroCaption.Opacity = 1 - .24 * left;
        });
    }

    // Animate the light, not the layout or the decoded bitmap. Text and buttons
    // are above this layer. All transitions share the console's idle-stop clock.
    void SweepHeroGlass()
    {
        var glint = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0, 248, 8, 41), 0),
            new(Color.FromArgb(60, 242, 22, 53), .32),
            new(Color.FromArgb(81, 255, 164, 146), .49),
            new(Color.FromArgb(106, 255, 240, 218), .5),
            new(Color.FromArgb(43, 251, 48, 62), .53),
            new(Color.FromArgb(0, 255, 28, 54), 1)
        }, new Point(0, 0), new Point(.48, .17));
        var slide = new TranslateTransform();
        glint.RelativeTransform = slide;
        HeroReflection.Background = glint;
        double strength = appearance.Glow / 100d;
        transitions.Start(HeroReflection, 480, left =>
        {
            slide.X = 1.12 - 2 * left;
            HeroReflection.Opacity = strength * 4 * left * (1 - left);
        }, quadratic: true, completed: () => HeroReflection.Background = null);
    }
}
