using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    static readonly FontFamily quickSymbols = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    void RefreshQuickPalette()
    {
        if (!QuickOpen) return;
        // Update only generated backgrounds. Keep loaded covers, focus, current page and icon requests.
        foreach (var button in quickCards)
        {
            if (button is not { Tag: GameConsoleEntry entry, Content: Grid { Tag: Border art } }) continue;
            if (art.Background is not ImageBrush) art.Background = QuickBackdrop(entry);
            if (!ConsoleMotion && button.RenderTransform is TranslateTransform lift)
            {
                transitions.Finish(lift);
                lift.Y = 0;
            }
        }
    }

    Brush QuickBackdrop(GameConsoleEntry entry)
    {
        var theme = ((SolidColorBrush)FindResource("ConsoleAccent")).Color;
        var back = ((SolidColorBrush)FindResource("ConsoleBack")).Color;
        uint seed = 0;
        foreach (var c in entry.Key) seed = unchecked(seed * 31 + c);
        var tint = Blend(theme, (seed % 6) switch
        {
            0 => Color.FromRgb(115, 145, 255), 1 => Color.FromRgb(205, 132, 255),
            2 => Color.FromRgb(255, 158, 118), 3 => Color.FromRgb(72, 214, 188),
            4 => Color.FromRgb(115, 206, 253), _ => Color.FromRgb(233, 142, 175)
        }, DeepTheme ? .13 : .72);
        var center = new Point(.31 + seed % 37 / 100d, -.04);
        if (entry.Kind == GameConsoleKind.Steam && !SystemParameters.HighContrast)
            return QuickLandscape(seed, theme, back);
        byte alpha = GlassEnabled ? (byte)Math.Round(GlassDensity * 2.4) : (byte)255;
        return Frozen(new RadialGradientBrush(new GradientStopCollection
        {
            new(WithAlpha(Blend(back, tint, .52), alpha), 0),
            new(WithAlpha(Blend(back, tint, .24), alpha), .53), new(WithAlpha(back, alpha), 1)
        }) { Center = center, GradientOrigin = center, RadiusX = .85, RadiusY = 1.14 });
    }

    void AddQuickCard(GameConsoleEntry entry, int index, double height, double width)
    {
        bool resume = trackedEntry?.Key == entry.Key;
        bool opening = openingGame == entry.Key;
        bool cover = entry.Kind == GameConsoleKind.Steam && entry.App?.IconPath is not null;
        bool compact = height < 154;
        double inset = compact ? 12 : 18;
        double titleSize = Math.Clamp(Math.Min(width / 13, height / 7.5), 14, 26);
        var lift = new TranslateTransform();
        var tile = new Grid { Margin = new Thickness(3), Background = Brushes.Transparent };
        var body = new Grid();
        var button = new Button
        {
            Style = (Style)FindResource("QuickCover"), Content = body, Tag = entry, RenderTransform = lift,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            ToolTip = entry.Name + " · " + entry.Detail
        };
        AutomationProperties.SetName(button, (opening ? "Запускается " : resume ? "Продолжить " : (entry.Target?.Button ?? "Открыть") + " ") + entry.Name);
        button.GotKeyboardFocus += (_, _) => { pendingQuickHover.Stop(); SelectQuickCard(index); };
        button.MouseMove += (_, _) => SetQuickHover(index);
        button.MouseLeave += (_, _) => pendingQuickHover.Stop();
        void SetLift()
        {
            double y = ConsoleMotion && IsConsoleForeground && (button.IsKeyboardFocused || tile.IsMouseOver) ? -3 : 0;
            double previous = lift.Y;
            if (ConsoleMotion && IsConsoleForeground && Math.Abs(y - previous) > .01)
                transitions.Start(lift, 125, left => lift.Y = y + (previous - y) * left, quadratic: true);
            else { transitions.Finish(lift); lift.Y = y; }
        }
        tile.MouseEnter += (_, _) => SetLift();
        tile.MouseLeave += (_, _) => SetLift();
        button.IsKeyboardFocusedChanged += (_, _) => SetLift();
        button.Click += (_, _) => OpenQuickEntry(entry);
        tile.Children.Add(button);
        quickCards.Add(button);

        var art = new Border { CornerRadius = new CornerRadius(19) };
        body.Tag = art;
        art.Background = QuickBackdrop(entry);
        body.Children.Add(art);
        var shade = new Border
        {
            CornerRadius = new CornerRadius(19),
            Background = Frozen(new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(8, 8, 12, 24), 0), new(Color.FromArgb(18, 8, 12, 24), .39),
                new(Color.FromArgb(220, 8, 12, 24), 1)
            }, new Point(.5, 0), new Point(.5, 1)))
        };
        body.Children.Add(shade);

        double side = Math.Clamp(height * (entry.Target is null ? .32 : .28), 30, 94);
        var symbol = new TextBlock
        {
            Text = entry.Target is null ? entry.Mark : entry.Target.Action switch
            {
                "host" => "\uE968", "join" => "\uE774", _ => "\uE7B8"
            },
            FontFamily = entry.Target is null ? FontFamily : quickSymbols, FontSize = side * .83,
            FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, height * (entry.Target is null ? .09 : .16))
        };
        symbol.SetResourceReference(TextBlock.ForegroundProperty, "ConsoleText");
        if (art.Background is DrawingBrush) symbol.Visibility = Visibility.Collapsed;
        if (!compact || height > 116)
        {
            if (entry is { Target: not null, PhoneTile: { } tileItem })
                body.Children.Add(new Image
                {
                    Source = MobileImLauncher.Icon(tileItem), Margin = symbol.Margin, Width = side, Height = side,
                    VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
                });
            else body.Children.Add(symbol);
        }
        if (entry.App is { } item)
        {
            outstandingQuickIcons++;
            IconLoader.Bind(art, item, source =>
            {
                outstandingQuickIcons--;
                if (closed || !QuickOpen || !quickCards.Contains(button)) return;
                if (cover)
                {
                    art.Background = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
                    if (source is BitmapSource coverImage && appearance.Backdrop == GameConsoleBackdrop.Game)
                    {
                        quickCovers[entry.Key] = coverImage;
                        if (entry.Key == lensEntry?.Key) UpdateScene();
                    }
                    if (art.IsLoaded && ConsoleMotion && IsConsoleForeground)
                        transitions.Fade(art, .5, 150);
                }
                else if (symbol.Parent != null)
                    body.Children.Add(new Image
                    {
                        Source = source, Margin = symbol.Margin, Width = side, Height = side,
                        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                        Stretch = Stretch.Uniform
                    });
                symbol.Visibility = Visibility.Collapsed;
            }, size: cover ? 512 : 96, square: !cover && entry.Kind == GameConsoleKind.Steam,
                token: quickArt!.Token, missing: () => outstandingQuickIcons--);
        }

        string sourceName = entry.Kind switch
        {
            GameConsoleKind.Steam => "Steam", GameConsoleKind.Apps => "Windows", _ => "ImLauncher"
        };
        if (height >= 94)
        {
            var badge = new Border
            {
                Background = Frozen(new SolidColorBrush(Color.FromArgb(175, 9, 14, 25))),
                Padding = new Thickness(10, 4, 10, 5), CornerRadius = new CornerRadius(10),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(inset, inset - 1, 50, 0)
            };
            var label = new TextBlock
            {
                Text = opening ? "Запуск…" : resume ? "▶  Продолжить" : sourceName, Foreground = Brushes.White,
                FontSize = compact ? 11 : 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
            };
            if (resume)
            {
                badge.SetResourceReference(Border.BackgroundProperty, "ConsoleAccent");
                label.SetResourceReference(ForegroundProperty, "ConsoleInk");
            }
            badge.Child = label;
            body.Children.Add(badge);
        }
        var description = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(inset, 0, height < 94 ? 55 : inset, inset - 1)
        };
        description.Children.Add(new TextBlock
        {
            Text = entry.Name, FontSize = titleSize, FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (entry.Target is not null && height >= 178)
            description.Children.Add(new TextBlock
            {
                Text = entry.Target.Button + "  ·  " + entry.Detail, Margin = new Thickness(0, 3, 0, 0),
                Foreground = Brushes.LightGray, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis
            });
        body.Children.Add(description);

        var star = QuickControl("", () => PinQuick(entry));
        star.FontFamily = quickSymbols;
        star.RenderTransform = lift;
        star.FontSize = compact ? 15 : 17;
        star.Padding = new Thickness(0);
        star.Width = star.Height = compact ? 31 : 37;
        star.HorizontalAlignment = HorizontalAlignment.Right;
        star.VerticalAlignment = VerticalAlignment.Top;
        star.SetResourceReference(BackgroundProperty, "ConsoleEditor");
        star.Margin = new Thickness(0, inset, inset, 0);
        star.Focusable = false;
        PaintQuickStar(star, entry);
        tile.Children.Add(star);
        QuickGrid.Children.Add(tile);
    }
}
