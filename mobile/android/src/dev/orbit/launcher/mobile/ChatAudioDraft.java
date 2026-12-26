package dev.orbit.launcher.mobile;

import android.content.ContentResolver;
import android.media.MediaDataSource;
import android.net.Uri;
import android.provider.OpenableColumns;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.util.Locale;

final class ChatAudioDraft {
    static final int MAX_BYTES = 8 * 1024 * 1024;

    final String name;
    final byte[] bytes;

    private ChatAudioDraft(String name, byte[] bytes) {
        this.name = name;
        this.bytes = bytes;
    }

    static ChatAudioDraft read(ContentResolver resolver, Uri source) throws IOException {
        String name = null;
        try (var row = resolver.query(source, new String[] { OpenableColumns.DISPLAY_NAME }, null, null, null)) {
            if (row != null && row.moveToFirst()) name = row.getString(0);
        }
        if (!supportedName(name)) throw new IOException("Выбери MP3, M4A или WAV.");
        try (var input = resolver.openInputStream(source); var output = new ByteArrayOutputStream()) {
            if (input == null) throw new IOException("Не удалось открыть аудиофайл.");
            var buffer = new byte[65536];
            int count;
            while ((count = input.read(buffer)) != -1) {
                if (count > MAX_BYTES - output.size()) throw new IOException("Размер аудиофайла превышает 8 МБ.");
                output.write(buffer, 0, count);
            }
            var bytes = output.toByteArray();
            if (!valid(name, bytes)) throw new IOException("Аудиофайл повреждён или имеет другой формат.");
            return new ChatAudioDraft(name, bytes);
        }
    }

    static boolean supportedName(String name) {
        if (name == null || name.length() > 180 || !name.equals(name.trim()) ||
                name.chars().anyMatch(value -> value < 32 || "<>:\"/\\|?*".indexOf(value) >= 0)) return false;
        String lower = name.toLowerCase(Locale.ROOT);
        return lower.endsWith(".mp3") || lower.endsWith(".m4a") || lower.endsWith(".wav");
    }

    static boolean valid(String name, byte[] bytes) {
        if (!supportedName(name) || bytes.length < 12 || bytes.length > MAX_BYTES) return false;
        String lower = name.toLowerCase(Locale.ROOT);
        if (lower.endsWith(".wav")) return has(bytes, 0, "RIFF") && has(bytes, 8, "WAVE");
        if (lower.endsWith(".m4a")) return has(bytes, 4, "ftyp");
        return has(bytes, 0, "ID3") || (bytes[0] & 255) == 255 && (bytes[1] & 224) == 224;
    }

    private static boolean has(byte[] bytes, int offset, String marker) {
        for (int i = 0; i < marker.length(); i++) if (bytes[offset + i] != marker.charAt(i)) return false;
        return true;
    }

    static MediaDataSource source(byte[] bytes) {
        return new MediaDataSource() {
            @Override public int readAt(long position, byte[] buffer, int offset, int size) {
                if (position < 0 || position >= bytes.length) return -1;
                int count = Math.min(size, bytes.length - (int)position);
                System.arraycopy(bytes, (int)position, buffer, offset, count);
                return count;
            }
            @Override public long getSize() { return bytes.length; }
            @Override public void close() { }
        };
    }
}
