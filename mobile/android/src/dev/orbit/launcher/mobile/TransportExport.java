package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Intent;
import android.net.Uri;
import android.os.Build;
import android.os.PersistableBundle;
import android.util.Base64;
import android.webkit.JavascriptInterface;
import android.webkit.ValueCallback;
import android.webkit.WebChromeClient;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.concurrent.atomic.AtomicBoolean;

/** JS has no path or clipboard read API. Android owns the source and destination pickers. */
final class TransportExport {
    private static final int OPEN_DOCUMENT = 619, CREATE_DOCUMENT = 620;
    private static final int MAX_FILE = 16 * 1024 * 1024;
    private final TransportController owner;
    private final AtomicBoolean exporting = new AtomicBoolean();
    private ValueCallback<Uri[]> selection;
    private TransportPhoto photo;
    private int photoTicket;
    private final TransportBulk bulk;
    private volatile boolean closed;
    private byte[] receiving, writing;
    private int cursor;
    private String filename;

    TransportExport(TransportController owner) {
        this.owner = owner;
        bulk = new TransportBulk(owner);
    }

    @JavascriptInterface public void inlineHeight(int pixels) {
        if (!closed && owner.member != null) owner.runOnUiThread(() -> { if (!closed) owner.inlineHeight(pixels); });
    }

    @JavascriptInterface public void inlineBusy(boolean busy) {
        if (!closed && owner.member != null) owner.runOnUiThread(() -> { if (!closed) owner.inlineBusy(busy); });
    }

    @JavascriptInterface public void inlineCall(boolean active) {
        if (!closed && owner.member != null) owner.runOnUiThread(() -> { if (!closed) owner.inlineCall(active); });
    }

    boolean streaming(String session) { return bulk.supported(session); }

    @JavascriptInterface public void bulkChoose(String session) {
        if (closed || session == null || session.length() > 256) return;
        owner.runOnUiThread(() -> {
            if (!closed && !exporting.get() && selection == null) bulk.choose(session, null);
        });
    }

    @JavascriptInterface public void bulkAccept(String session, String id) {
        if (closed || session == null || session.length() > 256 || id == null || !id.matches("[0-9a-f]{32}")) return;
        owner.runOnUiThread(() -> {
            if (!closed && !exporting.get() && selection == null) bulk.choose(session, id);
        });
    }

    @JavascriptInterface public void connectNetwork(String session) {
        if (closed || session == null || session.isEmpty() || session.length() > 256) return;
        owner.runOnUiThread(() -> { if (!closed) owner.connect(session); });
    }

    @JavascriptInterface public void copyCode(String code) {
        if (closed || code == null || code.length() > 15005 || !code.matches("(?:ORB|ANS)[23]\\.[A-Za-z0-9_-]+")) return;
        owner.runOnUiThread(() -> {
            if (closed || !owner.visible()) return;
            owner.confirm("Скопировать код подключения? Передайте его только собеседнику.", "Скопировать", () -> {
                var clipboard = owner.getSystemService(ClipboardManager.class);
                if (clipboard == null) return;
                var transfer = ClipData.newPlainText("Orbit", code);
                if (Build.VERSION.SDK_INT >= 33) {
                    var options = new PersistableBundle();
                    options.putBoolean(android.content.ClipDescription.EXTRA_IS_SENSITIVE, true);
                    transfer.getDescription().setExtras(options);
                }
                try {
                    clipboard.setPrimaryClip(transfer);
                    if (Build.VERSION.SDK_INT < 33) owner.notice("Код скопирован");
                } catch (RuntimeException unavailable) { owner.notice("Не удалось скопировать код."); }
            }, () -> {});
        });
    }

    @JavascriptInterface public void save(String body, boolean csv) {
        if (closed || body == null || body.length() > MAX_FILE / 4) return;
        create("Orbit-" + System.currentTimeMillis() + (csv ? ".csv" : ".json"),
                csv ? "text/csv" : "application/json", body.getBytes(StandardCharsets.UTF_8));
    }

    @JavascriptInterface public synchronized boolean beginFile(String name, int bytes) {
        if (closed || exporting.get() || bytes < 0 || bytes > MAX_FILE || name == null || name.length() > 180) return false;
        clearIncoming();
        filename = name.replaceAll("[/\\\\:*?\"<>|\\p{Cc}\\p{Cf}]", "_").trim();
        if (filename.isEmpty() || filename.startsWith(".")) filename = "Orbit.bin";
        receiving = new byte[bytes];
        return true;
    }

