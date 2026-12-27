using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Orbit;

// Overrides only. Older configurations keep their accent and inherit the original material.
enum PaintPart { Accent, Back, Panel, Control, Hover, Edge, Glow, Text, Muted }

sealed record GameConsolePaint(string? Back = null, string? Panel = null, string? Control = null, string? Hover = null,
    string? Edge = null, string? Glow = null, string? Text = null, string? Muted = null,
    int? Density = null, int? Light = null, GameConsoleAccent Source = GameConsoleAccent.Theme, string Accent = "#A6E5FF")
{
    static string? Valid(string? value) => Visuals.ReadThemeColor(value) is { } color ? OrbitSession.Hex(color) : null;

    internal GameConsolePaint Normalize() => this with
    {
        Back = Valid(Back), Panel = Valid(Panel), Control = Valid(Control), Hover = Valid(Hover), Edge = Valid(Edge),
        Glow = Valid(Glow), Text = Valid(Text), Muted = Valid(Muted), Accent = Valid(Accent) ?? "#A6E5FF",
        Density = Density is { } d ? Math.Clamp(d, 25, 100) : null,
        Light = Light is { } l ? Math.Clamp(l, 0, 100) : null,
        Source = Enum.IsDefined(Source) ? Source : GameConsoleAccent.Theme
    };
}

sealed partial class GameConsoleWindow
{
    static readonly string[] ThemeTitles = { "Графит", "Аврора", "Закат", "Рубин", "Аметист", "Обсидиан" };
    static readonly string[] PaintLabels = { "Акцент", "Фон", "Панели", "Кнопки", "Выбор", "Обводка", "Сияние", "Текст", "Подписи" };
    readonly Dictionary<PaintPart, Border> paintSamples = new();
    readonly Dictionary<string, GameConsolePaint> paints = new();
    GameConsolePaint paint = new();
    PaintPart paintPart;
    bool colorsTab, islandTab, widgetsTab;
    static bool IsDeepTheme(GameConsoleTheme value) => value is GameConsoleTheme.Crimson or GameConsoleTheme.Violet or GameConsoleTheme.Obsidian;
    bool DeepTheme => followOrbit ? !OrbitPalette.IsLight : IsDeepTheme(theme);
    int GlassDensity => followOrbit ? (OrbitPalette.IsLight ? 94 : 86) : paint.Density ?? (LiquidEnabled ? 65 : DeepTheme ? 82 : 64);
    int SceneLight => followOrbit ? (OrbitPalette.IsLight ? 20 : 37) : paint.Light ?? (LiquidEnabled ? 92 : DeepTheme ? 13 : 64);

    void LoadConsolePaints()
    {
        paints.Clear();
        foreach (var name in Enum.GetNames<GameConsoleTheme>())
            if (settings.GameConsolePaints?.GetValueOrDefault(name) is { } stored) paints[name] = stored.Normalize();
        paint = paints.GetValueOrDefault(theme.ToString()) ?? new();
        // The active accent is stored in the pre-existing settings for backward compatibility.
        paint = paint with { Source = appearance.AccentSource, Accent = appearance.CustomAccent };
    }

    void StashConsolePaint()
    {
        paint = paint with { Source = appearance.AccentSource, Accent = appearance.CustomAccent };
        if (paint == new GameConsolePaint()) paints.Remove(theme.ToString());
        else paints[theme.ToString()] = paint;
    }

    void UsePaint(GameConsolePaint value)
    {
        paint = value;
        appearance = appearance with { AccentSource = paint.Source, CustomAccent = paint.Accent };
        ApplyTheme(animate: true);
        SyncAppearanceEditor();
    }

    sealed class ThemeThumb(Button button, Image miniature)
    {
        internal ThemeTones? Last { get; private set; }

        internal void Show(ThemeTones tones)
        {
            if (Last == tones) return;
            Last = tones;
            button.Background = Frozen(new LinearGradientBrush(new GradientStopCollection
            {
                new(Blend(tones.Editor, tones.Tint, .46), 0), new(tones.Editor, .48), new(tones.Editor, 1)
            }, new Point(0, 0), new Point(1, .32)));
            button.Foreground = Frozen(new SolidColorBrush(tones.Text));
            var image = new DrawingGroup();
            using (var dc = image.Open())
            {
                var outline = new Pen(new SolidColorBrush(tones.Edge), 1);
                dc.DrawRoundedRectangle(new SolidColorBrush(tones.Back), outline, new Rect(.5, .5, 38, 26), 5, 5);
                dc.DrawRoundedRectangle(new LinearGradientBrush(tones.Tint, tones.Panel, 63), null, new Rect(3, 3, 21, 21), 3, 3);
                void Mark(Color tone, double x, double y, double w, double h) =>
                    dc.DrawRoundedRectangle(new SolidColorBrush(tone), null, new Rect(x, y, w, h), 1.5, 1.5);
                Mark(tones.Text, 6, 10, 12, 1.6);
                Mark(tones.Muted, 6, 13, 8, 1);
                Mark(tones.Accent, 6, 17, 10, 4);
                Mark(tones.Hover, 26, 3, 10, 6);
                Mark(tones.Control, 26, 10.5, 10, 6);
                Mark(tones.Control, 26, 18, 10, 6);
            }
            miniature.Source = Frozen(new DrawingImage(image));
        }
    }

