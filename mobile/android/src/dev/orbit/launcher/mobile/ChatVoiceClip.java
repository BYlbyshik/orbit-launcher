package dev.orbit.launcher.mobile;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.Locale;

final class ChatVoiceClip {
    static final String NAME = "Голосовое сообщение.wav";
    static final int RATE = 16000, HEADER = 44, MAX_SECONDS = 60;
    static final int MAX_BYTES = HEADER + MAX_SECONDS * RATE * 2;
    private static final int MIN_BYTES = HEADER + RATE * 2 / 5;

    static boolean validSize(long length) {
        return length >= MIN_BYTES && length <= MAX_BYTES && (length & 1) == 0;
    }

    static byte[] header(int length) {
        var wav = ByteBuffer.allocate(HEADER).order(ByteOrder.LITTLE_ENDIAN);
        wav.put("RIFF".getBytes(StandardCharsets.US_ASCII)).putInt(length - 8);
        wav.put("WAVEfmt ".getBytes(StandardCharsets.US_ASCII)).putInt(16);
        wav.putShort((short)1).putShort((short)1).putInt(RATE).putInt(RATE * 2);
        wav.putShort((short)2).putShort((short)16).put("data".getBytes(StandardCharsets.US_ASCII)).putInt(length - HEADER);
        return wav.array();
    }

    static boolean valid(byte[] wav) {
        if (!validSize(wav.length)) return false;
        byte[] expected = header(wav.length);
        for (int offset = 0; offset < HEADER; offset++) if (wav[offset] != expected[offset]) return false;
        return true;
    }

    static int milliseconds(int length) { return Math.max(0, length - HEADER) * 1000 / (RATE * 2); }

    static String duration(int milliseconds) {
        int seconds = milliseconds / 1000;
        return String.format(Locale.ROOT, "%d:%02d", seconds / 60, seconds % 60);
    }
}
