package dev.orbit.launcher.mobile;

import android.content.ContentResolver;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Matrix;
import android.media.ExifInterface;
import android.net.Uri;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;

final class ChatPhotoDraft {
    private static final int MAX_EDGE = 1600;
    final byte[] jpeg;
    final Bitmap thumbnail;

    private ChatPhotoDraft(byte[] jpeg, Bitmap thumbnail) {
        this.jpeg = jpeg;
        this.thumbnail = thumbnail;
    }

    static ChatPhotoDraft read(ContentResolver resolver, Uri uri) throws IOException {
        if (!"content".equals(uri.getScheme())) throw new IOException("Недоступный источник фото.");
        return read(() -> open(resolver, uri));
    }

    static ChatPhotoDraft captured(byte[] jpeg) throws IOException {
        return read(() -> new ByteArrayInputStream(jpeg));
    }

    private interface Source { InputStream open() throws IOException; }

    static Bitmap avatarSource(ContentResolver resolver, Uri uri) throws IOException {
        if (!"content".equals(uri.getScheme())) throw new IOException("Недоступный источник фото.");
        return decode(() -> open(resolver, uri), 1024);
    }

    private static Bitmap decode(Source source, int maxEdge) throws IOException {
        var bounds = new BitmapFactory.Options();
        bounds.inJustDecodeBounds = true;
        try (InputStream input = source.open()) {
            BitmapFactory.decodeStream(input, null, bounds);
        }
        int edge = Math.max(bounds.outWidth, bounds.outHeight);
        if (bounds.outWidth < 1 || bounds.outHeight < 1 || edge > 32000 ||
                (long)bounds.outWidth * bounds.outHeight > 160000000L) throw new IOException("Фото слишком большое или повреждено.");
        var options = new BitmapFactory.Options();
        options.inSampleSize = 1;
        while (edge / (options.inSampleSize * 2) >= maxEdge) options.inSampleSize *= 2;
        Bitmap image;
        try (InputStream input = source.open()) {
            image = BitmapFactory.decodeStream(input, null, options);
        }
        if (image == null) throw new IOException("Не удалось прочитать фото.");
        Bitmap scaled = null;
        try {
            var transform = "image/jpeg".equals(bounds.outMimeType) ? orientation(source) : new Matrix();
            int actual = Math.max(image.getWidth(), image.getHeight());
            if (actual > maxEdge) transform.postScale((float)maxEdge / actual, (float)maxEdge / actual);
            scaled = Bitmap.createBitmap(image, 0, 0, image.getWidth(), image.getHeight(), transform, true);
            return scaled;
        } finally { if (scaled != image) image.recycle(); }
    }

    private static ChatPhotoDraft read(Source source) throws IOException {
        Bitmap scaled = decode(source, MAX_EDGE);
        try {
            var bytes = new ByteArrayOutputStream();
            for (int quality : new int[] { 87, 72, 56 }) {
                bytes.reset();
                if (scaled.compress(Bitmap.CompressFormat.JPEG, quality, bytes) &&
                        bytes.size() >= 128 && bytes.size() <= OrbitLink.MAX_PHOTO_BYTES) {
                    float ratio = Math.min(1f, 136f / Math.max(scaled.getWidth(), scaled.getHeight()));
                    Bitmap small = Bitmap.createScaledBitmap(scaled, Math.max(1, Math.round(scaled.getWidth() * ratio)),
                            Math.max(1, Math.round(scaled.getHeight() * ratio)), true);
                    if (small == scaled) small = scaled.copy(Bitmap.Config.ARGB_8888, false);
                    return new ChatPhotoDraft(bytes.toByteArray(), small);
                }
            }
            throw new IOException("Фото не помещается в 2 МБ.");
        } finally { scaled.recycle(); }
    }

    static Bitmap view(byte[] jpeg) throws IOException { return view(jpeg, MAX_EDGE); }

    static Bitmap preview(byte[] jpeg) throws IOException { return view(jpeg, 640); }

    private static Bitmap view(byte[] jpeg, int limit) throws IOException {
        var bounds = new BitmapFactory.Options();
        bounds.inJustDecodeBounds = true;
        BitmapFactory.decodeByteArray(jpeg, 0, jpeg.length, bounds);
        if (!"image/jpeg".equals(bounds.outMimeType) || bounds.outWidth < 1 || bounds.outHeight < 1 ||
                Math.max(bounds.outWidth, bounds.outHeight) > MAX_EDGE) throw new IOException("Некорректное фото.");
        var options = new BitmapFactory.Options();
        options.inSampleSize = 1;
        int edge = Math.max(bounds.outWidth, bounds.outHeight);
        while (edge / options.inSampleSize > limit) options.inSampleSize *= 2;
        Bitmap image = BitmapFactory.decodeByteArray(jpeg, 0, jpeg.length, options);
        if (image == null) throw new IOException("Не удалось открыть фото.");
        return image;
    }

    private static InputStream open(ContentResolver resolver, Uri uri) throws IOException {
        InputStream input = resolver.openInputStream(uri);
        if (input == null) throw new IOException("Фото недоступно.");
        return input;
    }

    private static Matrix orientation(Source source) {
        var matrix = new Matrix();
        try (InputStream input = source.open()) {
            int value = new ExifInterface(input).getAttributeInt(ExifInterface.TAG_ORIENTATION, ExifInterface.ORIENTATION_NORMAL);
            switch (value) {
                case ExifInterface.ORIENTATION_FLIP_HORIZONTAL: matrix.setScale(-1, 1); break;
                case ExifInterface.ORIENTATION_ROTATE_180: matrix.setRotate(180); break;
                case ExifInterface.ORIENTATION_FLIP_VERTICAL: matrix.setScale(1, -1); break;
                case ExifInterface.ORIENTATION_TRANSPOSE: matrix.setRotate(90); matrix.postScale(-1, 1); break;
                case ExifInterface.ORIENTATION_ROTATE_90: matrix.setRotate(90); break;
                case ExifInterface.ORIENTATION_TRANSVERSE: matrix.setRotate(-90); matrix.postScale(-1, 1); break;
                case ExifInterface.ORIENTATION_ROTATE_270: matrix.setRotate(-90); break;
                default: break;
            }
        } catch (IOException | RuntimeException ignored) { }
        return matrix;
    }
}
