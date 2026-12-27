using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

enum GameConsoleLayout { Showcase, Library, Television }
enum GameConsoleAccent { Theme, Cover, Custom, Scene }
enum GameConsoleBackdrop { Matte, Silk, Game, Desktop, Liquid }

sealed record GameConsoleAppearance(GameConsoleLayout Layout = GameConsoleLayout.Showcase,
    GameConsoleAccent AccentSource = GameConsoleAccent.Theme, string CustomAccent = "#A6E5FF",
    int Glow = 55, int Scale = 100, int SafeArea = 0, bool Motion = true,
    GameConsoleBackdrop Backdrop = GameConsoleBackdrop.Matte,
    GameIslandEdge IslandEdge = GameIslandEdge.Top, int IslandSeconds = 10,
    bool FullWidth = false, bool ShowClock = true, string? Picture = null,
    int ClockWidth = 100, int PhotoWidth = 100, int PhotoAnchor = 4)
{
    internal GameConsoleAppearance Normalize() => this with
    {
        IslandEdge = Enum.IsDefined(IslandEdge) ? IslandEdge : GameIslandEdge.Top,
        IslandSeconds = IslandSeconds is 0 or 5 or 10 or 20 ? IslandSeconds : 10,
        Layout = Enum.IsDefined(Layout) ? Layout : GameConsoleLayout.Showcase,
        Backdrop = Enum.IsDefined(Backdrop) ? Backdrop : GameConsoleBackdrop.Matte,
        AccentSource = Enum.IsDefined(AccentSource) ? AccentSource : GameConsoleAccent.Theme,
        CustomAccent = Visuals.ReadThemeColor(CustomAccent) is { } color ? OrbitSession.Hex(color) : "#A6E5FF",
        Picture = Picture is { Length: > 0 and <= 1024 } ? Picture : null,
        ClockWidth = Math.Clamp(ClockWidth, 70, 160),
        PhotoWidth = Math.Clamp(PhotoWidth, 60, 200),
        PhotoAnchor = PhotoAnchor is >= 0 and < 9 ? PhotoAnchor : 4,
        Glow = Math.Clamp(Glow, 0, 100),
        Scale = Math.Clamp(Scale, 85, 140),
        SafeArea = Math.Clamp(SafeArea, 0, 6)
    };
}

sealed partial class GameConsoleWindow
{
    readonly OrbitSession.PaletteField accentPlane = new(hueStrip: false);
    readonly OrbitSession.PaletteField accentHue = new(hueStrip: true);
    sealed record CoverTint(Color? Color);
    readonly ConditionalWeakTable<BitmapSource, CoverTint> coverAccents = new();
    readonly HashSet<BitmapSource> pendingCoverAccents = new(ReferenceEqualityComparer.Instance);
    GameConsoleAppearance appearance = new();
    OrbitSession.PaletteField? controllerPalette;
    BitmapSource? heroBitmap;
    bool appearanceOpen, syncingAppearance, accentInputValid = true;
    double hue, saturation, brightness;

    internal static (string Accent, string Back, string Panel, string Control, string Edge, string Glow) ConsoleColors(GameConsoleTheme theme) => theme switch
    {
        GameConsoleTheme.Aurora => ("#9CE9CC", "#0A1A20", "#14282D", "#1C3439", "#325256", "#286653"),
        GameConsoleTheme.Sunset => ("#FFB591", "#1C121A", "#2B1D29", "#382634", "#64414E", "#963E52"),
        GameConsoleTheme.Crimson => ("#FF465C", "#060406", "#160D11", "#29151B", "#61303A", "#AE0927"),
        GameConsoleTheme.Violet => ("#B581FF", "#060409", "#140E1F", "#241833", "#493263", "#751BDD"),
        GameConsoleTheme.Obsidian => ("#E7E8EE", "#020203", "#101113", "#202126", "#34363C", "#494B55"),
        _ => ("#BBCEFF", "#0F131C", "#181F2B", "#202A3A", "#36445B", "#3B5272")
    };

    bool followOrbit;
    internal event Action? AppearanceCommitted;
    bool ConsoleMotion => followOrbit ? OrbitPalette.MotionEnabled : appearance.Motion && SystemParameters.ClientAreaAnimation;

    void OnOrbitPaletteChanged()
    {
        if (closed || !followOrbit) return;
        ApplyTheme(animate: true);
        if (appearanceOpen) PaintAppearanceValues();
        RefreshConsoleMotion();
    }

