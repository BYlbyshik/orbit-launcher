package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ContentResolver;
import android.content.Intent;
import android.net.Uri;
import android.os.CancellationSignal;
import android.os.ParcelFileDescriptor;
import android.os.SystemClock;
import android.provider.DocumentsContract;
import android.provider.OpenableColumns;
import android.system.ErrnoException;
import android.system.Os;
import android.system.OsConstants;
import android.text.format.Formatter;
import android.util.Base64;

import org.json.JSONObject;

import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.text.Normalizer;

import lab.orbit.net.Lab;

/** SAF grants stay in this activity. No paths, URIs or file contents enter the page. */
final class TransportBulk {
    private static final int SOURCE = 623, TARGET = 624;
    private static final String RETRY = "Связь или передача изменилась. Выберите файл заново.";
    private final TransportActivity owner;
    private final ContentResolver resolver;
    private Selection active;

    TransportBulk(TransportActivity owner) {
        this.owner = owner;
        resolver = owner.getContentResolver();
    }

    private static JSONObject state(String session) {
        if (session == null || session.isEmpty() || session.length() > 256) return null;
        try {
            var json = new JSONObject(new String(Base64.decode(Lab.bulkInfo(), Base64.DEFAULT), StandardCharsets.UTF_8));
            return session.equals(json.optString("Session")) && json.optBoolean("Capable") ? json : null;
        } catch (Exception | LinkageError unavailable) { return null; }
    }

    static boolean supported(String session) { return state(session) != null; }

    private static boolean ready(JSONObject state, String id) {
        if (state == null || !state.optBoolean("Ready")) return false;
        String phase = state.optString("Phase");
        if (id != null) return "incoming".equals(phase) && id.equals(state.optString("ID"));
        switch (phase) {
            case "idle": case "received": case "sent": case "cancelled": case "failed": return true;
            default: return false;
        }
    }

    // Only a suggested display name. Android, not the peer, chooses the document URI.
    private static String displayName(String raw) {
        String name = Normalizer.normalize(raw == null ? "" : raw, Normalizer.Form.NFKC)
                .replace('\\', '/');
        name = name.substring(name.lastIndexOf('/') + 1).replaceAll("[:*?\"<>|\\p{Cc}\\p{Cf}]", "_").trim();
        if (name.isEmpty() || name.startsWith(".") || name.length() > 180) return "Orbit.bin";
        return name;
    }

    boolean busy() { return active != null; }

    void choose(String session, String id) {
        if (active != null || !owner.visible()) return;
        var info = state(session);
        if (!ready(info, id)) { owner.notice(RETRY); return; }
        active = new Selection(session, id);
        Intent pick;
        if (id == null) {
            pick = new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("*/*");
        } else {
            pick = new Intent(Intent.ACTION_CREATE_DOCUMENT).setType("application/octet-stream")
                    .putExtra(Intent.EXTRA_TITLE, displayName(info.optString("Name")));
        }
        try { owner.startActivityForResult(pick.addCategory(Intent.CATEGORY_OPENABLE), id == null ? SOURCE : TARGET); }
        catch (RuntimeException unavailable) { active.complete("Системный выбор файла недоступен."); }
    }

    boolean result(int request, int result, Uri uri) {
        if (request != SOURCE && request != TARGET) return false;
        var current = active;
        if (current == null || !current.waiting || (request == SOURCE) != (current.id == null)) return true;
        current.waiting = false;
        if (result != Activity.RESULT_OK) current.complete(null);
        else if (uri == null) current.complete("Недоступный документ.");
        else if (request == SOURCE) new Thread(() -> current.source(uri), "orbit-file-open").start();
        else new Thread(() -> current.receive(uri), "orbit-file-receive").start();
        return true;
    }

    void close() {
        if (active == null) return;
        active.cancel();
        if (active.progress != null) active.progress.dismiss();
        active = null;
    }

    private final class Selection {
        final String session, id;
        final CancellationSignal signal = new CancellationSignal();
        boolean waiting = true;
        AlertDialog progress;
        volatile ParcelFileDescriptor copying;

