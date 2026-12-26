package dev.orbit.launcher.mobile;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;

public final class OrbitFramesChecks {
    private static final String GREETING = "Привет, Orbit \uD83D\uDEF0\uFE0F";
    private static final byte[] ATTACHMENT = { 0, 1, (byte) 255 };

    private static void check(boolean ok, String step) {
        if (!ok) throw new AssertionError(step);
    }

    private static DataInputStream fragmented(byte[] data) {
        return new DataInputStream(new ByteArrayInputStream(data) {
            @Override public int read(byte[] b, int offset, int count) {
                return super.read(b, offset, Math.min(3, count));
            }
        });
    }

    private static byte[] encode(OrbitFrames frame, String text) throws IOException {
        var bytes = new ByteArrayOutputStream();
        frame.write(new DataOutputStream(bytes), text);
        return bytes.toByteArray();
    }

    private static void bounds(OrbitFrames frame, int limit) throws IOException {
        for (String text : new String[] { "0", "Я".repeat(limit / 2) }) {
            byte[] data = encode(frame, text);
            int size = text.length() == 1 ? 1 : limit;
            check(data.length == 4 + size && ByteBuffer.wrap(data).getInt() == size, frame + " byte count");
            check(frame.read(fragmented(data)).equals(text), frame + " exact boundary");
        }
        for (int size : new int[] { Integer.MIN_VALUE, -1, 0, limit + 1, Integer.MAX_VALUE }) {
            try {
                frame.read(fragmented(ByteBuffer.allocate(4).putInt(size).array()));
                throw new AssertionError(frame + " accepted length " + size);
            } catch (EOFException wrong) {
                throw new AssertionError(frame + " read a payload for an invalid length", wrong);
            } catch (IOException expected) { }
        }
        for (String text : new String[] { "", "Я".repeat(limit / 2) + "0" }) {
            var bytes = new ByteArrayOutputStream();
            try {
                frame.write(new DataOutputStream(bytes), text);
                throw new AssertionError(frame + " wrote an invalid length");
            } catch (IOException expected) {
                check(bytes.size() == 0, frame + " left a partial header");
            }
        }
        byte[] valid = encode(frame, GREETING);
        for (int length = 0; length < valid.length; length++) {
            try {
                frame.read(fragmented(Arrays.copyOf(valid, length)));
                throw new AssertionError(frame + " accepted a truncated frame at " + length);
            } catch (EOFException expected) { }
        }
    }

    public static void main(String[] args) throws IOException {
        if (args.length != 1) throw new IllegalArgumentException("Expected one fixture directory");
        bounds(OrbitFrames.PEER, 65536);
        bounds(OrbitFrames.ASSISTANT_REQUEST, 16384);
        bounds(OrbitFrames.ASSISTANT_REPLY, 262144);

        Path folder = Path.of(args[0]);
        byte[] windows = Files.readAllBytes(folder.resolve("windows.bin"));
        byte[] utf8 = GREETING.getBytes(StandardCharsets.UTF_8);
        check(ByteBuffer.wrap(windows).getInt() == utf8.length, "Windows byte count");
        try (var input = fragmented(windows)) {
            check(GREETING.equals(OrbitFrames.PEER.read(input)), "Windows UTF-8");
            check("{}".equals(OrbitFrames.ASSISTANT_REPLY.read(input)), "adjacent reply");
            check(Arrays.equals(ATTACHMENT, input.readAllBytes()), "raw attachment boundary");
        }
        Path android = folder.resolve("android.bin");
        try (var output = new DataOutputStream(Files.newOutputStream(android))) {
            OrbitFrames.PEER.write(output, GREETING);
            OrbitFrames.ASSISTANT_REQUEST.write(output, "{}");
            output.write(ATTACHMENT);
        }
        check(Arrays.equals(windows, Files.readAllBytes(android)), "v1 wire mismatch");
        System.out.println("Orbit v1 frames passed: three limits, byte order, UTF-8, partial reads, EOF and raw attachment.");
    }
}
