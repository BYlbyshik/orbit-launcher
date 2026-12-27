using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

sealed record GameConsoleMeter(WidgetMetric Metric, WidgetView View = WidgetView.Number, string Source = "", bool Wide = false, bool Dial = false);
sealed record GameConsoleMeterLayout(GameConsoleMeter[] Cards, int IntervalSeconds = 2, int HistoryMinutes = 2)
{
    internal static GameConsoleMeterLayout Defaults(GameConsolePreset preset) => new(preset switch
    {
        GameConsolePreset.Minimal => new[] { new GameConsoleMeter(WidgetMetric.Cpu), new(WidgetMetric.Memory) },
        GameConsolePreset.Detailed => new[] { new GameConsoleMeter(WidgetMetric.Cpu, WidgetView.Bar), new(WidgetMetric.Gpu, WidgetView.Bar),
            new(WidgetMetric.Memory), new(WidgetMetric.DiskActive), new(WidgetMetric.Download) },
        _ => new[] { new GameConsoleMeter(WidgetMetric.Cpu, WidgetView.Bar, Dial: true),
            new(WidgetMetric.Gpu, WidgetView.Bar, Dial: true), new(WidgetMetric.Memory, WidgetView.Bar, Dial: true) }
    });

    internal GameConsoleMeterLayout Normalize()
    {
        var cards = (Cards ?? Array.Empty<GameConsoleMeter>()).Where(card =>
                card is not null && card.Metric != WidgetMetric.Default && Enum.IsDefined(card.Metric))
            .DistinctBy(card => card.Metric).Select(card => card with
            {
                View = Enum.IsDefined(card.View) ? card.View : WidgetView.Number,
                Dial = card.Dial && card.View == WidgetView.Bar,
                Source = (WidgetMetrics.IsDisk(card.Metric) || WidgetMetrics.IsNetwork(card.Metric)) &&
                    card.Source is { Length: <= 256 } source && !source.Any(char.IsControl) ? source : ""
            }).ToArray();
        return new(cards, Math.Clamp(IntervalSeconds, 1, 15), Math.Clamp(HistoryMinutes, 1, 10));
    }
}

class GameConsoleMeterSets
{
    public bool BackgroundCharts { get; set; }
    public Dictionary<GameConsolePreset, GameConsoleMeterLayout> Presets { get; set; } = new();

    internal GameConsoleMeterLayout Layout(GameConsolePreset preset) =>
        (Presets?.GetValueOrDefault(preset) ?? GameConsoleMeterLayout.Defaults(preset)).Normalize();

    internal Dictionary<GameConsolePreset, GameConsoleMeterLayout> CopyLayouts() =>
        Enum.GetValues<GameConsolePreset>().ToDictionary(preset => preset, Layout);
}

sealed class GameConsoleTelemetryOptions : GameConsoleMeterSets, System.Text.Json.Serialization.IJsonOnDeserialized
{
    public Dictionary<string, GameConsolePreset> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, GameConsoleMeterSets> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized()
    {
        Games = (Games ?? new()).DistinctBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        Profiles = (Profiles ?? new()).Where(p => p.Value is not null && Games.ContainsKey(p.Key))
            .DistinctBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
    }

    // Existing 3.0 assignments select a named shared preset until the first private edit.
    internal GameConsoleMeterSets For(string? key) =>
        key is not null && Profiles.TryGetValue(key, out var saved) ? saved : this;

    internal bool TryGamePreset(string? key, out GameConsolePreset preset)
    {
        preset = default;
        return key is not null && Games is not null && Games.TryGetValue(key, out preset) && Enum.IsDefined(preset);
    }
}

sealed partial class GameConsoleWindow
{
    enum MeterPicker { Cards, Add, Source }
    readonly GameConsoleTelemetryOptions telemetry;
    readonly DispatcherTimer sampler = new(DispatcherPriority.Background);
    GameConsoleMeterLayout? liveLayout;
    long firstMeterDeadline;
    bool liveBackground, sampling, meterEditorOpen, editingBackground, editingForGame;
    string? editingGame;
    GameConsolePreset editingPreset;
    sealed record MeterDraft(GameConsolePreset Selected, bool Background, Dictionary<GameConsolePreset, GameConsoleMeterLayout> Layouts);
    MeterDraft? otherDraft;
    GameConsolePreset SharedPreset => Enum.IsDefined(settings.GameConsolePreset) ? settings.GameConsolePreset : GameConsolePreset.Balanced;
    MeterPicker meterPicker;
    Dictionary<GameConsolePreset, GameConsoleMeterLayout> drafts = new();
    MeterReading[] readings = Array.Empty<MeterReading>();
    MeterReading[] runCharts = Array.Empty<MeterReading>();
    string? monitoredGame;

