package dev.orbit.launcher.mobile;

import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.net.InetSocketAddress;
import java.net.Proxy;
import java.net.Socket;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashSet;
import java.util.Set;
import java.util.concurrent.ScheduledThreadPoolExecutor;
import java.util.concurrent.TimeUnit;

import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SNIHostName;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.SSLSocketFactory;

/** Fixed-destination HTTPS transport. No redirects, no fallback on proxy
 * failure, no process-wide DNS, Authenticator or proxy setting changes. */
final class MobileBotHttp implements AutoCloseable {
    private static final String HOST = "api.telegram.org";
    private static final int MAX = 1024 * 1024;
    private static final ScheduledThreadPoolExecutor TIMER = new ScheduledThreadPoolExecutor(1, r -> {
        Thread thread = new Thread(r, "orbit-bot-timeout");
        thread.setDaemon(true);
        return thread;
    });
    static {
        TIMER.setRemoveOnCancelPolicy(true);
        TIMER.setKeepAliveTime(15, TimeUnit.SECONDS);
        TIMER.allowCoreThreadTimeOut(true);
    }

    static final class Reply {
        final int status;
        final byte[] body;
        Reply(int status, byte[] body) { this.status = status; this.body = body; }
    }

    private final MobileBotClient.Route route;
    private final Set<Exchange> active = new HashSet<>();
    private boolean closed;

    MobileBotHttp(MobileBotClient.Route route) { this.route = route; }

    @Override public synchronized void close() {
        if (closed) return;
        closed = true;
        // disconnect() can block inside a platform HTTP implementation.
        for (Exchange call : new ArrayList<>(active)) TIMER.execute(call::abort);
    }

    Reply request(String path, byte[] body) throws IOException {
        boolean probe = body == null;
        Exchange call = new Exchange();
        synchronized (this) {
            if (closed) throw new IOException();
            active.add(call);
        }
        Thread caller = Thread.currentThread();
        var deadline = TIMER.schedule(() -> {
            call.timedOut = true;
            call.abort();
        }, probe ? 13 : 40, TimeUnit.SECONDS);
        var stop = probe ? TIMER.scheduleWithFixedDelay(() -> {
            if (caller.isInterrupted()) call.abort();
        }, 200, 200, TimeUnit.MILLISECONDS) : null;
        try {
            if (caller.isInterrupted()) throw new IOException();
            Reply result = route.mode.equals("socks5")
                    ? call.socks(path, body) : call.http(path, body);
            synchronized (this) {
                if (closed || call.cancelled || caller.isInterrupted()) throw new IOException();
            }
            return result;
        } catch (IOException error) {
            if (call.timedOut) throw new java.net.SocketTimeoutException();
            throw error;
        } finally {
            deadline.cancel(false);
            if (stop != null) stop.cancel(false);
            synchronized (this) { active.remove(call); }
            call.abort();
        }
    }

    private final class Exchange {
        volatile Socket socket;
        volatile HttpsURLConnection connection;
        volatile boolean cancelled, timedOut;

        void abort() {
            cancelled = true;
            Socket s = socket;
            HttpsURLConnection c = connection;
            if (s != null) try { s.close(); } catch (IOException ignored) { }
            if (c != null) try { c.disconnect(); } catch (RuntimeException ignored) { }
        }

        Reply http(String path, byte[] body) throws IOException {
            URL url = new URL("https://" + HOST + path);
            HttpsURLConnection c = (HttpsURLConnection) (route.mode.equals("direct")
                    ? url.openConnection(Proxy.NO_PROXY) : url.openConnection());
            connection = c;
            if (cancelled) throw new IOException();
            c.setInstanceFollowRedirects(false);
            c.setUseCaches(false);
            c.setAllowUserInteraction(false);
            c.setConnectTimeout(10000);
            c.setReadTimeout(body == null ? 12000 : 35000);
            c.setRequestProperty("Accept-Encoding", "identity");
            if (body != null) {
                c.setRequestMethod("POST");
                c.setRequestProperty("Content-Type", "application/json");
                c.setDoOutput(true);
                c.setFixedLengthStreamingMode(body.length);
                try (var out = c.getOutputStream()) { out.write(body); }
            }
            int status = c.getResponseCode();
            if (body == null || status / 100 == 3) return new Reply(status, new byte[0]);
            try (InputStream in = status >= 400 ? c.getErrorStream() : c.getInputStream()) {
                return new Reply(status, in == null ? new byte[0] : readBounded(in, -1));
            }
        }

        Reply socks(String path, byte[] body) throws IOException {
            Socket tcp = new Socket(Proxy.NO_PROXY);
            socket = tcp;
            if (cancelled) throw new IOException();
            tcp.connect(new InetSocketAddress(route.host, route.port), 10000);
            tcp.setSoTimeout(10000);
            negotiate(tcp, route);
            var factory = (SSLSocketFactory) SSLSocketFactory.getDefault();
            // The SOCKS server sees the Telegram hostname and the encrypted
            // stream, never the API path. Verify Telegram's TLS identity before
            // writing a single HTTP byte, with the system trust store.
            try (var tls = (SSLSocket) factory.createSocket(tcp, HOST, 443, true)) {
                var parameters = tls.getSSLParameters();
                parameters.setEndpointIdentificationAlgorithm("HTTPS");
                parameters.setServerNames(Collections.singletonList(new SNIHostName(HOST)));
                tls.setSSLParameters(parameters);
                tls.startHandshake();
                tls.setSoTimeout(body == null ? 12000 : 35000);
                String request = (body == null ? "GET " : "POST ") + path + " HTTP/1.1\r\nHost: " + HOST +
                        "\r\nConnection: close\r\nAccept-Encoding: identity\r\n" +
                        (body == null ? "" : "Content-Type: application/json\r\nContent-Length: " + body.length + "\r\n") +
                        "\r\n";
                var out = tls.getOutputStream();
                out.write(request.getBytes(StandardCharsets.US_ASCII));
                if (body != null) out.write(body);
                out.flush();
                return response(new BufferedInputStream(tls.getInputStream()), body == null);
            }
        }
    }

