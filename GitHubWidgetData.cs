using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

enum GitHubView { Profile, Repository, Releases, Issues, PullRequests, Actions }
sealed record GitHubRow(string Title, string? Url = null);
sealed record GitHubCardData(string Heading, string Detail, GitHubRow[] Rows, string Url);

static class GitHubWidgetData
{
    static readonly Regex Account = new(@"\A[a-z0-9](?:[a-z0-9-]{0,38})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Repository = new(@"\A[a-z0-9_.-]{1,100}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 512 * 1024
    };
    sealed record CacheEntry(Task<GitHubCardData> Fetch, DateTimeOffset Started);
    static readonly Dictionary<(GitHubView, string, bool), CacheEntry> Cache = new();
    static readonly object CacheGate = new();

    internal static string? Target(GitHubView view, string value, bool signedIn)
    {
        value = value.Trim().TrimEnd('/');
        if (Uri.TryCreate(value, UriKind.Absolute, out var url))
        {
            if (url.Scheme != "https" || url.Host != "github.com" || !url.IsDefaultPort || url.UserInfo.Length != 0) return null;
            value = url.AbsolutePath.Trim('/');
        }
        if (view == GitHubView.Profile) return Account.IsMatch(value) || signedIn && value == "" ? value : null;
        var parts = value.Split('/');
        return parts.Length == 2 && Account.IsMatch(parts[0]) && Repository.IsMatch(parts[1]) &&
            parts[1] is not ("." or "..") ? value : null;
    }

    internal static Task<GitHubCardData> Read(GitHubView view, string target, bool signedIn, bool refresh = false)
    {
        lock (CacheGate)
        {
            var key = (view, target.ToLowerInvariant(), signedIn);
            var now = DateTimeOffset.UtcNow;
            if (Cache.TryGetValue(key, out var current))
            {
                if (!current.Fetch.IsCompleted) return current.Fetch;
                bool failed = current.Fetch.IsCompletedSuccessfully && current.Fetch.Result.Url.Length == 0;
                var lifetime = refresh ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(failed ? 1 : 10);
                if (now - current.Started < lifetime) return current.Fetch;
            }
            foreach (var old in Cache.Where(entry => entry.Value.Fetch.IsCompleted &&
                now - entry.Value.Started >= TimeSpan.FromMinutes(10)).Select(entry => entry.Key).ToArray())
                Cache.Remove(old);
            var fetch = Fetch(view, target, signedIn);
            Cache[key] = new CacheEntry(fetch, now);
            return fetch;
        }
    }

    static async Task<GitHubCardData> Fetch(GitHubView view, string target, bool signedIn)
    {
        try
        {
            if (Target(view, target, signedIn) is not { } valid) throw new InvalidDataException("Проверьте адрес GitHub в настройках.");
            target = valid;
            string endpoint = view switch
            {
                GitHubView.Profile => target.Length == 0 ? "user" : "users/" + target,
                GitHubView.Releases => "repos/" + target + "/releases?per_page=8",
                GitHubView.Issues => "search/issues?q=" + Uri.EscapeDataString($"repo:{target} is:issue is:open") +
                    "&sort=updated&order=desc&per_page=8",
                GitHubView.PullRequests => "repos/" + target + "/pulls?state=open&sort=updated&per_page=8",
                GitHubView.Actions => "repos/" + target + "/actions/runs?per_page=8",
                _ => "repos/" + target
            };
            using var json = signedIn ? await ReadSignedIn(endpoint).ConfigureAwait(false) : await ReadPublic(endpoint).ConfigureAwait(false);
            return Parse(view, target, json.RootElement);
        }
        catch (InvalidDataException ex) { return new GitHubCardData(target, ex.Message, Array.Empty<GitHubRow>(), ""); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or OperationCanceledException
            or Win32Exception or InvalidOperationException or KeyNotFoundException)
        {
            return new GitHubCardData(target, "Нет ответа от GitHub. Проверим ещё раз позже.", Array.Empty<GitHubRow>(), "");
        }
    }