    sealed record MeterChoice(string Name, string Detail, WidgetMetric Metric = WidgetMetric.Default, string Source = "");
    sealed class MeterReading(GameConsoleMeter card, WidgetView view, WidgetMonitor monitor, GameConsoleMeterLayout schedule)
    {
        internal readonly int Interval = schedule.IntervalSeconds, Minutes = schedule.HistoryMinutes;
        internal readonly GameConsoleMeter Card = card;
        internal readonly WidgetView View = view;
        internal readonly WidgetMonitor Monitor = monitor;
        internal TextBlock? Value;
        internal ProgressBar? Bar;
        internal MeterDial? Dial;
        internal WidgetChart? Chart;
        internal bool OnPage = true;
        internal int Revision = -1;
    }

    static string PresetName(GameConsolePreset preset) => preset switch
    {
        GameConsolePreset.Minimal => "Минимум", GameConsolePreset.Detailed => "Подробно", _ => "Баланс"
    };

    static string ViewName(GameConsoleMeter card, bool background) => card.Dial && card.View == WidgetView.Bar
        ? "Кольцо" : VisibleView(card, background) switch
    {
        WidgetView.Bar => "Шкала", WidgetView.Chart => "График", _ => "Число"
    };

    static string MeterName(WidgetMetric metric) => metric switch
    {
        WidgetMetric.Cpu => "CPU", WidgetMetric.Gpu => "GPU", WidgetMetric.Memory => "ОЗУ",
        WidgetMetric.FreeMemory => "Свободная ОЗУ", WidgetMetric.DiskUsed => "Место на диске",
        WidgetMetric.DiskActive => "Активность диска", WidgetMetric.DiskRead => "Чтение с диска",
        WidgetMetric.DiskWrite => "Запись на диск", WidgetMetric.Download => "Сеть ↓", WidgetMetric.Upload => "Сеть ↑",
        _ => WidgetMetrics.Label(metric)
    };

    static string? ProfileKey(GameConsoleEntry? game) =>
        game?.Kind is GameConsoleKind.Steam or GameConsoleKind.Packs ? game.Key : null;

    string? SelectedProfileKey => ProfileKey(QuickWidgetsActive ? lensEntry : Library.SelectedItem as GameConsoleEntry);

    // A phone can start another game without changing the library selection. Keep the
    // running game's history when the user browses a different game or opens search.
    void SetMeterRun(GameConsoleEntry? game, bool force = false)
    {
        var key = ProfileKey(game);
        if (!force && monitoredGame == key) return;
        monitoredGame = key;
        var old = runCharts;
        runCharts = Array.Empty<MeterReading>();
        if (key is not null)
        {
            bool assigned = telemetry.TryGamePreset(key, out var selected);
            var scope = assigned ? telemetry.For(key) : telemetry;
            if (scope.BackgroundCharts)
            {
                var layout = scope.Layout(assigned ? selected : SharedPreset);
                runCharts = layout.Cards.Where(card => card.View == WidgetView.Chart)
                    .Select(card => MakeReading(card, layout, true, old.Concat(readings))).ToArray();
            }
        }
        ReleaseUnused(old);
        UpdateMeterActivity();
    }

    static MeterReading MakeReading(GameConsoleMeter card, GameConsoleMeterLayout layout, bool background,
        IEnumerable<MeterReading> available)
    {
        var monitor = available.FirstOrDefault(row => row.Card.Metric == card.Metric && row.Card.Source == card.Source &&
            row.Interval == layout.IntervalSeconds && row.Minutes == layout.HistoryMinutes)?.Monitor
            ?? new WidgetMonitor(new MenuWidget
            {
                Metric = card.Metric, Source = card.Source, IntervalSeconds = layout.IntervalSeconds, HistoryMinutes = layout.HistoryMinutes
            });
        return new MeterReading(card, VisibleView(card, background), monitor, layout);
    }

    void ReleaseUnused(IEnumerable<MeterReading> old)
    {
        var retained = readings.Concat(runCharts).Select(row => row.Monitor).ToHashSet();
        DisposeReadings(old.Where(row => !retained.Contains(row.Monitor)).DistinctBy(row => row.Monitor).ToArray());
    }

