using System;
using System.Collections.Generic;
using System.Linq;

namespace Orbit;

enum MobileStatusWidget { None, Aura, Call }

// Zero keeps the original adaptive columns / square cells. Values are
// preferences, never rewritten when a narrower phone needs fewer columns.
sealed record MobileGridOptions(int Columns = 0, int Rows = 0, int IconScale = 100)
{
    internal MobileGridOptions Normalize() => new(
        Columns <= 0 ? 0 : Math.Clamp(Columns, 2, 12),
        Math.Clamp(Rows, 0, 12), Math.Clamp(IconScale, 65, 145));
}

sealed record MobilePanelCell(Guid Id, int Columns = 1, int Rows = 1, WidgetMetric Metric = WidgetMetric.Default,
    string Source = "", MobileStatusWidget Status = MobileStatusWidget.None)
{
    internal const int MetricLimit = 12;
    internal bool IsMetric => Metric != WidgetMetric.Default;
    internal bool IsWidget => IsMetric || Status != MobileStatusWidget.None;
    internal string Title => Status switch
    {
        MobileStatusWidget.Aura => "Музыка AURA",
        MobileStatusWidget.Call => "Звонок Orbit",
        _ => WidgetMetrics.Label(Metric)
    };
    internal static MobilePanelCell[] Normalize(IEnumerable<MobilePanelCell>? layout, IEnumerable<Guid> apps)
    {
        if (layout is null) return apps.Distinct().Select(id => new MobilePanelCell(id)).ToArray();
        var allowed = apps.ToHashSet();
        int metrics = 0;
        var ids = new HashSet<Guid>();
        var result = new List<MobilePanelCell>();
        foreach (var cell in layout.Take(MobileHost.ShortcutLimit + MetricLimit))
        {
            if (cell is null || cell.Id == Guid.Empty || !ids.Add(cell.Id)) continue;
            if (cell.IsWidget)
            {
                if (!Enum.IsDefined(cell.Metric) || !Enum.IsDefined(cell.Status) ||
                    cell.IsMetric && cell.Status != MobileStatusWidget.None || cell.Source is null ||
                    cell.Source.Length > 240 || cell.Source.Any(char.IsControl) || metrics >= MetricLimit) continue;
                metrics++;
            }
            else if (!allowed.Contains(cell.Id)) continue;

            result.Add(cell with { Columns = Math.Clamp(cell.Columns, 1, 2), Rows = Math.Clamp(cell.Rows, 1, 2) });
        }
        return result.ToArray();
    }
}

sealed record MobileReading(Guid Id, double? Value = null, string? Text = null);

sealed class MobileMetricReader(Func<MobileStatusWidget, string?>? readStatus) : IDisposable
{
    readonly Dictionary<(WidgetMetric Metric, string Source), WidgetMonitor> monitors = new();
    readonly object gate = new();

    static (WidgetMetric, string) Key(MobilePanelCell cell) => (cell.Metric, cell.Source);

    internal MobileReading[] Read(MobilePanelCell[] selected, MobilePanelCell[] valid)
    {
        lock (gate)
        {
            var allowed = valid.Where(cell => cell.IsMetric).Select(Key).ToHashSet();
            foreach (var key in monitors.Keys.Where(key => !allowed.Contains(key)).ToArray())
            {
                monitors[key].Dispose();
                monitors.Remove(key);
            }
            long now = Environment.TickCount64;
            return selected.Select(cell =>
            {
                if (!cell.IsMetric) return new MobileReading(cell.Id, Text: readStatus?.Invoke(cell.Status));
                var key = Key(cell);
                if (!monitors.TryGetValue(key, out var monitor))
                    monitors.Add(key, monitor = new WidgetMonitor(new MenuWidget
                    {
                        Metric = cell.Metric, Source = cell.Source, IntervalSeconds = 3, HistoryMinutes = 1
                    }));
                monitor.Sample(now);
                return new MobileReading(cell.Id, monitor.Value);
            }).ToArray();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var monitor in monitors.Values) monitor.Dispose();
            monitors.Clear();
        }
    }
}
