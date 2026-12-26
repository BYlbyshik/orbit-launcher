package dev.orbit.launcher.mobile;

import android.graphics.Bitmap;

import com.google.zxing.BarcodeFormat;
import com.google.zxing.EncodeHintType;
import com.google.zxing.WriterException;
import com.google.zxing.qrcode.QRCodeWriter;
import com.google.zxing.qrcode.decoder.ErrorCorrectionLevel;

import java.util.Collections;

final class ContactQr {
    private ContactQr() { }

    // One pixel per module including the standard quiet zone. The ImageView
    // uses integer scaling so the same bitmap stays sharp after rotation.
    static Bitmap encode(String contactCode) throws WriterException {
        var matrix = new QRCodeWriter().encode(contactCode, BarcodeFormat.QR_CODE, 0, 0,
                Collections.singletonMap(EncodeHintType.ERROR_CORRECTION, ErrorCorrectionLevel.M));
        int size = matrix.getWidth();
        int[] pixels = new int[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                pixels[y * size + x] = matrix.get(x, y) ? 0xFF0C1C29 : 0xFFFFFFFF;
        var bitmap = Bitmap.createBitmap(pixels, size, size, Bitmap.Config.ARGB_8888);
        bitmap.setDensity(Bitmap.DENSITY_NONE);
        return bitmap;
    }
}
