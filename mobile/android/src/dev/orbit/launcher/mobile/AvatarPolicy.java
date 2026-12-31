package dev.orbit.launcher.mobile;

import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;

/** Bounds shared by the picker, local cache and both transports. */
final class AvatarPolicy {
    static final int SIDE = 256, LIMIT = 28 * 1024;
    private static final char[] HEX = "0123456789abcdef".toCharArray();

    static String hash(byte[] bytes) {
        try {
            var out = new StringBuilder(64);
            for (byte b : MessageDigest.getInstance("SHA-256").digest(bytes))
                out.append(HEX[(b & 255) >>> 4]).append(HEX[b & 15]);
            return out.toString();
        } catch (NoSuchAlgorithmException impossible) { throw new AssertionError(impossible); }
    }

    static boolean validHash(String text) {
        if (text == null || text.length() != 64) return false;
        for (int i = 0; i < text.length(); i++) {
            char c = text.charAt(i);
            if ((c < '0' || c > '9') && (c < 'a' || c > 'f')) return false;
        }
        return true;
    }

    static boolean matches(String digest, byte[] bytes) {
        return validHash(digest) && bytes != null && bytes.length >= 128 && bytes.length <= LIMIT &&
                bytes[0] == (byte)0xff && bytes[1] == (byte)0xd8 &&
                bytes[bytes.length - 2] == (byte)0xff && bytes[bytes.length - 1] == (byte)0xd9 &&
                digest.equals(hash(bytes));
    }

    /** Model in source coordinates, independent of preview size and orientation. */
    static final class Crop {
        final int width, height;
        float centerX, centerY, zoom = 1;
        Crop(int width, int height) {
            this.width = width;
            this.height = height;
            centerX = width * .5f;
            centerY = height * .5f;
        }
        float side() { return Math.min(width, height) / zoom; }
        float left() { return centerX - side() * .5f; }
        float top() { return centerY - side() * .5f; }
        void scale(float value) {
            zoom = Math.max(1, Math.min(5, value));
            move(0, 0);
        }
        void move(float dx, float dy) {
            float half = side() * .5f;
            centerX = Math.max(half, Math.min(width - half, centerX - dx * side()));
            centerY = Math.max(half, Math.min(height - half, centerY - dy * side()));
        }
    }

    private AvatarPolicy() {}
}