    void ChooseThemeSource(object sender, RoutedEventArgs e)
    {
        if (!appearanceOpen || sender is not Button button) return;
        bool linked = ReferenceEquals(button, OrbitThemeButton);
        if (linked == followOrbit) return;
        EndControllerColorEdit();
        followOrbit = linked;
        ApplyTheme(animate: true);
        SyncAppearanceEditor();
        RefreshConsoleMotion();
    }

    void ConfigureAppearanceEditor()
    {
        BuildThemeChoices();
        AccentPlaneHost.Child = accentPlane;
        AccentHueHost.Child = accentHue;
        ConfigurePhotoAnchors();
        AutomationProperties.SetName(accentPlane, "Насыщенность и яркость");
        AutomationProperties.SetName(accentHue, "Цветовой тон");
        accentPlane.Changed += (x, y) => SelectPaletteColor(hue, x, 1 - y);
        accentHue.Changed += (_, y) => SelectPaletteColor(y * 360, saturation, brightness);
        foreach (var (name, value) in new[]
        {
            ("Лёд", "#A6E5FF"), ("Мята", "#94FFD5"), ("Янтарь", "#FFC078"),
            ("Сирень", "#C6ADFF"), ("Роза", "#FF9FBF"), ("Белый", "#F5F7FD")
        })
        {
            var swatch = new Button
            {
                Style = (Style)Resources["ConsoleSwatch"],
                Background = new SolidColorBrush(Visuals.ReadThemeColor(value)!.Value),
                ToolTip = name
            };
            AutomationProperties.SetName(swatch, name);
            swatch.Click += (_, _) => { SetPaintPart(value); SyncAppearanceEditor(); ApplyTheme(animate: true); };
            AccentSwatches.Children.Add(swatch);
        }
    }