    void ApplyPreset()
    {
        bool assigned = telemetry.TryGamePreset(SelectedProfileKey, out var selected);
        var preset = assigned ? selected : SharedPreset;
        var scope = assigned ? telemetry.For(SelectedProfileKey) : telemetry;
        var next = scope.Layout(preset);
        selectedPresetName = PresetName(preset);
        UpdatePresetCaption();
        PresetButton.ToolTip = assigned ? "Показатели для выбранной игры" : "Настроить показатели";
        AutomationProperties.SetName(PresetButton, $"Настроить показатели · {PresetName(preset)}");
        if (liveLayout is { } current && liveBackground == scope.BackgroundCharts &&
            current.IntervalSeconds == next.IntervalSeconds && current.HistoryMinutes == next.HistoryMinutes &&
            current.Cards.SequenceEqual(next.Cards)) return;

        var old = readings;
        liveLayout = next;
        meterPage = 0;
        liveBackground = scope.BackgroundCharts;
        readings = next.Cards.Select(card => MakeReading(card, next, liveBackground, old.Concat(runCharts))).ToArray();
        ReleaseUnused(old);
        BuildMeterCards();
        FitMeterStrip();
        UpdateMeterActivity();
    }

    static WidgetView VisibleView(GameConsoleMeter card, bool background) =>
        card.View == WidgetView.Chart && !background ? WidgetView.Bar : card.View;

    // Opening the library briefly should not initialise Windows performance counters.
    // Continuous charts keep their own deadlines even when the library is hidden.
    long MeterDue(MeterReading row) => row.Monitor.NextSampleTime == 0 &&
        row.View != WidgetView.Chart ? firstMeterDeadline : row.Monitor.NextSampleTime;

    void UpdateMeterActivity()
    {
        sampler.Stop();
        if (closed || sampling) return;
        long due = SamplingRows().Select(MeterDue).DefaultIfEmpty(long.MaxValue).Min();
        if (due == long.MaxValue) return;
        sampler.Interval = TimeSpan.FromMilliseconds(Math.Max(1, due - Environment.TickCount64));
        sampler.Start();
    }

    bool ShouldSample(MeterReading row) => consoleActive && !metersHidden && row.OnPage ||
        !chartsPausedForRun && monitoredGame is null && liveBackground && row.View == WidgetView.Chart;

    IEnumerable<MeterReading> SamplingRows()
    {
        if (monitoredGame == null || chartsPausedForRun || runCharts.Length == 0) return readings.Where(ShouldSample);
        if (!consoleActive || metersHidden) return runCharts;
        return readings.Where(ShouldSample).Concat(runCharts).DistinctBy(row => row.Monitor);
    }

