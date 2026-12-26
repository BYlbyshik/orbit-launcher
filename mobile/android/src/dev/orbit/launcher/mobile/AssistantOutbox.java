package dev.orbit.launcher.mobile;

import android.content.Context;
import android.os.Handler;
import android.os.Looper;

import dev.orbit.launcher.mobile.LanAttachment.Kind;

import org.json.JSONObject;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Comparator;
import java.util.Locale;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.Consumer;

import javax.crypto.Cipher;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

// Only submitted, unconfirmed messages belong here. All disk operations, including revocation,
// are serialized across Activity instances. Sending on the network uses independent executors.
final class AssistantOutbox {
    private static final ExecutorService DISK = Executors.newSingleThreadExecutor();
    private static final Handler UI = new Handler(Looper.getMainLooper());
    private static final long AUTO_RESUME_MS = 24 * 60 * 60 * 1000L;
    private static final String PENDING = ".pending", HELD = ".held", DATA = ".data";
    private final Context app;
    private final OrbitLink link;
    private File directory;
    private SecretKey key;
    private long ordinal;

    AssistantOutbox(Context context, OrbitLink link) {
        this.app = context.getApplicationContext();
        this.link = link;
    }

    private static File root(Context app) {
        return new File(app.getNoBackupFilesDir(), "assistant-outbox");
    }

    private static File scope(Context app, OrbitLink link) throws Exception {
        String identity = link.pin.toUpperCase(Locale.ROOT) + "/" + link.device + "/" + link.key;
        return new File(root(app), LanAttachment.digest(identity.getBytes(StandardCharsets.UTF_8)));
    }

    private static void clear(File folder) {
        File[] entries = folder.listFiles();
        if (entries != null) for (File entry : entries) if (entry.isFile()) entry.delete();
        folder.delete();
    }

    // Also called when the authenticated panel withdraws chat access before Chats was opened.
    static void purge(Context context, OrbitLink previous) {
        Context app = context.getApplicationContext();
        DISK.execute(() -> {
            try {
                if (previous != null) clear(scope(app, previous));
                else clearOthers(app, null);
            } catch (Exception unavailable) { /* A new binding never loads an old directory. */ }
        });
    }

    private static void clearOthers(Context app, File keep) {
        File[] folders = root(app).listFiles();
        if (folders != null) for (File folder : folders)
            if (!folder.equals(keep) && folder.getName().matches("[A-F0-9]{64}")) clear(folder);
    }

    static final class Recovery {
        final ChatSendQueue<ChatSubmission> queue = new ChatSendQueue<>();
        boolean incomplete, revoked;
    }

    private static final class Saved {
        final String request;
        final JSONObject record;
        final boolean held;

        Saved(String request, JSONObject record, boolean held) {
            this.request = request;
            this.record = record;
            this.held = held;
        }
    }

    void restore(Consumer<Recovery> result) {
        DISK.execute(() -> {
            var recovery = new Recovery();
            try {
                directory = scope(app, link);
                clearOthers(app, directory);
                if (directory.exists()) read(recovery);
            } catch (Exception error) { recovery.incomplete = true; }
            UI.post(() -> result.accept(recovery));
        });
    }

    private File path(String request, String extension) { return new File(directory, request + extension); }

    private void read(Recovery recovery) throws Exception {
        File[] entries = directory.listFiles();
        if (entries == null) throw new IOException();
        var rows = new ArrayList<Saved>();
        for (File entry : entries) {
            String name = entry.getName();
            if (name.endsWith(".tmp")) { entry.delete(); continue; }
            int split = name.lastIndexOf('.');
            if (split != 36) continue;
            String id = name.substring(0, split);
            String suffix = name.substring(split);
            if (DATA.equals(suffix)) {
                if (!path(id, PENDING).exists() && !path(id, HELD).exists()) entry.delete();
                continue;
            }
            if (!PENDING.equals(suffix) && !HELD.equals(suffix)) continue;
            try {
                if (!UUID.fromString(id).toString().equals(id) || entry.length() > 256 * 1024) throw new IOException();
                byte[] box = Files.readAllBytes(entry.toPath());
                if (box.length < 28) throw new IOException();
                Cipher cipher = cipher(id, Arrays.copyOf(box, 12));
                var record = new JSONObject(new String(cipher.doFinal(box, 12, box.length - 12), StandardCharsets.UTF_8));
                // Access may have been withdrawn and granted again entirely while the phone was offline.
                if (!link.chatGrant.equals(record.optString("grant"))) {
                    recovery.revoked = true;
                    Files.deleteIfExists(entry.toPath());
                    Files.deleteIfExists(path(id, DATA).toPath());
                    continue;
                }
                ordinal = Math.max(ordinal, record.getLong("order"));
                rows.add(new Saved(id, record, HELD.equals(suffix)));
            } catch (Exception damaged) { recovery.incomplete = true; }
        }
        rows.sort(Comparator.comparingLong(row -> row.record.optLong("order")));
        for (var row : rows) {
            try {
                var record = row.record;
                String type = record.getString("kind"), name = record.getString("name");
                Kind kind = "TEXT".equals(type) ? null : Kind.valueOf(type);
                String reason = row.held ? "Предыдущая попытка не удалась. Повторите отправку вручную." : null;
                long age = System.currentTimeMillis() - record.getLong("time");
                if (age < 0 || age > AUTO_RESUME_MS) reason = "Проверьте, актуально ли сообщение, и нажмите «Повторить».";
                ChatFileDraft data = null;
                if (kind != null) {
                    var file = path(row.request, DATA);
                    long length = record.getLong("length");
                    if (!LanAttachment.validSize(length, kind) || kind == Kind.FILE && !ChatFileDraft.validName(name) ||
                            kind == Kind.AUDIO && !ChatAudioDraft.supportedName(name)) throw new IOException();
                    data = new ChatFileDraft(name, record.getString("digest"), file, length);
                    if (!file.isFile() || file.length() != length) reason = "Вложение недоступно. Прикрепите его заново.";
                }
                var payload = new ChatSubmission(record.getString("text"), kind, name, data);
                if (recovery.queue.restore(record.getString("chat"), payload, kind != null, row.request, reason) == null)
                    recovery.incomplete = true;
            } catch (Exception damaged) { recovery.incomplete = true; }
        }
    }

