package dev.orbit.launcher.mobile;

import org.json.JSONObject;

import java.io.IOException;
import java.net.URI;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.Base64;
import java.util.Collections;
import java.util.Locale;

/** Untrusted input. Parsing a card must never cause DNS resolution or any network request. */
final class InternetContact {
    static final String PREFIX = "orbit-chat2:";
    static final int LIMIT = 8192;
    final LanContact peer;
    final String server, key;

    InternetContact(LanContact peer, String server, String key) {
        this.peer = peer;
        this.server = server;
        this.key = key;
    }

    boolean universal() { return !server.isEmpty(); }

    static String origin(String input) throws IOException {
        String s = input.trim().toLowerCase(Locale.ROOT);
        if (s.endsWith("/")) s = s.substring(0, s.length() - 1);
        if (s.length() > 300 || !s.matches("https?://[a-z0-9.\\[\\]:-]+"))
            throw new IOException("Введи адрес HTTPS без пути, пароля и параметров.");
        try {
            URI u = new URI(s).parseServerAuthority();
            int port = u.getPort();
            String host = u.getHost();
            if (host != null && !host.endsWith(".") && !s.endsWith(":") && port != 0 && port <= 65535 &&
                    ("https".equals(u.getScheme()) || host.equals("127.0.0.1") || host.equals("[::1]"))) {
                boolean standard = port == ("https".equals(u.getScheme()) ? 443 : 80);
                return u.getScheme() + "://" + host + (port == -1 || standard ? "" : ":" + port);
            }
        } catch (java.net.URISyntaxException invalid) { /* handled below */ }
        throw new IOException("Проверь домен и порт сервера. Для подключения нужен HTTPS.");
    }

    static boolean validKey(String key) {
        if (key == null || key.length() != 44) return false;
        try {
            byte[] data = Base64.getDecoder().decode(key);
            return data.length == 32 && !java.util.Arrays.equals(data, new byte[32]) &&
                    Base64.getEncoder().encodeToString(data).equals(key);
        } catch (IllegalArgumentException malformed) { return false; }
    }

    // Include the second public key in the human-readable comparison, not just the LAN certificate.
    static String fingerprint(String key) {
        try {
            var digest = MessageDigest.getInstance("SHA-256").digest(Base64.getDecoder().decode(key));
            var label = new StringBuilder();
            for (int i = 0; i < 8; i++) {
                if (i > 0 && i % 2 == 0) label.append(' ');
                label.append(String.format(Locale.ROOT, "%02X", digest[i] & 255));
            }
            return label.toString();
        } catch (java.security.NoSuchAlgorithmException impossible) { throw new IllegalStateException(impossible); }
    }

    static InternetContact parse(String input) throws Exception {
        String code = input.trim();
        if (!code.startsWith(PREFIX)) return new InternetContact(LanContact.fromCode(code), "", "");
        if (code.length() > LIMIT) throw new IOException("Слишком длинный код.");
        var bytes = Base64.getDecoder().decode(code.substring(PREFIX.length()));
        var json = new JSONObject(StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString());
        String id = field(json, "Id"), name = field(json, "Name"), key = field(json, "Key");
        String server = origin(field(json, "Server"));
        String lan = json.has("Lan") ? field(json, "Lan") : "";
        if (!LanContact.validId(id) || !LanContact.validName(name) || !validKey(key)
                || name.codePoints().anyMatch(c -> Character.getType(c) == Character.FORMAT))
            throw new IOException("Некорректный код контакта.");
        id = id.toUpperCase(Locale.ROOT);
        LanContact local = lan.isEmpty() ? null : LanContact.fromCode(lan);
        if (local != null && !id.equals(local.id)) throw new IOException("Не совпадают отпечатки контакта.");
        return new InternetContact(new LanContact(id, name.trim(),
                local == null ? Collections.emptyList() : local.routes, null, 0, false), server, key);
    }

    private static String field(JSONObject json, String name) throws Exception {
        if (!(json.get(name) instanceof String)) throw new IOException("Некорректный код контакта.");
        return json.getString(name);
    }

    static String export(String id, String name, String key, String server, String lan) throws Exception {
        var json = new JSONObject().put("Id", id).put("Name", name).put("Key", key)
                .put("Server", server).put("Lan", lan);
        String code = PREFIX + Base64.getEncoder().encodeToString(json.toString().getBytes(StandardCharsets.UTF_8));
        parse(code);
        return code;
    }
}
