package dev.orbit.launcher.mobile;

import android.content.ContentResolver;
import android.graphics.BitmapFactory;
import android.media.Image;
import android.net.Uri;

import com.google.zxing.BinaryBitmap;
import com.google.zxing.DecodeHintType;
import com.google.zxing.LuminanceSource;
import com.google.zxing.PlanarYUVLuminanceSource;
import com.google.zxing.RGBLuminanceSource;
import com.google.zxing.ReaderException;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;

import java.io.IOException;
import java.util.Collections;
import java.util.Map;

final class PairQr {
    private static final Map<DecodeHintType, ?> HINTS = Collections.singletonMap(DecodeHintType.TRY_HARDER, Boolean.TRUE);
    private final QRCodeReader reader = new QRCodeReader();

    String camera(Image image, byte[] luminance) {
        int width = image.getWidth(), height = image.getHeight();
        var plane = image.getPlanes()[0];
        if (plane.getPixelStride() != 1 || luminance.length < width * height) return null;
        var pixels = plane.getBuffer();
        int start = pixels.position(), rowStride = plane.getRowStride();
        if (rowStride < width || pixels.remaining() < rowStride * (height - 1) + width) return null;
        for (int row = 0; row < height; row++) {
            pixels.position(start + row * rowStride);
            pixels.get(luminance, row * width, width);
        }
        return read(new PlanarYUVLuminanceSource(luminance, width, height, 0, 0, width, height, false));
    }

    String image(ContentResolver resolver, Uri source) throws IOException {
        var sizing = new BitmapFactory.Options();
        sizing.inJustDecodeBounds = true;
        try (var input = resolver.openInputStream(source)) {
            BitmapFactory.decodeStream(input, null, sizing);
        }
        int side = Math.max(sizing.outWidth, sizing.outHeight);
        if (sizing.outWidth <= 0 || sizing.outHeight <= 0) throw new IOException("Не удалось открыть изображение.");
        var options = new BitmapFactory.Options();
        options.inSampleSize = 1;
        while (side / options.inSampleSize > 1800) options.inSampleSize *= 2;
        try (var input = resolver.openInputStream(source)) {
            var bitmap = BitmapFactory.decodeStream(input, null, options);
            if (bitmap == null) throw new IOException("Не удалось открыть изображение.");
            try {
                int width = bitmap.getWidth(), height = bitmap.getHeight();
                var pixels = new int[width * height];
                bitmap.getPixels(pixels, 0, width, 0, 0, width, height);
                return read(new RGBLuminanceSource(width, height, pixels));
            } finally { bitmap.recycle(); }
        }
    }

    private String read(LuminanceSource source) {
        try {
            return reader.decode(new BinaryBitmap(new HybridBinarizer(source)), HINTS).getText().trim();
        } catch (ReaderException noCode) {
            return null;
        } finally { reader.reset(); }
    }
}