    void ToggleAppearance(object sender, RoutedEventArgs e)
    {
        if (meterEditorOpen || runEditorOpen) return;
        if (appearanceOpen) { CloseAppearance(commit: false); return; }
        LeaveQuickFor(QuickDestination.Appearance);
        CloseWindows(false);
        ClosePhone();
        CloseQueue(returnFocus: false);
        CloseChatPanel(returnFocus: false);
        appearanceOpen = true;
        paintPart = PaintPart.Accent;
        colorsTab = islandTab = widgetsTab = false;
        AppearanceCard.Visibility = Visibility.Visible;
        LibraryCard.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(LibraryCard, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(LibraryCard, KeyboardNavigationMode.None);
        PlayButton.IsHitTestVisible = false;
        PlayButton.Focusable = false;
        RunProfileButton.IsEnabled = false;
        ChatButton.IsEnabled = false;
        PresetButton.IsEnabled = false;
        QueueButton.IsEnabled = false;
        SyncAppearanceEditor();
        FitLayout();
        if (ConsoleMotion)
        {
            // Slide the opaque sheet. Fading the full sheet blends two sets of text during the transition.
            var slide = new TranslateTransform();
            AppearanceCard.RenderTransform = slide;
            transitions.Start(AppearanceCard, 170, left => slide.X = 12 * left);
        }
        (followOrbit ? OrbitThemeButton : SeparateThemeButton).Focus();
        AppearanceScroll.ScrollToTop();
    }

    void SaveAppearance(object sender, RoutedEventArgs e)
    {
        if (!accentInputValid) return;
        CloseAppearance(commit: true);
    }

    void CancelAppearance(object sender, RoutedEventArgs e) => CloseAppearance(commit: false);

    void CloseAppearance(bool commit, bool returnFocus = true)
    {
        if (!appearanceOpen) return;
        gameIsland?.Close();
        appearanceOpen = false;
        EndControllerColorEdit();
        AppearanceCard.ClearValue(RenderTransformProperty);
        AppearanceCard.Visibility = Visibility.Collapsed;
        LibraryCard.Visibility = Visibility.Visible;
        LibraryCard.IsHitTestVisible = true;
        LibraryCard.ClearValue(KeyboardNavigation.TabNavigationProperty);
        LibraryCard.ClearValue(KeyboardNavigation.DirectionalNavigationProperty);
        PlayButton.IsHitTestVisible = true;
        PlayButton.Focusable = true;
        RunProfileButton.IsEnabled = true;
        ChatButton.IsEnabled = true;
        PresetButton.IsEnabled = true;
        QueueButton.IsEnabled = true;
        if (commit)
        {
            StashConsolePaint();
            settings.GameConsolePaints = paints.Count == 0 ? null : new(paints);
            settings.GameConsoleTheme = theme;
            settings.GameFollowTheme = followOrbit;
            settings.GameConsoleAppearance = appearance;
            ConfigureIslandHotkey();
            save();
            AppearanceCommitted?.Invoke();
        }
        else
        {
            ReloadSavedAppearance();
            AlignBoardPhoto();
        }
        FitLayout();
        if (!ReturnToQuick(QuickDestination.Appearance, returnFocus) && returnFocus) ThemeButton.Focus();
    }

    internal bool EditingAppearance => appearanceOpen;

    internal void ReloadSavedAppearance()
    {
        theme = Enum.IsDefined(settings.GameConsoleTheme) ? settings.GameConsoleTheme : GameConsoleTheme.Graphite;
        followOrbit = settings.GameFollowTheme;
        appearance = SavedConsoleAppearance();
        LoadConsolePaints();
        ApplyTheme();
        RefreshConsoleMotion();
    }

    void ResetAppearance(object sender, RoutedEventArgs e)
    {
        appearance = new(AccentSource: appearance.AccentSource, CustomAccent: appearance.CustomAccent,
            Backdrop: GameConsoleBackdrop.Silk, IslandEdge: appearance.IslandEdge, IslandSeconds: appearance.IslandSeconds,
            FullWidth: appearance.FullWidth);
        if (!followOrbit) paint = paint with { Density = null, Light = null };
        ApplyTheme(animate: true);
        SyncAppearanceEditor();
        FitLayout();
    }

    void SelectConsoleTheme(object sender, RoutedEventArgs e)
    {
        if (!appearanceOpen || sender is not Button { Tag: string selected } || !Enum.TryParse<GameConsoleTheme>(selected, out var next))
            return;
        StashConsolePaint();
        theme = next;
        UsePaint(paints.GetValueOrDefault(theme.ToString()) ?? new());
    }

    void SelectConsoleLayout(object sender, RoutedEventArgs e)
    {
        if (!appearanceOpen || sender is not Button { Tag: string selected } || !Enum.TryParse<GameConsoleLayout>(selected, out var layout))
            return;
        appearance = appearance with { Layout = layout };
        PaintAppearanceChoices();
        FitLayout();
    }

    void SelectConsoleAccentSource(object sender, RoutedEventArgs e)
    {
        if (!appearanceOpen || sender is not Button { Tag: string selected } || !Enum.TryParse<GameConsoleAccent>(selected, out var mode))
            return;
        paintPart = PaintPart.Accent;
        appearance = appearance with { AccentSource = mode };
        SyncAppearanceEditor();
        ApplyTheme(animate: true);
    }

    void AdjustAppearance(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!appearanceOpen || syncingAppearance) return;
        appearance = appearance with
        {
            Glow = (int)ConsoleGlowSlider.Value, Scale = (int)ConsoleScaleSlider.Value, SafeArea = (int)ConsoleSafeAreaSlider.Value
        };
        PaintAppearanceValues();
        if (ReferenceEquals(sender, ConsoleGlowSlider)) ApplyAmbientLight();
        else FitLayout();
    }

    void ToggleConsoleMotion(object sender, RoutedEventArgs e)
    {
        if (followOrbit) return;
        appearance = appearance with { Motion = !appearance.Motion };
        PaintAppearanceValues();
        RefreshConsoleMotion();
    }

    void RefreshConsoleMotion()
    {
        if (musicTimer.IsEnabled) SetMusicInterval();
        if (!ConsoleMotion)
        {
            transitions.FinishAll();
            gameIsland?.FinishMotion();
            spectrum.SetFrame(null, Colors.Transparent);
            SpectrumHost.Visibility = Visibility.Collapsed;
            ScenePrevious.Background = null;
            AppearanceCard.ClearValue(RenderTransformProperty);
        }
    }

    void ConsoleAccentHexChanged(object sender, TextChangedEventArgs e)
    {
        if (!appearanceOpen || syncingAppearance || !CanEditPaint) return;
        var parsed = OrbitSession.ParseHex(ConsoleAccentHex.Text);
        SetAccentInputValidity(parsed.HasValue);
        if (parsed is not { } valid) return;
        SetPaintPart(OrbitSession.Hex(valid));
        (double tone, saturation, brightness) = OrbitSession.ToHsv(valid);
        if (saturation > 0) hue = tone;
        PaintPalette();
        ApplyTheme();
    }