    async void Sample()
    {
        sampler.Stop();
        if (sampling || closed) return;
        var group = readings;
        long tick = Environment.TickCount64;
        var due = SamplingRows().Where(row => MeterDue(row) <= tick).ToArray();
        if (due.Length == 0) { UpdateMeterActivity(); return; }
        sampling = true;
        try
        {
            await Task.Run(() =>
            {
                long now = Environment.TickCount64;
                foreach (var reader in due) reader.Monitor.Sample(now);
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.IO.IOException) { }
        finally
        {
            sampling = false;
            UpdateMeterActivity();
        }
        if (!closed && consoleActive && !metersHidden && ReferenceEquals(readings, group)) RefreshMeters();
    }

    void ReleaseReadings()
    {
        var old = readings.Concat(runCharts).DistinctBy(row => row.Monitor).ToArray();
        readings = runCharts = Array.Empty<MeterReading>();
        DisposeReadings(old);
    }

    static void DisposeReadings(MeterReading[] old)
    {
        if (old.Length == 0) return;
        _ = Task.Run(() => { foreach (var row in old) row.Monitor.Dispose(); });
    }

    string selectedPresetName = "";

    int meterPage, meterPageCount = 1;

    void UpdatePresetCaption()
    {
        PresetCaption.Text = PresetButton.Width >= 188 ? $"Показатели · {selectedPresetName}" : "Показатели";
        PresetCaption.Visibility = PresetButton.Width < 100 ? Visibility.Collapsed : Visibility.Visible;
    }

    void NextMeterPage(object sender, RoutedEventArgs e) => MoveMeterPage(1);

    void ScrollMeterPages(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || meterPageCount <= 1) return;
        MoveMeterPage(e.Delta > 0 ? -1 : 1);
        e.Handled = true;
    }

    void MoveMeterPage(int delta)
    {
        meterPage = (meterPage + delta + meterPageCount) % meterPageCount;
        FitMeterStrip();
    }

    // Measure against the shell rather than the previous layout pass. Reserve a legible
    // minimum for every card before shrinking the optional widgets or paging the meters.
    void FitMeterStrip()
    {
        if (consoleTextScale <= 0) return;
        double width = Math.Floor((ActualWidth > 0 ? ActualWidth : Width) - ConsoleShell.Margin.Left - ConsoleShell.Margin.Right);
        if (QuickWidgetsActive) width = Math.Min(width, QuickLayer.MaxWidth);
        if (width <= 0) return;
        width = ArrangeShowcaseFooter(width);
        ClockWidthValue.Text = $"{appearance.ClockWidth}%";
        PhotoWidthValue.Text = $"{appearance.PhotoWidth}%";
        var widgets = Math.Min(consoleTextScale, 1.24);
        bool photo = BoardPhoto.Visibility == Visibility.Visible, clock = appearance.ShowClock;
        double photoMin = photo ? 84 : 0, clockMin = clock ? 96 : 0;
        double photoExtra = photo ? Math.Max(0, 181 * widgets * appearance.PhotoWidth / 100 - photoMin) : 0;
        double clockExtra = clock ? Math.Max(0, 148 * widgets * appearance.ClockWidth / 100 - clockMin) : 0;
        double fixedWidth = (photo ? photoMin + 8 : 0) + (clock ? clockMin + 8 : 0);
        double minUnit = Math.Ceiling(68 * Math.Max(1, consoleTextScale * .89));
        static double Weight(MeterReading row) => row.Card.Wide ? 1.55 : 1;
        double minCards = readings.Sum(row => Math.Ceiling(Weight(row) * minUnit) + 7);
        double spare = width - fixedWidth - minCards - 4;
        PresetButton.Width = width >= 1100 && spare >= 188 ? 188 : width >= 860 && spare >= 126 ? 126 : 44;
        UpdatePresetCaption();
        bool paging = spare < PresetButton.Width && readings.Length > 1;
        double room = width - PresetButton.Width - (paging ? 68 : 0) - 4;
        double portion = Math.Clamp((room - fixedWidth - minCards) / Math.Max(1, photoExtra + clockExtra), 0, 1);
        BoardPhoto.Width = photoMin + Math.Floor(photoExtra * portion);
        BoardClock.Width = clockMin + Math.Floor(clockExtra * portion);
        room -= fixedWidth + Math.Floor(photoExtra * portion) + Math.Floor(clockExtra * portion);
        int first = 0, last = readings.Length;
        meterPageCount = 1;
        if (paging)
        {
            var pages = new List<int> { 0 };
            double used = 0;
            for (int i = 0; i < readings.Length; i++)
            {
                double cost = Math.Ceiling(Weight(readings[i]) * minUnit) + 7;
                if (used > 0 && used + cost > room) { pages.Add(i); used = 0; }
                used += cost;
            }
            meterPageCount = pages.Count;
            meterPage = Math.Min(meterPage, meterPageCount - 1);
            first = pages[meterPage];
            last = meterPage + 1 < pages.Count ? pages[meterPage + 1] : readings.Length;
            MeterPageButton.Content = $"{meterPage + 1}/{meterPageCount}  ›";
            AutomationProperties.SetName(MeterPageButton, $"Следующие показатели. Страница {meterPage + 1} из {meterPageCount}");
        }
        else meterPage = 0;
        MeterPageButton.Visibility = meterPageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        double weight = 0;
        for (int i = first; i < last; i++) weight += Weight(readings[i]);
        double limit = QuickWidgetsActive ? (last - first >= 3 ? 392 : 252) * consoleTextScale : width;
        double unit = Math.Clamp((room - 7 * (last - first)) / Math.Max(1, weight), 1, limit);
        bool changed = false;
        for (int i = 0; i < readings.Length; i++)
        {
            var row = readings[i];
            bool visible = i >= first && i < last;
            changed |= visible != row.OnPage;
            row.OnPage = visible;
            var card = (Border)Metrics.Children[i];
            card.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible)
            {
                card.Width = Math.Floor(unit * Weight(row));
                card.Padding = card.Width >= 194 * consoleTextScale ? new Thickness(15, 3, 11, 3) : new Thickness(8, 3, 8, 3);
                FitDial(row, card.Width);
            }
        }
        if (changed) { UpdateMeterActivity(); RefreshMeters(); }
        else RefreshMeterPreview();
    }

