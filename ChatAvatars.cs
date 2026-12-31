using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

// Only verified certificate IDs and admitted network member IDs can index
// the cache. Neither a display name nor a remote path is ever a filename.
internal static class ChatAvatars
{
    internal const int Side = 256, MaxBytes = 28 * 1024;
    internal const string Self = "self";
    internal static event Action? ChangedByUser;
    static event Action<string>? Changed;
    static readonly object gate = new();
    static readonly Dictionary<string, Entry> memory = new();
    static readonly Queue<string> order = new();
    sealed record Entry(string Hash, byte[]? Jpeg, BitmapSource? Image, long Updated);
    static readonly Entry Empty = new("", null, null, 0);

    internal static string Revision => Read(Self).Hash;
    internal static byte[]? OwnBytes() => Read(Self).Jpeg?.ToArray();
    internal static string CachedHash(string peer, string? alternate = null) =>
        Key(peer) is { } id ? Latest(id, Key(alternate)).Hash : "";
    internal static bool Cached(string peer, string hash) => hash is { Length: 64 } && CachedHash(peer) == hash;
    internal static bool Matches(string peer, string? alternate, string hash) =>
        Key(peer) is { } id && Latest(id, Key(alternate)).Hash == hash;

    static Entry Latest(string id, string? alternate)
    {
        var first = Read(id);
        if (alternate == null) return first;
        var other = Read(alternate);
        return other.Updated > first.Updated ? other : first;
    }

    static string? Key(string? peer)
    {
        if (peer == null || !(peer.Length == 68 && peer.StartsWith("lan:", StringComparison.Ordinal) ||
                              peer.Length == 28 && peer.StartsWith("net:", StringComparison.Ordinal))) return null;
        foreach (char c in peer.AsSpan(4)) if (!char.IsAsciiHexDigit(c)) return null;
        return peer.ToLowerInvariant();
    }

    internal static string? RoomKey(string? thread)
    {
        if (thread == null || !thread.StartsWith("orbit/room/", StringComparison.Ordinal)) return null;
        int slash = thread.LastIndexOf('/');
        return slash > 10 ? Key("net:" + thread[(slash + 1)..]) : null;
    }

    internal static string? LinkedKey(ChatProfile profile, string? contact, IEnumerable<OrbitThread>? routes)
    {
        if (contact == null) return null;
        // Only use links proven by the transport. Prefer the selected room
        // to an older link when the same contact exists on several networks.
        var thread = routes?.FirstOrDefault(t => t.LocalContact == contact &&
            t.Key.StartsWith("orbit/room/", StringComparison.Ordinal));
        if (thread != null) return RoomKey(thread.Key);
        var link = profile.RoomLinks.FirstOrDefault(x => x.Contact == contact);
        return link == null ? null : Key("net:" + link.Member);
    }

    static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    static string PathFor(string id) => Path.Combine(Catalog.Data, "ChatAvatars",
        Digest(Encoding.ASCII.GetBytes("orbit-avatar-1/" + id)) + ".dat");
    static byte[] Entropy(string id) => Encoding.ASCII.GetBytes("orbit-avatar-1/" + id);
    static bool ImageError(Exception ex) => ex is IOException or InvalidDataException or FormatException or
        UnauthorizedAccessException or CryptographicException or NotSupportedException or COMException or
        ArgumentException or InvalidOperationException or OverflowException;