    void SelectPaletteColor(double h, double s, double v)
    {
        if (!appearanceOpen || !CanEditPaint) return;
        (hue, saturation, brightness) = (h, s, v);
        SetPaintPart(OrbitSession.Hex(OrbitSession.FromHsv(h, s, v)));
        WriteAccentHex();
        PaintPalette();
        ApplyTheme();
    }

    void WriteAccentHex()
    {
        syncingAppearance = true;
        ConsoleAccentHex.Text = PartHex(paintPart);
        syncingAppearance = false;
        SetAccentInputValidity(true);
    }

    void SyncAppearanceEditor()
    {
        syncingAppearance = true;
        ConsoleGlowSlider.Value = appearance.Glow;
        ConsoleScaleSlider.Value = appearance.Scale;
        ClockWidthSlider.Value = appearance.ClockWidth;
        PhotoWidthSlider.Value = appearance.PhotoWidth;
        PaintSelection(PhotoAnchors, appearance.PhotoAnchor.ToString());
        ConsoleSafeAreaSlider.Value = appearance.SafeArea;
        GlassDensitySlider.Value = GlassDensity;
        SceneLightSlider.Value = SceneLight;
        var accent = ConsoleColor(PartHex(paintPart));
        (hue, saturation, brightness) = OrbitSession.ToHsv(accent);
        WriteAccentHex();
        PaintAppearanceValues();
        PaintAppearanceChoices();
        PaintPalette();
    }

    void SetAccentInputValidity(bool valid)
    {
        accentInputValid = valid;
        AppearanceSaveButton.IsEnabled = valid;
        ConsoleColorError.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
    }

    void PaintPalette()
    {
        accentPlane.Set(hue, saturation, brightness);
        accentHue.Set(hue, saturation, brightness);
        ConsoleColorSample.Background = new SolidColorBrush(ConsoleColor(PartHex(paintPart)));
    }

    void PaintAppearanceChoices()
    {
        PaintTabs();
        PaintSelection(LayoutChoices, appearance.Layout.ToString());
        PaintSelection(AccentSources, appearance.AccentSource.ToString());
        PaintSelection(SceneChoices, appearance.Backdrop.ToString());
    }

    void PaintSelection(Panel choices, string selected)
    {
        foreach (var button in choices.Children.OfType<Button>())
        {
            bool active = Equals(button.Tag, selected);
            AutomationProperties.SetItemStatus(button, active ? "Выбрано" : "");
            if (choices == AppearanceTabs) QuickHighlight(button, active);
            else button.SetResourceReference(BackgroundProperty, active ? "ConsoleChoice" : "ConsoleControl");
            button.SetResourceReference(BorderBrushProperty, active ? "ConsoleAccent" : "ConsoleEdge");
        }
    }

    void PaintAppearanceValues()
    {
        GlassDensityValue.Text = $"{GlassDensity}%";
        SceneLightValue.Text = $"{SceneLight}%";
        ConsoleGlowValue.Text = $"{appearance.Glow}%";
        ConsoleScaleValue.Text = $"{appearance.Scale}%";
        ConsoleSafeAreaValue.Text = appearance.SafeArea == 0 ? "Авто" : $"{appearance.SafeArea}%";
        ConsoleMotionButton.IsEnabled = !followOrbit;
        ConsoleMotionButton.Content = (followOrbit ? ConsoleMotion : appearance.Motion) ? "Анимации · вкл." : "Анимации · выкл.";
        ThemeSourceHint.Text = OrbitPalette.IsLight
            ? "Светлая тема, акцент и анимации из настроек Orbit. Своя палитра сохранена."
            : "Тёмная тема, акцент и анимации из настроек Orbit. Своя палитра сохранена.";
    }

    void SetHeroBitmap(BitmapSource? image)
    {
        if (ReferenceEquals(heroBitmap, image)) return;
        heroBitmap = image;
        if (appearance.Backdrop == GameConsoleBackdrop.Game) UpdateScene();
        if (!followOrbit && appearance.AccentSource == GameConsoleAccent.Cover) ApplyTheme();
    }

    // Only sample the immutable bitmap already in use. The accent never opens a desktop file.
    BitmapSource? AccentImage => followOrbit ? null : appearance.AccentSource switch
    {
        GameConsoleAccent.Cover => heroBitmap,
        GameConsoleAccent.Scene => SceneImage,
        _ => null
    };

