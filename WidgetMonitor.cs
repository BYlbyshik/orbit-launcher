using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Input;

namespace Orbit;

static class WidgetMetrics
{
    internal static WidgetMetric Resolve(MenuWidget widget) => widget.Metric != WidgetMetric.Default ? widget.Metric : widget.Kind switch
    {
        MenuWidgetKind.Storage => WidgetMetric.DiskUsed,
        MenuWidgetKind.Network => WidgetMetric.Download,
        _ => WidgetMetric.Memory
    };

    internal static bool IsMonitor(MenuWidget widget) =>
        widget.Kind is MenuWidgetKind.System or MenuWidgetKind.Storage or MenuWidgetKind.Network;

    internal static bool IsDisk(WidgetMetric metric) =>
        metric is WidgetMetric.DiskUsed or WidgetMetric.DiskActive or WidgetMetric.DiskRead or WidgetMetric.DiskWrite;

    internal static bool IsNetwork(WidgetMetric metric) => metric is WidgetMetric.Download or WidgetMetric.Upload;
    internal static bool IsPercent(WidgetMetric metric) =>
        metric is WidgetMetric.Cpu or WidgetMetric.Memory or WidgetMetric.DiskUsed or WidgetMetric.DiskActive or WidgetMetric.Gpu;

    internal static string Label(WidgetMetric metric) => metric switch
    {
        WidgetMetric.Cpu => "Загрузка процессора",
        WidgetMetric.Gpu => "Загрузка GPU",
        WidgetMetric.Memory => "Загрузка ОЗУ",
        WidgetMetric.FreeMemory => "Свободная ОЗУ",
        WidgetMetric.DiskUsed => "Занято на диске",
        WidgetMetric.DiskActive => "Активность диска",
        WidgetMetric.DiskRead => "Чтение с диска",
        WidgetMetric.DiskWrite => "Запись на диск",
        WidgetMetric.Download => "Приём по сети",
        WidgetMetric.Upload => "Передача по сети",
        _ => "Мониторинг"
    };

    internal static string Unit(WidgetMetric metric) => IsPercent(metric) ? "%" : metric switch
    {
        WidgetMetric.FreeMemory => "ГиБ",
        WidgetMetric.Download or WidgetMetric.Upload => "Мбит/с",
        _ => "МБ/с"
    };

    internal static string SystemDrive => Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    internal static IReadOnlyList<(string Id, string Title)> Sources(WidgetMetric metric)
    {
        if (IsDisk(metric))
        {
            var disks = new List<(string, string)>
            {
                metric == WidgetMetric.DiskUsed ? ("", "Системный диск") : ("", "Все диски")
            };
            disks.AddRange(DriveInfo.GetDrives().Where(drive => drive.DriveType is DriveType.Fixed or DriveType.Removable)
                .Select(drive => (drive.Name, drive.Name.TrimEnd('\\'))));
            return disks;
        }
        if (IsNetwork(metric))
        {
            var adapters = new List<(string, string)> { ("", "Все активные адаптеры") };
            adapters.AddRange(Adapters().Select(adapter => (adapter.Id, adapter.Name)));
            return adapters;
        }
        return new[] { ("", "Вся система") };
    }

    internal static NetworkInterface[] Adapters()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Where(adapter =>
                adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToArray();
        }
        catch (NetworkInformationException) { return Array.Empty<NetworkInterface>(); }
    }
}

sealed class WidgetMonitor : IDisposable
{
    const double GiB = 1024d * 1024 * 1024;
    readonly MenuWidget widget;
    readonly List<double?> history = new();
    Dictionary<string, long> bytes = new();
    SharedCounter? query;
    long nextTime;
    long lastSample;
    long previousNetwork;
    internal WidgetMetric Metric { get; }
    internal int Capacity { get; }
    sealed record SampleFrame(double?[] History, string Source, double Scale, int Revision);
    volatile SampleFrame frame = new(Array.Empty<double?>(), "", 1, 0);
    readonly object sampleLock = new();
    string sourceLabel = "";
    bool disposed;
    internal IReadOnlyList<double?> History => frame.History;
    internal string SourceLabel => frame.Source;
    internal double? Value
    {
        get
        {
            var samples = frame.History;
            return samples.Length == 0 ? null : samples[^1];
        }
    }
    internal int Revision => frame.Revision;

