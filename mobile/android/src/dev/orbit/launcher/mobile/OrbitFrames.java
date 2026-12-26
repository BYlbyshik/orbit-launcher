package dev.orbit.launcher.mobile;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;

/** Orbit v1: a big-endian byte count followed by exactly that much UTF-8.
 * The caller owns the stream. Raw attachment bytes can follow the JSON directly. */
enum OrbitFrames {
    PEER(65536, "Неверный размер сообщения."),
    ASSISTANT_REQUEST(16384, "Неверный размер запроса."),
    ASSISTANT_REPLY(262144, "Неверный ответ ПК.");

    private final int limit;
    private final String invalidLength;

    OrbitFrames(int limit, String invalidLength) {
        this.limit = limit;
        this.invalidLength = invalidLength;
    }

    String read(DataInputStream input) throws IOException {
        int count = input.readInt();
        if (count < 1 || count > limit) throw new IOException(invalidLength);
        byte[] bytes = new byte[count];
        input.readFully(bytes);
        return new String(bytes, StandardCharsets.UTF_8);
    }

    void write(DataOutputStream output, String value) throws IOException {
        byte[] bytes = value.getBytes(StandardCharsets.UTF_8);
        if (bytes.length == 0) throw new IOException(invalidLength);
        if (bytes.length > limit) throw new IOException("Сообщение слишком большое.");
        output.writeInt(bytes.length);
        output.write(bytes);
        output.flush();
    }
}
