using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

static class GitHubWidgetAuth
{
    internal static readonly string BundledCli = Path.Combine(Catalog.Data, "Tools", "GitHubCLI", "gh.exe");
    const string ZipUrl = "https://github.com/cli/cli/releases/download/v2.108.0/gh_2.108.0_windows_amd64.zip";
    const string ZipDigest = "FBF16C540C4C167FD0B55DA15E52CD62EE47A36BDB54E3092583699EFF301EF7";
    static readonly SemaphoreSlim Installing = new(1, 1);
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90), MaxResponseContentBufferSize = 20 * 1024 * 1024 };

    internal static async Task<string> EnsureCli()
    {
        await Installing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (GitHubWidgetData.FindCli() is { } existing) return existing;
            byte[] zip = await Http.GetByteArrayAsync(ZipUrl).ConfigureAwait(false);
            if (!Convert.ToHexString(SHA256.HashData(zip)).Equals(ZipDigest, StringComparison.Ordinal))
                throw new InvalidDataException("Проверка GitHub CLI не пройдена.");

            string folder = Path.GetDirectoryName(BundledCli)!;
            Directory.CreateDirectory(folder);
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Путь к GitHub CLI перенаправлен.");
            string temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using var archive = new ZipArchive(new MemoryStream(zip));
                var entry = archive.Entries.SingleOrDefault(file => file.Name == "gh.exe");
                if (entry is null || entry.Length is <= 0 or > 100 * 1024 * 1024)
                    throw new InvalidDataException("Архив GitHub CLI не содержит программы.");
                using (var stream = entry.Open())
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                    await stream.CopyToAsync(output).ConfigureAwait(false);
                File.Move(temporary, BundledCli);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            return BundledCli;
        }
        finally { Installing.Release(); }
    }

    internal static async Task SignIn(string executable)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = false };
        foreach (var argument in new[] { "auth", "login", "--hostname", "github.com", "--web", "--clipboard", "--skip-ssh-key" })
            start.ArgumentList.Add(argument);
        Isolate(start);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось открыть вход GitHub.");
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException("Подтверждение входа в GitHub не завершено.");
    }

    internal static void Isolate(ProcessStartInfo start)
    {
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        start.Environment.Remove("GH_TOKEN");
        start.Environment.Remove("GITHUB_TOKEN");
    }
}