    internal WidgetMonitor(MenuWidget widget)
    {
        this.widget = widget;
        Metric = WidgetMetrics.Resolve(widget);
        Capacity = Math.Clamp(Math.Clamp(widget.HistoryMinutes, 1, 10) * 60 / Math.Clamp(widget.IntervalSeconds, 1, 30) + 1, 2, 601);
    }

    internal double Scale => frame.Scale;

    double SampleScale() => WidgetMetrics.IsPercent(Metric) ? 100 :
        widget.ScaleMaximum is double limit && double.IsFinite(limit) && limit > 0 ? limit :
        Math.Max(1, history.Select(sample => sample.GetValueOrDefault()).DefaultIfEmpty().Max() * 1.15);

    internal long NextSampleTime => Volatile.Read(ref nextTime);
    internal bool IsDue(long now) => now >= NextSampleTime;

    internal void Sample(long now)
    {
        lock (sampleLock)
        {
            if (disposed || !IsDue(now)) return;
            long interval = Math.Clamp(widget.IntervalSeconds, 1, 30) * 1000L;
            Volatile.Write(ref nextTime, now + interval);
            if (lastSample != 0 && now - lastSample >= interval * 2)
            {
                int missed = (int)Math.Min(Capacity - 1, (now - lastSample) / interval - 1);
                for (int i = 0; i < missed; i++) history.Add(null);
                bytes.Clear();
                previousNetwork = 0;
                query?.Dispose();
                query = null;
            }
            lastSample = now;

            double? value = Read(now);
            history.Add(value is double finite && double.IsFinite(finite) ? Math.Max(0, finite) : null);
            if (history.Count > Capacity) history.RemoveRange(0, history.Count - Capacity);
            frame = new SampleFrame(history.ToArray(), sourceLabel, SampleScale(), frame.Revision + 1);
        }
    }

    internal void SetPreviewHistory(double[] values)
    {
        lock (sampleLock)
        {
            history.Clear();
            history.AddRange(values.TakeLast(Capacity).Select(value => (double?)value));
            frame = new SampleFrame(history.ToArray(), "Demo data", SampleScale(), frame.Revision + 1);
            Volatile.Write(ref nextTime, long.MaxValue);
        }
    }