    private Cipher cipher(String id, byte[] iv) throws Exception {
        if (key == null) key = LinkStore.key(false);
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        if (iv == null) cipher.init(Cipher.ENCRYPT_MODE, key);
        else cipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(128, iv));
        cipher.updateAAD(("orbit-outbox/1/" + directory.getName() + "/" + id).getBytes(StandardCharsets.UTF_8));
        return cipher;
    }

    private static void move(File from, File to) throws IOException {
        Files.move(from.toPath(), to.toPath(), StandardCopyOption.ATOMIC_MOVE);
    }

    private void saveData(String id, ChatSubmission message) throws Exception {
        File target = path(id, DATA);
        if (message.stored() != null) {
            var data = message.stored();
            if (!data.source.isFile() || data.source.length() != data.length) throw new IOException();
            if (!target.equals(data.source)) {
                // Both paths are internal app storage. Never copy a large document a second time.
                move(data.source, target);
                message.staged(new ChatFileDraft(data.name, data.digest, target, data.length));
            }
        } else {
            byte[] bytes = message.bytes();
            String digest = LanAttachment.digest(bytes);
            try (var stream = new FileOutputStream(target)) {
                stream.write(bytes);
                stream.getFD().sync();
            }
            message.staged(new ChatFileDraft(message.name, digest, target, bytes.length));
        }
    }

    private void write(ChatSendQueue.Item<ChatSubmission> item) throws Exception {
        if (directory == null) directory = scope(app, link);
        if (!directory.isDirectory() && !directory.mkdirs()) throw new IOException();
        String id = item.request;
        File pending = path(id, PENDING), held = path(id, HELD);
        var message = item.payload;
        // Inline payloads are already in memory. Keep the original file draft in place
        // until there is room for the durable request header.
        if (message.hasAttachment() && message.file() == null) saveData(id, message);
        if (held.exists()) { move(held, pending); return; }
        if (pending.exists()) return;
        var record = new JSONObject().put("order", ++ordinal).put("time", System.currentTimeMillis())
                .put("grant", link.chatGrant).put("chat", item.chat).put("text", message.text).put("name", message.name)
                .put("kind", message.kind == null ? "TEXT" : message.kind.name());
        if (message.hasAttachment()) record.put("length", message.stored().length).put("digest", message.stored().digest);
        Cipher cipher = cipher(id, null);
        byte[] box = cipher.doFinal(record.toString().getBytes(StandardCharsets.UTF_8));
        if (cipher.getIV().length != 12) throw new IOException();
        File temp = path(id, ".tmp");
        try (var stream = new FileOutputStream(temp)) {
            stream.write(cipher.getIV());
            stream.write(box);
            stream.getFD().sync();
        }
        if (message.file() != null) saveData(id, message);
        move(temp, pending);
    }

    void stage(ChatSendQueue.Item<ChatSubmission> item, Consumer<String> result) {
        DISK.execute(() -> {
            try {
                write(item);
                UI.post(() -> result.accept(null));
            } catch (Exception error) {
                UI.post(() -> result.accept("Не удалось сохранить сообщение на телефоне. Проверьте вложение и свободное место."));
            }
        });
    }

    void hold(String id) {
        DISK.execute(() -> {
            try { move(path(id, PENDING), path(id, HELD)); }
            catch (IOException ignored) { /* The same request always keeps its identity. */ }
        });
    }

    void remove(ChatSendQueue.Item<ChatSubmission> item, Consumer<Boolean> result) {
        DISK.execute(() -> {
            boolean removed = false;
            try {
                if (directory != null) {
                    Files.deleteIfExists(path(item.request, PENDING).toPath());
                    Files.deleteIfExists(path(item.request, HELD).toPath());
                    path(item.request, ".tmp").delete();
                    path(item.request, DATA).delete();
                }
                item.payload.discard();
                removed = true;
            } catch (IOException error) {
                // Even if deletion fails, prevent a subsequent launch from auto-sending this row.
                try { move(path(item.request, PENDING), path(item.request, HELD)); }
                catch (IOException ignored) { /* Report the failed removal below. */ }
            }
            boolean success = removed;
            UI.post(() -> result.accept(success));
        });
    }
}
