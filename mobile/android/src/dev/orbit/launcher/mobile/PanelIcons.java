package dev.orbit.launcher.mobile;

import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.os.Handler;
import android.os.Looper;
import android.util.LruCache;
import android.widget.ImageView;

import java.io.IOException;
import java.net.Socket;
import java.util.ArrayList;
import java.util.Base64;
import java.util.LinkedHashMap;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;

/** Only the visible layout is requested. No files or credentials are cached. */
final class PanelIcons {
    private static final class Request {
        final String id, hash;
        final ArrayList<ImageView> targets = new ArrayList<>();
        final ArrayList<Runnable> callbacks = new ArrayList<>();

        Request(String id, String hash) { this.id = id; this.hash = hash; }

        void display(Bitmap image) {
            for (ImageView target : targets) target.setImageBitmap(image);
            for (Runnable ready : callbacks) ready.run();
        }
    }

    private final LruCache<String,Bitmap> images = new LruCache<String,Bitmap>(14 * 1024 * 1024) {
        @Override protected int sizeOf(String key, Bitmap bitmap) {
            return bitmap.getAllocationByteCount() + 2 * key.length();
        }
    };
    private final LinkedHashMap<String,Request> pending = new LinkedHashMap<>();
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ThreadPoolExecutor decoder = new ThreadPoolExecutor(0, 1, 8, TimeUnit.SECONDS,
            new LinkedBlockingQueue<>(), r -> new Thread(r, "Orbit-icons"));
    private volatile int generation;
    private volatile Socket active;

    void reset() {
        generation++;
        pending.clear();
        decoder.getQueue().clear();
        ui.removeCallbacksAndMessages(null);
        Socket socket = active;
        if (socket != null) try { socket.close(); } catch (IOException ignored) { }
    }

    void clear() {
        reset();
        images.evictAll();
    }

    void close() {
        clear();
        decoder.shutdownNow();
    }

    void show(ImageView target, String encoded, String hash, String id, Runnable ready) {
        if (decoder.isShutdown()) return;
        if (hash.length() == 64) {
            Bitmap sharp = images.get(hash);
            if (sharp != null) {
                target.setImageBitmap(sharp);
                ready.run();
                return;
            }
            var item = pending.computeIfAbsent(hash, key -> new Request(id, key));
            item.targets.add(target);
            item.callbacks.add(ready);
        }
        // Keep the 32px preview usable on older hosts and during a slow transfer.
        if (encoded.isEmpty() || encoded.length() > 3600) return;
        Bitmap cached = images.get(encoded);
        if (cached != null) {
            target.setImageBitmap(cached);
            ready.run();
            return;
        }
        int expected = generation;
        decoder.execute(() -> {
            if (generation != expected) return;
            Bitmap bitmap;
            try { bitmap = decode(Base64.getDecoder().decode(encoded), true); }
            catch (IllegalArgumentException ignored) { return; }
            if (bitmap == null || generation != expected) return;
            ui.post(() -> {
                if (generation != expected) return;
                images.put(encoded, bitmap);
                target.setImageBitmap(bitmap);
                ready.run();
            });
        });
    }

    void load(OrbitLink link, String revision) {
        if (pending.isEmpty() || link == null || revision.isEmpty() || decoder.isShutdown()) return;
        var requests = new ArrayList<>(pending.values());
        pending.clear();
        int expected = generation;
        decoder.execute(() -> {
            for (int start = 0; start < requests.size() && expected == generation; start += 6) {
                var batch = requests.subList(start, Math.min(requests.size(), start + 6));
                String[] ids = new String[batch.size()];
                for (int i = 0; i < ids.length; i++) ids[i] = batch.get(i).id;
                byte[][] data = null;
                for (int attempt = 0; attempt < 2 && expected == generation; attempt++) {
                    try (Socket socket = new Socket()) {
                        active = socket;
                        if (expected != generation) return;
                        data = link.panelIcons(revision, ids, socket);
                        break;
                    } catch (Exception unavailable) {
                        if (expected != generation || attempt > 0) return;
                        try { Thread.sleep(250); }
                        catch (InterruptedException stopped) { Thread.currentThread().interrupt(); return; }
                    } finally { active = null; }
                }
                if (data == null) return;
                for (int i = 0; i < data.length && expected == generation; i++) {
                    Request request = batch.get(i);
                    try {
                        if (!OrbitLink.matchesIcon(data[i], request.hash)) continue;
                        Bitmap bitmap = decode(data[i], false);
                        if (bitmap == null || expected != generation) continue;
                        ui.post(() -> {
                            if (generation != expected) return;
                            images.put(request.hash, bitmap);
                            request.display(bitmap);
                        });
                    } catch (Exception ignored) { /* Keep this tile's preview. */ }
                }
            }
        });
    }

    private static Bitmap decode(byte[] data, boolean preview) {
        var bounds = new BitmapFactory.Options();
        bounds.inJustDecodeBounds = true;
        BitmapFactory.decodeByteArray(data, 0, data.length, bounds);
        if (bounds.outWidth != bounds.outHeight || bounds.outWidth < 1 || bounds.outWidth > 256 ||
                (preview && bounds.outWidth != 32) || !"image/png".equals(bounds.outMimeType)) return null;
        return BitmapFactory.decodeByteArray(data, 0, data.length);
    }
}