    readonly Dictionary<GameConsoleTheme, ThemeThumb> themeThumbs = new();
    static readonly GameConsolePaint defaultPaint = new();

    void RefreshThemeThumbs()
    {
        if (followOrbit || !appearanceOpen || colorsTab || islandTab || widgetsTab) return;
        var cover = CoverColor;
        foreach (var (preset, thumbnail) in themeThumbs)
        {
            bool current = theme == preset;
            var colors = current ? paint : paints.GetValueOrDefault(preset.ToString()) ?? defaultPaint;
            thumbnail.Show(ResolveTones(preset, colors, current ? appearance.AccentSource : colors.Source,
                current ? appearance.CustomAccent : colors.Accent, cover));
        }
    }

    void BuildThemeChoices()
    {
        foreach (var preset in Enum.GetValues<GameConsoleTheme>())
        {
            string title = ThemeTitles[(int)preset];
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            var miniature = new Image { Width = 39, Height = 27, Margin = new(0, 0, 7, 0) };
            content.Children.Add(miniature);
            content.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
            var button = new Button
            {
                Style = (Style)Resources["ConsoleAccentOption"], Tag = preset.ToString(),
                Content = new Viewbox { Child = content, StretchDirection = System.Windows.Controls.StretchDirection.DownOnly },
                Padding = new(5, 0, 5, 0), Margin = new(0, 0, 6, 6), Height = 52, FontSize = 13
            };
            themeThumbs.Add(preset, new(button, miniature));
            AutomationProperties.SetName(button, title);
            button.Click += SelectConsoleTheme;
            ThemeChoices.Children.Add(button);
        }
        foreach (var part in Enum.GetValues<PaintPart>())
        {
            var sample = new Border
            {
                Width = 16, Height = 16, CornerRadius = new(6), BorderThickness = new(1),
                BorderBrush = Frozen(new SolidColorBrush(Color.FromArgb(78,255,255,255))), Margin = new(0,0,7,0)
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(sample);
            content.Children.Add(new TextBlock { Text = PaintLabels[(int)part] });
            var button = new Button
            {
                Style = (Style)Resources["ConsoleAccentOption"], Content = content, Tag = part.ToString(),
                Margin = new(0,0,6,6), Padding = new(3,8,3,8), FontSize = 13
            };
            AutomationProperties.SetName(button, PaintLabels[(int)part]);
            button.Click += (_, _) => { EndControllerColorEdit(); paintPart = part; SyncAppearanceEditor(); };
            ColorParts.Children.Add(button);
            paintSamples.Add(part, sample);
        }
    }

    void SwitchAppearanceTab(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        gameIsland?.Close();
        islandTab = Equals(button.Tag, "Island");
        colorsTab = Equals(button.Tag, "Colors");
        widgetsTab = Equals(button.Tag, "Widgets");
        EndControllerColorEdit();
        SyncAppearanceEditor();
        AppearanceScroll.ScrollToTop();
    }

    void PaintTabs()
    {
        PaintSelection(AppearanceTabs, islandTab ? "Island" : colorsTab ? "Colors" : widgetsTab ? "Widgets" : "Style");
        AppearanceWidgets.Visibility = widgetsTab ? Visibility.Visible : Visibility.Collapsed;
        RefreshMeterPreview();
        RefreshBoardClock();
        AppearanceIsland.Visibility = islandTab ? Visibility.Visible : Visibility.Collapsed;
        PaintIslandOptions();
        AppearanceStyle.Visibility = AppearanceTuning.Visibility = colorsTab || islandTab || widgetsTab ? Visibility.Collapsed : Visibility.Visible;
        ThemeSourcePanel.Visibility = islandTab || widgetsTab ? Visibility.Collapsed : Visibility.Visible;
        QuickHighlight(OrbitThemeButton, followOrbit);
        QuickHighlight(SeparateThemeButton, !followOrbit);
        AutomationProperties.SetItemStatus(OrbitThemeButton, followOrbit ? "Выбрано" : "");
        AutomationProperties.SetItemStatus(SeparateThemeButton, !followOrbit ? "Выбрано" : "");
        ThemeSourceSample.Visibility = followOrbit ? Visibility.Visible : Visibility.Collapsed;
        ThemeChoices.Visibility = followOrbit ? Visibility.Collapsed : Visibility.Visible;
        AppearanceColors.Visibility = colorsTab && !followOrbit ? Visibility.Visible : Visibility.Collapsed;
        GlassTuning.Visibility = GlassEnabled && !followOrbit ? Visibility.Visible : Visibility.Collapsed;
        RefreshThemeThumbs();
        foreach (var button in ThemeChoices.Children.OfType<Button>())
        {
            bool active = Equals(button.Tag, theme.ToString());
            button.SetResourceReference(BorderBrushProperty, active ? "ConsoleAccent" : "ConsoleEdge");
            button.BorderThickness = new Thickness(active ? 2 : 1);
        }
        PaintPartTitle.Text = ThemeTitles[(int)theme] + "  ·  " + PaintLabels[(int)paintPart];
        PaintSelection(ColorParts, paintPart.ToString());
        bool accentPart = paintPart == PaintPart.Accent;
        AccentSources.Visibility = accentPart ? Visibility.Visible : Visibility.Collapsed;
        CustomConsoleAccent.Visibility = !accentPart || appearance.AccentSource == GameConsoleAccent.Custom
            ? Visibility.Visible : Visibility.Collapsed;
        CoverAccentCaption.Visibility = accentPart && appearance.AccentSource is (GameConsoleAccent.Cover or GameConsoleAccent.Scene)
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateAccentCaption();
        UpdatePaintSamples();
    }

    string PartHex(PaintPart part)
    {
        var seed = ConsoleColors(theme);
        string Resolved(string key) => OrbitSession.Hex(((SolidColorBrush)Resources["Console" + key]).Color);
        return part switch
        {
            PaintPart.Back => paint.Back ?? seed.Back, PaintPart.Panel => paint.Panel ?? seed.Panel,
            PaintPart.Control => paint.Control ?? seed.Control, PaintPart.Hover => paint.Hover ?? Resolved("Hover"),
            PaintPart.Edge => paint.Edge ?? Resolved("Edge"), PaintPart.Glow => paint.Glow ?? Resolved("Glow"),
            PaintPart.Text => paint.Text ?? "#F5F7FD", PaintPart.Muted => paint.Muted ?? "#BBC6D8",
            _ => appearance.AccentSource == GameConsoleAccent.Custom ? appearance.CustomAccent : Resolved("Accent")
        };
    }

    void UpdatePaintSamples()
    {
        if (followOrbit || !appearanceOpen || !colorsTab) return;
        foreach (var (part, sample) in paintSamples)
        {
            var color = ConsoleColor(PartHex(part));
            if (sample.Background is not SolidColorBrush previous || previous.Color != color)
                sample.Background = Frozen(new SolidColorBrush(color));
        }
        bool adjusted = (paintPart is PaintPart.Text or PaintPart.Muted or PaintPart.Accent or PaintPart.Control or PaintPart.Hover) &&
            ConsoleColor(PartHex(paintPart)) != WithAlpha(((SolidColorBrush)Resources["Console" + paintPart]).Color, 255);
        PaintNote.Text = adjusted ? "Для читаемости Orbit подстроил яркость. Исходный цвет сохранится." :
            "У каждой темы своя палитра. Изменения применятся после сохранения.";
    }

    bool CanEditPaint => !followOrbit && (paintPart != PaintPart.Accent || appearance.AccentSource == GameConsoleAccent.Custom);

    void SetPaintPart(string? hex)
    {
        if (paintPart == PaintPart.Accent)
            appearance = appearance with { AccentSource = hex == null ? GameConsoleAccent.Theme : GameConsoleAccent.Custom,
                CustomAccent = hex ?? "#A6E5FF" };
        else paint = paintPart switch
        {
            PaintPart.Back => paint with { Back = hex }, PaintPart.Panel => paint with { Panel = hex },
            PaintPart.Control => paint with { Control = hex }, PaintPart.Hover => paint with { Hover = hex },
            PaintPart.Edge => paint with { Edge = hex }, PaintPart.Glow => paint with { Glow = hex },
            PaintPart.Text => paint with { Text = hex }, PaintPart.Muted => paint with { Muted = hex },
            _ => paint
        };
    }

    void ResetPaintPart(object sender, RoutedEventArgs e)
    {
        SetPaintPart(null);
        ApplyTheme(animate: true);
        SyncAppearanceEditor();
    }

    void ResetThemePaint(object sender, RoutedEventArgs e) => UsePaint(new(Density: paint.Density, Light: paint.Light));

    void AdjustGlass(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!appearanceOpen || syncingAppearance) return;
        paint = ReferenceEquals(sender, GlassDensitySlider)
            ? paint with { Density = (int)GlassDensitySlider.Value }
            : paint with { Light = (int)SceneLightSlider.Value };
        PaintAppearanceValues();
        ApplyTheme();
    }
}
