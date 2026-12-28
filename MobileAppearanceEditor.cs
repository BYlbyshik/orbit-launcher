using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    string MobileWallpaperFolder => Path.Combine(MobileFolder, "Wallpapers");
    string? loadedWallpaper;
    MobileWallpaper? cachedWallpaper;

    MobileWallpaper? MobileWallpaperFor(MobileAppearance look)
    {
        if (look.Wallpaper != loadedWallpaper)
        {
            cachedWallpaper = look.Wallpaper is { } id ? MobileWallpaper.Read(MobileWallpaperFolder, id) : null;
            loadedWallpaper = look.Wallpaper;
        }
        return cachedWallpaper;
    }

    // Older profiles with a hand-picked phone palette stay independent until linked.
    bool PhoneFollowsTheme => settings.MobileFollowTheme ?? MatchesDefaultColors(MobileAppearance.Normalize(settings.MobileLook));

    static bool MatchesDefaultColors(MobileAppearance look) =>
        look.Background == MobileAppearance.Default.Background && look.Surface == MobileAppearance.Default.Surface &&
        look.Accent == MobileAppearance.Default.Accent;

    static MobileAppearance WithOrbitColors(MobileAppearance look) => look with
    {
        Background = Hex(Chrome(ThemeTone.Window, "#20263F").Color),
        Surface = Hex(Chrome(ThemeTone.Surface, "#2C3B55").Color),
        Accent = Hex(OrbitPalette.Accent.Color)
    };

    MobileAppearance PhoneLook()
    {
        var saved = MobileAppearance.Normalize(settings.MobileLook);
        return PhoneFollowsTheme ? WithOrbitColors(saved) : saved;
    }

    void EditMobileAppearance(bool landscapeFirst)
    {
        var original = MobileAppearance.Normalize(settings.MobileLook);
        var draft = original;
        bool linked = PhoneFollowsTheme;
        MobileAppearance ViewLook() => linked ? WithOrbitColors(draft) : draft;
        MobileWallpaper? image = MobileWallpaperFor(original);
        int scale = Math.Clamp(settings.MobileUiScale, 85, 125);
        Rect work = SystemParameters.WorkArea;
        bool wide = work.Width >= 860;
        var (dialog, body) = CreateEditor("Оформление телефона", Math.Min(wide ? 1060 : 610, work.Width - 36));
        dialog.MaxHeight = work.Height - 26;
        dialog.Content = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        var orientation = new MonitorPicker<bool>(new[] { (false, "Вертикальная"), (true, "Горизонтальная") }, landscapeFirst);
        body.Children.Add(orientation.Control);
        var stage = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        if (wide)
        {
            stage.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(61, GridUnitType.Star) });
            stage.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(39, GridUnitType.Star) });
        }
        else
        {
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        body.Children.Add(stage);
        var previewBoard = new MobileBoardPreview(Math.Clamp(work.Height - (wide ? 185 : 390), 270, 650));
        var controls = new StackPanel { Margin = wide ? new Thickness(16, 0, 0, 0) : new Thickness(0, 12, 0, 0) };
        if (wide) Grid.SetColumn(controls, 1); else Grid.SetRow(controls, 1);
        stage.Children.Add(previewBoard);
        stage.Children.Add(controls);
        var apps = PhonePreviewCatalog();
        var portrait = MobilePanelCell.Normalize(settings.MobilePortrait, apps.Keys);
        var landscape = MobilePanelCell.Normalize(settings.MobileLandscape, apps.Keys);
        var emptyPreview = new[]
        {
            new MobilePanelCell(Guid.NewGuid(), 2, 1, WidgetMetric.Cpu),
            new MobilePanelCell(Guid.NewGuid(), 1, 1, Status: MobileStatusWidget.Call),
            new MobilePanelCell(Guid.NewGuid(), 2, 1, Status: MobileStatusWidget.Aura),
            new MobilePanelCell(Guid.NewGuid(), 1, 1, WidgetMetric.Memory)
        };
        bool synchronizing = false;
        var repaints = new System.Collections.Generic.List<Action>();

        void Paint()
        {
            var cells = orientation.Value ? landscape : portrait;
            previewBoard.Render(orientation.Value, cells.Length != 0 ? cells : emptyPreview, apps, scale, ViewLook(), image?.Preview,
                orientation.Value ? settings.MobileLandscapeGrid : settings.MobilePortraitGrid);
            foreach (var update in repaints) update();
        }

        void ColorField(string label, Func<MobileAppearance, string> read, Func<MobileAppearance, string, MobileAppearance> change)
        {
            var strip = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            var patch = Panel(Brush(read(ViewLook())), 7, stroke: Line);
            patch.Width = 22;
            patch.Height = 22;
            patch.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(patch, Dock.Left);
            strip.Children.Add(patch);
            var text = Label(label, 12, Text, true);
            text.VerticalAlignment = VerticalAlignment.Center;
            strip.Children.Add(text);
            var button = Button(strip, () =>
            {
                if (PickThemeColor(label, read(ViewLook())) is not { } picked || ReadThemeColor(picked) is not Color color) return;
                draft = ViewLook();
                linked = false;
                draft = change(draft, $"#{color.R:X2}{color.G:X2}{color.B:X2}");
                Paint();
            }, Chrome(ThemeTone.Control, "#50476285"));
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Margin = new Thickness(0, 0, 0, 6);
            Describe(button, label);
            controls.Children.Add(button);
            repaints.Add(() => patch.Background = Brush(read(ViewLook())));
        }

        void Range(string label, int min, int max, int step, Func<int> read, Action<int> write)
        {
            var header = Label("", 12, Text);
            header.Margin = new Thickness(0, 7, 0, 1);
            controls.Children.Add(header);
            var slider = new Slider { Minimum = min, Maximum = max, TickFrequency = step, SmallChange = step,
                IsSnapToTickEnabled = true, IsMoveToPointEnabled = true };
            System.Windows.Automation.AutomationProperties.SetName(slider, label);
            slider.ValueChanged += (_, e) =>
            {
                if (synchronizing) return;
                write((int)e.NewValue);
                Paint();
            };
            controls.Children.Add(slider);
            repaints.Add(() =>
            {
                synchronizing = true;
                header.Text = $"{label} · {read()}%";
                slider.Value = read();
                synchronizing = false;
            });
        }

        var modeLabel = Label("", 13, Text, true);
        var mode = Button(modeLabel, () => { linked = !linked; Paint(); });
        mode.Margin = new Thickness(0, 0, 0, 8);
        mode.ToolTip = "При выборе своего цвета телефон перейдёт на отдельную палитру.";
        controls.Children.Add(mode);
        repaints.Add(() =>
        {
            modeLabel.Text = linked ? "Цвета Orbit  ✓" : "Своя палитра";
            modeLabel.Foreground = linked ? Dark : Text;
            mode.Background = linked ? Accent : Chrome(ThemeTone.Control, "#394B70");
            Describe(mode, modeLabel.Text);
        });
        var presets = new UniformGrid { Rows = 1, Margin = new Thickness(-3, 0, -3, 10) };
        controls.Children.Add(presets);
        foreach (var (theme, name) in new[] { (GameConsoleTheme.Crimson, "Рубин"),
                     (GameConsoleTheme.Violet, "Аметист"), (GameConsoleTheme.Obsidian, "Обсидиан") })
        {
            var sample = draft.WithTheme(theme);
            var stroke = Brush(sample.Accent);
            var chip = Button(Label(name, 12, stroke, true), () =>
            {
                linked = false;
                draft = draft.WithTheme(theme);
                Paint();
            }, Brush(sample.Surface), new Thickness(2, 9, 2, 9));
            chip.Background = Brush(sample.Surface);
            chip.Margin = new Thickness(3, 0, 3, 0);
            chip.ToolTip = "Изменить фон, панели и акцент, сохранив обои и размер";
            presets.Children.Add(chip);
            repaints.Add(() =>
            {
                bool selected = !linked && draft == draft.WithTheme(theme);
                chip.BorderBrush = selected ? stroke : Line;
                Describe(chip, selected ? name + " · выбрано" : name);
            });
        }
        ColorField("Цвет фона", look => look.Background, (look, value) => look with { Background = value });
        ColorField("Цвет панелей", look => look.Surface, (look, value) => look with { Surface = value });
        ColorField("Акцент и кнопки", look => look.Accent, (look, value) => look with { Accent = value });
        Range("Непрозрачность панелей", 45, 100, 5, () => draft.Opacity, value => draft = draft with { Opacity = value });
        Range("Затемнение обоев", 0, 85, 1, () => draft.Shade, value => draft = draft with { Shade = value });
        Range("Размер интерфейса", 85, 125, 5, () => scale, value => scale = value);
        var feedback = Label("", 11, Muted);
        feedback.TextWrapping = TextWrapping.Wrap;

        var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 4) };
        controls.Children.Add(buttons);
        var choose = Button(Label("Выбрать обои", 12), null, Chrome(ThemeTone.Control, "#50476285"));
        var remove = Button(Label("Убрать обои", 12), () =>
        {
            image = null;
            draft = draft with { Wallpaper = null };
            Paint();
        });
        var reset = Button(Label("По умолчанию", 12), () =>
        {
            linked = true;
            draft = MobileAppearance.Default;
            image = null;
            scale = 100;
            Paint();
        });
        var save = Button(Label("Применить", 12, Dark, true), () => dialog.DialogResult = true, Accent);
        save.IsDefault = true;
        foreach (var button in new[] { choose, remove, reset, save })
        {
            button.Margin = new Thickness(0, 0, 6, 5);
            buttons.Children.Add(button);
        }
        controls.Children.Add(feedback);
        repaints.Add(() => remove.IsEnabled = image is not null);
        choose.Click += async (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Обои телефона",
                Filter = "Изображения|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp",
                CheckFileExists = true
            };
            if (picker.ShowDialog(dialog) != true) return;
            choose.IsEnabled = save.IsEnabled = false;
            feedback.Text = "Готовим обои…";
            try
            {
                var loaded = await Task.Run(() => MobileWallpaper.Import(picker.FileName));
                if (!dialog.IsVisible) return;
                image = loaded;
                draft = draft with { Wallpaper = loaded.Id };
                feedback.Text = "";
                Paint();
            }
            catch (Exception ex) when (MobileWallpaper.ImageError(ex))
            {
                feedback.Text = "Не удалось открыть изображение. " + ex.Message;
            }
            finally
            {
                choose.IsEnabled = save.IsEnabled = true;
            }
        };
        BindMobilePreview(previewBoard, Paint);
        orientation.Changed += Paint;
        Paint();
        if (!ShowEditor(dialog, orientation.Control) || preview) return;

        int previousScale = settings.MobileUiScale;
        var previousMode = settings.MobileFollowTheme;
        try
        {
            if (image is { } wallpaper && wallpaper.Id != original.Wallpaper)
            {
                Directory.CreateDirectory(MobileWallpaperFolder);
                ChatIdentity.ReplaceFile(Path.Combine(MobileWallpaperFolder, wallpaper.Id + ".jpg"), wallpaper.Jpeg);
            }
            settings.MobileLook = draft;
            settings.MobileFollowTheme = linked;
            settings.MobileUiScale = scale;
            Catalog.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            settings.MobileLook = original;
            settings.MobileFollowTheme = previousMode;
            settings.MobileUiScale = previousScale;
            Report("Оформление телефона не сохранено. " + ex.Message);
            return;
        }
        loadedWallpaper = draft.Wallpaper;
        cachedWallpaper = image;
        if (original.Wallpaper is { } old && old != draft.Wallpaper)
        {
            try { File.Delete(Path.Combine(MobileWallpaperFolder, old + ".jpg")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        mobileHost?.UpdateAppearance(ViewLook(), image, scale);
    }
}