    void RefreshMeterPreview()
    {
        if (!appearanceOpen || !widgetsTab) return;
        var first = readings.FirstOrDefault(row => row.OnPage);
        PreviewMeter.Visibility = first == null ? Visibility.Collapsed : Visibility.Visible;
        if (first == null) return;
        PreviewMeterLabel.Text = MeterName(first.Card.Metric);
        PreviewMeterValue.Text = first.Value?.Text ?? "—";
    }

    void BuildMeterCards()
    {
        Metrics.Children.Clear();
        foreach (var row in readings)
        {
            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            string label = !row.Card.Wide ? row.Card.Metric switch
            {
                WidgetMetric.FreeMemory => "Свободно ОЗУ", WidgetMetric.DiskUsed => "Место",
                WidgetMetric.DiskActive => "Диск", WidgetMetric.DiskRead => "Диск ↓",
                WidgetMetric.DiskWrite => "Диск ↑", _ => MeterName(row.Card.Metric)
            } : MeterName(row.Card.Metric);
            var title = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
            title.SetResourceReference(TextBlock.FontSizeProperty, "ConsoleMeterTitleSize");
            title.SetResourceReference(TextBlock.ForegroundProperty, "ConsoleMuted");
            content.Children.Add(title);
            var value = new TextBlock { Text = "—", FontWeight = FontWeights.SemiBold };
            value.SetResourceReference(TextBlock.FontSizeProperty, "ConsoleMeterValueSize");
            value.SetResourceReference(TextBlock.ForegroundProperty, "ConsoleText");
            content.Children.Add(new Viewbox
            {
                StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left,
                Child = value
            });
            row.Value = value;
            row.Bar = null;
            row.Dial = null;
            row.Chart = null;
            row.Revision = -1;
            if (row.View == WidgetView.Bar)
            {
                var bar = new ProgressBar { Height = 4, Margin = new Thickness(0, 5, 0, 1), Maximum = 1,
                    Focusable = false, IsHitTestVisible = false, BorderThickness = new Thickness(0) };
                bar.SetResourceReference(Control.ForegroundProperty, "ConsoleAccent");
                bar.SetResourceReference(Control.BackgroundProperty, "ConsoleControl");
                content.Children.Add(bar);
                row.Bar = bar;
            }
            else if (row.View == WidgetView.Chart)
            {
                var chart = new WidgetChart(row.Monitor, Brushes.LightSteelBlue)
                {
                    Margin = new Thickness(0, 3, 0, 1), Focusable = false, IsHitTestVisible = false
                };
                chart.SetResourceReference(WidgetChart.InkProperty, "ConsoleAccent");
                chart.SetResourceReference(HeightProperty, "ConsoleChartHeight");
                content.Children.Add(chart);
                row.Chart = chart;
            }

            FrameworkElement face = content;
            if (row.View == WidgetView.Bar && row.Card.Dial)
            {
                var layout = new Grid { VerticalAlignment = VerticalAlignment.Center };
                layout.ColumnDefinitions.Add(new ColumnDefinition());
                layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Dial = new MeterDial(row.Card.Metric);
                Grid.SetColumn(row.Dial, 1);
                layout.Children.Add(content);
                layout.Children.Add(row.Dial);
                face = layout;
            }
            var border = new Border
            {
                Child = face, CornerRadius = new CornerRadius(19),
                Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 0), BorderThickness = new Thickness(1)
            };
            border.SetResourceReference(Border.BackgroundProperty, "ConsoleDockSurface");
            border.SetResourceReference(Border.BorderBrushProperty, "ConsoleGlassEdge");

            border.SetResourceReference(HeightProperty, "ConsoleMeterHeight");
            border.ToolTip = WidgetMetrics.Label(row.Card.Metric) + (row.Card.Source.Length == 0 ? "" : $" · {row.Card.Source}");
            Metrics.Children.Add(border);
        }
        RefreshMeters();
    }

    void RefreshMeters()
    {
        foreach (var row in readings)
        {
            var monitor = row.Monitor;
            if (!row.OnPage || row.Revision == monitor.Revision || row.Value is not { } value) continue;
            row.Revision = monitor.Revision;
            value.Text = monitor.Value is { } number
                ? $"{number.ToString(WidgetMetrics.IsPercent(monitor.Metric) ? "0" : "0.##", CultureInfo.CurrentCulture)} {WidgetMetrics.Unit(monitor.Metric)}"
                : "—";
            if (row.Bar is { } bar)
            {
                double? sample = monitor.Value is double raw && monitor.Scale > 0
                    ? Math.Clamp(raw / monitor.Scale, 0, 1) : null;
                bar.Value = sample ?? 0;
                row.Dial?.ShowLevel(sample, transitions, ConsoleMotion && IsConsoleForeground && !metersHidden);
            }
            row.Chart?.InvalidateVisual();
        }
        RefreshMeterPreview();
    }

    void OpenMeterEditor(object sender, RoutedEventArgs e)
    {
        if (appearanceOpen || runEditorOpen) return;
        if (meterEditorOpen) { CloseMeterEditor(); return; }
        var profileKey = SelectedProfileKey;
        LeaveQuickFor(QuickDestination.Meters);
        CloseQueue(returnFocus: false);
        CloseChatPanel(returnFocus: false);
        editingGame = profileKey;
        editingForGame = telemetry.TryGamePreset(editingGame, out editingPreset);
        if (!editingForGame) editingPreset = SharedPreset;
        var scope = editingForGame ? telemetry.For(editingGame) : telemetry;
        drafts = scope.CopyLayouts();
        editingBackground = scope.BackgroundCharts;
        otherDraft = null;
        meterPicker = MeterPicker.Cards;
        meterEditorOpen = true;
        RunProfileButton.IsEnabled = false;
        LibraryCard.Visibility = Visibility.Collapsed;
        MeterEditor.Visibility = Visibility.Visible;
        QueueButton.IsEnabled = false;
        ChatButton.IsEnabled = false;
        ThemeButton.IsEnabled = false;
        FitLayout();
        PaintMeterEditor();
        MeterDoneButton.Focus();
    }

    void CancelMeterEditor(object sender, RoutedEventArgs e) => CloseMeterEditor();

    void CloseMeterEditor(bool focus = true)
    {
        if (!meterEditorOpen) return;
        meterEditorOpen = false;
        RunProfileButton.IsEnabled = true;
        MeterEditor.Visibility = Visibility.Collapsed;
        LibraryCard.Visibility = Visibility.Visible;
        QueueButton.IsEnabled = true;
        ChatButton.IsEnabled = true;
        ThemeButton.IsEnabled = true;
        FitLayout();
        if (!ReturnToQuick(QuickDestination.Meters, focus) && focus) PresetButton.Focus();
    }

    bool BackFromMeterEditor()
    {
        if (!meterEditorOpen) return false;
        if (meterPicker == MeterPicker.Cards) CloseMeterEditor();
        else SetMeterPicker(MeterPicker.Cards);
        return true;
    }

    void PaintMeterEditor(int index = 0)
    {
        var layout = drafts[editingPreset];
        var card = index >= 0 && index < layout.Cards.Length ? layout.Cards[index] : null;
        PresetChoiceButton.Content = PresetName(editingPreset);
        IntervalChoiceButton.Content = $"Опрос · {layout.IntervalSeconds} с";
        HistoryToggleButton.Content = editingBackground ? "Графики в фоне · вкл." : "Графики в фоне · выкл.";
        HistoryLengthButton.Content = $"История · {layout.HistoryMinutes} мин";
        HistoryLengthButton.IsEnabled = editingBackground;
        ScopeButton.IsEnabled = editingGame is not null;
        ScopeButton.Content = editingForGame ? "Для игры" : "Общий набор";
        UpdateMeterEditorActions(card is not null, index, layout.Cards.Length);

        MeterEditorList.ItemsSource = meterPicker switch
        {
            MeterPicker.Add => Enum.GetValues<WidgetMetric>().Where(metric => metric != WidgetMetric.Default &&
                !layout.Cards.Any(existing => existing.Metric == metric))
                .Select(metric => new MeterChoice(WidgetMetrics.Label(metric), "", metric)).ToArray(),
            MeterPicker.Source when card is not null => WidgetMetrics.Sources(card.Metric)
                .Select(source => new MeterChoice(source.Title, "", card.Metric, source.Id)).ToArray(),
            _ => layout.Cards.Select(item => new MeterChoice(MeterName(item.Metric),
                ViewName(item, editingBackground) + (item.Wide ? " · широкая" : "") +
                (item.Source.Length == 0 ? "" : " · свой источник"), item.Metric)).ToArray()
        };
        MeterEditorList.SelectedIndex = MeterEditorList.Items.Count == 0 ? -1 :
            meterPicker == MeterPicker.Cards ? Math.Clamp(index, 0, MeterEditorList.Items.Count - 1) : 0;
        PaintMeterEditorSelection();
    }

    void UpdateMeterEditorActions(bool selected, int index, int count)
    {
        bool cards = meterPicker == MeterPicker.Cards;
        MeterPresetOptions.Visibility = cards ? Visibility.Visible : Visibility.Collapsed;
        MeterPickReturn.Visibility = cards ? Visibility.Collapsed : Visibility.Visible;
        MeterArrangement.Visibility = cards ? Visibility.Visible : Visibility.Collapsed;
        MeterStyleOptions.Visibility = cards ? Visibility.Visible : Visibility.Collapsed;
        MeterListTitle.Text = meterPicker switch
        {
            MeterPicker.Add => "Добавить показатель", MeterPicker.Source => "Выбрать источник", _ =>
                editingForGame && Library.SelectedItem is GameConsoleEntry entry ? $"Только для игры · {entry.Name}" : "Общие показатели"
        };
        MeterDoneButton.IsEnabled = cards;
        MeterUpButton.IsEnabled = selected && index > 0;
        MeterDownButton.IsEnabled = selected && index < count - 1;
        MeterRemoveButton.IsEnabled = selected;
        MeterAddButton.IsEnabled = count < Enum.GetValues<WidgetMetric>().Length - 1;
    }

    void PaintMeterEditorSelection()
    {
        if (!meterEditorOpen || meterPicker != MeterPicker.Cards) return;
        var cards = drafts[editingPreset].Cards;
        int index = MeterEditorList.SelectedIndex;
        var card = index >= 0 && index < cards.Length ? cards[index] : null;
        UpdateMeterEditorActions(card is not null, index, cards.Length);
        MeterViewButton.Content = card is null ? "Вид" : $"Вид · {ViewName(card, editingBackground)}";
        MeterViewButton.IsEnabled = card is not null;
        MeterWidthButton.Content = card?.Wide == true ? "Широкая" : "Компактная";
        MeterWidthButton.IsEnabled = card is not null;
        MeterSourceButton.IsEnabled = card is not null && (WidgetMetrics.IsDisk(card.Metric) || WidgetMetrics.IsNetwork(card.Metric));
    }

    int sourceRow;

    void SetMeterPicker(MeterPicker picker)
    {
        if (!meterEditorOpen) return;
        if (meterPicker == MeterPicker.Cards) sourceRow = MeterEditorList.SelectedIndex;
        meterPicker = picker;
        PaintMeterEditor(picker is MeterPicker.Source or MeterPicker.Cards ? sourceRow : 0);
        FocusMeterList();
    }

    void FocusMeterList()
    {
        if (MeterEditorList.SelectedItem is not { } item) return;
        MeterEditorList.ScrollIntoView(item);
        MeterEditorList.UpdateLayout();
        if (MeterEditorList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row) row.Focus();
    }

    void ChooseMeter()
    {
        if (MeterEditorList.SelectedItem is not MeterChoice choice || meterPicker == MeterPicker.Cards) return;
        var layout = drafts[editingPreset];
        var cards = layout.Cards.ToList();
        if (meterPicker == MeterPicker.Add)
        {
            if (cards.Any(card => card.Metric == choice.Metric)) return;
            cards.Add(new GameConsoleMeter(choice.Metric));
            sourceRow = cards.Count - 1;
        }
        else
        {
            if (sourceRow < 0 || sourceRow >= cards.Count) return;
            cards[sourceRow] = cards[sourceRow] with { Source = choice.Source };
        }
        drafts[editingPreset] = layout with { Cards = cards.ToArray() };
        SetMeterPicker(MeterPicker.Cards);
    }

    void MeterListSelectionChanged(object sender, SelectionChangedEventArgs e) => PaintMeterEditorSelection();

    void MeterListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter) || meterPicker == MeterPicker.Cards) return;
        e.Handled = true;
        if (!e.IsRepeat) ChooseMeter();
    }

    void MeterListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject origin &&
            ItemsControl.ContainerFromElement(MeterEditorList, origin) is ListBoxItem) ChooseMeter();
    }

    void AddMeter(object sender, RoutedEventArgs e) => SetMeterPicker(MeterPicker.Add);
    void PickMeterSource(object sender, RoutedEventArgs e) => SetMeterPicker(MeterPicker.Source);
    void AcceptMeterPicker(object sender, RoutedEventArgs e) => ChooseMeter();
    void BackMeterPicker(object sender, RoutedEventArgs e) => SetMeterPicker(MeterPicker.Cards);
    void RemoveMeter(object sender, RoutedEventArgs e) => EditMeter(null);
    void ChangeMeterWidth(object sender, RoutedEventArgs e) => EditMeter(card => card with { Wide = !card.Wide });
    void ChangeMeterView(object sender, RoutedEventArgs e) => EditMeter(card => NextMeterView(card, editingBackground));

    void EditMeter(Func<GameConsoleMeter, GameConsoleMeter>? change)
    {
        var layout = drafts[editingPreset];
        int index = MeterEditorList.SelectedIndex;
        if (index < 0 || index >= layout.Cards.Length) return;
        var cards = layout.Cards.ToList();
        if (change is null) cards.RemoveAt(index); else cards[index] = change(cards[index]);
        drafts[editingPreset] = layout with { Cards = cards.ToArray() };
        PaintMeterEditor(index);
    }

    void MoveMeterUp(object sender, RoutedEventArgs e) => MoveMeter(-1);
    void MoveMeterDown(object sender, RoutedEventArgs e) => MoveMeter(1);

    void MoveMeter(int offset)
    {
        var layout = drafts[editingPreset];
        int index = MeterEditorList.SelectedIndex;
        int destination = index + offset;
        if (index < 0 || index >= layout.Cards.Length || destination < 0 || destination >= layout.Cards.Length) return;
        var cards = layout.Cards.ToArray();
        (cards[index], cards[destination]) = (cards[destination], cards[index]);
        drafts[editingPreset] = layout with { Cards = cards };
        PaintMeterEditor(destination);
    }

    void CycleMeterPreset(object sender, RoutedEventArgs e)
    {
        editingPreset = (GameConsolePreset)(((int)editingPreset + 1) % 3);
        meterPicker = MeterPicker.Cards;
        PaintMeterEditor();
    }

    void CycleMeterInterval(object sender, RoutedEventArgs e)
    {
        var layout = drafts[editingPreset];
        int interval = layout.IntervalSeconds switch { 1 => 2, 2 => 5, 5 => 10, _ => 1 };
        drafts[editingPreset] = layout with { IntervalSeconds = interval };
        PaintMeterEditor(MeterEditorList.SelectedIndex);
    }

    void CycleHistoryLength(object sender, RoutedEventArgs e)
    {
        var layout = drafts[editingPreset];
        int minutes = layout.HistoryMinutes switch { 1 => 2, 2 => 5, 5 => 10, _ => 1 };
        drafts[editingPreset] = layout with { HistoryMinutes = minutes };
        PaintMeterEditor(MeterEditorList.SelectedIndex);
    }

    void ToggleBackgroundHistory(object sender, RoutedEventArgs e)
    {
        editingBackground = !editingBackground;
        PaintMeterEditor(MeterEditorList.SelectedIndex);
    }

    void TogglePresetScope(object sender, RoutedEventArgs e)
    {
        if (editingGame is null) return;
        var previous = new MeterDraft(editingPreset, editingBackground, drafts);
        var next = otherDraft ?? (editingForGame
            ? new MeterDraft(SharedPreset, telemetry.BackgroundCharts, telemetry.CopyLayouts())
            : new MeterDraft(editingPreset, editingBackground, drafts.ToDictionary(d => d.Key, d => d.Value.Normalize())));
        otherDraft = previous;
        editingForGame = !editingForGame;
        (editingPreset, editingBackground, drafts) = (next.Selected, next.Background, next.Layouts);
        PaintMeterEditor();
    }

    void ResetMeterPreset(object sender, RoutedEventArgs e)
    {
        drafts[editingPreset] = GameConsoleMeterLayout.Defaults(editingPreset);
        PaintMeterEditor();
    }

    void CommitMeterPreset(object sender, RoutedEventArgs e)
    {
        if (!meterEditorOpen || meterPicker != MeterPicker.Cards) return;
        var layouts = drafts.ToDictionary(draft => draft.Key, draft => draft.Value.Normalize());
        if (editingForGame && editingGame is { } key)
        {
            telemetry.Profiles[key] = new GameConsoleMeterSets { BackgroundCharts = editingBackground, Presets = layouts };
            telemetry.Games[key] = editingPreset;
        }
        else
        {
            telemetry.BackgroundCharts = editingBackground;
            telemetry.Presets = layouts;
            settings.GameConsolePreset = editingPreset;
            if (editingGame is not null)
            {
                telemetry.Games.Remove(editingGame);
                telemetry.Profiles.Remove(editingGame);
            }
        }
        save();
        SetMeterRun(monitoringEntry, force: true);
        ApplyPreset();
        CloseMeterEditor();
    }
}