    static async Task<JsonDocument> ReadPublic(string endpoint)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/" + endpoint);
        request.Headers.UserAgent.ParseAdd("Orbit-Launcher");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new InvalidDataException("Объект не найден или требует входа.");
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new InvalidDataException("GitHub ограничил запросы. Попробуем позже.");
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
    }

    internal static string? FindCli()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI", "gh.exe"),
            Path.Combine(local, "Programs", "GitHub CLI", "gh.exe"),
            Path.Combine(local, "Microsoft", "WinGet", "Links", "gh.exe"),
            GitHubWidgetAuth.BundledCli
        }.FirstOrDefault(File.Exists);
    }

    internal static async Task<string?> SignedInUser()
    {
        if (FindCli() is null) return null;
        try
        {
            using var user = await ReadSignedIn("user").ConfigureAwait(false);
            return user.RootElement.TryGetProperty("login", out var login) ? login.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or JsonException or Win32Exception or OperationCanceledException)
        {
            return null;
        }
    }

    internal static void ClearSignedInCache()
    {
        lock (CacheGate)
            foreach (var key in Cache.Keys.Where(key => key.Item3).ToArray()) Cache.Remove(key);
    }

    static async Task<JsonDocument> ReadSignedIn(string endpoint)
    {
        var cli = FindCli() ?? throw new InvalidDataException("Установите GitHub CLI и войдите в настройках виджета.");
        var start = new ProcessStartInfo(cli) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "api", "--hostname", "github.com", "--method", "GET", endpoint })
            start.ArgumentList.Add(argument);
        GitHubWidgetAuth.Isolate(start);
        using var process = Process.Start(start) ?? throw new InvalidDataException("Не удалось запустить GitHub CLI.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var message = await error.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidDataException(message.Contains("404", StringComparison.Ordinal)
                    ? "Объект не найден или аккаунту не выдан доступ."
                    : "Проверьте вход и доступ к GitHub в настройках виджета.");
            return JsonDocument.Parse(await output.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            throw;
        }
    }

    internal static GitHubCardData Parse(GitHubView view, string target, JsonElement root)
    {
        string Text(JsonElement node, string key) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
        long Count(string key) => root.TryGetProperty(key, out var value) && value.TryGetInt64(out long size) ? size : 0;
        string Line(JsonElement node, string title, string? fallback = null)
        {
            string value = Text(node, title);
            return value.Length > 0 ? value : fallback is null ? "" : Text(node, fallback);
        }
        if (view == GitHubView.Profile)
        {
            string login = Text(root, "login");
            string name = Line(root, "name", "login");
            return new GitHubCardData(name, "@" + login, new[]
            {
                new GitHubRow($"{Count("public_repos")} публичных реп.   ·   {Count("followers")} подписчиков"),
                new GitHubRow(Text(root, "bio"))
            }, "https://github.com/" + Uri.EscapeDataString(login));
        }
        string url = "https://github.com/" + target;
        if (view == GitHubView.Repository)
            return new GitHubCardData(target, Text(root, "description"), new[]
            {
                new GitHubRow($"★ {Count("stargazers_count")}   ·   Форков {Count("forks_count")}"),
                new GitHubRow(string.Join("   ·   ", new[] { Text(root, "language"), Text(root, "default_branch") }.Where(s => s.Length > 0)))
            }, url);

        GitHubRow Row(JsonElement item, string title)
        {
            string? link = null;
            if (Uri.TryCreate(Text(item, "html_url"), UriKind.Absolute, out var address) &&
                address.Scheme == "https" && address.Host == "github.com" && address.IsDefaultPort &&
                address.UserInfo.Length == 0 && address.AbsolutePath.StartsWith("/" + target + "/", StringComparison.OrdinalIgnoreCase))
                link = address.AbsoluteUri;
            return new GitHubRow(title, link);
        }

        string NumberedTitle(JsonElement item) =>
            item.TryGetProperty("number", out var number) && number.TryGetInt64(out long id)
                ? $"#{id}  {Line(item, "title")}" : Line(item, "title");

        GitHubRow[] rows = view switch
        {
            GitHubView.Releases => root.EnumerateArray().Take(8).Select(item => Row(item, Line(item, "name", "tag_name"))).ToArray(),
            GitHubView.Issues => root.GetProperty("items").EnumerateArray().Take(8)
                .Select(item => Row(item, NumberedTitle(item))).ToArray(),
            GitHubView.PullRequests => root.EnumerateArray().Take(8).Select(item => Row(item, NumberedTitle(item))).ToArray(),
            GitHubView.Actions => root.GetProperty("workflow_runs").EnumerateArray().Take(8)
                .Select(item => Row(item, Line(item, "name") + " · " + WorkflowStatus(Line(item, "conclusion", "status")))).ToArray(),
            _ => Array.Empty<GitHubRow>()
        };
        var (label, suffix) = view switch
        {
            GitHubView.Releases => ("Последние релизы", "/releases"),
            GitHubView.Issues => ("Открытые задачи", "/issues"),
            GitHubView.PullRequests => ("Открытые pull requests", "/pulls"),
            _ => ("Последние запуски Actions", "/actions")
        };
        return new GitHubCardData(target, label, rows.Length > 0 ? rows : new[] { new GitHubRow("Новых записей нет.") }, url + suffix);
    }

    static string WorkflowStatus(string status) => status switch
    {
        "success" => "успешно",
        "failure" => "ошибка",
        "cancelled" => "отменён",
        "queued" => "в очереди",
        "in_progress" => "выполняется",
        _ => status
    };
}