    BitmapSource? SceneImage => GlassEnabled && sceneChoice == appearance.Backdrop
        ? (SceneArtwork.Background as ImageBrush)?.ImageSource as BitmapSource : null;
    Color? ImageTint(BitmapSource? image) =>
        image != null && coverAccents.TryGetValue(image, out var cached) ? cached.Color : null;

    void UpdateAccentCaption()
    {
        if (followOrbit || !appearanceOpen || appearance.AccentSource is not (GameConsoleAccent.Cover or GameConsoleAccent.Scene)) return;
        var image = AccentImage;
        CoverAccentCaption.Text = appearance.AccentSource == GameConsoleAccent.Scene && !GlassEnabled
            ? "На матовом фоне используется цвет темы."
            : image == null || !coverAccents.TryGetValue(image, out var sample) || sample.Color == null
                ? "Пока нет подходящего оттенка, используется цвет темы."
                : appearance.AccentSource == GameConsoleAccent.Cover ? "Цвет выбранной игры" :
                    "Цвет текущего фона · поменять фон можно в разделе «Тема и вид».";
    }

    async void ReadImageAccent()
    {
        if (libraryPaused || AccentImage is not { IsFrozen: true } image || coverAccents.TryGetValue(image, out _) ||
            !pendingCoverAccents.Add(image)) return;
        Color? result = null;
        try { result = await Task.Run(() => SampleCoverAccent(image)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException) { }
        pendingCoverAccents.Remove(image);
        if (closed) return;
        coverAccents.Add(image, new(result));
        if (!libraryPaused && ReferenceEquals(AccentImage, image)) ApplyTheme(animate: true);
    }

    internal static Color? SampleCoverAccent(BitmapSource image)
    {
        int side = Math.Max(image.PixelWidth, image.PixelHeight);
        if (side == 0) return null;
        double scale = Math.Min(1, 32d / side);
        BitmapSource bitmap = scale < 1 ? new TransformedBitmap(image, new ScaleTransform(scale, scale)) : image;
        var sample = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        int stride = sample.PixelWidth * 4;
        var pixels = new byte[sample.PixelHeight * stride];
        sample.CopyPixels(pixels, stride, 0);
        var buckets = new (double Weight, double R, double G, double B)[12];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] < 180) continue;
            Color color = Color.FromRgb(pixels[i + 2], pixels[i + 1], pixels[i]);
            var (h, s, v) = OrbitSession.ToHsv(color);
            if (s < .25 || v < .2) continue;
            double weight = s * s * v;
            ref var bucket = ref buckets[Math.Min(buckets.Length - 1, (int)(h / 30))];
            bucket.Weight += weight;
            bucket.R += weight * color.R;
            bucket.G += weight * color.G;
            bucket.B += weight * color.B;
        }
        var strongest = buckets.MaxBy(bucket => bucket.Weight);
        double total = strongest.Weight;
        if (total < 2) return null;
        var (hue, saturation, brightness) = OrbitSession.ToHsv(
            Color.FromRgb((byte)(strongest.R / total), (byte)(strongest.G / total), (byte)(strongest.B / total)));
        return OrbitSession.FromHsv(hue, Math.Clamp(saturation, .52, .86), Math.Clamp(brightness, .86, 1));
    }

    // The theme gallery and the live window use exactly the same contrast and glass adjustments.
    readonly record struct ThemeTones(Color Accent, Color Back, Color Panel, Color Control, Color Edge, Color Hover,
        Color Text, Color Muted, Color Ink, Color Editor, Color Glow, Color Focus, Color Danger, Color Tint);

    Color? CoverColor => ImageTint(heroBitmap);

    ThemeTones ResolveTones(GameConsoleTheme theme, GameConsolePaint paint, GameConsoleAccent source, string customHex, Color? cover)
    {
        bool deep = IsDeepTheme(theme);
        int density = paint.Density ?? (LiquidEnabled ? 65 : deep ? 82 : 64);
        var (accentHex, backHex, panelHex, controlHex, edgeHex, glowHex) = ConsoleColors(theme);
        Color original = ConsoleColor(accentHex);
        Color? seed = source switch
        {
            GameConsoleAccent.Cover => cover,
            GameConsoleAccent.Scene => ImageTint(SceneImage),
            GameConsoleAccent.Custom => Visuals.ReadThemeColor(customHex),
            _ => null
        };
        Color back = ConsoleColor(paint.Back ?? backHex);
        Color panel = ConsoleColor(paint.Panel ?? panelHex);
        bool lightPaper = OrbitPalette.Contrast(Colors.Black, panel) > OrbitPalette.Contrast(Colors.White, panel);
        Color Legible(Color value) => OrbitPalette.ReadableDataColor(value, panel, lightPaper);
        Color candidate = seed ?? original;
        Color accent = Legible(candidate);
        Color ink = OrbitPalette.Contrast(Colors.White, accent) > OrbitPalette.Contrast(Colors.Black, accent) ? Colors.White : Colors.Black;
        Color tint = Visuals.ReadThemeColor(paint.Glow) ?? seed ?? ConsoleColor(glowHex);
        Color glow = Visuals.ReadThemeColor(paint.Glow) ?? (deep ? tint : accent);
        Color hover = Blend(back, tint, seed.HasValue ? .23 : .54);
        Color edge = seed is { } custom ? Blend(ConsoleColor(edgeHex), custom, .11) : ConsoleColor(edgeHex);
        Color control = ConsoleColor(paint.Control ?? controlHex);
        Color editor = panel;
        Color text = Legible(ConsoleColor(paint.Text ?? "#F5F7FD"));
        Color muted = Legible(ConsoleColor(paint.Muted ?? "#BBC6D8"));
        Color danger = Legible(ConsoleColor("#FFBFC8"));
        Color ReadableSurface(Color requested)
        {
            for (int step = 0; step < 16; ++step)
            {
                var test = Blend(requested, editor, step / 16d);
                if (OrbitPalette.Contrast(test, text) >= 4.5 && OrbitPalette.Contrast(test, muted) >= 3)
                    return WithAlpha(test, requested.A);
            }
            return WithAlpha(editor, requested.A);
        }
        if (GlassEnabled)
        {
            panel = WithAlpha(panel, (byte)Math.Round(density * 2.55));
            control = WithAlpha(control, (byte)Math.Round(density * 2.45));
            edge = deep ? WithAlpha(Blend(edge, accent, .38), 121) : WithAlpha(Blend(accent, Colors.White, .62), 53);
            hover = WithAlpha(Blend(hover, accent, .20), 218);
        }
        edge = Visuals.ReadThemeColor(paint.Edge) ?? edge;
        hover = Visuals.ReadThemeColor(paint.Hover) ?? hover;
        if (paint.Panel != null || paint.Control != null || paint.Hover != null || paint.Text != null || paint.Muted != null)
        {
            control = ReadableSurface(control);
            hover = ReadableSurface(hover);
        }
        return new(accent, back, panel, control, edge, hover, text, muted, ink, editor, glow,
            Blend(accent, lightPaper ? Colors.Black : Colors.White, .44), danger, tint);
    }

    ThemeTones SharedTones()
    {
        // Keep the Orbit accent intact for filled controls. Small labels and focus rings
        // need separate contrast against the local surface, especially in light mode.
        static Color Tone(ThemeTone tone, string fallback) => OrbitPalette.Chrome(tone, fallback).Color;
        Color accent = OrbitPalette.Accent.Color;
        Color back = Tone(ThemeTone.Window, "#0F131C");
        Color editor = Tone(ThemeTone.Surface, "#181F2B");
        Color control = Tone(ThemeTone.Control, "#202A3A");
        Color ink = OrbitPalette.Contrast(Colors.White, accent) > OrbitPalette.Contrast(Colors.Black, accent)
            ? Colors.White : Colors.Black;
        Color glow = Tone(ThemeTone.Glow, "#3B5272");
        Color focus = OrbitPalette.ReadableDataColor(accent, editor, OrbitPalette.IsLight);
        byte alpha = GlassEnabled ? (byte)Math.Round(GlassDensity * 2.55) : (byte)255;
        return new(accent, back, WithAlpha(editor, alpha), WithAlpha(control, alpha),
            Tone(ThemeTone.Edge, "#36445B"), Tone(ThemeTone.Selected, "#344763"),
            Tone(ThemeTone.Text, "#F5F7FD"), Tone(ThemeTone.Muted, "#BBC6D8"), ink, editor, glow,
            focus, Tone(ThemeTone.Danger, "#FFBFC8"), Blend(back, glow, OrbitPalette.IsLight ? .28 : .52));
    }

    void ApplyTheme(bool animate = false)
    {
        var (accent, back, panel, control, edge, hover, text, muted, ink, editor, glow, focus, danger, tint) =
            followOrbit ? SharedTones() : ResolveTones(theme, paint, appearance.AccentSource, appearance.CustomAccent, CoverColor);
        var choice = Blend(hover, accent, .22);
        if (OrbitPalette.Contrast(choice, text) < 4.5) choice = hover;
        foreach (var (key, color) in new[]
        {
            ("Accent", accent), ("Back", back), ("Panel", panel), ("Control", control), ("Edge", edge),
            ("Hover", hover), ("Text", text), ("Muted", muted), ("Ink", ink), ("Editor", editor), ("Glow", glow),
            ("Focus", focus), ("Danger", danger), ("AccentText", followOrbit ? focus : accent), ("Choice", choice)
        })
            if (Resources["Console" + key] is not SolidColorBrush existing || existing.Color != color)
                Resources["Console" + key] = Frozen(new SolidColorBrush(color));
        Resources["ConsoleHero"] = Frozen(new LinearGradientBrush(Blend(back, tint, .51), back, 66));
        PaintShowcase(back, panel, control, accent, text, muted, hover, ink);
        SetDefaultCover(back, tint, accent);
        Resources["ConsoleWash"] = Frozen(new LinearGradientBrush(new GradientStopCollection
        {
            new(WithAlpha(back, 14), 0), new(WithAlpha(back, followOrbit && OrbitPalette.IsLight ? (byte)145 : (byte)82), .48),
            new(WithAlpha(back, 234), 1)
        }, new Point(.85, .09), new Point(.17, 1)));
        gameIsland?.RefreshPalette();
        RefreshQuickPalette();
        UpdatePaintSamples();
        RefreshThemeThumbs();
        PaintScene(back);
        ApplyAmbientLight(animate);
        UpdateAccentCaption();
        if (AccentImage != null) ReadImageAccent();
    }

    void ApplyAmbientLight(bool animate = false)
    {
        if (TryFindResource("ConsoleGlow") is not SolidColorBrush brush) return;
        byte alpha = (byte)Math.Round(appearance.Glow * .96);
        bool wasVisible = AmbientLight.Visibility == Visibility.Visible;
        AmbientLight.Visibility = alpha == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (alpha == 0) return;
        AmbientLight.Background = Frozen(new RadialGradientBrush(new GradientStopCollection
        {
            new(WithAlpha(brush.Color, alpha), 0), new(WithAlpha(brush.Color, (byte)(alpha / 3)), .38),
            new(WithAlpha(brush.Color, 0), 1)
        })
        {
            Center = new Point(.21, .03), GradientOrigin = new Point(.14, .02), RadiusX = .85, RadiusY = .90
        });
        if (animate && ConsoleMotion && IsConsoleForeground)
            transitions.Fade(AmbientLight, wasVisible ? .62 : 0, 220);
    }

    static Color ConsoleColor(string hex) => Visuals.ReadThemeColor(hex)!.Value;
    static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);
    static Color Blend(Color from, Color to, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * amount), (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount));

    static T Frozen<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }

    bool StartControllerColorEdit()
    {
        if (!appearanceOpen || Keyboard.FocusedElement is not OrbitSession.PaletteField field) return false;
        controllerPalette = controllerPalette == field ? null : field;
        ConsolePaletteHint.Text = controllerPalette is null ? "A · выбрать цвет" : "Крестовина · цвет     B · готово";
        return true;
    }

    bool EndControllerColorEdit()
    {
        if (controllerPalette is null) return false;
        controllerPalette = null;
        ConsolePaletteHint.Text = "A · выбрать цвет";
        return true;
    }

    bool AdjustAppearanceOnController(UIElement focused, int direction)
    {
        if (!appearanceOpen) return false;
        if (focused is Slider slider && direction is 4 or 8)
        {
            slider.Value = Math.Clamp(slider.Value + (direction == 4 ? -1 : 1) * slider.SmallChange,
                slider.Minimum, slider.Maximum);
            return true;
        }
        if (controllerPalette is not { } palette) return false;
        if (!ReferenceEquals(focused, palette)) { EndControllerColorEdit(); return false; }
        palette.Nudge(direction switch { 1 => Key.Up, 2 => Key.Down, 4 => Key.Left, 8 => Key.Right, _ => Key.None }, .045);
        return true;
    }
}
