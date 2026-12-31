package dev.orbit.launcher.mobile;

import android.Manifest;
import android.app.Activity;
import android.app.Dialog;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Bitmap;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.net.Uri;
import android.util.Base64;
import android.view.Gravity;
import android.view.Window;
import android.view.WindowManager;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;

import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.util.Arrays;

import lab.orbit.net.Lab;

/** One local selection, tied to the verified peer that opened the F1 chooser. */
final class TransportPhoto {
    static final int PICK = 621, CAMERA = 622;
    private static final int LIMIT = 16 * 1024 * 1024;
    private final TransportController activity;
    private final TransportExport host;
    private final PhotoControls style;
    final String session;
    final boolean streaming;
    private final int ticket;
    private Dialog sheet;
    private CallCameraPicker camera;
    private Bitmap preview;
    private ImageView image;
    private byte[] jpeg;
    private boolean picking, asking, closed, attaching;

    TransportPhoto(TransportController activity, TransportExport host, int ticket) {
        this.activity = activity;
        this.host = host;
        this.ticket = ticket;
        this.session = session();
        streaming = host.streaming(session);
        style = new PhotoControls(activity.activity);
    }

    private String session() {
        if (activity.member != null) return activity.verifiedMemberTicket();
        try { return new JSONObject(Lab.networkInfo()).optString("Session"); }
        catch (Exception | LinkageError unavailable) { return ""; }
    }

    private boolean valid() {
        if (closed) return false;
        if (activity.visible() && !session.isEmpty() && session.equals(session())) return true;
        fail("Связь изменилась. Выберите вложение заново.");
        return false;
    }

    private LinearLayout panel(String title, String detail) {
        sheet = new Dialog(activity.activity);
        sheet.requestWindowFeature(Window.FEATURE_NO_TITLE);
        sheet.getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        sheet.getWindow().setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
        sheet.setOnCancelListener(d -> finish(false));
        var scroll = new ScrollView(activity);
        scroll.setBackground(style.shape(0xff211b25, 22, 1));
        var body = style.column();
        int gap = style.dp(17);
        body.setPadding(gap, gap, gap, gap);
        body.setGravity(Gravity.CENTER_HORIZONTAL);
        style.add(body, style.label(title, 20, 0xfffff1f5, true), 0);
        style.add(body, style.label(detail, 14, 0xffcbbac5, false), 6);
        scroll.addView(body);
        sheet.setContentView(scroll);
        return body;
    }

    private void show(LinearLayout body) {
        style.add(body, style.button("Отмена", false, v -> finish(false)), 8);
        sheet.show();
        resize();
    }

    void resize() {
        if (camera != null) camera.resize();
        if (sheet == null) return;
        var cfg = activity.getResources().getConfiguration();
        if (image != null) image.setMaxHeight(style.dp(Math.max(100, Math.min(350, cfg.screenHeightDp - 265))));
        sheet.getWindow().setLayout(style.dp(Math.min(410, cfg.screenWidthDp - 24)), -2);
    }

    void choose() {
        if (!valid()) return;
        var body = panel("Добавить вложение", streaming
                ? "Фото до 16 МиБ. Для больших файлов и оригиналов выберите «Файл»."
                : "До 16 МиБ. Передача начнётся после согласия собеседника.");
        style.add(body, style.button("Галерея", true, v -> pick()), 16);
        style.add(body, style.button("Камера", false, v -> requestCamera()), 8);
        style.add(body, style.button("Файл", false, v -> { if (valid()) finish(true); }), 8);
        show(body);
    }

    private void hide() {
        if (sheet != null) sheet.dismiss();
        sheet = null;
    }

    private void pick() {
        if (!valid()) return;
        hide();
        picking = true;
        var intent = new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("image/*").addCategory(Intent.CATEGORY_OPENABLE);
        try { activity.startActivityForResult(intent, PICK); }
        catch (RuntimeException unavailable) { fail("Не удалось открыть галерею."); }
    }

    void picked(int result, Uri uri) {
        if (!picking) return;
        picking = false;
        if (result != Activity.RESULT_OK) { finish(false); return; }
        if (uri == null) { fail("Выберите изображение в галерее."); return; }
        if (valid()) prepare(uri, null);
    }

    private void requestCamera() {
        if (!valid()) return;
        hide();
        asking = true;
        if (activity.checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) permission(true);
        else {
            try { activity.requestPermissions(new String[]{Manifest.permission.CAMERA}, CAMERA); }
            catch (RuntimeException unavailable) { permission(false); }
        }
    }

