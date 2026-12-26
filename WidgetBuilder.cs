using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    readonly Dictionary<MenuWidget, WidgetMonitor> monitors = new();
    readonly Dictionary<FrameworkElement, MenuWidget> monitorViews = new();
    readonly Dictionary<FrameworkElement, Action> visibleWidgetUpdates = new();
    bool widgetSchedulePending;

    void WatchWidgetActivity(FrameworkElement card, Action refresh)
    {
        void Update(bool shown)
        {
            bool changed = shown && !exiting
                ? visibleWidgetUpdates.TryAdd(card, refresh)
                : visibleWidgetUpdates.Remove(card);
            if (!changed || exiting || !desktopReady || widgetSchedulePending) return;

            // Rebuilding a page may detach and attach a whole shelf in one layout pass.
            widgetSchedulePending = true;
            app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                widgetSchedulePending = false;
                if (!exiting && desktopReady) ScheduleWidgetTimer(DesktopWorkPaused);
            });
        }
        card.Loaded += (_, _) => Update(card.IsVisible);
        card.IsVisibleChanged += (_, _) => Update(card.IsLoaded && card.IsVisible);
        card.Unloaded += (_, _) => Update(false);
    }

    WidgetMonitor MonitorFor(MenuWidget widget)
    {
        if (!monitors.TryGetValue(widget, out var state)) monitors.Add(widget, state = new WidgetMonitor(widget));
        return state;
    }

    bool samplingWidgets;
    bool WidgetChartsEnabled => settings.ContinuousMonitoring || documentationPreview;

    IEnumerable<MenuWidget> ConfiguredMonitors() =>
        settings.FavoriteWidgets.Concat(settings.Sections.SelectMany(section => section.Widgets))
            .Concat(settings.DesktopMenuWidgets.Select(entry => entry.Widget)).Concat(settings.IslandWidgets)
            .Where(WidgetMetrics.IsMonitor);

    void ScheduleWidgetTimer(bool paused)
    {
        widgetTimer.Stop();
        if (exiting) return;
        long delay = 1000;
        if (paused || visibleWidgetUpdates.Count == 0)
        {
            if (!WidgetChartsEnabled || GamePausesCharts || samplingWidgets) return;
            // Hidden surfaces wake only for the next requested continuous chart.
            long due = long.MaxValue;
            foreach (var widget in ConfiguredMonitors())
            {
                if (widget.View != WidgetView.Chart) continue;
                due = Math.Min(due, MonitorFor(widget).NextSampleTime);
            }
            if (due == long.MaxValue) return;
            delay = Math.Max(1, due - Environment.TickCount64);
        }
        widgetTimer.Interval = TimeSpan.FromMilliseconds(delay);
        widgetTimer.Start();
    }

    WidgetView VisibleMonitorView(WidgetView view) =>
        view == WidgetView.Chart && !WidgetChartsEnabled ? WidgetView.Bar : view;

    void ChangeMonitoringMode()
    {
        settings.ContinuousMonitoring = !settings.ContinuousMonitoring;
        ScheduleWidgetTimer(DesktopWorkPaused);
        if (!preview) desktop.Refresh();
        island?.RebuildTabs();
        SampleWidgets();
    }

    async void SampleWidgets()
    {
        if (DesktopWorkPaused || visibleWidgetUpdates.Count == 0) widgetTimer.Stop();
        if (samplingWidgets || exiting || DesktopWorkPaused && (GamePausesCharts || !WidgetChartsEnabled)) return;
        samplingWidgets = true;
        try
        {
            if (monitors.Count == 0 && !WidgetChartsEnabled)
            {
                RefreshWidgetViews();
                return;
            }

            var configured = ConfiguredMonitors().ToHashSet();
            var removed = monitors.Keys.Where(widget => !configured.Contains(widget)).ToArray();
            var retired = removed.Select(widget => monitors[widget]).ToArray();
            foreach (var widget in removed) monitors.Remove(widget);

            long now = Environment.TickCount64;
            var visible = DesktopWorkPaused ? Enumerable.Empty<MenuWidget>() :
                monitorViews.Where(view => view.Key.IsVisible).Select(view => view.Value).Where(configured.Contains);
            if (GamePausesCharts && WidgetChartsEnabled) visible = visible.Where(widget => widget.View != WidgetView.Chart);
            var background = WidgetChartsEnabled && !GamePausesCharts ? configured.Where(widget => widget.View == WidgetView.Chart) :
                Enumerable.Empty<MenuWidget>();
            var active = visible.Union(background).Select(MonitorFor).Where(state => state.IsDue(now)).ToArray();
            if (active.Length == 0 && retired.Length == 0)
            {
                if (!DesktopWorkPaused) RefreshWidgetViews();
                return;
            }
            await System.Threading.Tasks.Task.Run(() =>
            {
                foreach (var state in retired) state.Dispose();
                long sampleTime = Environment.TickCount64;
                foreach (var state in active) state.Sample(sampleTime);
            });
            if (launcher.Dispatcher.HasShutdownStarted) return;
            await launcher.Dispatcher.InvokeAsync(() =>
            {
                if (exiting || DesktopWorkPaused) return;
                RefreshWidgetViews();
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (exiting || launcher.Dispatcher.HasShutdownStarted) { }
        finally
        {
            samplingWidgets = false;
            if (desktopReady && (DesktopWorkPaused || visibleWidgetUpdates.Count == 0))
                ScheduleWidgetTimer(DesktopWorkPaused);
        }
    }

    void RefreshWidgetViews()
    {
        foreach (var refresh in visibleWidgetUpdates.Values.ToArray()) refresh();
    }

    string DisplayWidgetTitle(MenuWidget widget) => !string.IsNullOrWhiteSpace(widget.Title) &&
        !(widget.Kind == MenuWidgetKind.GitHub && widget.Title.StartsWith("GitHub · ", StringComparison.Ordinal)) ? widget.Title :
        WidgetMetrics.IsMonitor(widget) ? WidgetMetrics.Label(WidgetMetrics.Resolve(widget)) : WidgetTitle(widget.Kind);

    Brush MonitorColor(MenuWidget widget)
    {
        if (widget.Color.Length > 0)
        {
            try { return Chrome(ThemeTone.Data, widget.Color); }
            catch (FormatException) { }
        }
        return Accent;
    }

    FrameworkElement MonitoringBody(MenuWidget widget, WidgetMonitor state, out Action refresh, double? chartHeight = null)
    {
        var ink = MonitorColor(widget);
        var values = new StackPanel();
        var primary = Label("—", 22, ink, true);
        primary.TextTrimming = TextTrimming.CharacterEllipsis;
        values.Children.Add(primary);
        var secondary = Label("", 12, Muted);
        secondary.TextWrapping = TextWrapping.Wrap;
        var axis = Label("", 10.5, Muted);
        axis.TextTrimming = TextTrimming.CharacterEllipsis;
        WidgetChart? chart = null;
        Grid? scaleBar = null;
        var mode = VisibleMonitorView(widget.View);
        if (mode == WidgetView.Chart)
        {
            chart = new WidgetChart(state, ink) { Height = chartHeight ?? 50 };
            values.Children.Add(chart);
            values.Children.Add(axis);
        }
        else if (mode == WidgetView.Bar)
        {
            var meter = Panel(Chrome(ThemeTone.Inset, "#427687A7"), 4);
            meter.Height = 6;
            meter.Margin = new Thickness(0, 9, 0, 7);
            scaleBar = new Grid();
            scaleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) });
            scaleBar.ColumnDefinitions.Add(new ColumnDefinition());
            scaleBar.Children.Add(Panel(ink, 4));
            meter.Child = scaleBar;
            values.Children.Add(meter);
        }
        values.Children.Add(secondary);

        int revision = -1;
        refresh = () =>
        {
            if (state.Revision == revision) return;
            revision = state.Revision;
            string unit = WidgetMetrics.Unit(state.Metric);
            if (documentationPreview) unit = unit.Replace("Мбит/с", "Mb/s").Replace("МБ/с", "MB/s").Replace("ГиБ", "GiB");
            primary.Text = state.Value is double amount
                ? $"{amount.ToString(unit == "%" ? "0" : "0.##", CultureInfo.CurrentCulture)} {unit}" : "—";
            secondary.Text = state.SourceLabel +
                (state.Value is null ? (state.SourceLabel.Length > 0 ? " · нет замера" : "Нет замера") : "");
            if (chart is not null)
            {
                string displayUnit = documentationPreview ? unit.Replace("Мбит/с", "Mb/s").Replace("МБ/с", "MB/s").Replace("ГиБ", "GiB") : unit;
                axis.Text = $"{Math.Clamp(widget.HistoryMinutes, 1, 10)} {Ui("мин", "min")} · 0–{state.Scale:0.##} {displayUnit}";
                chart.InvalidateVisual();
            }
            if (scaleBar is not null)
            {
                double fraction = Math.Clamp(state.Value.GetValueOrDefault() / state.Scale, 0, 1);
                scaleBar.ColumnDefinitions[0].Width = new GridLength(fraction, GridUnitType.Star);
                scaleBar.ColumnDefinitions[1].Width = new GridLength(1 - fraction, GridUnitType.Star);
            }
        };
        return values;
    }

    MenuWidget? EditMonitor(MenuWidget source)
    {
        var (dialog, body) = CreateEditor("Конструктор виджета", 584);
        dialog.MaxHeight = Math.Max(280, SystemParameters.WorkArea.Height - 36);
        dialog.Content = null;
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        dialog.Content = scroll;

        var title = Input(out var titleField, "Название виджета", Accent, source.Title);
        titleField.MaxLength = 42;
        body.Children.Add(title);

        var fields = new UniformGrid { Columns = 2, Margin = new Thickness(0, 13, 0, 3) };
        body.Children.Add(fields);
        var metrics = Enum.GetValues<WidgetMetric>().Where(metric => metric != WidgetMetric.Default)
            .Select(metric => (metric, WidgetMetrics.Label(metric))).ToArray();
        var kind = new MonitorPicker<WidgetMetric>(metrics, WidgetMetrics.Resolve(source));
        var origin = new MonitorPicker<string>(WidgetMetrics.Sources(kind.Value), source.Source, retainMissing: true);
        var formats = new List<(WidgetView, string)> { (WidgetView.Number, "Число"), (WidgetView.Bar, "Шкала") };
        if (WidgetChartsEnabled) formats.Add((WidgetView.Chart, "График"));
        var view = new MonitorPicker<WidgetView>(formats, VisibleMonitorView(source.View));
        var interval = new MonitorPicker<int>(new[] { 1, 2, 5, 10, 30 }.Select(seconds => (seconds, $"{seconds} с")),
            Math.Clamp(source.IntervalSeconds, 1, 30));
        var history = new MonitorPicker<int>(new[] { 1, 2, 5, 10 }.Select(minutes => (minutes, $"{minutes} мин")),
            Math.Clamp(source.HistoryMinutes, 1, 10));
        var color = new MonitorPicker<string>(new[]
        {
            ("", "Акцент Orbit"), ("#95DCFF", "Голубой"), ("#CCBAFF", "Сиреневый"), ("#FEC09C", "Персиковый"), ("#A8EDBD", "Зелёный")
        }, source.Color);

        void Field(string name, FrameworkElement control)
        {
            var column = new StackPanel { Margin = new Thickness(0, 0, 8, 8) };
            var label = Label(name, 12, Muted, true);
            label.Margin = new Thickness(0, 0, 0, 3);
            column.Children.Add(label);
            column.Children.Add(control);
            fields.Children.Add(column);
        }

        Field("Показатель", kind.Control);
        Field("Источник", origin.Control);
        Field("Вид", view.Control);
        Field("Обновление", interval.Control);
        if (WidgetChartsEnabled) Field("История графика", history.Control);
        Field("Цвет", color.Control);
        var limitInput = Input(out var limitField, "Пусто — автоматически", Accent, source.ScaleMaximum?.ToString(CultureInfo.CurrentCulture) ?? "");
        limitInput.Height = 40;
        limitField.MaxLength = 12;
        Field("Верхняя граница шкалы", limitInput);
        var range = Label("", 11.5, Muted);
        range.TextWrapping = TextWrapping.Wrap;
        range.Margin = new Thickness(0, 2, 0, 9);
        body.Children.Add(range);
        if (!WidgetChartsEnabled)
        {
            var tip = Label("График доступен при постоянном мониторинге в настройках системы.", 11.5, Muted);
            tip.TextWrapping = TextWrapping.Wrap;
            tip.Margin = new Thickness(0, 0, 0, 9);
            body.Children.Add(tip);
        }

        var previewCard = Panel(Chrome(ThemeTone.Surface, "#B42A3958"), 15, new Thickness(13), Chrome(ThemeTone.Edge, "#7088AB"));
        var previewStack = new StackPanel();
        previewCard.Child = previewStack;
        body.Children.Add(previewCard);
        var previewTitle = Label("", 13, Text, true);
        previewTitle.Margin = new Thickness(0, 0, 0, 6);
        previewStack.Children.Add(previewTitle);
        var previewContent = new ContentControl();
        previewStack.Children.Add(previewContent);

        bool TryLimit(out double? limit)
        {
            limit = null;
            if (view.Value == WidgetView.Number || WidgetMetrics.IsPercent(kind.Value) || string.IsNullOrWhiteSpace(limitField.Text))
                return true;
            if ((!double.TryParse(limitField.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double amount) &&
                !double.TryParse(limitField.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out amount)) ||
                !double.IsFinite(amount) || amount <= 0 || amount > 1_000_000_000) return false;
            limit = amount;
            return true;
        }

        MenuWidget Draft(double? limit) => new()
        {
            Kind = WidgetMetrics.IsDisk(kind.Value) ? MenuWidgetKind.Storage :
                WidgetMetrics.IsNetwork(kind.Value) ? MenuWidgetKind.Network : MenuWidgetKind.System,
            Id = source.Id, Columns = source.Columns, Rows = source.Rows, InAppGrid = source.InAppGrid,
            Title = titleField.Text.Trim(),
            Metric = kind.Value, View = view.Value, Source = origin.Value, Color = color.Value,
            IntervalSeconds = interval.Value, HistoryMinutes = history.Value, ScaleMaximum = limit
        };

        WidgetMonitor? sample = null;
        Action? refresh = null;
        void RebuildPreview()
        {
            history.Control.IsEnabled = view.Value == WidgetView.Chart;
            limitInput.IsEnabled = view.Value != WidgetView.Number && !WidgetMetrics.IsPercent(kind.Value);
            limitInput.Opacity = limitInput.IsEnabled ? 1 : .55;
            range.Text = WidgetMetrics.IsPercent(kind.Value) ? "Для процентов диапазон 0–100 %." :
                limitInput.IsEnabled ? $"Граница в {WidgetMetrics.Unit(kind.Value)}. Пустое поле включает автоподбор." : "";
            TryLimit(out var limit);
            var draft = Draft(limit);
            if (sample is { } retired) _ = System.Threading.Tasks.Task.Run(retired.Dispose);
            sample = new WidgetMonitor(draft);
            previewTitle.Text = DisplayWidgetTitle(draft);
            previewContent.Content = MonitoringBody(draft, sample, out var refreshPreview);
            refresh = refreshPreview;
            refresh();
        }

        kind.Changed += () => { origin.Replace(WidgetMetrics.Sources(kind.Value), ""); RebuildPreview(); };
        origin.Changed += RebuildPreview;
        view.Changed += RebuildPreview;
        interval.Changed += RebuildPreview;
        history.Changed += RebuildPreview;
        color.Changed += RebuildPreview;
        limitField.LostKeyboardFocus += (_, _) => RebuildPreview();
        titleField.TextChanged += (_, _) => previewTitle.Text = DisplayWidgetTitle(Draft(null));
        RebuildPreview();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        bool readingPreview = false;
        timer.Tick += async (_, _) =>
        {
            if (readingPreview || sample is not { } target) return;
            readingPreview = true;
            try
            {
                await System.Threading.Tasks.Task.Run(() => target.Sample(Environment.TickCount64));
                if (ReferenceEquals(target, sample)) refresh?.Invoke();
            }
            finally { readingPreview = false; }
        };
        timer.Start();

        MenuWidget? result = null;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        var cancel = Button(Label("Отмена", 13, Muted), () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        var apply = Button(Label("Сохранить", 13, Dark, true), () =>
        {
            if (!TryLimit(out double? limit))
            {
                range.Foreground = Chrome(ThemeTone.Danger, "#FFC1C7");
                range.Text = "Введите положительное число для верхней границы.";
                limitField.Focus();
                return;
            }
            result = Draft(limit);
            dialog.DialogResult = true;
        }, Accent);
        actions.Children.Add(cancel);
        actions.Children.Add(apply);
        body.Children.Add(actions);
        try { return ShowEditor(dialog, titleField) ? result : null; }
        finally
        {
            timer.Stop();
            if (sample is { } retired) _ = System.Threading.Tasks.Task.Run(retired.Dispose);
            sample = null;
        }
    }

    sealed class MonitorPicker<T>
    {
        readonly TextBlock caption = Label("", 13);
        IReadOnlyList<(T Value, string Label)> choices = Array.Empty<(T, string)>();
        public Button Control { get; }
        public T Value { get; private set; } = default!;
        public event Action? Changed;

        public MonitorPicker(IEnumerable<(T Value, string Label)> entries, T selected, bool retainMissing = false)
        {
            var row = new DockPanel();
            var mark = Label("⌄", 13, Muted);
            DockPanel.SetDock(mark, Dock.Right);
            mark.Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(mark);
            caption.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(caption);
            Control = Button(row, Open, Chrome(ThemeTone.Control, "#573D5378"), new Thickness(10, 5, 10, 5));
            Control.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Control.Height = 36;
            Replace(entries, selected, retainMissing);
        }

        public void Replace(IEnumerable<(T Value, string Label)> entries, T selected, bool retainMissing = false)
        {
            var updated = entries.ToList();
            var match = updated.FindIndex(entry => EqualityComparer<T>.Default.Equals(entry.Value, selected));
            if (match < 0 && retainMissing)
            {
                updated.Add((selected, "Сохранённый источник"));
                match = updated.Count - 1;
            }
            choices = updated;
            Select(choices[Math.Max(0, match)]);
        }

        void Select((T Value, string Label) item)
        {
            Value = item.Value;
            caption.Text = item.Label;
            System.Windows.Automation.AutomationProperties.SetName(Control, item.Label);
        }

        void Open()
        {
            var menu = new ContextMenu { PlacementTarget = Control, Placement = PlacementMode.Bottom };
            foreach (var option in choices)
                AddMenu(menu, option.Label, () => { Select(option); Changed?.Invoke(); });
            menu.IsOpen = true;
        }
    }
}
