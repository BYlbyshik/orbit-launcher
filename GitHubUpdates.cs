using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;

namespace Orbit;

sealed record OrbitRelease(SemanticVersion Version, Uri Installer, long Size, string Digest);

static class GitHubUpdates
{
    internal const string Repository = "https://github.com/BYlbyshik/orbit-launcher";
    internal const string AssetName = "Orbit-Setup-x64.exe";
    const string Releases = "https://api.github.com/repos/BYlbyshik/orbit-launcher/releases";
    const long MaximumInstallerSize = 512L * 1024 * 1024;
    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { MaxAutomaticRedirections = 4 })
        {
            Timeout = TimeSpan.FromSeconds(25),
            MaxResponseContentBufferSize = 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Orbit-Launcher");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    internal static async Task<OrbitRelease?> FindLatest(SemanticVersion installed, CancellationToken token)
    {
        OrbitRelease? latest = null;
        SemanticVersion? missingInstaller = null;
        for (int page = 1; ; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Releases}?per_page=10&page={page}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Http.SendAsync(request, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri is not { Scheme: "https", Host: "api.github.com" })
                throw new InvalidDataException("Неизвестный адрес GitHub Releases.");
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(bytes);
            foreach (var release in json.RootElement.EnumerateArray())
            {
                var version = ReadVersion(release);
                if (version is null || version.CompareTo(latest?.Version ?? installed) <= 0) continue;

                var candidate = ReadInstaller(release, version);
                if (candidate is not null) latest = candidate;
                else if (missingInstaller is null || version.CompareTo(missingInstaller) > 0) missingInstaller = version;
            }

            if (!response.Headers.TryGetValues("Link", out var links) ||
                !links.Any(link => link.Contains("rel=\"next\"", StringComparison.Ordinal))) break;
        }

        if (latest is null && missingInstaller is not null)
            throw new InvalidDataException($"Для версии {missingInstaller.ToNormalizedString()} нет установщика с контрольной суммой.");
        return latest;
    }

    static SemanticVersion? ReadVersion(JsonElement release)
    {
        if (release.GetProperty("draft").GetBoolean()) return null;
        string? tag = release.GetProperty("tag_name").GetString();
        return tag is not null && Regex.IsMatch(tag, @"\Av[0-9][0-9A-Za-z.+-]*\z")
            && SemanticVersion.TryParse(tag[1..], out var version)
            ? version : null;
    }

    static OrbitRelease? ReadInstaller(JsonElement release, SemanticVersion version)
    {
        string tag = release.GetProperty("tag_name").GetString()!;
        string url = $"{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{AssetName}";
        string unescapedUrl = $"{Repository}/releases/download/{tag}/{AssetName}";
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            string? downloadUrl = asset.GetProperty("browser_download_url").GetString();
            if (asset.GetProperty("name").GetString() != AssetName || asset.GetProperty("state").GetString() != "uploaded"
                || downloadUrl != url && downloadUrl != unescapedUrl) continue;
            if (!asset.GetProperty("size").TryGetInt64(out long size) || size <= 0 || size > MaximumInstallerSize) continue;
            string? digest = asset.TryGetProperty("digest", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (digest is null || !Regex.IsMatch(digest, @"\Asha256:[0-9a-f]{64}\z", RegexOptions.IgnoreCase)) continue;
            return new OrbitRelease(version, new Uri(url), size, digest[7..]);
        }
        return null;
    }

    internal static async Task<string> Download(OrbitRelease release, string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, $"Orbit-{release.Version.ToNormalizedString()}-Setup-x64.exe");
        if (File.Exists(destination))
        {
            using var cached = File.OpenRead(destination);
            if (await Matches(cached, release, token).ConfigureAwait(false)) return destination;
        }

        string partial = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using var response = await Http.GetAsync(release.Installer, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri is not { Scheme: "https" } final ||
                final.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("GitHub перенаправил загрузку на неожиданный адрес.");
            if (response.Content.Headers.ContentLength is long length && length != release.Size)
                throw new InvalidDataException("Размер установщика отличается от опубликованного.");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(8));
            var downloadToken = deadline.Token;
            using var source = await response.Content.ReadAsStreamAsync(downloadToken).ConfigureAwait(false);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var chunk = new byte[65536];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(chunk, downloadToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > release.Size) throw new InvalidDataException("Загрузка превысила опубликованный размер.");
                    sha.AppendData(chunk.AsSpan(0, read));
                    await file.WriteAsync(chunk.AsMemory(0, read), downloadToken).ConfigureAwait(false);
                }
                if (total != release.Size || !string.Equals(Convert.ToHexString(sha.GetHashAndReset()), release.Digest,
                    StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Контрольная сумма установщика не совпадает с GitHub.");
            }
            File.Move(partial, destination, overwrite: true);
            return destination;
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static async Task<bool> Matches(Stream file, OrbitRelease release, CancellationToken token)
    {
        if (file.Length != release.Size) return false;
        byte[] hash = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), release.Digest, StringComparison.OrdinalIgnoreCase);
    }
}
