package dev.orbit.launcher.mobile;

import android.content.Context;
import android.net.Uri;
import android.provider.OpenableColumns;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.security.MessageDigest;
import java.util.function.LongConsumer;

final class ChatFileDraft {
    final String name, digest;
    final File source;
    final long length;

    private ChatFileDraft(String name, String digest, File source, long length) {
        this.name = name;
        this.digest = digest;
        this.source = source;
        this.length = length;
    }

    static boolean validName(String name) {
        return name != null && !name.isEmpty() && name.length() <= 180 && !name.endsWith(" ") && !name.endsWith(".") &&
                name.chars().noneMatch(value -> value < 32 || "<>:\"/\\|?*".indexOf(value) >= 0);
    }

    static boolean validSize(long length) { return length >= 0; }

    static ChatFileDraft read(Context context, Uri uri) throws Exception {
        var resolver = context.getContentResolver();
        String name = null;
        long expectedLength = -1;
        try (var row = resolver.query(uri, new String[] { OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE }, null, null, null)) {
            if (row != null && row.moveToFirst()) {
                int title = row.getColumnIndex(OpenableColumns.DISPLAY_NAME);
                int size = row.getColumnIndex(OpenableColumns.SIZE);
                if (title >= 0) name = row.getString(title);
                if (size >= 0 && !row.isNull(size)) expectedLength = row.getLong(size);
            }
        }
        if (!validName(name)) throw new IOException("У файла недопустимое имя для обмена с Windows.");
        File copy = temporary(context);
        boolean success = false;
        try (var input = resolver.openInputStream(uri); var output = new FileOutputStream(copy)) {
            if (input == null) throw new IOException("Не удалось открыть выбранный файл.");
            var hash = MessageDigest.getInstance("SHA-256");
            if (expectedLength > copy.getUsableSpace())
                throw new IOException("На телефоне недостаточно места для файла.");
            long length = copy(input, output, Long.MAX_VALUE, hash);
            success = true;
            return new ChatFileDraft(name, LanAttachment.hexDigest(hash.digest()), copy, length);
        } finally {
            if (!success) copy.delete();
        }
    }

    static File temporary(Context context) throws IOException {
        var dir = new File(context.getFilesDir(), "chat-file-staging");
        if (!dir.isDirectory() && !dir.mkdirs() && !dir.isDirectory()) throw new IOException("Хранилище недоступно.");
        var leftovers = dir.listFiles();
        if (leftovers != null) {
            long oldest = System.currentTimeMillis() - 24 * 60 * 60 * 1000L;
            for (File file : leftovers) if (file.getName().endsWith(".transfer") && file.lastModified() < oldest) file.delete();
        }
        return File.createTempFile("orbit-", ".transfer", dir);
    }

    static long copy(InputStream input, OutputStream output, long limit, MessageDigest hash) throws IOException {
        return copy(input, output, limit, hash, null);
    }

    static long copy(InputStream input, OutputStream output, long limit, MessageDigest hash,
                     LongConsumer progress) throws IOException {
        var buffer = new byte[65536];
        long total = 0;
        long nextTick = 0;
        int count;
        while ((count = input.read(buffer)) != -1) {
            if (Thread.currentThread().isInterrupted()) throw new IOException("Передача прервана.");
            if (count > limit - total) throw new IOException("Файл изменился во время передачи.");
            if (hash != null) hash.update(buffer, 0, count);
            output.write(buffer, 0, count);
            total += count;
            if (progress != null && (total == limit || System.nanoTime() >= nextTick)) {
                progress.accept(total);
                nextTick = System.nanoTime() + 250_000_000L;
            }
        }
        return total;
    }

    void discard() { source.delete(); }
}