    // Validate encoded dimensions before asking WIC to decode untrusted data.
    // Baseline and progressive 8-bit JPEGs from the two native clients only.
    static BitmapSource Decode(byte[] jpeg)
    {
        if (jpeg.Length is < 16 or > MaxBytes || jpeg[0] != 255 || jpeg[1] != 216 ||
            jpeg[^2] != 255 || jpeg[^1] != 217) throw new InvalidDataException();
        int offset = 2;
        bool frame = false, scan = false;
        while (offset + 4 < jpeg.Length)
        {
            if (jpeg[offset++] != 255) throw new InvalidDataException();
            while (offset < jpeg.Length && jpeg[offset] == 255) offset++;
            if (offset + 3 >= jpeg.Length) throw new InvalidDataException();
            int kind = jpeg[offset++];
            int size = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(offset));
            if (size < 2 || offset + size > jpeg.Length) throw new InvalidDataException();
            if (kind == 0xda) { scan = true; break; }
            if (kind is >= 0xc0 and <= 0xcf && kind != 0xc4)
            {
                if (frame || kind is not (0xc0 or 0xc2) || size < 11 || jpeg[offset + 2] != 8 ||
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(offset + 3)) != Side ||
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(offset + 5)) != Side) throw new InvalidDataException();
                frame = true;
            }
            offset += size;
        }
        if (!frame || !scan) throw new InvalidDataException();
        using var stream = new MemoryStream(jpeg, writable:false);
        var image = new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        if (image.PixelWidth != Side || image.PixelHeight != Side) throw new InvalidDataException();
        image.Freeze();
        return image;
    }

    internal static byte[] Encode(BitmapSource picture)
    {
        if (picture.PixelWidth != Side || picture.PixelHeight != Side) throw new InvalidDataException();
        // Fresh pixels only. Never copy EXIF, location, original name or embedded thumbnails.
        var rgb = new FormatConvertedBitmap(picture, PixelFormats.Bgr24, null, 0);
        for (int quality = 92; quality >= 20; quality -= 8)
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(rgb, null, null, null));
            using var output = new MemoryStream();
            encoder.Save(output);
            if (output.Length <= MaxBytes) return output.ToArray();
        }
        throw new InvalidDataException();
    }

    static Entry Remember(string path, Entry entry)
    {
        // Bound cached decoded images and misses, including a large directory
        // whose first lookups all return the default monogram.
        if (!memory.ContainsKey(path)) order.Enqueue(path);
        memory[path] = entry;
        while (order.Count > 64) memory.Remove(order.Dequeue());
        return entry;
    }

    static Entry Read(string id)
    {
        string path = PathFor(id);
        lock (gate)
        {
            if (memory.TryGetValue(path, out var item)) return item;
            try
            {
                var file = new FileInfo(path);
                if (file.Exists && file.Length is > 0 and <= MaxBytes + 4096 &&
                    (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                    (file.Directory!.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    using var input = file.OpenRead();
                    byte[] data = new byte[file.Length];
                    input.ReadExactly(data);
                    byte[] jpeg = ProtectedData.Unprotect(data, Entropy(id), DataProtectionScope.CurrentUser);
                    if (jpeg.Length == 1 && jpeg[0] == 0)
                        return Remember(path, Empty with { Updated = file.LastWriteTimeUtc.Ticks });
                    return Remember(path, new(Digest(jpeg), jpeg, Decode(jpeg), file.LastWriteTimeUtc.Ticks));
                }
            }
            catch (Exception ex) when (ImageError(ex)) { /* A missing/corrupt cache is a miss. */ }
            return Remember(path, Empty);
        }
    }

    internal static void SaveOwn(byte[]? jpeg)
    {
        Store(Self, jpeg == null ? "" : Digest(jpeg), jpeg);
        ChangedByUser?.Invoke();
    }

    internal static void Commit(string peer, string hash, byte[]? jpeg) =>
        Store(Key(peer) ?? throw new InvalidDataException(), hash, jpeg);

    static void Store(string id, string hash, byte[]? jpeg)
    {
        if (jpeg is { Length: > MaxBytes } || (jpeg == null ? hash != "" : hash?.Length != 64))
            throw new InvalidDataException();
        byte[]? bytes = jpeg?.ToArray();
        if (bytes != null && Digest(bytes) != hash) throw new InvalidDataException();
        string path = PathFor(id);
        try
        {
            var decoded = bytes == null ? null : Decode(bytes);
            lock (gate)
            {
                var folder = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                // A zero marker remembers a deletion without retaining any
                // photo, so an older image on a linked route cannot reappear.
                byte[] blob = ProtectedData.Protect(bytes ?? [0], Entropy(id), DataProtectionScope.CurrentUser);
                try
                {
                    using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        output.Write(blob);
                    File.Move(tmp, path, overwrite:true);
                }
                finally { File.Delete(tmp); }
                Remember(path, new(hash!, bytes, decoded, File.GetLastWriteTimeUtc(path).Ticks));
            }
        }
        catch (Exception ex) when (ImageError(ex) && ex is not IOException and not InvalidDataException)
        { throw new InvalidDataException("Не удалось сохранить фото профиля.", ex); }
        Changed?.Invoke(id);
    }

    internal static void Bind(Border circle, string? peer, string? alternate = null)
    {
        var initial = circle.Child;
        var fill = circle.Background;
        Observe(circle, peer, alternate, entry =>
        {
            circle.Child = entry.Image == null ? initial : null;
            circle.Background = entry.Image == null ? fill : new ImageBrush(entry.Image) { Stretch = Stretch.UniformToFill };
        });
    }

    internal static void BindWeb(FrameworkElement element, string peer, string? alternate, Action<string> send) =>
        Observe(element, peer, alternate, entry => send(entry.Jpeg == null ? "" : Convert.ToBase64String(entry.Jpeg)));

    // Do not block WPF on disk or DPAPI. Invalidate only a mounted avatar,
    // without replacing chat rows, interrupting a call or changing selection.
    static void Observe(FrameworkElement element, string? peer, string? alternate, Action<Entry> apply)
    {
        string? id = peer == Self ? Self : Key(peer);
        if (id == null) return;
        string? alias = Key(alternate);
        int generation = 0;
        bool attached = false;
        async void Refresh()
        {
            if (!attached || !element.IsVisible) return;
            int request = ++generation;
            var entry = await Task.Run(() => Latest(id, alias));
            if (request == generation && attached && element.IsVisible) apply(entry);
        }
        void ChangedPhoto(string key)
        {
            if ((key == id || key == alias) && !element.Dispatcher.HasShutdownStarted)
                element.Dispatcher.BeginInvoke(Refresh);
        }
        void Connect()
        {
            if (attached) return;
            attached = true;
            Changed += ChangedPhoto;
            Refresh();
        }
        element.Loaded += (_, _) => Connect();
        element.Unloaded += (_, _) => { Changed -= ChangedPhoto; attached = false; generation++; };
        element.IsVisibleChanged += (_, _) => { if (element.IsVisible) Refresh(); };
        if (element.IsLoaded) Connect();
    }
}
