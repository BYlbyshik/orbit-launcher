package dev.orbit.launcher.mobile;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.DataInputStream;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.SSLSocketFactory;
import dev.orbit.launcher.mobile.MobileBotClient.Stage;
import dev.orbit.launcher.mobile.MobileBotClient.Failure;

import static java.nio.charset.StandardCharsets.US_ASCII;
import static java.nio.charset.StandardCharsets.UTF_8;

/** JVM only. Every SOCKS request terminates on loopback. No traffic is forwarded. */
public final class MobileBotChecks {
    private static final String TOKEN = "9100000011:" + "_".repeat(36);
    private static final String USER = "orbit-test", PASSWORD = "fixture-secret";
    private static final String DATA = "ORBIT1." + "ABCD".repeat(2050);
    private final List<String> pieces = new ArrayList<>();
    private boolean webhook;

    private static void check(boolean ok) {
        if (!ok) throw new AssertionError();
    }

    private static String field(DataInputStream in) throws Exception {
        return new String(in.readNBytes(in.readUnsignedByte()), UTF_8);
    }

    private static void negotiate(Socket socket, boolean auth, boolean reject) throws Exception {
        socket.setSoTimeout(5000);
        var in = new DataInputStream(socket.getInputStream());
        var out = socket.getOutputStream();
        byte method = auth ? (byte)2 : (byte)0;
        check(in.readUnsignedByte() == 5 && in.readUnsignedByte() == 1 && in.readUnsignedByte() == method);
        out.write(new byte[]{5, method});
        if (auth) {
            check(in.readUnsignedByte() == 1 && USER.equals(field(in)) && PASSWORD.equals(field(in)));
            out.write(new byte[]{1, reject ? (byte)1 : (byte)0});
            if (reject) return;
        }
        check(in.readInt() == 0x05010003 && field(in).equals("api.telegram.org") && in.readUnsignedShort() == 443);
        out.write(new byte[]{5, 0, 0, 1, 127, 0, 0, 1, 1, 1});
    }

    private static JSONObject update(long sender, int id, String text) throws Exception {
        return new JSONObject().put("update_id", id).put("message", new JSONObject()
                .put("from", new JSONObject().put("id", sender).put("username", "PeerTestBot").put("is_bot", true))
                .put("date", System.currentTimeMillis() / 1000)
                .put("chat", new JSONObject().put("id", sender).put("type", "private")).put("text", text));
    }

    private Object api(String method, JSONObject json) throws Exception {
        switch (method) {
            case "probe": return null;
            case "getMe": return new JSONObject().put("id", 91).put("username", "TestBot").put("is_bot", true);
            case "getWebhookInfo": return new JSONObject().put("url", webhook ? "https://example.invalid/"+TOKEN : "");
            case "sendMessage":
                int index = pieces.size();
                check(index == 0 ? json.getString("chat_id").equals("@PeerTestBot") : json.getLong("chat_id") == 92);
                byte[] hash = MessageDigest.getInstance("SHA-256").digest(DATA.getBytes(US_ASCII));
                StringBuilder hex = new StringBuilder();
                for (int i = 0; i < 16; i++) hex.append(String.format(Locale.ROOT, "%02X", hash[i]));
                String fragment = json.getString("text");
                check(fragment.equals("ORBIT1.F." + hex + "." + index + ".3." +
                        DATA.substring(index * 4000, Math.min(DATA.length(), (index + 1) * 4000))));
                pieces.add(fragment);
                return new JSONObject().put("chat", new JSONObject().put("id", 92).put("type", "private"));
            case "getUpdates":
                check(json.getInt("limit") == 32 && json.getInt("timeout") == 25);
                if (json.getInt("offset") == 0)
                    return new JSONArray().put(update(94, 1, "ORBIT1.XXXX")).put(update(92, 2, pieces.get(2)))
                            .put(update(92, 3, pieces.get(0))).put(update(92, 4, pieces.get(0)))
                            .put(update(92, 5, pieces.get(1)));
                check(json.getInt("offset") == 6);
                return new JSONArray().put(update(92, 6, pieces.get(1)));
            default: throw new AssertionError();
        }
    }

    // Only the HTTP start line and headers are ASCII. Read the body by byte count.
    @SuppressWarnings("deprecation")
    private void serve(Socket socket, String method, boolean chunked) throws Exception {
        var factory = (SSLSocketFactory)SSLSocketFactory.getDefault();
        try (var tls = (SSLSocket)factory.createSocket(socket, "localhost", 443, true)) {
            tls.setUseClientMode(false);
            tls.startHandshake();
            var in = new DataInputStream(tls.getInputStream());
            var out = tls.getOutputStream();
            boolean probe = method.equals("probe");
            check(in.readLine().equals(probe ? "GET / HTTP/1.1" : "POST /bot" + TOKEN + "/" + method + " HTTP/1.1"));
            int size = 0;
            boolean foundHost = false;
            for (String h = in.readLine(); !h.isEmpty(); h = in.readLine()) {
                check(!h.contains(USER) && !h.contains(PASSWORD) && !h.contains(TOKEN));
                if (h.startsWith("Content-Length: ")) size = Integer.parseInt(h.substring(16));
                if (h.equals("Host: api.telegram.org")) foundHost = true;
            }
            check(foundHost && size >= 0 && size <= 16384);
            var request = size == 0 ? new JSONObject() : new JSONObject(new String(in.readNBytes(size), UTF_8));
            var body = new JSONObject().put("ok", true).put("result", api(method, request)).toString().getBytes(UTF_8);
            String headers = "HTTP/1.1 " + (probe ? "302 Found" : "200 OK") + "\r\nConnection: close\r\n" +
                    (chunked ? "Transfer-Encoding: chunked\r\n\r\n" + Integer.toHexString(body.length) + "\r\n" :
                            "Content-Length: " + body.length + "\r\n\r\n");
            out.write(headers.getBytes(US_ASCII));
            out.write(body);
            if (chunked) out.write("\r\n0\r\n\r\n".getBytes(US_ASCII));
            out.flush();
        }
    }

