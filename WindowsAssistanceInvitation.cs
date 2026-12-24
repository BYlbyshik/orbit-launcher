using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Orbit;

static class WindowsAssistanceInvitation
{
    internal const int MaximumSize = 24 * 1024;
    internal const string Extension = ".msrcIncident";
    const int IdsLength = 65;
    const int PayloadStart = IdsLength + 1;
    const int MaximumEncoded = (MaximumSize + 2) / 3 * 4;
    internal static string Executable => Path.Combine(Environment.SystemDirectory, "msra.exe");

    internal static string FormatIds(Guid request, Guid transfer) => $"{request:N}:{transfer:N}";

    internal static string Format(Guid request, Guid transfer, byte[] payload) =>
        FormatIds(request, transfer) + ":" + Convert.ToBase64String(payload);

    internal static bool ValidWire(string? value, bool hasFile)
    {
        if (value is null || !TryReadIds(value, out _, out _)) return false;
        int encoded = value.Length - PayloadStart;
        return hasFile
            ? encoded is > 0 and <= MaximumEncoded && (encoded & 3) == 0 && value[IdsLength] == ':'
            : value.Length == IdsLength;
    }

    internal static bool TryReadIds(string? value, out Guid request, out Guid transfer)
    {
        request = transfer = Guid.Empty;
        return value is { Length: >= IdsLength } && value[32] == ':' &&
            Guid.TryParseExact(value.AsSpan(0, 32), "N", out request) && request != Guid.Empty &&
            Guid.TryParseExact(value.AsSpan(33, 32), "N", out transfer) && transfer != Guid.Empty;
    }

    internal static byte[]? Decode(string wire, DateTimeOffset now)
    {
        if (!ValidWire(wire, hasFile: true)) return null;
        byte[] payload;
        try { payload = Convert.FromBase64String(wire[PayloadStart..]); }
        catch (FormatException) { return null; }
        return IsSupported(payload, now) ? payload : null;
    }

    internal static async Task<byte[]> Read(string file, CancellationToken token)
    {
        if (!Path.GetExtension(file).Equals(Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Выберите файл приглашения Windows с расширением .msrcIncident.");
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        if (stream.Length is < 1 or > MaximumSize) throw new InvalidDataException("Размер приглашения Windows превышает 24 КБ.");
        var payload = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        if (!IsSupported(payload, DateTimeOffset.UtcNow))
            throw new InvalidDataException("Нужно действующее приглашение Windows, защищённое паролем.");
        return payload;
    }

    internal static bool IsSupported(byte[] payload, DateTimeOffset now)
    {
        if (payload.Length is < 1 or > MaximumSize) return false;
        try
        {
            using var stream = new MemoryStream(payload, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumSize,
                IgnoreWhitespace = true
            });
            var document = XDocument.Load(reader);
            var root = document.Root;
            if (root?.Name != "UPLOADINFO" || (string?)root.Attribute("TYPE") != "Escalated" ||
                document.DescendantNodes().Any(node => node is XProcessingInstruction ||
                    node is XText text && !string.IsNullOrWhiteSpace(text.Value))) return false;
            var children = root.Elements().Take(2).ToArray();
            if (children is not [var data] || data.Name != "UPLOADDATA" || data.HasElements) return false;
            if (((string?)data.Attribute("RCTICKETENCRYPTED")) != "1" ||
                string.IsNullOrWhiteSpace((string?)data.Attribute("PassStub")) ||
                (string.IsNullOrWhiteSpace((string?)data.Attribute("RCTICKET")) &&
                 string.IsNullOrWhiteSpace((string?)data.Attribute("LHTICKET")))) return false;
            if (!long.TryParse((string?)data.Attribute("DtStart"), NumberStyles.None, CultureInfo.InvariantCulture, out long started) ||
                !int.TryParse((string?)data.Attribute("DtLength"), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)) return false;

            long timestamp = now.ToUnixTimeSeconds();
            return minutes > 0 && started <= timestamp + 300 && started > timestamp - minutes * 60L;
        }
        catch (XmlException) { return false; }
    }

    internal static ProcessStartInfo Command(string? file)
    {
        var info = new ProcessStartInfo(Executable) { UseShellExecute = true };
        if (file is not null)
        {
            info.ArgumentList.Add("-openfile");
            info.ArgumentList.Add(file);
        }
        return info;
    }

    internal static Task<AssistanceWindow> OpenAsync(byte[]? invitation, CancellationToken token)
    {
        var result = new TaskCompletionSource<AssistanceWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Keep cleanup alive if the last Orbit window closes while Windows is launching assistance.
        var launch = new Thread(() =>
        {
            try { result.SetResult(Open(invitation, token)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { result.SetCanceled(token); }
            catch (Exception ex) { result.SetException(ex); }
        }) { Name = "Orbit Windows assistance", IsBackground = false };
        launch.Start();
        return result.Task;
    }

    static AssistanceWindow Open(byte[]? invitation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? path = null;
        try
        {
            if (invitation is not null)
            {
                if (!IsSupported(invitation, DateTimeOffset.UtcNow))
                    throw new InvalidDataException("Приглашение Windows истекло.");
                string folder = Path.Combine(Catalog.Data, "LocalChat", "Assistance");
                Directory.CreateDirectory(folder);
                RemoveExpiredCopies(folder);
                path = Path.Combine(folder, Guid.NewGuid().ToString("N") + Extension);
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                file.Write(invitation);
            }

            token.ThrowIfCancellationRequested();
            var process = Process.Start(Command(path));
            if (process is null) throw new InvalidOperationException("Windows не запустила удалённую помощь.");
            try
            {
                var window = new AssistanceWindow(process, path);
                path = null;
                token.Register(static state => ((AssistanceWindow)state!).EndNow(), window);
                return window;
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        finally
        {
            if (path is not null) Remove(path);
        }
    }

    internal sealed class AssistanceWindow : IDisposable
    {
        readonly Process process;
        readonly string? invitationCopy;

        internal AssistanceWindow(Process process, string? invitationCopy)
        {
            this.process = process;
            this.invitationCopy = invitationCopy;
            Exited = process.WaitForExitAsync();
            if (invitationCopy is not null) _ = RemoveAfterLaunch(invitationCopy, Exited);
        }

        internal Task Exited { get; }

        internal bool EndNow()
        {
            if (invitationCopy is not null) Remove(invitationCopy);
            try
            {
                if (!process.HasExited) process.Kill();
                return true;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            { return Exited.IsCompletedSuccessfully; }
        }

        internal async Task<bool> CloseAsync()
        {
            if (invitationCopy is not null) Remove(invitationCopy);
            try
            {
                if (!Exited.IsCompleted && process.CloseMainWindow() &&
                    await Task.WhenAny(Exited, Task.Delay(900)).ConfigureAwait(false) == Exited)
                    return Exited.IsCompletedSuccessfully;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }

            return EndNow() && await Task.WhenAny(Exited, Task.Delay(1600)).ConfigureAwait(false) == Exited &&
                Exited.IsCompletedSuccessfully;
        }

        public void Dispose() => process.Dispose();
    }

    static async Task RemoveAfterLaunch(string path, Task processExit)
    {
        await Task.WhenAny(processExit, Task.Delay(TimeSpan.FromMinutes(3))).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        Remove(path);
    }

    static void RemoveExpiredCopies(string folder)
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-10);
        try
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*" + Extension).Take(32))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _) &&
                    File.GetLastWriteTimeUtc(file) < cutoff) Remove(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