    @JavascriptInterface public synchronized boolean filePart(String encoded) {
        if (closed || receiving == null || encoded == null || encoded.length() > 65536) return false;
        try {
            byte[] part = Base64.decode(encoded, Base64.NO_WRAP);
            if (part.length > receiving.length - cursor) { clearIncoming(); return false; }
            System.arraycopy(part, 0, receiving, cursor, part.length);
            cursor += part.length;
            return true;
        } catch (IllegalArgumentException invalid) { clearIncoming(); return false; }
    }

    @JavascriptInterface public synchronized boolean finishFile() {
        if (closed || receiving == null || cursor != receiving.length) { clearIncoming(); return false; }
        byte[] file = receiving;
        receiving = null;
        cursor = 0;
        return create(filename, "application/octet-stream", file);
    }

    private void clearIncoming() {
        if (receiving != null) Arrays.fill(receiving, (byte)0);
        receiving = null;
        cursor = 0;
    }

    private boolean create(String name, String type, byte[] bytes) {
        if (!exporting.compareAndSet(false, true)) { Arrays.fill(bytes, (byte)0); return false; }
        owner.runOnUiThread(() -> {
            if (closed || !owner.visible() || selection != null || bulk.busy()) { release(bytes); return; }
            writing = bytes;
            Intent picker = new Intent(Intent.ACTION_CREATE_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
                    .setType(type).putExtra(Intent.EXTRA_TITLE, name);
            try { owner.startActivityForResult(picker, CREATE_DOCUMENT); }
            catch (RuntimeException unavailable) {
                writing = null;
                release(bytes);
                owner.notice("Нет приложения для сохранения файлов.");
            }
        });
        return true;
    }

    private void release(byte[] bytes) {
        Arrays.fill(bytes, (byte)0);
        exporting.set(false);
    }

    void choose(ValueCallback<Uri[]> callback, WebChromeClient.FileChooserParams request) {
        if (closed || !owner.visible() || exporting.get() || selection != null || bulk.busy() ||
                request.getMode() != WebChromeClient.FileChooserParams.MODE_OPEN) {
            callback.onReceiveValue(null);
            return;
        }
        selection = callback;
        // The text inputs are for invitation and answer codes only.
        for (String type : request.getAcceptTypes()) {
            if ("text/plain".equals(type) || ".txt".equals(type)) { openDocument(); return; }
        }
        photo = new TransportPhoto(owner, this, ++photoTicket);
        photo.choose();
    }

    void photoDone(TransportPhoto source, boolean ordinaryFile) {
        if (photo != source) return;
        photo = null;
        boolean original = ordinaryFile && !closed && owner.visible();
        if (original && !source.streaming) { openDocument(); return; }
        var callback = selection;
        selection = null;
        if (callback != null) callback.onReceiveValue(null);
        if (original) bulk.choose(source.session, null);
    }

    void permission(boolean granted) { if (photo != null) photo.permission(granted); }
    void background() { if (photo != null) photo.background(); }
    void resize() { if (photo != null) photo.resize(); }

    private void openDocument() {
        Intent pick = new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*");
        try { owner.startActivityForResult(pick, OPEN_DOCUMENT); }
        catch (RuntimeException unavailable) {
            var callback = selection;
            selection = null;
            callback.onReceiveValue(null);
            owner.notice("Нет приложения для выбора файлов.");
        }
    }

    void result(int request, int result, Intent data) {
        Uri chosen = result == Activity.RESULT_OK && data != null && !closed ? data.getData() : null;
        boolean valid = chosen != null && "content".equals(chosen.getScheme()) && chosen.getAuthority() != null &&
                !chosen.getAuthority().startsWith(owner.getPackageName() + ".");
        if (bulk.result(request, result, valid ? chosen : null)) return;
        if (request == TransportPhoto.PICK && photo != null) {
            photo.picked(result, valid ? chosen : null);
        } else if (request == OPEN_DOCUMENT && selection != null && photo == null) {
            var callback = selection;
            selection = null;
            callback.onReceiveValue(valid && owner.visible() ? new Uri[] { chosen } : null);
        } else if (request == CREATE_DOCUMENT && writing != null) {
            var file = writing;
            writing = null;
            if (!valid) { release(file); return; }
            new Thread(() -> {
                try {
                    try (var output = owner.getContentResolver().openOutputStream(chosen, "wt")) {
                        if (output == null) throw new IOException();
                        output.write(file);
                    }
                    owner.runOnUiThread(() -> owner.notice("Файл сохранён"));
                } catch (IOException | RuntimeException error) {
                    owner.runOnUiThread(() -> owner.notice("Сохранить файл не удалось."));
                } finally { release(file); }
            }, "orbit-export").start();
        }
    }

    synchronized void close() {
        closed = true;
        bulk.close();
        if (photo != null) photo.finish(false);
        clearIncoming();
        if (writing != null) { release(writing); writing = null; }
        if (selection != null) { selection.onReceiveValue(null); selection = null; }
    }
}
