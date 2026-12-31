package dev.orbit.launcher.mobile;

import java.nio.charset.StandardCharsets;

public final class AvatarPolicyChecks {
    private static void check(boolean value, String test) {
        if (!value) throw new AssertionError(test);
    }

    private static void position(AvatarPolicy.Crop crop, float left, float top, float side) {
        check(Math.abs(crop.left() - left) < .001f && Math.abs(crop.top() - top) < .001f &&
              Math.abs(crop.side() - side) < .001f, "crop position and size");
    }

    // Only the wire envelope is checked here. BitmapFactory validates image dimensions on Android.
    private static byte[] envelope(int length) {
        var b = new byte[length];
        b[0] = b[length - 2] = (byte)0xff;
        b[1] = (byte)0xd8;
        b[length - 1] = (byte)0xd9;
        return b;
    }

    public static void main(String[] args) {
        check(AvatarPolicy.SIDE == 256 && AvatarPolicy.LIMIT == 28 * 1024, "wire format");
        String hash = AvatarPolicy.hash("abc".getBytes(StandardCharsets.UTF_8));
        check(hash.equals("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"), "SHA-256");
        check(AvatarPolicy.validHash(hash) && !AvatarPolicy.validHash(hash.toUpperCase()) &&
              !AvatarPolicy.validHash(null) && !AvatarPolicy.validHash("") &&
              !AvatarPolicy.validHash("g" + hash.substring(1)), "revision must be lowercase hex");
        for (int length : new int[]{127, 128, 28672, 28673}) {
            byte[] data = envelope(length);
            check(AvatarPolicy.matches(AvatarPolicy.hash(data), data) == (length == 128 || length == 28672), "limits");
        }
        byte[] data = envelope(900);
        String expected = AvatarPolicy.hash(data);
        data[8] ^= 1;
        check(!AvatarPolicy.matches(expected, data), "mismatched revision");
        data[data.length - 1] = 0;
        check(!AvatarPolicy.matches(AvatarPolicy.hash(data), data), "missing JPEG end marker");
        check(!AvatarPolicy.matches(expected, null), "missing data");

        var wide = new AvatarPolicy.Crop(1200, 800);
        position(wide, 200, 0, 800);
        wide.move(2f, -1f);
        position(wide, 0, 0, 800);
        wide.scale(2);
        position(wide, 200, 200, 400);
        wide.move(-3f, -2f);
        position(wide, 800, 400, 400);
        wide.scale(0);
        position(wide, 400, 0, 800);
        var tall = new AvatarPolicy.Crop(300, 1000);
        position(tall, 0, 350, 300);
        tall.scale(9);
        position(tall, 120, 470, 60);
        tall.move(50, -50);
        position(tall, 0, 940, 60);
        System.out.println("Avatar wire policy and crop checks passed.");
    }
}
