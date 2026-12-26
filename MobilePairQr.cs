using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZXing;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace Orbit;

static class MobilePairQr
{
    internal static BitmapSource Render(string invitation)
    {
        var matrix = new QRCodeWriter().encode(invitation, BarcodeFormat.QR_CODE, 0, 0,
            new Dictionary<EncodeHintType, object>
            {
                [EncodeHintType.MARGIN] = 4,
                [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.M
            });
        var pixels = new byte[matrix.Width * matrix.Height];
        for (int y = 0; y < matrix.Height; y++)
            for (int x = 0; x < matrix.Width; x++)
                pixels[y * matrix.Width + x] = matrix[x, y] ? (byte)0 : (byte)255;
        var image = BitmapSource.Create(matrix.Width, matrix.Height, 96, 96, PixelFormats.Gray8, null,
            pixels, matrix.Width);
        image.Freeze();
        return image;
    }
}
