using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed record ChatAttachmentDraft(string Name, long Length, string? Path, byte[]? Png, BitmapSource? Preview)
{
    internal VoiceClip? Voice { get; init; }
    internal bool SendAsPhoto { get; init; }
    internal bool CanSendAsPhoto => Preview != null && (Png != null ||
        System.IO.Path.GetExtension(Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg");
    long LastWrite { get; init; }

    // Take ownership of the clipboard data on the dispatcher. Do image encoding,
    // thumbnail generation and disk access only when the delegate runs on a worker.
    internal static Func<ChatAttachmentDraft>? Capture(IDataObject data)
    {
        if (data.GetDataPresent(DataFormats.FileDrop))
        {
            if (data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } paths)
                throw new InvalidDataException("Выберите один файл для этого сообщения.");
            string path = paths[0];
            return () => FromFile(path);
        }
        if (!data.GetDataPresent(DataFormats.Bitmap) || data.GetData(DataFormats.Bitmap) is not BitmapSource image)
            return null;
        CheckDimensions(image);
        var source = image.IsFrozen ? image : image.CloneCurrentValue();
        if (!source.IsFrozen) source.Freeze();
        return () => FromBitmap(source);
    }

    static void CheckDimensions(BitmapSource image)
    {
        if (image.PixelWidth is <= 0 or > 8192 || image.PixelHeight is <= 0 or > 8192 ||
            (long)image.PixelWidth * image.PixelHeight > 32_000_000)
            throw new InvalidDataException("Изображение слишком большое. Прикрепите его как файл.");
    }

    internal async Task SendAsync(LocalMessenger service, string conversation, string caption, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Voice != null)
            await service.OfferVoiceClip(conversation, Voice, token, caption).ConfigureAwait(false);
        else if (CanSendAsPhoto && SendAsPhoto)
        {
            byte[] photo = Png ?? await ReadPhoto(token).ConfigureAwait(false);
            await service.OfferChatPhoto(conversation, photo, caption, token).ConfigureAwait(false);
        }
        else if (Png != null)
            await service.OfferClipboardImage(conversation, Png, token, caption).ConfigureAwait(false);
        else if (Path != null)
            await service.OfferFile(conversation, Path, token, caption).ConfigureAwait(false);
        else throw new InvalidDataException("Вложение недоступно.");
    }

    async Task<byte[]> ReadPhoto(CancellationToken token)
    {
        using var file = new FileStream(Path!, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        if (Length is <= 0 or > LocalMessenger.MaxClipboardImageSize ||
            file.Length != Length || File.GetLastWriteTimeUtc(Path!).Ticks != LastWrite)
            throw new IOException("Изображение изменилось. Прикрепите его заново.");
        var bytes = new byte[(int)Length];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
                FormatException or InvalidDataException or ArgumentException or System.Runtime.InteropServices.ExternalException) { }
        }
        var draft = new ChatAttachmentDraft(file.Name, length, file.FullName, null, preview)
            { LastWrite = file.LastWriteTimeUtc.Ticks };
        return draft with { SendAsPhoto = draft.CanSendAsPhoto };
    }

    internal static ChatAttachmentDraft FromBitmap(BitmapSource source)
    {
        CheckDimensions(source);
        using var buffer = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        encoder.Save(buffer);
        if (buffer.Length > LocalMessenger.MaxClipboardImageSize)
            throw new InvalidDataException("Изображение превышает 16 МБ. Уменьшите его и вставьте снова.");

        buffer.Position = 0;
        var thumbnail = Thumbnail(buffer);
        return new ChatAttachmentDraft("Изображение.png", buffer.Length, null, buffer.ToArray(), thumbnail)
            { SendAsPhoto = true };
    }

    static BitmapSource Thumbnail(Stream source)
    {
        var dimensions = BitmapDecoder.Create(source, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        CheckDimensions(dimensions);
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
