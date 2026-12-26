using System;
using System.IO;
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