    // RFC 1928 / 1929. Request proxy-side DNS and advertise only the
    // configured authentication method. No global credential callbacks.
    static void negotiate(Socket socket, MobileBotClient.Route route) throws IOException {
        var in = new DataInputStream(socket.getInputStream());
        var out = socket.getOutputStream();
        byte method = route.user.isEmpty() ? (byte)0 : (byte)2;
        out.write(new byte[]{5, 1, method});
        out.flush();
        if (in.readUnsignedByte() != 5 || in.readUnsignedByte() != method)
            throw new MobileBotClient.Failure("proxyAuth");
        if (method == 2) {
            byte[] user = route.user.getBytes(StandardCharsets.UTF_8);
            byte[] pass = route.password.getBytes(StandardCharsets.UTF_8);
            out.write(1);
            out.write(user.length);
            out.write(user);
            out.write(pass.length);
            out.write(pass);
            out.flush();
            if (in.readUnsignedByte() != 1 || in.readUnsignedByte() != 0)
                throw new MobileBotClient.Failure("proxyAuth");
        }
        byte[] destination = HOST.getBytes(StandardCharsets.US_ASCII);
        out.write(new byte[]{5, 1, 0, 3, (byte)destination.length});
        out.write(destination);
        out.write(new byte[]{1, (byte)187});
        out.flush();
        if (in.readUnsignedByte() != 5 || in.readUnsignedByte() != 0 || in.readUnsignedByte() != 0)
            throw new IOException();
        int n;
        switch (in.readUnsignedByte()) {
            case 1: n = 4; break;
            case 3: n = in.readUnsignedByte(); break;
            case 4: n = 16; break;
            default: throw new IOException();
        }
        if (n == 0) throw new IOException();
        in.readFully(new byte[n + 2]);
    }

    private static String line(InputStream in) throws IOException {
        var line = new StringBuilder();
        while (line.length() < 8192) {
            int b = in.read();
            if (b == '\r' && in.read() == '\n') return line.toString();
            if (b < 32 && b != '\t') throw new IOException();
            line.append((char)b);
        }
        throw new IOException();
    }

    private static void copy(InputStream in, ByteArrayOutputStream out, int length) throws IOException {
        if (length < -1 || length > MAX - out.size()) throw new IOException();
        byte[] buffer = new byte[8192];
        while (length != 0) {
            int n = in.read(buffer, 0, length < 0 ? buffer.length : Math.min(length, buffer.length));
            if (n < 0) {
                if (length < 0) return;
                throw new EOFException();
            }
            if (n == 0 || out.size() + n > MAX) throw new IOException();
            out.write(buffer, 0, n);
            if (length > 0) length -= n;
        }
    }

    private static byte[] readBounded(InputStream in, int length) throws IOException {
        var out = new ByteArrayOutputStream();
        copy(in, out, length);
        return out.toByteArray();
    }

    // One HTTP/1.x response per proxy tunnel. Close on all parse errors.
    static Reply response(InputStream in, boolean probe) throws IOException {
        String first = line(in);
        if (!first.matches("HTTP/1\\.[01] [2-5][0-9]{2}(?: .*)?")) throw new IOException();
        int status = Integer.parseInt(first.substring(9, 12));
        int length = -1, budget = 65536;
        boolean chunks = false;
        while (true) {
            String h = line(in);
            if (h.isEmpty()) break;
            budget -= h.length() + 2;
            int colon = h.indexOf(':');
            if (budget < 0 || colon <= 0) throw new IOException();
            String name = h.substring(0, colon);
            String value = h.substring(colon + 1).trim();
            if ("Content-Length".equalsIgnoreCase(name)) {
                if (length >= 0 || !value.matches("[0-9]{1,9}")) throw new IOException();
                length = Integer.parseInt(value);
            } else if ("Transfer-Encoding".equalsIgnoreCase(name)) {
                if (chunks || !"chunked".equalsIgnoreCase(value)) throw new IOException();
                chunks = true;
            } else if ("Content-Encoding".equalsIgnoreCase(name) && !"identity".equalsIgnoreCase(value)) {
                throw new IOException();
            }
        }
        if (probe || status / 100 == 3) return new Reply(status, new byte[0]);
        if (!chunks) return new Reply(status, readBounded(in, length));
        if (length != -1) throw new IOException();
        var out = new ByteArrayOutputStream();
        for (int i = 0; i < 2048; i++) {
            String chunk = line(in);
            int separator = chunk.indexOf(';');
            String size = separator < 0 ? chunk : chunk.substring(0, separator);
            if (!size.matches("[0-9a-fA-F]{1,7}")) throw new IOException();
            int n = Integer.parseInt(size, 16);
            if (n == 0) return new Reply(status, out.toByteArray());
            copy(in, out, n);
            if (!line(in).isEmpty()) throw new IOException();
        }
        throw new IOException();
    }
}
