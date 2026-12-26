using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// Check-GameConsole.ps1 counts OS calls in a temporary build only. Use real
// Windows counters and elapsed time, without opening a desktop or a network port.
static class WidgetSamplingChecks
{
    static int scans, collections;

    internal static NetworkInterface[] ReadAdapters()
    {
        Interlocked.Increment(ref scans);
        return NetworkInterface.GetAllNetworkInterfaces();
    }

    internal static uint Collect(nint handle, Func<nint, uint> read)
    {
        Interlocked.Increment(ref collections);
        return read(handle);
    }

    static WidgetMonitor New(WidgetMetric metric, int seconds = 1, int history = 1) =>
        new(new MenuWidget { Metric = metric, IntervalSeconds = seconds, HistoryMinutes = history });

    static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    internal static void Run()
    {
        WidgetMetric[] metrics = { WidgetMetric.Cpu, WidgetMetric.Gpu, WidgetMetric.Download, WidgetMetric.Upload };
        var panels = Enumerable.Range(0, 3).Select(i => metrics.Select(metric => New(metric, 1, i + 1)).ToArray()).ToArray();
        var widgets = panels.SelectMany(row => row).ToArray();
        try
        {
            // Three independently configured views with the same four readings.
            const int count = 6;
            for (int tick = 0; tick <= count; tick++)
            {
                if (tick != 0) Thread.Sleep(1010);
                if (tick == 1) { scans = collections = 0; }
                long now = Environment.TickCount64;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                foreach (var monitor in widgets) monitor.Sample(now);
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Console.WriteLine($"Sample {tick}: {elapsed:F2} ms, {allocated} managed bytes, {collections} PDH reads, {scans} scans. " +
                    "Values: " + string.Join(", ", panels[0].Select(m => m.Value?.ToString("F1") ?? "-")));
                foreach (var monitor in widgets) monitor.Sample(now + 50);
                Check(widgets.All(m => m.Revision == tick + 1), "premature sample or skipped history");
            }
            Console.WriteLine($"Measured {count} ticks: {collections} PDH reads, {scans} adapter scans.");
            Check(scans == count && collections == 2 * count, "duplicate samples or Windows CPU/GPU counters unavailable");
            Check(panels.All(row => row.Select(w => w.Value).SequenceEqual(panels[0].Select(w => w.Value))),
                "panels disagree on simultaneous readings");
            Check(panels[0][0].Capacity != panels[1][0].Capacity && panels[0][0].History.Count == count + 1,
                "shared source changed chart settings");
        }
        finally { foreach (var monitor in widgets) monitor.Dispose(); }
        CheckSubscribers();
        CheckGpu();
    }

    static void CheckSubscribers()
    {
        long start = Environment.TickCount64 + 400;
        scans = collections = 0;
        var clients = Enumerable.Range(0, 12).Select(_ => New(WidgetMetric.Cpu)).ToArray();
        using var slow = New(WidgetMetric.Cpu, seconds: 3);
        using var next = New(WidgetMetric.Cpu);
        using var separate = New(WidgetMetric.Cpu);
        try
        {
            Parallel.ForEach(clients, client => client.Sample(start));
            Check(collections == 1, "concurrent clients started separate queries");
            slow.Sample(start);
            separate.Sample(start + 450);
            Check(collections == 3, "different cadences or phases shared counters");
            clients[0].Dispose();
            clients[0].Dispose();
            Parallel.ForEach(clients, client => client.Sample(start + 1000));
            Check(collections == 4 && clients[0].Revision == 1 && clients[11].Revision == 2, "one close affected other clients");
            Parallel.ForEach(clients, client => client.Dispose());
            next.Sample(start + 1000);
            Check(collections == 5, "last client did not release its source");
            next.Sample(start + 4000);
            Check(next.History.Count == 4 && next.History[1] == null && next.History[2] == null, "lost pause in history");
        }
        finally { foreach (var client in clients) client.Dispose(); }
        // Let the last desktop snapshot expire so this measures phone requests alone.
        Thread.Sleep(210);
        using var phone = new MobileMetricReader(null);
        var cells = new[] { new MobilePanelCell(Guid.NewGuid(), Metric: WidgetMetric.Download),
            new MobilePanelCell(Guid.NewGuid(), Metric: WidgetMetric.Upload) };
        phone.Read(cells, cells);
        phone.Read(cells, cells);
        Check(scans == 1, $"phone panel alone used {scans} scans");
        Console.WriteLine("Concurrent subscribers, independent intervals, disconnect, history gaps and phone polling passed.");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Engine { public nint Name; public uint Status; public double Load; }

    static void CheckGpu()
    {
        // Model the Windows x64 PDH array independently from the production offsets.
        var rows = new (string Name, uint Status, double Load)[] {
            ("invalid", 0, 92), ("pid_1_luid_a", 0, double.NaN), ("pid_2_luid_a", 2, 95),
            ("pid_3_luid_a", 0, 0), ("pid_4_luid_a", 1, 21), ("pid_5_luid_b", 0, 42),
            ("pid_6_LUID_A", 0, 25), ("pid_7_luid_a", 0, 60)
        };
        var names = rows.Select(row => Marshal.StringToHGlobalUni(row.Name)).ToArray();
        int stride = Marshal.SizeOf<Engine>();
        var buffer = Marshal.AllocHGlobal(stride * rows.Length);
        try
        {
            for (int i = 0; i < rows.Length; i++)
                Marshal.StructureToPtr(new Engine { Name = names[i], Status = rows[i].Status, Load = rows[i].Load },
                    buffer + stride * i, false);
            double? Peak(int n, int? limit = null) =>
                WidgetMonitor.PerformanceQuery.PeakGpuLoad(buffer, (uint)(stride * (limit ?? rows.Length)), (uint)n);
            Check(Peak(3) == null && Peak(4) == 0 && Peak(6) == 42 && Peak(7) == 46 &&
                Peak(8) == 100 && Peak(8, 6) == 42, "GPU status, engine grouping, bounds or peak mismatch");
            Console.WriteLine("GPU: missing, idle, active, summed per engine, capped, bounded by buffer length passed.");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            foreach (var name in names) Marshal.FreeHGlobal(name);
        }
    }
}
