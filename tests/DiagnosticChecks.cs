using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit;

if (!Path.GetFileName(Environment.CurrentDirectory).StartsWith("orbit-diagnostics-")) return 2;
static void Require(bool good, string step)
{
    if (!good) throw new InvalidOperationException(step);
    Console.WriteLine("PASS " + step);
}
static string Contents(string file)
{
    using var zip = ZipFile.OpenRead(file);
    if (zip.Entries.Count != 2 || zip.GetEntry("summary.txt") == null || zip.GetEntry("events.jsonl") == null)
        throw new InvalidOperationException("unexpected ZIP contents");
    return string.Join("\n",zip.Entries.Select(e =>
    {
        using var r = new StreamReader(e.Open());
        return r.ReadToEnd();
    }));
}
const string folder = "test-profile/diagnostics", file = "test-export.zip", sentinel = "SECRET-4459";
OrbitDiagnostics.Start(folder, "messenger");
var log = OrbitDiagnostics.Current!;
File.WriteAllText(Path.Combine(folder, "profile.json"), sentinel);
File.WriteAllText(Path.Combine(folder, "events.jsonl"), "garbage-" + sentinel + "\n");
OrbitDiagnostics.Record("ui","open");
OrbitDiagnostics.Record("chat",sentinel);
OrbitDiagnostics.Record("chat","peer","test@example.org");
OrbitDiagnostics.Failure("contact","check",new HttpRequestException("https://fake.invalid/" + sentinel,null,HttpStatusCode.TooManyRequests));
long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
OrbitDiagnostics.FromTransport([new(now,"coord_tls_timeout",0), new(now,"unsafe_value",0),new(now,"peer_linked",9000),
    new(long.MaxValue,"peer_lost",0), new(now,"coord_http",503)]);
Require(log.Export(file) == 5,"flush before export, structured transport allowlist and invalid time bounds");
string text = Contents(file);
Require(text.Contains("coord-tls-timeout") && text.Contains("503") && text.Contains("429") &&
    !text.Contains(sentinel) && !text.Contains("fake.invalid") && !text.Contains("example.org") && !text.Contains("unsafe"),
    "no user content, IPs, URLs, exception text or unrelated files");
log.SetEnabled(false);
OrbitDiagnostics.Record("network","while-off");
OrbitDiagnostics.Stop();
OrbitDiagnostics.Start(folder,"messenger");
log = OrbitDiagnostics.Current!;
Require(!log.Enabled && log.Export(file) == 5,"opt-out survives restart without logging stop or launch");
Thread.Sleep(10);
log.SetEnabled(true);
OrbitDiagnostics.FromTransport([new(now,"direct_wait",0)]);
OrbitDiagnostics.Record("network","resumed");
log.Export(file);
text = Contents(file);
Require(!text.Contains("while-off") && !text.Contains("direct-wait") && text.Contains("resumed"),"late native events cannot undo opt-out");
log.Clear();
Require(log.Export(file)==0 && File.Exists(file) && File.Exists(Path.Combine(folder,"profile.json")),"clear preserves exports and unrelated files");
for (int j=0;j<20;j++)
{
    Parallel.For(0,800,i=>OrbitDiagnostics.Record("chat","test","ok",i));
    log.Flush();
}
var inputs = Directory.GetFiles(folder,"*.jsonl");
Require(inputs.Length == 2 && inputs.All(p=>new FileInfo(p).Length <= OrbitDiagnostics.Journal.SegmentBytes),"bounded rotation under parallel writes");
Parallel.For(0,4000,i=>OrbitDiagnostics.Record("network","burst","ok",i));
OrbitDiagnostics.Record("app","last");
OrbitDiagnostics.Stop();
OrbitDiagnostics.Start(folder,"messenger");
log = OrbitDiagnostics.Current!;
int count = log.Export(file);
Require(count>0 && count<16000 && Contents(file).Contains("last"),"burst, shutdown flush, rotation and restart");
using (var zip = ZipFile.OpenRead(file))
using (var reader = new StreamReader(zip.GetEntry("events.jsonl")!.Open()))
{
    DateTime last = DateTime.MinValue;
    while (reader.ReadLine() is {} row)
    {
        var e = JsonSerializer.Deserialize<OrbitDiagnostics.Entry>(row)!;
        if (e.Utc.Kind != DateTimeKind.Utc || e.Utc < last) throw new InvalidOperationException("UTC order");
        last = e.Utc;
    }
}
log.Clear();
File.WriteAllText("bad-folder","unwritable");
var broken = new OrbitDiagnostics.Journal("bad-folder","unknown");
Require(broken.StorageError && !broken.Enabled,"ordered UTC events and unavailable storage");
OrbitDiagnostics.Stop();
return 0;
