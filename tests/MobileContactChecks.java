package dev.orbit.launcher.mobile;

import com.sun.net.httpserver.HttpServer;
import org.json.JSONObject;

import java.io.IOException;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;
import java.util.Base64;
import java.util.Collections;
import java.util.concurrent.atomic.AtomicInteger;

/** Java 11, Android-compatible JSON and an isolated loopback panel fixture. */
public final class MobileContactChecks {
    private static void require(boolean valid) { if (!valid) throw new AssertionError(); }

    private static String raw(JSONObject payload) {
        return "orbit-chat2:" + Base64.getEncoder().encodeToString(payload.toString().getBytes(StandardCharsets.UTF_8));
    }

    private static void invalid(JSONObject payload) throws Exception {
        try { InternetContact.parse(raw(payload)); throw new AssertionError(); }
        catch (IOException | IllegalArgumentException expected) { }
    }

    public static void main(String[] args) throws Exception {
        String id = "ABCD".repeat(16);
        String key = Base64.getEncoder().encodeToString("0123456789ABCDEF".repeat(2).getBytes(StandardCharsets.UTF_8));
        String local = new LanContact(id, "Тест", Collections.singletonList(new LanContact.Route("10.20.30.40", 32718)),
                null, 0, false).code();
        require(local.startsWith("orbit-chat1:") && !InternetContact.parse(local).universal());
        String server = "https://orbit.example.org:8743";
        String code = InternetContact.export(id, "Тест", key, server, local);
        var card = InternetContact.parse(code);
        require(card.universal() && card.peer.id.equals(id) && card.peer.name.equals("Тест"));
        require(card.peer.routes.size() == 1 && card.server.equals(server) && card.key.equals(key));
        String desktopJson = "{\"Id\":\"" + id + "\",\"Name\":\"\\u0422\\u0435\\u0441\\u0442\",\"Key\":\""
                + key + "\",\"Server\":\"" + server + "\",\"Lan\":\"" + local + "\"}";
        var desktopCard = InternetContact.parse("orbit-chat2:" +
                Base64.getEncoder().encodeToString(desktopJson.getBytes(StandardCharsets.UTF_8)));
        require(desktopCard.peer.name.equals("Тест") && desktopCard.peer.id.equals(card.peer.id));
        var payload = new JSONObject().put("Id", id).put("Name", "PC").put("Server", server).put("Key", key);
        require(InternetContact.parse(raw(payload)).peer.routes.isEmpty());
        require(InternetContact.parse(raw(payload.put("Lan", ""))).peer.routes.isEmpty());
        invalid(payload.put("Lan", local).put("Id", "A".repeat(64)));
        invalid(payload.put("Id", id).put("Lan", code));
        invalid(payload.put("Lan", local).put("Key", key.substring(1)));
        invalid(payload.put("Key", Base64.getEncoder().encodeToString(new byte[32])));
        invalid(payload.put("Key", key).put("Name", "invalid\n"));
        invalid(payload.put("Name", "X").put("extra", "a".repeat(8192)));
        payload.remove("extra");
        for (String invalid : new String[] { "https://", "ftp://example.org", "http://example.org",
                "https://owner@host.com", "https://host.com?param", "https://host.com/path", "https://host.com#",
                "https://host.com:0", "https://a.com:65536", "http://10.0.0.1", "http://127.0.0.1.nxt",
                "https://a.com%2fb", "https://a.com:8080/" + "a".repeat(400) }) invalid(payload.put("Server", invalid));
        require(InternetContact.origin("https://ABC.example:443/").equals("https://abc.example"));
        require(InternetContact.origin("http://127.0.0.1:9700").equals("http://127.0.0.1:9700"));
        require(InternetContact.fingerprint(key).matches("[0-9A-F]{4}( [0-9A-F]{4}){3}"));
        var updated = new LanContact(id, "A", card.peer.routes, "local alias", 7, false, server, key)
                .refreshed("B", 8, new LanContact.Route("192.168.10.11", 32718));
        require(updated.name.equals("B") && updated.internetKey.equals(key) && updated.internetServer.equals(server));
        require(!new String(Base64.getDecoder().decode(updated.code().substring("orbit-chat1:".length())),
                StandardCharsets.UTF_8).contains(key));
        coordination(server, key);
        panel();
        System.out.println("Android contact cards, shared coordination preferences and native-only panel checks passed");
    }

    private static void coordination(String server, String key) throws Exception {
        var old = new JSONObject().put("Server", server).put("Key", key).put("Secret", "fixture");
        var saved = CoordinatorOptions.read(old);
        require(saved.server.equals(server) && saved.saved.equals(server) && saved.networkServer().isEmpty());
        require(CoordinatorOptions.read(old.put("Networks", "true")).networkServer().isEmpty());
        saved.change(server, true).write(old);
        var both = CoordinatorOptions.read(old);
        require(both.networkServer().equals(server) && both.server.equals(server));
        both.change("", true).write(old);
        var disabled = CoordinatorOptions.read(old);
        require(disabled.saved.equals(server) && disabled.server.isEmpty() && disabled.networkServer().isEmpty());
        require(old.getString("Key").equals(key) && old.getString("Secret").equals("fixture"));
        var enabled = disabled.change(disabled.saved, disabled.networks);
        require(enabled.networkServer().equals(server));
        var chats = enabled.change("https://SECOND.example:443/", false);
        require(chats.server.equals("https://second.example") && chats.networkServer().isEmpty());
        try { chats.change("http://insecure.example", true); throw new AssertionError(); }
        catch (IOException expected) { }
        require(chats.networkServer().isEmpty());
        require(CoordinatorOptions.OFF.server.isEmpty() && CoordinatorOptions.OFF.networkServer().isEmpty());
    }

    private static void panel() throws Exception {
        var server = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
        String path = "/" + "f".repeat(48) + "/";
        String root = "http://127.0.0.1:" + server.getAddress().getPort() + path;
        var sent = new AtomicInteger();
        server.createContext(path + "contact", e -> {
            try {
                sent.incrementAndGet();
                var headers = e.getRequestHeaders();
                require("POST".equals(e.getRequestMethod()));
                require("1".equals(headers.getFirst("X-Orbit-Contact")) && headers.getFirst("Origin") == null);
                require("application/json".equals(headers.getFirst("Content-Type")));
                String text = new String(e.getRequestBody().readAllBytes(), StandardCharsets.UTF_8);
                if (text.contains("redirect")) {
                    e.getResponseHeaders().set("Location", root + "other");
                    e.sendResponseHeaders(307, -1);
                } else {
                    byte[] data = (text.contains("overflow") ? "x".repeat(8193) : "{\"OK\":true,\"Phase\":\"waiting\"}")
                            .getBytes(StandardCharsets.UTF_8);
                    e.sendResponseHeaders(200, data.length);
                    e.getResponseBody().write(data);
                }
            } finally { e.close(); }
        });
        server.createContext(path + "other", e -> { sent.addAndGet(100); e.close(); });
        server.start();
        try {
            require(!ContactApi.validRoot("https://example.net" + path));
            require(!ContactApi.validRoot("http://127.0.0.1:9000/"));
            require(!ContactApi.validRoot(root + "../"));
            require(ContactApi.request(root, "status", new JSONObject()).getBoolean("OK"));
            for (String action : new String[] { "redirect", "overflow" }) {
                try { ContactApi.request(root, action, new JSONObject()); throw new AssertionError(); }
                catch (IOException expected) { }
            }
            require(sent.get() == 3);
        } finally { server.stop(0); }
    }
}
