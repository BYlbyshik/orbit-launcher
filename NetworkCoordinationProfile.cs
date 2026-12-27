using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orbit;

// Pairing material only travels in the already verified direct session.
// Each direction gets an independent key. No bot token goes into a binding.
sealed record CoordinationBinding(long Bot, string Username, string Key, string Nonce, string Ack="")
{
    internal static CoordinationBinding Create(NetworkBot bot) =>
        new(bot.Id, bot.Username, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            Guid.NewGuid().ToString("N"));

    internal string Encode() => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this))
        .TrimEnd('=').Replace('+','-').Replace('/','_');

    internal static CoordinationBinding? Parse(string? text)
    {
        if (text is not { Length: > 32 and <= 512 } ||
            text.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')) return null;
        try
        {
            string encoded = text.Replace('-','+').Replace('_','/');
            var result = JsonSerializer.Deserialize<CoordinationBinding>(Convert.FromBase64String(
                encoded.PadRight((encoded.Length + 3) / 4 * 4,'=')));
            if (result is not { Bot: > 0, Username.Length: >= 5 and <= 32, Key.Length: 44 } ||
                !CoordinationPeer.ValidId(result.Nonce,32) ||
                result.Ack != "" && !CoordinationPeer.ValidId(result.Ack,32) ||
                result.Username.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
                Convert.FromBase64String(result.Key).Length != 32 || result.Encode() != text) return null;
            return result;
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }

    public override string ToString() => "Pairing material";
}

sealed record CoordinationSignal(string Kind, string Attempt, string Data, long Time, long Sequence)
{
    public override string ToString() => "Coordination signal";
}

sealed class CoordinationPeer
{
    public string Member { get; set; } = "";
    public CoordinationBinding Local { get; set; } = null!;
    public CoordinationBinding Remote { get; set; } = null!;
    public long Sent { get; set; }
    public long Received { get; set; }
    public bool Paused { get; set; }
    public bool Backup { get; set; }

    internal const string Prefix = "ORBIT1.";
    internal bool IsLeader(string self) => string.CompareOrdinal(self, Member) < 0;
    internal static bool ValidId(string? value, int count) =>
        value?.Length == count && value.All(c => char.IsAsciiHexDigit(c));

    static byte[] Context(string room, string from, string to, long sender, long recipient) =>
        Encoding.ASCII.GetBytes(FormattableString.Invariant($"Orbit network coordination/1/{room}/{from}/{to}/{sender}/{recipient}"));

    internal string Seal(string room, string self, CoordinationSignal signal)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(signal);
        var key = Convert.FromBase64String(Local.Key);
        try
        {
            if (clear.Length > 72000 || signal.Sequence != Sent || signal.Sequence <= 0) throw new InvalidDataException();
            byte[] box = new byte[12+16+clear.Length];
            RandomNumberGenerator.Fill(box.AsSpan(0,12));
            using var cipher = new AesGcm(key, 16);
            cipher.Encrypt(box.AsSpan(0,12), clear, box.AsSpan(28), box.AsSpan(12,16),
                Context(room, self, Member, Local.Bot, Remote.Bot));
            return Prefix + Convert.ToBase64String(box);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal CoordinationSignal? Open(string room, string self, NetworkBotMessage message, long now)
    {
        if (Paused || message.Sender.Id != Remote.Bot || message.Text is not { Length: > 45 and <= 98304 } ||
            !message.Text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            byte[] box = Convert.FromBase64String(message.Text[Prefix.Length..]);
            if (box.Length is < 29 or > 72028) return null;
            byte[] data = new byte[box.Length-28];
            var key = Convert.FromBase64String(Remote.Key);
            try
            {
                using var cipher = new AesGcm(key, 16);
                cipher.Decrypt(box.AsSpan(0,12), box.AsSpan(28), box.AsSpan(12,16), data,
                    Context(room, Member, self, Remote.Bot, Local.Bot));
                var signal = JsonSerializer.Deserialize<CoordinationSignal>(data);
                if (signal == null || !ValidId(signal.Attempt,32) ||
                    signal.Time < now-180 || signal.Time > now+30 ||
                    signal.Sequence <= Received || signal.Data is null) return null;
                return signal.Kind switch
                {
                    "knock" when signal.Data.Length == 0 => signal,
                    "offer" or "answer" when signal.Data.Length is > 8 and < 64000 => signal,
                    "compare" when signal.Data.Length is >= 8 and <= 80 => signal,
                    "text" when signal.Data.Length is >= 1 and <= 1000 => signal,
                    "decline" when signal.Data.Length==0 => signal,
                    _ => null
                };
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(data);
            }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException) { return null; }
    }
}

sealed class CoordinationProfile
{
    public int Version { get; set; } = 1;
    public string Token { get; set; } = "";
    public NetworkBotProxy Proxy { get; set; } = new();
    public NetworkBot? Own { get; set; }
    public bool Enabled { get; set; }
    public bool Startup { get; set; } = true;
    public bool AutoBind { get; set; }
    public HashSet<string> ManualOnly { get; set; } = new();
    public string Room { get; set; } = "";
    public string Self { get; set; } = "";
    public List<CoordinationPeer> Peers { get; set; } = new();

    internal bool Fits(GroupStatus group) => Room == group.Room && Self == group.Self &&
        ((Room=="" && Self=="" && Peers.Count==0) ||
         (CoordinationPeer.ValidId(Room,24) && CoordinationPeer.ValidId(Self,24)));

    static byte[] Entropy => Encoding.UTF8.GetBytes("Orbit/Network/coordination/v1");
    static string PathFor(string folder) => Path.Combine(folder,"coordination.dat");

    internal void Save(string folder)
    {
        Directory.CreateDirectory(folder);
        string path = PathFor(folder);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".new";
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(this);
        try
        {
            var bytes = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    internal static CoordinationProfile Read(string folder)
    {
        var file = new FileInfo(PathFor(folder));
        if (!file.Exists) return new();
        if (file.Length is <= 0 or > 524288) throw new InvalidDataException();
        var raw = ProtectedData.Unprotect(File.ReadAllBytes(file.FullName), Entropy, DataProtectionScope.CurrentUser);
        try
        {
            var p = JsonSerializer.Deserialize<CoordinationProfile>(raw);
            if (p is not { Version: 1, Peers.Count: <= 250, ManualOnly.Count: <= 250, Token.Length: <= 256, Room.Length: <= 24, Self.Length: <= 24 } ||
                p.Proxy is null || !p.Proxy.TryNormalize(out _,out _) ||
                p.ManualOnly.Any(id=>!CoordinationPeer.ValidId(id,24) || id==p.Self) ||
                (p.Enabled && (p.Own is not { Id: > 0 } || string.IsNullOrEmpty(p.Token))) ||
                p.Peers.Any(b => b is null || b.Local is null || b.Remote is null ||
                    !CoordinationPeer.ValidId(b.Member,24) || b.Member == p.Self ||
                    b.Local.Bot != p.Own?.Id || b.Remote.Bot == b.Local.Bot ||
                    CoordinationBinding.Parse(b.Remote.Encode()) is null ||
                    CoordinationBinding.Parse(b.Local.Encode()) is null ||
                    b.Sent < 0 || b.Received < 0) ||
                p.Peers.Select(b=>b.Member).Distinct().Count()!=p.Peers.Count ||
                p.Peers.Select(b=>b.Remote.Bot).Distinct().Count()!=p.Peers.Count)
                throw new InvalidDataException();
            return p;
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal static void Erase(string folder) => File.Delete(PathFor(folder));
}
