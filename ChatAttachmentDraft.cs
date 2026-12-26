using System;
using System.IO;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed record ChatAttachmentDraft(string Name, long Length, string? Path, byte[]? Png, BitmapSource? Preview)
{
    internal VoiceClip? Voice { get; init; }

    internal static ChatAttachmentDraft FromVoice(VoiceClip voice) =>
        new(VoiceClip.Title, voice.Wav.Length, null, null, null) { Voice = voice };

    internal static ChatAttachmentDraft FromFile(string path)
    {
        var file = new FileInfo(path);
        long length = file.Length;

        BitmapSource? preview = null;
        if (length <= LocalMessenger.MaxClipboardImageSize &&
            file.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif")
        {
            try
            {
                using var source = file.OpenRead();
                preview = Thumbnail(source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException) { }
        }
        return new ChatAttachmentDraft(file.Name, length, file.FullName, null, preview);
    }

    internal static ChatAttachmentDraft FromBitmap(BitmapSource source)
    {
        using var buffer = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        encoder.Save(buffer);
        if (buffer.Length > LocalMessenger.MaxClipboardImageSize)
            throw new InvalidDataException("Изображение превышает 16 МБ. Уменьшите его и вставьте снова.");

        buffer.Position = 0;
        var thumbnail = Thumbnail(buffer);
        return new ChatAttachmentDraft("Изображение.png", buffer.Length, null, buffer.ToArray(), thumbnail);
    }

    static BitmapSource Thumbnail(Stream source)
    {
        var dimensions = BitmapDecoder.Create(source, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        bool tall = dimensions.PixelHeight > dimensions.PixelWidth;
        int target = Math.Min(160, tall ? dimensions.PixelHeight : dimensions.PixelWidth);
        source.Position = 0;

        var thumbnail = new BitmapImage();
        thumbnail.BeginInit();
        thumbnail.CacheOption = BitmapCacheOption.OnLoad;
        if (tall) thumbnail.DecodePixelHeight = target;
        else thumbnail.DecodePixelWidth = target;
        thumbnail.StreamSource = source;
        thumbnail.EndInit();
        thumbnail.Freeze();
        return thumbnail;
    }
}
