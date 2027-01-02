package dev.orbit.launcher.mobile;

import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.net.HttpURLConnection;
import java.net.Proxy;
import java.net.URL;
import java.nio.charset.StandardCharsets;

/** The native contact interface is never exposed to the page or reached through a system proxy. */
final class ContactApi {
    private ContactApi() {}
    // Keep the command client usable in the plain-JVM coordinator checks.
    static volatile java.util.function.BiConsumer<JSONObject,Throwable> diagnostic;

    static boolean validRoot(String root) {
        if (root == null || !root.matches("http://127\\.0\\.0\\.1:[1-9][0-9]{0,4}/[A-Za-z0-9_-]{20,128}/")) return false;
        try { return new URL(root).getPort() <= 65535; }
        catch (IOException ignored) { return false; }
    }

    static JSONObject request(String root, String action, JSONObject fields) throws Exception {
        if (!validRoot(root)) throw new IOException();
        byte[] body = fields.put("Action", action).toString().getBytes(StandardCharsets.UTF_8);
        var client = (HttpURLConnection) new URL(root + "contact").openConnection(Proxy.NO_PROXY);
        try {
            client.setInstanceFollowRedirects(false);
            client.setUseCaches(false);
            client.setConnectTimeout(1800);
            client.setReadTimeout(action.equals("check") ? 25500 : 4500);
            client.setRequestMethod("POST");
            client.setRequestProperty("Content-Type", "application/json");
            client.setRequestProperty("X-Orbit-Contact", "1");
            client.setDoOutput(true);
            client.setFixedLengthStreamingMode(body.length);
            try (var stream = client.getOutputStream()) { stream.write(body); }
            if (client.getResponseCode() != 200) throw new IOException();
            try (var input = client.getInputStream(); var output = new ByteArrayOutputStream()) {
                var part = new byte[1024];
                for (int n; (n = input.read(part)) != -1; ) {
                    if (output.size() + n > 8192) throw new IOException();
                    output.write(part, 0, n);
                }
                var reply = new JSONObject(new String(output.toByteArray(), StandardCharsets.UTF_8));
                var sink = diagnostic;
                if (sink != null) sink.accept(reply, null);
                else reply.remove("Diagnostics");
                return reply;
            }
        } catch (Exception failure) {
            var sink = diagnostic;
            if (sink != null) sink.accept(null, failure);
            throw failure;
        } finally {
            java.util.Arrays.fill(body, (byte) 0);
            client.disconnect();
        }
    }
}
