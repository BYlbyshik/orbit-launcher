package dev.orbit.launcher.mobile;

import android.content.Context;
import android.content.SharedPreferences;
import android.graphics.Bitmap;
import android.graphics.Color;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.os.Handler;
import android.os.Looper;
import android.util.AtomicFile;
import android.view.View;
import android.widget.FrameLayout;
import android.widget.ImageView;

import org.json.JSONObject;

import java.io.File;
import java.io.IOException;
import java.lang.ref.WeakReference;
import java.nio.file.Files;
import java.security.MessageDigest;
import java.util.Objects;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.Consumer;

final class PhoneAppearance {
    private static final String LOOK = "mobile-look";
    private static final String CUSTOM = "mobile-look-custom";
    private static final String LEGACY_SCALE = "ui-scale";
    private static final String PC_LOOK = "mobile-look-pc";
    private static final String PC_ORIGIN = "mobile-look-pc-origin";
    private static final Object PC_FILE_LOCK = new Object();
    // Separate activities can reuse the dashboard wallpaper without decoding
    // another full image or keeping any Activity alive. Accessed on the UI thread.
    private static WeakReference<Bitmap> displayedImage = new WeakReference<>(null);
    private static String displayedId;
    private final MainActivity activity;
    private final SharedPreferences preferences;
    private final AtomicFile pcWallpaper;
    private final ExecutorService io = Executors.newFixedThreadPool(2);
    private final Handler ui = new Handler(Looper.getMainLooper());
    private MobileAppearance own, remote;
    private Bitmap ownImage, remoteImage;
    private boolean custom, closed;
    private int legacyScale;
    private OrbitLink computer;
    private String pin;
    private String fetching;
    private MobileAppearanceEditor editor;

    // Both live views and activities restored from a saved task follow the
    // same rule. Neither the visible screen nor PC availability changes it.
    static final class Source {
        static boolean follows(boolean custom, boolean cached) {
            return MobileEdition.PANEL && !custom && cached;
        }

        static boolean matches(String trusted, String peer) {
            return MobileEdition.PANEL && trusted != null && trusted.length() == 64 && trusted.equalsIgnoreCase(peer);
        }

        static boolean accepts(String trusted, String peer, String state) {
            return matches(trusted, peer) && ("paired".equals(state) || "panel".equals(state) || "online".equals(state));
        }
    }

    PhoneAppearance(MainActivity activity) {
        this.activity = activity;
        preferences = activity.getPreferences(Context.MODE_PRIVATE);
        pcWallpaper = new AtomicFile(new File(activity.getFilesDir(), "mobile-pc-wallpaper.jpg"));
        custom = preferences.getBoolean(CUSTOM, false);
        legacyScale = preferences.getInt(LEGACY_SCALE, 0);
        own = readStyle(preferences, LOOK, legacyScale == 0 ? 100 : legacyScale);
        if (own == null) own = MobileAppearance.DEFAULT;
        if (MobileEdition.PANEL && LinkStore.hasPairing(activity)) {
            pin = preferences.getString(PC_ORIGIN, null);
            if (pin != null) remote = readStyle(preferences, PC_LOOK, 100);
        }
        final String id = own.wallpaper;
        if (id != null) perform(() -> {
            File path = file(id).getBaseFile();
            if (path.length() < 128 || path.length() > OrbitLink.MAX_PHOTO_BYTES) throw new IOException();
            return verified(id, Files.readAllBytes(path.toPath()));
        }, image -> {
            if (Objects.equals(id, own.wallpaper)) {
                ownImage = image;
                if (!followsComputer()) changed();
                else if (editor != null) editor.refreshComputer();
            }
        }, error -> { });
    }

    private static MobileAppearance readStyle(SharedPreferences prefs, String key, int scale) {
        try {
            String saved = prefs.getString(key, null);
            return saved == null && PC_LOOK.equals(key) ? null :
                    MobileAppearance.read(saved == null ? null : new JSONObject(saved), scale);
        } catch (org.json.JSONException | ClassCastException ignored) { return null; }
    }

    // Activities opened outside the remote use the exact same source as the dashboard.
    static MobileAppearance savedStyle(Context context) {
        var prefs = context.getSharedPreferences(MainActivity.class.getSimpleName(), Context.MODE_PRIVATE);
        if (Source.follows(prefs.getBoolean(CUSTOM, false), prefs.contains(PC_ORIGIN))
                && LinkStore.hasPairing(context)) {
            var pc = readStyle(prefs, PC_LOOK, 100);
            if (pc != null) return pc;
        }
        int scale = prefs.getInt(LEGACY_SCALE, 0);
        var local = readStyle(prefs, LOOK, scale == 0 ? 100 : scale);
        return local != null ? local : MobileAppearance.DEFAULT;
    }

    // A changed IP is normal. The pin is the paired computer's public certificate
    // fingerprint. Neither the invitation nor the device secret belongs in this cache.
    void restoreLink(OrbitLink restored) {
        if (!MobileEdition.PANEL || restored == null) {
            forgetComputer();
            return;
        }
        if (!Source.matches(pin, restored.pin) || remote == null) forgetComputer();
        pin = restored.pin;
        fetchWallpaper(); // disk only until an authenticated panel arrives
    }