        Selection(String session, String id) { this.session = session; this.id = id; }

        boolean current() { return !signal.isCanceled() && ready(state(session), id); }

        void cancel() {
            signal.cancel();
            var reader = copying;
            if (reader != null) closeDocument(reader);
        }

        void complete(String message) {
            owner.runOnUiThread(() -> {
                if (active != this) return;
                active = null;
                if (progress != null) progress.dismiss();
                if (message != null && !signal.isCanceled() && owner.visible()) owner.notice(message);
            });
        }

        void source(Uri uri) {
            ParcelFileDescriptor document = null;
            try {
                if (!current()) { complete(RETRY); return; }
                String label = "Orbit.bin";
                long reported = -1;
                try (var row = resolver.query(uri, new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE},
                        null, null, null, signal)) {
                    if (row != null && row.moveToFirst()) {
                        int name = row.getColumnIndex(OpenableColumns.DISPLAY_NAME);
                        int size = row.getColumnIndex(OpenableColumns.SIZE);
                        if (name >= 0) label = displayName(row.getString(name));
                        if (size >= 0 && !row.isNull(size)) reported = row.getLong(size);
                    }
                } catch (RuntimeException ignored) { /* SAF streams may have no metadata. */ }
                document = resolver.openFileDescriptor(uri, "r", signal);
                if (document == null) throw new IOException();
                long length = document.getStatSize();
                if (length < 0 && reported > 0) length = reported;
                if (length < 0) {
                    var stream = document;
                    String name = label;
                    owner.runOnUiThread(() -> requestCopy(stream, name));
                    document = null;
                } else send(document, label, length);
            } catch (IOException | RuntimeException | LinkageError unavailable) {
                complete("Не удалось открыть выбранный файл.");
            } finally { closeDocument(document); }
        }

        void send(ParcelFileDescriptor file, String name, long length) throws IOException {
            if (!current()) { complete(RETRY); return; }
            String encoded = Base64.encodeToString(name.getBytes(StandardCharsets.UTF_8), Base64.NO_WRAP);
            int fd = ParcelFileDescriptor.dup(file.getFileDescriptor()).detachFd();
            boolean chosen;
            try { chosen = Lab.bulkChoose(session, encoded, length, fd); }
            catch (UnsatisfiedLinkError missing) { ParcelFileDescriptor.adoptFd(fd).close(); throw missing; }
            complete(chosen ? null : RETRY);
        }

        void requestCopy(ParcelFileDescriptor stream, String name) {
            if (!current() || !owner.visible()) { closeDocument(stream); complete(RETRY); return; }
            copying = stream;
            owner.confirm("Источник не указал размер файла. Подготовить временную копию в памяти устройства? " +
                    "Она займёт место на диске до завершения или отмены передачи.", "Подготовить", () -> {
                progress = new AlertDialog.Builder(owner).setTitle("Подготовка файла").setMessage("Читаем документ…")
                        .setNegativeButton("Отмена", (dialog, button) -> cancel()).setOnCancelListener(dialog -> cancel()).show();
                new Thread(() -> copy(stream, name), "orbit-file-copy").start();
            }, () -> { closeDocument(stream); complete(null); });
        }

