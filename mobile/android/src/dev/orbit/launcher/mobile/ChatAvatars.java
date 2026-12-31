package dev.orbit.launcher.mobile;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.os.Handler;
import android.os.Looper;
import android.util.AtomicFile;
import android.util.LruCache;

import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.Comparator;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/** No network work here. All storage and decoding methods run off the UI thread. */
final class ChatAvatars {
    static final String SELF = "own";
    static final ExecutorService io = Executors.newSingleThreadExecutor();
    private static final LruCache<String, Bitmap> icons = new LruCache<>(32);
    private static final LruCache<String, String> hashes = new LruCache<>(256);

    static String networkKey(String room, String peer) {
        return room.isEmpty() || peer.isEmpty() ? "" : "net:" + room + ":" + peer;
    }

    private static File location(Context context, String key) {
        if (SELF.equals(key)) return new File(context.getNoBackupFilesDir(), "chat-avatar.jpg");
        // Neither filenames nor the cache index contain public IDs.
        return new File(new File(context.getCacheDir(), "orbit-faces"),
                AvatarPolicy.hash(key.getBytes(StandardCharsets.UTF_8)) + ".jpg");
    }

    private static Bitmap decode(byte[] bytes) {
        var options = new BitmapFactory.Options();
        options.inJustDecodeBounds = true;
        BitmapFactory.decodeByteArray(bytes, 0, bytes.length, options);
        if (!"image/jpeg".equals(options.outMimeType) || options.outWidth != AvatarPolicy.SIDE ||
                options.outHeight != AvatarPolicy.SIDE) return null;
        options.inJustDecodeBounds = false;
        options.inSampleSize = 2;
        return BitmapFactory.decodeByteArray(bytes, 0, bytes.length, options);
    }

    private static byte[] read(Context context, String key) {
        File file = location(context, key);
        if (file.length() < 128 || file.length() > AvatarPolicy.LIMIT) return null;
        try {
            byte[] data = new AtomicFile(file).readFully();
            return data.length <= AvatarPolicy.LIMIT ? data : null;
        } catch (IOException | RuntimeException unavailable) { return null; }
    }

    static synchronized String ownHash(Context context) { return cached(context, SELF); }
    static synchronized byte[] ownBytes(Context context) {
        var data = read(context, SELF);
        return AvatarPolicy.matches(ownHash(context), data) ? data : null;
    }

    static synchronized String cached(Context context, String key) {
        if (key.isEmpty()) return "";
        String previous = hashes.get(key);
        if (previous != null && (previous.isEmpty() || location(context, key).isFile())) return previous;
        byte[] data = read(context, key);
        if (data == null) {
            icons.remove(key);
            if (!location(context, key).exists()) hashes.put(key, "");
            else hashes.remove(key);
            return "";
        }
        String digest = AvatarPolicy.hash(data);
        Bitmap bitmap = AvatarPolicy.matches(digest, data) ? decode(data) : null;
        if (bitmap == null) return "";
        hashes.put(key, digest);
        icons.put(key, bitmap);
        return digest;
    }

    // Only the in-memory lookup runs on the main thread.
    static Bitmap memory(String key) { return key.isEmpty() ? null : icons.get(key); }

    static synchronized Bitmap load(Context context, String key) {
        if (key.isEmpty()) return null;
        Bitmap cached = icons.get(key);
        if (cached != null) return cached;
        String hash = cached(context, key);
        if (hash.isEmpty()) return null;
        if ((cached = icons.get(key)) != null) return cached;
        byte[] bytes = read(context, key);
        if (!AvatarPolicy.matches(hash, bytes)) return null;
        Bitmap decoded = decode(bytes);
        if (decoded != null) icons.put(key, decoded);
        return decoded;
    }

    static boolean receive(Context context, String key, String hash, byte[] bytes) {
        if (key == null || !key.startsWith("net:") && !key.startsWith("lan:")) return false;
        return store(context, key, hash, bytes);
    }

    static boolean save(Context context, byte[] jpeg) {
        return store(context, SELF, jpeg == null ? "" : AvatarPolicy.hash(jpeg), jpeg);
    }

    private static synchronized boolean store(Context context, String key, String hash, byte[] bytes) {
        boolean remove = "".equals(hash) && (bytes == null || bytes.length == 0);
        // A peer with no avatar announces an empty revision on each snapshot.
        // Avoid repeated filesystem work in the regular network polling loop.
        if (remove && "".equals(hashes.get(key))) return true;
        if (!remove && !AvatarPolicy.matches(hash, bytes)) return false;
        try {
            var path = location(context, key);
            var file = new AtomicFile(path);
            if (remove) {
                if (!path.isFile() && icons.get(key) == null && hashes.get(key) == null) {
                    hashes.put(key, "");
                    return true;
                }
                file.delete();
                if (path.exists()) return false;
                hashes.put(key, "");
                icons.remove(key);
            } else {
                if (hash.equals(cached(context, key))) return true;
                Bitmap decoded = decode(bytes);
                if (decoded == null) return false;
                var output = file.startWrite();
                try {
                    output.write(bytes);
                    file.finishWrite(output);
                } catch (IOException | RuntimeException error) {
                    file.failWrite(output);
                    return false;
                }
                hashes.put(key, hash);
                icons.put(key, decoded);
                if (!SELF.equals(key)) trim(path.getParentFile());
            }
            new Handler(Looper.getMainLooper()).post(() -> ChatAvatarView.changed(key));
            return true;
        } catch (IOException | RuntimeException unavailable) { return false; }
    }

    private static void trim(File directory) {
        var files = directory.listFiles((dir, name) -> name.endsWith(".jpg"));
        if (files == null || files.length <= 256) return;
        Arrays.sort(files, Comparator.comparingLong(File::lastModified));
        for (int i = 0; i < files.length - 224; ++i) files[i].delete();
    }

    private ChatAvatars() {}
}