    double? Read(long now)
    {
        switch (Metric)
        {
            case WidgetMetric.Memory:
            case WidgetMetric.FreeMemory:
                sourceLabel = "Физическая память Windows";
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (!GlobalMemoryStatusEx(ref memory)) return null;
                return Metric == WidgetMetric.Memory ? memory.Load : memory.AvailablePhysical / GiB;
            case WidgetMetric.DiskUsed:
                try
                {
                    var drive = new DriveInfo(widget.Source.Length == 0 ? WidgetMetrics.SystemDrive : widget.Source);
                    sourceLabel = drive.Name.TrimEnd('\\');
                    return drive.IsReady && drive.TotalSize > 0
                        ? 100d * (drive.TotalSize - drive.TotalFreeSpace) / drive.TotalSize : null;
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
            case WidgetMetric.Download:
            case WidgetMetric.Upload:
                return ReadNetwork(now);
            case WidgetMetric.Gpu:
                sourceLabel = "Самый загруженный движок GPU";
                query ??= SharedCounter.Join(@"\GPU Engine(*)\Utilization Percentage", widget.IntervalSeconds, now);
                return query.Read(now, gpu: true);
            default:
                return ReadCounter(now);
        }
    }

    // Capture both directions together. Each monitor still compares the byte
    // totals against its own last sample, including after an adapter reconnect.
    readonly record struct AdapterTotals(string Id, string Name, long Received, long Sent);
    sealed record NetworkTotals(long Time, AdapterTotals[] Rows);
    static readonly object networkGate = new();
    static NetworkTotals? network;
    const int BurstMs = 150;

    static NetworkTotals ReadAdapters(long now)
    {
        lock (networkGate)
        {
            if (network is { } recent && now - recent.Time <= BurstMs) return recent;
            var adapters = WidgetMetrics.Adapters();
            var rows = new AdapterTotals[adapters.Length];
            for (int i = 0; i < adapters.Length; i++)
            {
                var adapter = adapters[i];
                rows[i] = new(adapter.Id, adapter.Name, -1, -1);
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                try
                {
                    var stats = adapter.GetIPStatistics();
                    rows[i] = new(adapter.Id, adapter.Name, stats.BytesReceived, stats.BytesSent);
                }
                catch (NetworkInformationException) { }
            }
            return network = new(now, rows);
        }
    }

    double? ReadNetwork(long now)
    {
        var current = new Dictionary<string, long>();
        long transferred = 0;
        int continuing = 0;
        sourceLabel = widget.Source.Length == 0 ? "Все активные адаптеры" : "Адаптер недоступен";
        var snapshot = ReadAdapters(now);
        foreach (var adapter in snapshot.Rows)
        {
            if (widget.Source.Length > 0 && adapter.Id != widget.Source) continue;
            if (widget.Source.Length > 0) sourceLabel = adapter.Name;
            long count = Metric == WidgetMetric.Download ? adapter.Received : adapter.Sent;
            if (count < 0) continue;
            current[adapter.Id] = count;
            if (bytes.TryGetValue(adapter.Id, out long previous) && count >= previous)
            {
                transferred += count - previous;
                continuing++;
            }
        }
        bytes = current;
        long elapsed = snapshot.Time - previousNetwork;
        previousNetwork = snapshot.Time;
        return continuing == 0 || elapsed <= 0 ? null : transferred * 8d / elapsed / 1000;
    }

    double? ReadCounter(long now)
    {
        if (Metric == WidgetMetric.Cpu)
        {
            sourceLabel = "Все логические процессоры";
            query ??= SharedCounter.Join(@"\Processor Information(_Total)\% Processor Time", widget.IntervalSeconds, now);
            return query.Read(now) is double cpu ? Math.Clamp(cpu, 0, 100) : null;
        }
        string instance = widget.Source.Length == 0 ? "_Total" : widget.Source.TrimEnd('\\');
        // A logical-drive instance is a letter and colon. Saved settings can survive device changes.
        if (instance != "_Total" && (instance.Length != 2 || !char.IsAsciiLetter(instance[0]) || instance[1] != ':'))
            return null;
        sourceLabel = instance == "_Total" ? "Все диски" : instance;
        string counter = Metric switch
        {
            WidgetMetric.DiskRead => "Disk Read Bytes/sec",
            WidgetMetric.DiskWrite => "Disk Write Bytes/sec",
            _ => "% Idle Time"
        };
        query ??= SharedCounter.Join($@"\LogicalDisk({instance})\{counter}", widget.IntervalSeconds, now);
        if (query.Read(now) is not double amount) return null;
        return Metric == WidgetMetric.DiskActive ? Math.Clamp(100 - amount, 0, 100) : amount / 1_000_000;
    }

    public void Dispose()
    {
        lock (sampleLock)
        {
            disposed = true;
            query?.Dispose();
            query = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    // PDH computes rates from consecutive reads. Share one native query only
    // for the same counter, period and sampling phase. No worker runs when
    // panels are hidden, and the final subscriber releases the handle.
    sealed class SharedCounter(string path, int period, long first) : IDisposable
    {
        static readonly List<SharedCounter> pool = new();
        readonly object gate = new();
        readonly string key = path;
        readonly int interval = period;
        long sampledAt = first;
        int subscribers;
        PerformanceQuery? native;
        double? value;

        internal static SharedCounter Join(string path, int seconds, long now)
        {
            int period = Math.Clamp(seconds, 1, 30) * 1000;
            lock (pool)
            {
                foreach (var reader in pool)
                {
                    if (reader.interval != period || !reader.key.Equals(path, StringComparison.OrdinalIgnoreCase)) continue;
                    long age = now - Volatile.Read(ref reader.sampledAt);
                    if (Math.Abs(age) > BurstMs && Math.Abs(age - period) > BurstMs) continue;
                    reader.subscribers++;
                    return reader;
                }
                var created = new SharedCounter(path, period, now) { subscribers = 1 };
                pool.Add(created);
                return created;
            }
        }

        internal double? Read(long now, bool gpu = false)
        {
            lock (gate)
            {
                // Nearby panels can drift by a few frames. Do not collect a
                // second near-zero rate or repeat the initial warm-up read.
                if (native is not null && now - sampledAt < interval / 2) return value;
                Volatile.Write(ref sampledAt, now);
                native ??= new PerformanceQuery(key);
                return value = gpu ? native.ReadGpu() : native.Read();
            }
        }

        public void Dispose()
        {
            lock (pool)
            {
                if (--subscribers != 0) return;
                pool.Remove(this);
            }
            native?.Dispose();
        }
    }

    internal sealed class PerformanceQuery : IDisposable
    {
        nint query;
        readonly nint counter;

        internal PerformanceQuery(string path)
        {
            if (PdhOpenQuery(null, 0, out query) == 0) PdhAddEnglishCounter(query, path, 0, out counter);
        }

        internal double? Read()
        {
            if (query == 0 || counter == 0 || PdhCollectQueryData(query) != 0 ||
                PdhGetFormattedCounterValue(counter, 0x200, 0, out var value) != 0 || value.Status > 1)
                return null;
            return value.Value;
        }

        internal double? ReadGpu()
        {
            if (query == 0 || counter == 0 || PdhCollectQueryData(query) != 0) return null;
            uint size = 0, count = 0;
            uint status = PdhGetFormattedCounterArray(counter, 0x200, ref size, ref count, 0);
            if (status != 0x800007d2 || size == 0 || size > 16_000_000) return null;
            nint buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArray(counter, 0x200, ref size, ref count, buffer) != 0) return null;
                return PeakGpuLoad(buffer, size, count);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        internal static double? PeakGpuLoad(nint buffer, uint size, uint count)
        {
            Dictionary<string, double>? engines = null;
            bool available = false;
            int length = (int)Math.Min(count, size / stride);
            for (int i = 0; i < length; i++)
            {
                var item = buffer + i * stride;
                if ((uint)Marshal.ReadInt32(item, statusOffset) > 1) continue;
                double load = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, numberOffset));
                // Idle processes expose many zero-valued GPU instances.
                // Validate one name for a real 0% result, then skip the rest.
                if (!double.IsFinite(load) || load == 0 && available) continue;
                string? name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                if (name is null) continue;
                int marker = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
                if (marker < 0) continue;
                available = true;
                if (load == 0) continue;
                engines ??= new(StringComparer.OrdinalIgnoreCase);
                string engine = name[marker..];
                engines[engine] = engines.GetValueOrDefault(engine) + load;
            }
            return !available ? null : engines is null ? 0 : Math.Clamp(engines.Values.Max(), 0, 100);
        }

        public void Dispose()
        {
            if (query == 0) return;
            PdhCloseQuery(query);
            query = 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CounterValue { public uint Status; public double Value; }
        [StructLayout(LayoutKind.Sequential)]
        struct ArrayValue { public nint Name; public CounterValue Value; }

        static readonly int stride = Marshal.SizeOf<ArrayValue>();
        static readonly int statusOffset = (int)Marshal.OffsetOf<ArrayValue>(nameof(ArrayValue.Value));
        static readonly int numberOffset = statusOffset + (int)Marshal.OffsetOf<CounterValue>(nameof(CounterValue.Value));

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQuery(string? source, nuint user, out nint query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounter(nint query, string path, nuint user, out nint counter);
        [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(nint query);
        [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterValue(nint counter, uint flags, nint type, out CounterValue value);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhGetFormattedCounterArray(nint counter,
            uint flags, ref uint size, ref uint count, nint values);
        [DllImport("pdh.dll")] static extern uint PdhCloseQuery(nint query);
    }
}

sealed class WidgetChart : FrameworkElement
{
    static readonly Pen GridLine = new(OrbitPalette.Chrome(ThemeTone.Edge, Color.FromArgb(65, 159, 180, 214)), 1);
    static readonly Brush ProbeFill = Visuals.Chrome(ThemeTone.Popup, "#EC182034");
    readonly WidgetMonitor state;
    internal static readonly DependencyProperty InkProperty = DependencyProperty.Register(
        "Ink", typeof(Brush), typeof(WidgetChart), new FrameworkPropertyMetadata(Brushes.LightSteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));
    double? marker;
    bool pinned;

    internal WidgetChart(WidgetMonitor state, Brush ink)
    {
        this.state = state;
        SetValue(InkProperty, ink);
        Height = 50;
        Margin = new Thickness(0, 5, 0, 4);
        Cursor = Cursors.Cross;
        Focusable = true;
        System.Windows.Automation.AutomationProperties.SetName(this, WidgetMetrics.Label(state.Metric) + " · график");
    }

    void Probe(double x)
    {
        marker = Math.Clamp((x - 2) / Math.Max(1, ActualWidth - 4), 0, 1);
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!pinned) Probe(e.GetPosition(this).X);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!pinned) { marker = null; InvalidateVisual(); }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        pinned = !pinned;
        Probe(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            pinned = false;
            marker = null;
        }
        else if (e.Key is Key.Left or Key.Right)
        {
            pinned = true;
            double offset = (e.Key == Key.Left ? -1d : 1d) / Math.Max(1, state.Capacity - 1);
            marker = Math.Clamp((marker ?? 1) + offset, 0, 1);
        }
        else { base.OnKeyDown(e); return; }
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth - 4, height = ActualHeight - 4;
        if (width <= 0 || height <= 0) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        for (int line = 0; line < 3; line++)
        {
            double y = 2 + height * line / 2;
            dc.DrawLine(GridLine, new Point(2, y), new Point(width + 2, y));
        }
        var samples = state.History;
        if (samples.Count == 0) return;
        double step = width / (state.Capacity - 1), max = state.Scale;
        var ink = (Brush)GetValue(InkProperty);
        var stroke = new Pen(ink, 1.8);
        Point? previous = null;
        for (int index = 0; index < samples.Count; index++)
        {
            if (samples[index] is not double amount)
            {
                previous = null;
                continue;
            }
            var next = new Point(2 + width - step * (samples.Count - index - 1),
                2 + height * (1 - Math.Clamp(amount / max, 0, 1)));
            if (previous is { } start) dc.DrawLine(stroke, start, next);
            else dc.DrawEllipse(ink, null, next, 1.6, 1.6);
            previous = next;
        }
        if (marker is not { } position) return;
        int offset = (int)Math.Round((1 - position) * (state.Capacity - 1));
        int selected = samples.Count - 1 - offset;
        if (selected < 0 || samples[selected] is not double value) return;
        double x = 2 + width - offset * step;
        double yPoint = 2 + height * (1 - Math.Clamp(value / max, 0, 1));
        dc.DrawLine(GridLine, new Point(x, 2), new Point(x, height + 2));
        dc.DrawEllipse(ink, null, new Point(x, yPoint), 3.2, 3.2);
        var text = new FormattedText($"{value:0.##} {WidgetMetrics.Unit(state.Metric)}", CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, Visuals.Text, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        double tx = Math.Clamp(x + 6, 2, Math.Max(2, ActualWidth - text.Width - 9));
        double ty = yPoint > 20 ? 2 : Math.Max(2, ActualHeight - text.Height - 5);
        dc.DrawRoundedRectangle(ProbeFill, null,
            new Rect(tx - 2, ty, text.Width + 6, text.Height + 2), 4, 4);
        dc.DrawText(text, new Point(tx + 1, ty + 1));
    }
}
