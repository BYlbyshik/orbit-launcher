using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// Only low-cardinality event labels cross this boundary. Never pass UI strings,
// command arguments, exception messages, request bodies or device identifiers.
internal static class OrbitDiagnostics
{
    internal sealed record Signal(long At, string Event, int Code);
    internal sealed record Entry(DateTime Utc, string Area, string Action, string Result, int Code);
    static readonly HashSet<string> signals = new((
        "queue_overflow coord_on coord_off coord_invalid coord_start coord_match coord_wait coord_http coord_retry " +
        "coord_dns coord_tcp coord_tls coord_timeout coord_dns_timeout coord_tcp_timeout coord_tls_timeout " +
        "coord_response_timeout coord_read_error coord_incompatible coord_busy coord_rejected coord_invalid_mail " +
        "coord_mode_mismatch coord_cancelled coord_no_contact coord_no_path coord_error direct_start direct_wait " +
        "direct_connect direct_verify direct_online direct_lost direct_stop og3_offer og3_answer og3_recover " +
        "og3_rejected og3_invalid og3_mismatch og3_busy og3_denied og3_route_failed og3_expired og3_cancelled " +
        "og3_verify og3_verified og3_permission og3_allowed og3_failed ice_start ice_checking ice_connected " +
        "ice_failed ice_no_local_stun ice_no_remote_stun ice_no_response peer_linked peer_paused peer_restored " +
        "peer_lost peer_disconnect peer_revoked peer_denied recovery_scheduled recovery_started recovery_wait " +
        "recovery_success recovery_failed vpn_allowed vpn_denied").Split(' '), StringComparer.Ordinal);

    static Journal? current;
    internal static Journal? Current => Volatile.Read(ref current);
    internal static bool Enabled => Current?.Enabled == true;
    internal static void Start(string folder, string edition)
    {
        var journal = new Journal(folder, edition);
        Volatile.Write(ref current, journal);
        Record("app","start");
    }

    internal static void Stop()
    {
        var journal = Interlocked.Exchange(ref current, null);
        if (journal == null) return;
        journal.Add(new(DateTime.UtcNow, "app", "stop", "ok", 0));
        journal.Flush();
    }

    internal static void Record(string area, string action, string result = "ok", int code = 0)
    {
        if (Current is { Enabled:true } journal)
            journal.Add(new(DateTime.UtcNow, area, action, result, code));
    }

