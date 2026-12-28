package dev.orbit.launcher.mobile;

import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.os.Handler;
import android.os.Looper;
import android.util.LruCache;
import android.widget.ImageView;

import java.util.Base64;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;

/** Owned by one Activity. Only the worker touches compressed icon data. */
final class PanelIcons {
    // At most 96 32x32 bitmaps and their bounded encoded keys. No disk cache.
    private final LruCache<String,Bitmap> images = new LruCache<>(96);
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ThreadPoolExecutor decoder = new ThreadPoolExecutor(0, 1, 8, TimeUnit.SECONDS,
            new LinkedBlockingQueue<>(), r -> new Thread(r, "Orbit-icons"));
    private volatile int generation;

    void reset() {
        generation++;
        decoder.getQueue().clear();
        ui.removeCallbacksAndMessages(null);
    }

    void close() {
        reset();
        decoder.shutdownNow();
        images.evictAll();
    }

    void show(ImageView target, String encoded, Runnable ready) {
        if (encoded.isEmpty() || encoded.length() > 3600 || decoder.isShutdown()) return;
        Bitmap cached = images.get(encoded);
        if (cached != null) {
            target.setImageBitmap(cached);
            ready.run();
            return;
        }
        int expected = generation;
        decoder.execute(() -> {
            if (generation != expected) return;
            Bitmap bitmap = decode(encoded);
            if (bitmap == null || generation != expected) return;
            ui.post(() -> {
                if (generation != expected) return;
                images.put(encoded, bitmap);
                target.setImageBitmap(bitmap);
                ready.run();
            });
        });
    }

    private static Bitmap decode(String encoded) {
        try {
            byte[] data = Base64.getDecoder().decode(encoded);
            var bounds = new BitmapFactory.Options();
            bounds.inJustDecodeBounds = true;
            BitmapFactory.decodeByteArray(data, 0, data.length, bounds);
            if (bounds.outWidth != 32 || bounds.outHeight != 32) return null;
            return BitmapFactory.decodeByteArray(data, 0, data.length);
        } catch (IllegalArgumentException ignored) {
            return null;
        }
    }
}