        void copy(ParcelFileDescriptor stream, String name) {
            File temp = null;
            try (var input = new ParcelFileDescriptor.AutoCloseInputStream(stream)) {
                if (!current()) { complete(RETRY); return; }
                temp = File.createTempFile("orbit-source-", ".part", owner.getCacheDir());
                try (var document = ParcelFileDescriptor.open(temp, ParcelFileDescriptor.MODE_READ_WRITE)) {
                    // Unlink while the file is empty. Android reclaims it on the last
                    // descriptor close, even if the app process is killed mid-transfer.
                    if (!temp.delete()) throw new IOException();
                    temp = null;
                    long total = 0, update = 0;
                    byte[] buffer = new byte[65536];
                    try (var output = new ParcelFileDescriptor.AutoCloseOutputStream(
                            ParcelFileDescriptor.dup(document.getFileDescriptor()))) {
                        for (int n; (n = input.read(buffer)) != -1;) {
                            if (signal.isCanceled()) return;
                            long now = SystemClock.elapsedRealtime();
                            if (now >= update) {
                                if (!current()) { complete(RETRY); return; }
                                if (owner.getCacheDir().getUsableSpace() < 32L * 1024 * 1024) throw new IOException();
                                String size = Formatter.formatShortFileSize(owner, total);
                                owner.runOnUiThread(() -> { if (active == this) progress.setMessage("Подготовлено " + size); });
                                update = now + 250;
                            }
                            output.write(buffer, 0, n);
                            total += n;
                        }
                    }
                    Os.lseek(document.getFileDescriptor(), 0, OsConstants.SEEK_SET);
                    send(document, name, total);
                }
            } catch (IOException | ErrnoException | RuntimeException | LinkageError failure) {
                complete("Не удалось подготовить копию. Проверьте доступ к файлу и свободное место.");
            } finally {
                copying = null;
                if (temp != null) temp.delete();
                if (signal.isCanceled()) complete(null);
            }
        }

        void receive(Uri uri) {
            Receipt receipt = new Receipt(uri);
            try {
                if (!current()) { complete(RETRY); return; }
                receipt.document = resolver.openFileDescriptor(uri, "wt", signal);
                if (receipt.document == null) throw new IOException();
                if (!current()) { complete(RETRY); return; }
                int fd = ParcelFileDescriptor.dup(receipt.document.getFileDescriptor()).detachFd();
                try { Lab.bulkAccept(session, id, fd, receipt); }
                catch (UnsatisfiedLinkError missing) { ParcelFileDescriptor.adoptFd(fd).close(); throw missing; }
            } catch (IOException | RuntimeException | LinkageError unavailable) {
                complete("Не удалось открыть место сохранения. Выберите другой документ.");
            } finally {
                if (!receipt.finished) receipt.finish(false);
                complete(null);
            }
        }
    }

    // An Android provider can report errors through its original descriptor.
    // The engine closes its duplicate first. Only acknowledge after the SAF commit.
    private final class Receipt implements Lab.Receipt {
        final Uri target;
        ParcelFileDescriptor document;
        boolean finished;

        Receipt(Uri target) { this.target = target; }

        @Override public boolean finish(boolean verified) {
            if (finished) return false;
            finished = true;
            if (verified && document != null) {
                try {
                    if (document.getStatSize() >= 0) Os.fsync(document.getFileDescriptor());
                    if (document.canDetectErrors()) document.checkError();
                    document.close();
                    return true;
                } catch (Exception failed) { /* Roll back the incomplete document below. */ }
            }
            // No descriptor means we never touched the returned URI. In
            // particular, a late picker result must not delete an existing file.
            if (document == null) return false;
            // Roll back through the still-open grant first. Some providers
            // acknowledge an unsupported delete operation without doing it.
            boolean cleared = false;
            try {
                if (document.getStatSize() >= 0) {
                    Os.ftruncate(document.getFileDescriptor(), 0);
                    cleared = document.getStatSize() == 0;
                }
            } catch (Exception ignored) { }
            try { document.closeWithError("Orbit: cancelled"); }
            catch (Exception ignored) { closeDocument(document); }
            try {
                if (DocumentsContract.isDocumentUri(owner, target) &&
                        DocumentsContract.deleteDocument(resolver, target)) return !verified;
            } catch (Exception ignored) { }
            if (cleared) return !verified;
            try (var incomplete = resolver.openOutputStream(target, "wt")) {
                if (incomplete == null) throw new IOException();
            } catch (Exception unavailable) {
                owner.runOnUiThread(() -> owner.notice("Проверьте папку сохранения. Мог остаться незавершённый файл."));
            }
            return !verified;
        }
    }

    private static void closeDocument(ParcelFileDescriptor file) {
        if (file != null) try { file.close(); } catch (IOException ignored) { }
    }
}
