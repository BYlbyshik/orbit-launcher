using System;
using System.IO;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

static class ChatPhoto
{
    internal const int MaximumSize = 2 * 1024 * 1024;
    internal const int MaximumDimension = 1600;
    internal const string Name = "Фото.jpg";

    internal static bool ValidSize(long size) => size is >= 128 and <= MaximumSize;

    static BitmapSource Pixels(Stream source, int maxEdge = MaximumDimension)
    {
        if (!ValidSize(source.Length)) throw new InvalidDataException("Фото превышает допустимый размер.");
        var decoder = new JpegBitmapDecoder(source, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None);
        if (decoder.Frames.Count != 1) throw new InvalidDataException("Некорректное фото.");
        var image = decoder.Frames[0];
        if (image.PixelWidth is <= 0 or > MaximumDimension || image.PixelHeight is <= 0 or > MaximumDimension)
            throw new InvalidDataException("Размер фото превышает допустимый.");
        double scale = Math.Min(1, (double)maxEdge / Math.Max(image.PixelWidth, image.PixelHeight));
        BitmapSource sized = scale < 1 ? new TransformedBitmap(image, new ScaleTransform(scale, scale)) : image;
        var converted = new FormatConvertedBitmap(sized, PixelFormats.Bgr24, null, 0);
        int stride = sized.PixelWidth * 3;
        var pixels = new byte[stride * sized.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var result = BitmapSource.Create(sized.PixelWidth, sized.PixelHeight, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
        result.Freeze();
        return result;
    }

    internal static byte[] Normalize(byte[] bytes)
    {
        using var source = new MemoryStream(bytes, writable: false);
        var image = Pixels(source);
        using var output = new MemoryStream();
        var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(output);
        if (!ValidSize(output.Length)) throw new InvalidDataException("Фото превышает допустимый размер.");
        return output.ToArray();
    }

    // Desktop drafts can be larger than a wire photo. Keep incoming JPEG checks
    // strict and apply the larger input limits only to explicitly selected drafts.
    internal static byte[] NormalizeDraft(byte[] bytes, CancellationToken token)
    {
        if (bytes.Length is < 24 or > LocalMessenger.MaxClipboardImageSize)
            throw new InvalidDataException("Выберите изображение PNG или JPEG до 16 МБ.");
        bool png = bytes[0] == 0x89 && bytes.AsSpan(1, 7).SequenceEqual("PNG\r\n\u001a\n"u8);
        if (!png && !(bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff))
            throw new InvalidDataException("Отправить как фото можно PNG или JPEG.");

        try
        {
            using var source = new MemoryStream(bytes, writable: false);
            const BitmapCreateOptions options = BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile;
            BitmapDecoder decoder = png ? new PngBitmapDecoder(source, options, BitmapCacheOption.None) :
                new JpegBitmapDecoder(source, options, BitmapCacheOption.None);
            if (decoder.Frames.Count != 1) throw new InvalidDataException("Выберите одно изображение.");
            var frame = decoder.Frames[0];
            int width = frame.PixelWidth, height = frame.PixelHeight;
            if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || (long)width * height > 32_000_000)
                throw new InvalidDataException("Изображение слишком большое. Уменьшите его или отправьте файлом.");
            int orientation = png ? 1 : Orientation(frame);
            token.ThrowIfCancellationRequested();

            // Request a scaled decode before copying pixels. Never propagate the
            // original metadata (which may include GPS coordinates) into the JPEG.
            source.Position = 0;
            double scale = Math.Min(1, (double)MaximumDimension / Math.Max(width, height));
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = source;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = Math.Max(1, (int)Math.Round(width * scale));
            image.DecodePixelHeight = Math.Max(1, (int)Math.Round(height * scale));
            image.Rotation = orientation switch
            {
                3 or 4 => Rotation.Rotate180,
                5 or 6 => Rotation.Rotate90,
                7 or 8 => Rotation.Rotate270,
                _ => Rotation.Rotate0
            };
            image.EndInit();
            BitmapSource oriented = orientation is 2 or 4 or 5 or 7
                ? new TransformedBitmap(image, new ScaleTransform(-1, 1)) : image;
            var pixels = new FormatConvertedBitmap(oriented, PixelFormats.Bgr24, null, 0);
            using var output = new MemoryStream();
            foreach (int quality in new[] { 88, 78, 64 })
            {
                token.ThrowIfCancellationRequested();
                output.SetLength(0);
                var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(BitmapFrame.Create(pixels));
                encoder.Save(output);
                if (ValidSize(output.Length)) return output.ToArray();
            }
            throw new InvalidDataException("Фото не удалось сжать до 2 МБ. Отправьте оригинал файлом.");
        }
        catch (Exception ex) when (ex is NotSupportedException or FormatException or ArgumentException or
            OverflowException or System.Runtime.InteropServices.ExternalException)
        {
            throw new InvalidDataException("Не удалось прочитать изображение. Выберите другой PNG или JPEG.", ex);
        }
    }

    static int Orientation(BitmapFrame frame)
    {
        try
        {
            return frame.Metadata is BitmapMetadata metadata &&
                metadata.GetQuery("/app1/ifd/{ushort=274}") is ushort value ? value : 1;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or
            System.Runtime.InteropServices.COMException) { return 1; }
    }

    internal static BitmapSource Load(string path)
    {
        using var source = File.OpenRead(path);
        return Pixels(source);
    }

    internal static BitmapSource LoadPreview(string path)
    {
        using var source = File.OpenRead(path);
        return Pixels(source, 512);
    }

    internal static bool Validate(Stream source)
    {
        try { _ = Pixels(source); return true; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or
            FormatException or ArgumentException or System.Runtime.InteropServices.ExternalException) { return false; }
    }
}
