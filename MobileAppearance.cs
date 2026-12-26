using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed record MobileAppearance(string Background = "#102127", string Surface = "#172B34", string Accent = "#99EBCB",
    int Opacity = 100, int Shade = 48, string? Wallpaper = null)
{
    internal static MobileAppearance Default { get; } = new();

    internal MobileAppearance WithTheme(GameConsoleTheme theme)
    {
        var colors = GameConsoleWindow.ConsoleColors(theme);
        return this with { Background = colors.Back, Surface = colors.Panel, Accent = colors.Accent };
    }

    internal static MobileAppearance Normalize(MobileAppearance? look) => look is null ? Default : new(
        Hex(look.Background, Default.Background), Hex(look.Surface, Default.Surface), Hex(look.Accent, Default.Accent),
        Math.Clamp(look.Opacity, 45, 100), Math.Clamp(look.Shade, 0, 85),
        ValidWallpaper(look.Wallpaper) ? look.Wallpaper!.ToUpperInvariant() : null);

    internal static bool ValidWallpaper(string? id) => id is { Length: 64 } && id.All(Uri.IsHexDigit);

    static string Hex(string? value, string fallback) => value is { Length: 7 } && value[0] == '#' &&
        value.Skip(1).All(Uri.IsHexDigit) ? value.ToUpperInvariant() : fallback;
}

sealed record MobileWallpaper(string Id, byte[] Jpeg, BitmapSource Preview)
{
    internal const int MaximumSize = 768 * 1024;
    const int MaximumEdge = 1440;
    const int MaximumImportSize = 32 * 1024 * 1024;

    internal static MobileWallpaper Import(string path)
    {
        using var source = File.OpenRead(path);
        if (source.Length is < 128 or > MaximumImportSize) throw new InvalidDataException("Выберите изображение до 32 МБ.");
        var metadata = BitmapDecoder.Create(source, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
        if (metadata.Frames.Count == 0) throw new InvalidDataException("Изображение не содержит кадра.");
        var frame = metadata.Frames[0];
        int largest = Math.Max(frame.PixelWidth, frame.PixelHeight);
        if (frame.PixelWidth < 1 || frame.PixelHeight < 1 || largest > 16000 ||
            (long)frame.PixelWidth * frame.PixelHeight > 80000000)
            throw new InvalidDataException("Изображение слишком большое.");
        int orientation = Orientation(frame);
        source.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = source;
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (frame.PixelWidth >= frame.PixelHeight) image.DecodePixelWidth = Math.Min(largest, MaximumEdge);
        else image.DecodePixelHeight = Math.Min(largest, MaximumEdge);
        image.Rotation = orientation switch
        {
            3 or 4 => Rotation.Rotate180,
            5 or 6 => Rotation.Rotate90,
            7 or 8 => Rotation.Rotate270,
            _ => Rotation.Rotate0
        };
        image.EndInit();

        BitmapSource corrected = orientation is 2 or 4 or 5 or 7
            ? new TransformedBitmap(image, new ScaleTransform(-1, 1)) : image;
        using var buffer = new MemoryStream();
        foreach (int quality in new[] { 85, 72, 58 })
        {
            buffer.SetLength(0);
            var jpeg = new JpegBitmapEncoder { QualityLevel = quality };
            jpeg.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(corrected, PixelFormats.Bgr24, null, 0)));
            jpeg.Save(buffer);
            if (buffer.Length <= MaximumSize) return Decode(buffer.ToArray());
        }
        throw new InvalidDataException("Обои не удалось уменьшить до допустимого размера.");
    }

    static int Orientation(BitmapFrame image)
    {
        try
        {
            if (image.Metadata is not BitmapMetadata metadata) return 1;
            return metadata.GetQuery("/app1/ifd/{ushort=274}") is ushort value ? value : 1;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or
            System.Runtime.InteropServices.COMException) { return 1; }
    }

    internal static MobileWallpaper? Read(string folder, string id)
    {
        if (!MobileAppearance.ValidWallpaper(id)) return null;
        try
        {
            using var image = File.OpenRead(Path.Combine(folder, id + ".jpg"));
            if (image.Length is < 128 or > MaximumSize) return null;
            byte[] data = new byte[(int)image.Length];
            image.ReadExactly(data);
            if (!Convert.ToHexString(SHA256.HashData(data)).Equals(id, StringComparison.OrdinalIgnoreCase)) return null;
            return Decode(data);
        }
        catch (Exception ex) when (ImageError(ex)) { return null; }
    }

    static MobileWallpaper Decode(byte[] jpeg)
    {
        using var source = new MemoryStream(jpeg, writable: false);
        var decoder = new JpegBitmapDecoder(source, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        if (frame.PixelWidth is < 1 or > MaximumEdge || frame.PixelHeight is < 1 or > MaximumEdge)
            throw new InvalidDataException("Неверный размер обоев.");
        frame.Freeze();
        return new MobileWallpaper(Convert.ToHexString(SHA256.HashData(jpeg)), jpeg, frame);
    }

    internal static bool ImageError(Exception ex) => ex is IOException or UnauthorizedAccessException or NotSupportedException or
        ArgumentException or InvalidOperationException or FormatException or System.Runtime.InteropServices.COMException;
}

sealed partial class MobileHost
{
    MobileAppearance appearance = MobileAppearance.Default;
    MobileWallpaper? wallpaper;

    internal void UpdateAppearance(MobileAppearance next, MobileWallpaper? image, int? scale = null)
    {
        var normalized = MobileAppearance.Normalize(next);
        lock (gate)
        {
            if (closed) return;
            wallpaper = image?.Id == normalized.Wallpaper ? image : null;
            var visible = normalized with { Wallpaper = wallpaper?.Id };
            int nextScale = scale.HasValue ? Math.Clamp(scale.Value, 85, 125) : uiScale;
            if (appearance == visible && uiScale == nextScale) return;
            appearance = visible;
            uiScale = nextScale;
            ChangePanel();
        }
    }

    async Task SendWallpaper(Command command, Stream connection, CancellationToken token)
    {
        Reply reply;
        byte[]? body = null;
        lock (gate)
        {
            if (closed || command.Device == Guid.Empty || !ValidSecret(command.Key)) reply = new Reply("denied");
            else
            {
                string digest = Convert.ToHexString(SHA256.HashData(Convert.FromHexString(command.Key!)));
                if (!devices.Any(entry => entry.Device.Id == command.Device && MatchesSecret(entry.KeyHash, digest)))
                    reply = new Reply("denied");
                else if (wallpaper is not { } current || command.WallpaperId != current.Id) reply = new Reply("changed");
                else
                {
                    body = current.Jpeg;
                    reply = new Reply("wallpaper", Length: body.Length);
                }
            }
        }
        await WriteReply(connection, reply, token).ConfigureAwait(false);
        if (body is not null) await connection.WriteAsync(body, token).ConfigureAwait(false);
    }
}