    void forgetComputer() {
        computer = null;
        fetching = null;
        remote = null;
        remoteImage = null;
        if (pin == null && !preferences.contains(PC_LOOK) && !preferences.contains(PC_ORIGIN)) return;
        pin = null;
        preferences.edit().remove(PC_ORIGIN).remove(PC_LOOK).apply();
        removeOldWallpaper();
        if (editor != null) editor.refreshComputer();
    }

    private boolean followsComputer() { return Source.follows(custom, remote != null); }

    MobileAppearance style() { return followsComputer() ? remote : own; }
    Bitmap image() { return followsComputer() ? remoteImage : ownImage; }
    int scale() { return followsComputer() && legacyScale != 0 ? Math.max(85, Math.min(125, legacyScale)) : style().scale; }

    MobileAppearance localStyle() { return own; }
    Bitmap localImage() { return ownImage; }
    MobileAppearance computerStyle() { return remote; }
    Bitmap computerImage() { return remoteImage; }
    boolean ownSelected() { return !followsComputer(); }

    boolean remote(OrbitLink link, JSONObject panel) {
        MobileAppearance previous = style();
        Bitmap previousImage = image();
        // Only a confirmed pairing, its panel and its authenticated presence
        // response carry styles. Never use a discovery result or invitation.
        if (panel == null) {
            if (link != null && !Source.matches(pin, link.pin)) return false;
            forgetComputer();
            if (link != null) pin = link.pin; // access may be restored with the same pairing
            return !style().same(previous) || image() != previousImage;
        }
        if (link == null || !Source.accepts(pin, link.pin, panel.optString("state"))) return false;
        var value = panel.optJSONObject("appearance");
        var next = value == null && remote != null ? remote :
                MobileAppearance.read(value, panel.optInt("scale", 100));
        if (!next.same(remote)) {
            String oldId = remote == null ? null : remote.wallpaper;
            if (!Objects.equals(oldId, next.wallpaper)) {
                remoteImage = null;
                fetching = null;
            }
            remote = next;
            try {
                preferences.edit().putString(PC_ORIGIN, pin).putString(PC_LOOK, next.json().toString()).apply();
            } catch (org.json.JSONException ignored) { }
            if (oldId != null && next.wallpaper == null) removeOldWallpaper();
            if (editor != null) editor.refreshComputer();
        }
        computer = link;
        fetchWallpaper();
        return !style().same(previous) || image() != previousImage;
    }

    private void removeOldWallpaper() {
        if (closed) return;
        io.execute(() -> {
            synchronized (PC_FILE_LOCK) {
                var latest = readStyle(preferences, PC_LOOK, 100);
                if (latest == null || latest.wallpaper == null) pcWallpaper.delete();
            }
        });
    }

    private Bitmap loadWallpaper(String id, OrbitLink link) throws Exception {
        // Cache at most one PC JPEG. Always check its digest, even after a crash.
        synchronized (PC_FILE_LOCK) {
            long size = pcWallpaper.getBaseFile().length();
            if (size >= 128 && size <= OrbitLink.MAX_PHOTO_BYTES) {
                try { return verified(id, pcWallpaper.readFully()); }
                catch (Exception stale) { /* request the latest wallpaper below */ }
            }
        }
        if (link == null) throw new IOException("Ожидание подключения.");
        byte[] bytes = link.wallpaper(id);
        Bitmap bitmap = verified(id, bytes);
        synchronized (PC_FILE_LOCK) {
            var latest = readStyle(preferences, PC_LOOK, 100);
            if (latest == null || !id.equals(latest.wallpaper) ||
                    !Source.matches(preferences.getString(PC_ORIGIN, null), link.pin)) return bitmap;
            try {
                var stream = pcWallpaper.startWrite();
                try {
                    stream.write(bytes);
                    pcWallpaper.finishWrite(stream);
                } catch (IOException failure) { pcWallpaper.failWrite(stream); }
            } catch (IOException ignored) { /* keep the in-memory image if storage is full */ }
        }
        return bitmap;
    }

    private void fetchWallpaper() {
        var link = computer;
        var id = remote == null ? null : remote.wallpaper;
        if (id == null || remoteImage != null || id.equals(fetching)) return;
        fetching = id;
        perform(() -> loadWallpaper(id, link), image -> {
            if (remote == null || !id.equals(remote.wallpaper)) return;
            fetching = null;
            remoteImage = image;
            if (followsComputer()) changed();
            else if (editor != null) editor.refreshComputer();
        }, failure -> {
            if (!id.equals(fetching)) return;
            fetching = null;
            if (computer != null && computer != link) fetchWallpaper();
        });
    }

    static Bitmap displayedWallpaper(MobileAppearance look) {
        return look.wallpaper != null && look.wallpaper.equals(displayedId) ? displayedImage.get() : null;
    }