    private void run(boolean auth, boolean reject) throws Exception {
        try (var server = new ServerSocket(0, 10, InetAddress.getByName("127.0.0.1"))) {
            server.setSoTimeout(6000);
            var route = new MobileBotClient.Route("socks5", "127.0.0.1:" + server.getLocalPort(),
                    auth ? USER : "", auth ? PASSWORD : "");
            var worker = Executors.newSingleThreadExecutor();
            var exchange = worker.submit(() -> {
                boolean chunked = false;
                for (var method : List.of("probe", "getMe", "getWebhookInfo", "sendMessage",
                        "sendMessage", "sendMessage", "getUpdates", "getUpdates")) {
                    try (var socket = server.accept()) {
                        negotiate(socket, auth, reject);
                        if (reject) break;
                        serve(socket, method, chunked);
                        chunked = !chunked;
                    }
                }
                return true;
            });
            worker.shutdown();
            try (var client = new MobileBotClient(TOKEN, new MobileBotClient.Route(route.json()))) {
                var phases=new ArrayList<Stage>();
                if (reject) {
                    try { client.verify(phases::add); throw new AssertionError(); }
                    catch (MobileBotClient.Failure e) {
                        check(phases.equals(List.of(Stage.IDENTITY)));
                        check(e.code.equals("proxyAuth") && e.getCause() == null &&
                                !e.toString().contains(TOKEN) && !e.toString().contains(PASSWORD));
                    }
                } else {
                    MobileBotClient.probe(route);
                    check(client.verify(phases::add).id == 91);
                    check(phases.equals(List.of(Stage.IDENTITY,Stage.WEBHOOK)));
                    client.send(92, "PeerTestBot", DATA);
                    var messages = client.poll(List.of(92L));
                    check(messages.size() == 1 && messages.get(0).sender.id == 92 && messages.get(0).text.equals(DATA));
                    check(client.poll(List.of(92L)).isEmpty());
                }
            } finally { check(exchange.get(12, TimeUnit.SECONDS)); }
        }
        System.out.println("PASS Mobile SOCKS5 auth=" + auth + ", refused=" + reject);
    }

    private void diagnostics() throws Exception {
        check(MobileBotClient.validToken(TOKEN) && !MobileBotClient.validToken("invalid"));
        check(Stage.INBOX.failure(new Failure("timeout")).contains("Нет ответа"));
        check(Stage.INBOX.failure(new Failure("network")).contains("Сбой запроса"));
        check(!Stage.INBOX.failure(new Failure("denied")).contains("друга"));
        for (var stage:Stage.values()) {
            String safe=stage.failure(new Failure(TOKEN+PASSWORD));
            check(safe.startsWith(stage.title) && !safe.contains(TOKEN) && !safe.contains(PASSWORD));
        }
        webhook=true;
        try (var server=new ServerSocket(0,2,InetAddress.getByName("127.0.0.1"))) {
            server.setSoTimeout(6000);
            var worker=Executors.newSingleThreadExecutor();
            var exchange=worker.submit(()->{
                for (String method:List.of("getMe","getWebhookInfo")) {
                    try (var socket=server.accept()) {
                        negotiate(socket,false,false);
                        serve(socket,method,false);
                    }
                }
                return true;
            });
            worker.shutdown();
            var route = new MobileBotClient.Route("socks5", "127.0.0.1:" + server.getLocalPort(), "", "");
            try (var client=new MobileBotClient(TOKEN,route)) {
                var phases=new ArrayList<Stage>();
                try { client.verify(phases::add); throw new AssertionError(); }
                catch (Failure error) {
                    check(phases.equals(List.of(Stage.IDENTITY,Stage.WEBHOOK)) && "webhook".equals(error.code));
                    String text=Stage.WEBHOOK.failure(error);
                    check(text.contains("webhook") && !text.contains(TOKEN) && !text.contains("example.invalid"));
                }
            } finally { check(exchange.get(12,TimeUnit.SECONDS)); }
        }
        System.out.println("PASS bot verification steps and private error messages");
    }

    public static void main(String[] args) throws Exception {
        new MobileBotChecks().run(false, false);
        new MobileBotChecks().run(true, true);
        new MobileBotChecks().run(true, false);
        new MobileBotChecks().diagnostics();
    }
}
