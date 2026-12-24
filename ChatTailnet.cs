using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

static class ChatTailnet
{
    internal static string? Normalize(string? name)
    {
        if (name is null) return null;
        string host = name.TrimEnd('.').ToLowerInvariant();
        return host.Length <= 253 && host.EndsWith(".ts.net", StringComparison.Ordinal) &&
            host.Split('.').Length >= 4 && Uri.CheckHostName(host) == UriHostNameType.Dns ? host : null;
    }

    internal static bool IsAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
    }

    internal static async Task<string?> LocalName(CancellationToken token)
    {
        using var state = await Query(token, "status", "--json", "--peers=false").ConfigureAwait(false);
        if (state?.RootElement is not { ValueKind: JsonValueKind.Object } root ||
            !root.TryGetProperty("BackendState", out var backend) || Text(backend) != "Running" ||
            !root.TryGetProperty("Self", out var self) || self.ValueKind != JsonValueKind.Object ||
            !self.TryGetProperty("DNSName", out var dns)) return null;
        return Normalize(Text(dns));
    }

    internal static async Task<IPAddress[]> Resolve(string host, CancellationToken token)
    {
        if (Normalize(host) is not { } normalized) return Array.Empty<IPAddress>();
        using var reply = await Query(token, "dns", "query", "--json", normalized + ".", "A").ConfigureAwait(false);
        if (reply?.RootElement is not { ValueKind: JsonValueKind.Object } root ||
            !root.TryGetProperty("ResponseCode", out var code) || Text(code) != "RCodeSuccess" ||
            !root.TryGetProperty("Answers", out var answers) || answers.ValueKind != JsonValueKind.Array)
            return Array.Empty<IPAddress>();

        var addresses = new List<IPAddress>();
        foreach (var answer in answers.EnumerateArray())
            if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("Type", out var kind) &&
                Text(kind) == "TypeA" && answer.TryGetProperty("Body", out var body) &&
                IPAddress.TryParse(Text(body), out var address) && IsAddress(address)) addresses.Add(address);
        return addresses.Distinct().Take(3).ToArray();
    }

    static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static async Task<JsonDocument?> Query(CancellationToken token, params string[] arguments)
    {
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        if (!File.Exists(exe) || token.IsCancellationRequested) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(2000);
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var tool = Process.Start(start);
            if (tool is null) return null;
            var stdout = tool.StandardOutput.ReadToEndAsync(budget.Token);
            var stderr = tool.StandardError.ReadToEndAsync(budget.Token);
            await Task.WhenAll(tool.WaitForExitAsync(budget.Token), stdout, stderr).ConfigureAwait(false);
            if (tool.ExitCode != 0 || stdout.Result.Length > 256000) return null;
            return JsonDocument.Parse(stdout.Result);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or JsonException or
            OperationCanceledException or UnauthorizedAccessException) { return null; }
    }
}