    static FrameLayout background(Context activity, MobileAppearance look, Bitmap image) {
        var root = new FrameLayout(activity);
        if (image == null) {
            var edge = MobileAppearance.blend(look.background, Color.BLACK, .20);
            var light = MobileAppearance.blend(look.background, look.accent, .10);
            root.setBackground(new GradientDrawable(GradientDrawable.Orientation.TL_BR, new int[] {edge, light, look.background}));
        } else {
            root.setBackgroundColor(look.background);
            var photo = new ImageView(activity);
            photo.setImageBitmap(image);
            photo.setScaleType(ImageView.ScaleType.CENTER_CROP);
            photo.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
            root.addView(photo, new FrameLayout.LayoutParams(-1, -1));
            var shade = new View(activity);
            shade.setBackgroundColor(MobileAppearance.alpha(look.background, look.shade));
            shade.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
            root.addView(shade, new FrameLayout.LayoutParams(-1, -1));
        }
        return root;
    }

    void show(View content) {
        var look = style();
        var wallpaper = image();
        if (displayedImage.get() != wallpaper) displayedImage = new WeakReference<>(wallpaper);
        displayedId = look.wallpaper;
        var root = background(activity, look, wallpaper);
        root.addView(content, new FrameLayout.LayoutParams(-1, -1));
        activity.setContentView(root);
    }

    void edit() {
        if (editor != null) return;
        editor = new MobileAppearanceEditor(activity, this);
        editor.open();
    }

    void editorClosed(MobileAppearanceEditor value) { if (editor == value) editor = null; }

    static final class Photo {
        final String id;
        final Bitmap image;
        final byte[] jpeg;

        Photo(String id, Bitmap image, byte[] jpeg) {
            this.id = id;
            this.image = image;
            this.jpeg = jpeg;
        }
    }

    void importWallpaper(Uri uri, Runnable cleanup, Consumer<Photo> success, Consumer<Exception> failed) {
        perform(() -> {
            try {
                var draft = ChatPhotoDraft.read(activity.getContentResolver(), uri);
                draft.thumbnail.recycle();
                return new Photo(digest(draft.jpeg), ChatPhotoDraft.view(draft.jpeg), draft.jpeg);
            } finally { cleanup.run(); }
        }, success, failed);
    }

    void save(MobileAppearance look, Photo photo, boolean useOwn, Runnable success, Consumer<Exception> error) {
        String previous = own.wallpaper;
        perform(() -> {
            if (useOwn && photo != null && photo.jpeg != null && photo.id.equals(look.wallpaper)) {
                var path = file(photo.id);
                var stream = path.startWrite();
                try {
                    stream.write(photo.jpeg);
                    path.finishWrite(stream);
                } catch (IOException failure) {
                    path.failWrite(stream);
                    throw failure;
                }
            }

            var settings = preferences.edit().putBoolean(CUSTOM, useOwn).remove(LEGACY_SCALE);
            if (useOwn) settings.putString(LOOK, look.json().toString());
            if (!settings.commit()) {
                if (useOwn && look.wallpaper != null && !look.wallpaper.equals(previous)) file(look.wallpaper).delete();
                throw new IOException();
            }
            if (useOwn && previous != null && !previous.equals(look.wallpaper)) file(previous).delete();
            return look;
        }, saved -> {
            legacyScale = 0;
            custom = useOwn;
            if (useOwn) {
                if (photo != null && photo.id.equals(saved.wallpaper)) ownImage = photo.image;
                else if (!Objects.equals(own.wallpaper, saved.wallpaper)) ownImage = null;
                own = saved;
            }
            success.run();
            changed();
        }, error);
    }

    private void changed() {
        activity.appearanceChanged();
        if (editor != null) editor.refreshComputer();
    }

    private AtomicFile file(String id) { return new AtomicFile(new File(activity.getFilesDir(), "wallpaper-" + id + ".jpg")); }

    private static Bitmap verified(String id, byte[] bytes) throws Exception {
        if (bytes == null || !id.equals(digest(bytes))) throw new IOException("Недоступные обои.");
        return ChatPhotoDraft.view(bytes);
    }

    private static String digest(byte[] jpeg) throws Exception {
        byte[] bytes = MessageDigest.getInstance("SHA-256").digest(jpeg);
        char[] result = new char[bytes.length * 2];
        String hex = "0123456789ABCDEF";
        for (int i = 0; i < bytes.length; i++) {
            result[i * 2] = hex.charAt((bytes[i] & 255) >>> 4);
            result[i * 2 + 1] = hex.charAt(bytes[i] & 15);
        }
        return new String(result);
    }

    private interface Load<T> { T read() throws Exception; }

    private <T> void perform(Load<T> job, Consumer<T> success, Consumer<Exception> failure) {
        if (closed) return;
        io.execute(() -> {
            try {
                T value = job.read();
                ui.post(() -> { if (!closed) success.accept(value); });
            } catch (Exception error) {
                ui.post(() -> { if (!closed) failure.accept(error); });
            }
        });
    }

    void close() {
        closed = true;
        if (editor != null) editor.close();
        ui.removeCallbacksAndMessages(null);
        io.shutdownNow();
    }
}