    internal static void Failure(string area, string action, Exception error)
    {
        if (!Enabled) return;
        int code = error is HttpRequestException { StatusCode: {} status } ? (int)status : 0;
        string reason = error.GetBaseException() switch
        {
            SocketException socket => socket.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData => "dns",
                SocketError.TimedOut => "timeout",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable => "unreachable",
                SocketError.ConnectionRefused => "refused",
                SocketError.ConnectionReset or SocketError.ConnectionAborted => "reset",
                SocketError.AddressAlreadyInUse => "port-busy",
                SocketError.AccessDenied => "forbidden",
                _ => "socket"
            },
            AuthenticationException => "tls",
            TimeoutException => "timeout",
            OperationCanceledException => "cancelled",
            UnauthorizedAccessException => "forbidden",
            HttpRequestException => "http",
            JsonException or FormatException or InvalidDataException => "invalid",
            IOException => "io",
            System.Security.Cryptography.CryptographicException => "identity",
            _ => "failed"
        };
        Record(area, action, reason, code);
    }

    internal static void FromTransport(Signal[]? events)
    {
        if (events is not { Length: >0 } || Current is not { Enabled:true } journal) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var e in events.Take(64))
        {
            if (e == null || !signals.Contains(e.Event) || e.Code != 0 && e.Code is <100 or >599 ||
                e.At < now - 86400000 || e.At > now + 1000) continue;
            journal.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(e.At).UtcDateTime,
                "transport", e.Event.Replace('_','-'), "event", e.Code));
        }
    }

    // At most two 512 KiB segments. Disk I/O never holds the producer lock.
    internal sealed class Journal
    {
        internal const int SegmentBytes = 512 * 1024;
        const int Capacity = 1024;
        readonly object queueLock = new(), diskLock = new();
        readonly Queue<Entry> pending = new();
        readonly string folder, active, older, off, edition;
        long since;
        int dropped;
        bool scheduled;
        volatile bool enabled, storageError;
        internal bool Enabled => enabled;
        internal bool StorageError => storageError;
        internal Journal(string path, string edition)
        {
            folder = path;
            active = Path.Combine(path, "events.jsonl");
            older = Path.Combine(path, "previous.jsonl");
            off = Path.Combine(path, "logging.off");
            this.edition = edition is "launcher" or "messenger" or "complete" ? edition : "unknown";
            try
            {
                Directory.CreateDirectory(path);
                enabled = !File.Exists(off);
            }
            catch (Exception ex) when (StorageFailure(ex)) { storageError = true; }
        }

        static bool StorageFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or NotSupportedException or ArgumentException;

        static bool Label(string? s) => s is {Length: >0 and <=40} && s[0] is >= 'a' and <= 'z' &&
            s.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.');
        static bool Valid(Entry e) => e.Utc.Kind == DateTimeKind.Utc && e.Code is >=0 and <=999999 &&
            Label(e.Area) && Label(e.Action) && Label(e.Result);

        internal void Add(Entry e)
        {
            if (!enabled || !Valid(e)) return;
            lock (queueLock)
            {
                if (!enabled || e.Utc.Ticks < since) return;
                if (pending.Count == Capacity) { pending.Dequeue(); dropped = Math.Min(999999, dropped + 1); }
                pending.Enqueue(e);
                if (scheduled) return;
                scheduled = true;
            }
            _ = FlushLater();
        }

        async Task FlushLater()
        {
            await Task.Delay(350).ConfigureAwait(false);
            Flush();
        }

        internal void Flush()
        {
            lock (diskLock)
            {
                Entry[] batch;
                lock (queueLock)
                {
                    scheduled = false;
                    if (pending.Count == 0) return;
                    if (dropped > 0) pending.Enqueue(new(DateTime.UtcNow, "log", "dropped", "overflow", dropped));
                    dropped = 0;
                    batch = pending.ToArray();
                    pending.Clear();
                }
                try
                {
                    Directory.CreateDirectory(folder);
                    var buffer = new StringBuilder();
                    foreach (var e in batch) buffer.Append(JsonSerializer.Serialize(e)).Append('\n');
                    var file = new FileInfo(active);
                    // Serialized event fields are ASCII only.
                    if (file.Exists && file.Length + buffer.Length > SegmentBytes) File.Move(active, older, true);
                    File.AppendAllText(active, buffer.ToString(), new UTF8Encoding(false));
                    storageError = false;
                }
                catch (Exception ex) when (StorageFailure(ex)) { storageError = true; }
            }
        }

        internal void SetEnabled(bool value)
        {
            lock (diskLock)
            {
                Directory.CreateDirectory(folder);
                if (value) File.Delete(off);
                else File.WriteAllText(off, "off");
                lock (queueLock)
                {
                    enabled = value;
                    since = DateTime.UtcNow.Ticks;
                }
                Flush();
                if (value) Add(new(DateTime.UtcNow, "log", "enabled", "ok", 0));
            }
        }

        internal void Clear()
        {
            lock (diskLock)
            {
                lock (queueLock)
                {
                    since = DateTime.UtcNow.Ticks;
                    pending.Clear();
                    dropped = 0;
                }
                File.Delete(active);
                File.Delete(older);
                storageError = false;
            }
        }

        // Recreate each record on export. Never zip the profile directory or raw files.
        internal int Export(string destination)
        {
            var events = new List<Entry>();
            lock (diskLock)
            {
                Flush();
                if (storageError) throw new IOException("diagnostics storage");
                foreach (string path in new[]{older, active})
                {
                    var file = new FileInfo(path);
                    if (!file.Exists || file.Length > SegmentBytes || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (var row in File.ReadLines(path))
                    {
                        if (row.Length is 0 or >512) continue;
                        try
                        {
                            if (JsonSerializer.Deserialize<Entry>(row) is {} e && Valid(e)) events.Add(e);
                        }
                        catch (JsonException) { }
                    }
                }
            }
            if (events.Count == 0) return 0;
            var sorted = events.OrderBy(e=>e.Utc).ToArray();
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
                {
                    using (var summary = new StreamWriter(zip.CreateEntry("summary.txt").Open()))
                    {
                        var version = typeof(OrbitDiagnostics).Assembly.GetName().Version;
                        summary.WriteLine($"Orbit {version?.ToString(3)} / Windows {Environment.OSVersion.Version} / {edition}");
                        summary.WriteLine($"Export UTC {DateTime.UtcNow:O}");
                        summary.WriteLine($"Events {sorted.Length} / {sorted[0].Utc:O} to {sorted[^1].Utc:O}");
                        summary.WriteLine("Recent network events (UTC)");
                        foreach (var e in sorted.Where(e => e.Area is not ("app" or "ui" or "dock" or "settings" or "game" or "update" or "log")).TakeLast(40))
                            summary.WriteLine($"{e.Utc:O} {e.Area} {e.Action} {e.Result} {e.Code}");
                    }
                    using var writer = new StreamWriter(zip.CreateEntry("events.jsonl").Open());
                    foreach (var e in sorted) writer.WriteLine(JsonSerializer.Serialize(e));
                }
                File.Move(temp, destination, true);
                return sorted.Length;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