    void permission(boolean granted) {
        if (!asking) return;
        asking = false;
        if (!granted) { fail("Нет доступа к камере. Можно выбрать снимок в галерее."); return; }
        if (!valid()) return;
        camera = CallCameraPicker.forPhoto(activity.activity, bytes -> {
            camera = null;
            if (bytes != null && valid()) prepare(null, bytes);
            else {
                if (bytes != null) Arrays.fill(bytes, (byte)0);
                finish(false);
            }
        });
        camera.setOnDismissListener(dialog -> { if (dialog == camera) finish(false); });
        camera.show();
    }

    // Some content providers return pipes or report no length. Always bound the actual stream.
    private byte[] read(Uri uri) throws IOException {
        var resolver = activity.getContentResolver();
        try (var input = resolver.openInputStream(uri)) {
            if (input == null) throw new IOException();
            byte[] chunk = new byte[32768];
            var output = new ByteArrayOutputStream();
            try {
                for (int n; (n = input.read(chunk)) != -1;) {
                    if (n > LIMIT - output.size()) throw new IOException();
                    output.write(chunk, 0, n);
                }
                return output.toByteArray();
            } finally { Arrays.fill(chunk, (byte)0); }
        }
    }

    private void prepare(Uri uri, byte[] capture) {
        new Thread(() -> {
            byte[] raw = capture;
            ChatPhotoDraft draft = null;
            try {
                if (uri != null) raw = read(uri);
                if (raw == null || raw.length > LIMIT) throw new IOException();
                // Re-encoding applies EXIF rotation and excludes location and camera metadata.
                draft = ChatPhotoDraft.captured(raw);
                draft.thumbnail.recycle();
                Bitmap display = ChatPhotoDraft.preview(draft.jpeg);
                byte[] result = draft.jpeg;
                activity.runOnUiThread(() -> review(result, display));
            } catch (IOException | RuntimeException | OutOfMemoryError badImage) {
                if (draft != null) Arrays.fill(draft.jpeg, (byte)0);
                activity.runOnUiThread(() -> fail("Не удалось открыть фото. Выберите изображение до 16 МиБ."));
            } finally { if (raw != null) Arrays.fill(raw, (byte)0); }
        }, "orbit-direct-photo").start();
    }

    private void review(byte[] bytes, Bitmap display) {
        if (!valid()) { Arrays.fill(bytes, (byte)0); display.recycle(); return; }
        jpeg = bytes;
        preview = display;
        var body = panel("Предпросмотр фото", "JPEG без геометок · " + Math.max(1, (jpeg.length + 1023) / 1024) +
                " КиБ. Для отправки оригинала выберите «Файл».");
        image = new ImageView(activity);
        image.setImageBitmap(display);
        image.setContentDescription("Выбранное фото");
        image.setScaleType(ImageView.ScaleType.FIT_CENTER);
        image.setAdjustViewBounds(true);
        style.add(body, image, 12);
        style.add(body, style.button("Прикрепить фото", true, v -> {
            if (!valid() || attaching) return;
            attaching = true;
            v.setEnabled(false);
            send("begin(" + ticket + "," + jpeg.length + ")", 0);
        }), 12);
        show(body);
    }

    // Transfer to the in-memory file input only. F1 still requires Offer and Accept.
    private void send(String call, int offset) {
        activity.photoScript(call, result -> {
            if (!valid()) return;
            if (!"true".equals(result)) { fail("Передача занята. Выберите фото ещё раз."); return; }
            if (offset < 0) { finish(false); return; }
            if (offset == jpeg.length) { send("finish(" + ticket + ")", -1); return; }
            int size = Math.min(48 * 1024, jpeg.length - offset);
            String part = Base64.encodeToString(jpeg, offset, size, Base64.NO_WRAP);
            send("append(" + ticket + "," + offset + ",'" + part + "')", offset + size);
        });
    }

    void background() {
        if (!picking && !asking) finish(false);
    }

    private void fail(String message) {
        if (!closed && activity.visible()) activity.notice(message);
        finish(false);
    }

    void finish(boolean file) {
        if (closed) return;
        closed = true;
        if (camera != null) camera.dismiss();
        camera = null;
        if (image != null) image.setImageDrawable(null);
        if (preview != null) preview.recycle();
        if (jpeg != null) Arrays.fill(jpeg, (byte)0);
        hide();
        if (attaching) activity.photoScript("cancel(" + ticket + ")", null);
        host.photoDone(this, file);
    }
}
