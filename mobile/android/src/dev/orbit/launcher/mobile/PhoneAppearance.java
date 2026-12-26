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
    private final MainActivity activity;
    private final SharedPreferences preferences;
    private final ExecutorService io = Executors.newFixedThreadPool(2);
    private final Handler ui = new Handler(Looper.getMainLooper());
    private MobileAppearance own, remote;
    private Bitmap ownImage, remoteImage;
    private boolean custom, closed;
    private int legacyScale;
    private OrbitLink computer;
    private String fetching;
    private MobileAppearanceEditor editor;

    PhoneAppearance(MainActivity activity) {
        this.activity = activity;
        preferences = activity.getPreferences(Context.MODE_PRIVATE);
        custom = preferences.getBoolean(CUSTOM, false);
        legacyScale = preferences.getInt(LEGACY_SCALE, 0);
        MobileAppearance loaded = MobileAppearance.DEFAULT;
        try {
            loaded = MobileAppearance.read(new JSONObject(preferences.getString(LOOK, "{}")),
                    legacyScale == 0 ? 100 : legacyScale);
        } catch (org.json.JSONException ignored) { }
        own = loaded;
        final String id = own.wallpaper;
        if (id != null) perform(() -> {
            File path = file(id).getBaseFile();
            if (path.length() < 128 || path.length() > OrbitLink.MAX_PHOTO_BYTES) throw new IOException();
            return verified(id, Files.readAllBytes(path.toPath()));
        }, image -> {
            if (Objects.equals(id, own.wallpaper)) {
                ownImage = image;
                changed();
            }
        }, error -> { });
    }

    private boolean followsComputer() { return !custom && remote != null && activity.followsComputerAppearance(); }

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
        var next = panel == null ? null : MobileAppearance.read(panel.optJSONObject("appearance"), panel.optInt("scale", 100));
        if (computer != link || !Objects.equals(remote == null ? null : remote.wallpaper, next == null ? null : next.wallpaper)) {
            remoteImage = null;
            fetching = null;
        }
        computer = link;
        remote = next;
        fetchWallpaper();
        if (editor != null) editor.refreshComputer();
        return !style().same(previous) || image() != previousImage;
    }

    private void fetchWallpaper() {
        var link = computer;
        var id = remote == null ? null : remote.wallpaper;
        if (link == null || id == null || remoteImage != null || id.equals(fetching)) return;
        fetching = id;
        perform(() -> verified(id, link.wallpaper(id)), image -> {
            if (computer != link || remote == null || !id.equals(remote.wallpaper)) return;
            fetching = null;
            remoteImage = image;
            if (followsComputer()) changed();
            else if (editor != null) editor.refreshComputer();
        }, failure -> {
            if (computer == link && id.equals(fetching)) fetching = null;
        });
    }

    static FrameLayout background(MainActivity activity, MobileAppearance look, Bitmap image) {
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
        var root = background(activity, style(), image());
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
