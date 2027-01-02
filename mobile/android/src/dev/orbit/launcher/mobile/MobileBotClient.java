package dev.orbit.launcher.mobile;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.io.IOException;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;
import java.util.concurrent.locks.ReentrantLock;
import java.util.function.Consumer;

/** Synchronous on dedicated workers. Poll and send may run concurrently.
 * The caller authenticates each reassembled ORBIT1 envelope independently.
 */
final class MobileBotClient implements AutoCloseable {
    private static final String PREFIX = "ORBIT1.", FRAGMENT = "ORBIT1.F.";
    private static final int PART = 4000, MAX = 96 * 1024, LIFETIME = 180000;

    static final class Bot {
        final long id;
        final String username;
        Bot(long id, String username) { this.id = id; this.username = username; }
    }

    static final class Message {
        final Bot sender;
        final String text;
        Message(Bot sender, String text) { this.sender = sender; this.text = text; }
    }

    // Keep diagnostics independent of exceptions, HTTP response text and
    // request URLs (the latter contain the bot token).
    enum Stage {
        INPUT("Проверка настроек"), IDENTITY("1 из 3 · Проверка токена"),
        WEBHOOK("2 из 3 · Проверка webhook"), STORE("3 из 3 · Сохранение на телефоне"),
        INBOX("Приём из Telegram");
        final String title;
        Stage(String title) { this.title=title; }
        String failure(Failure error) {
            return title+" · "+Failure.explain(error.code);
        }
    }

    static final class Failure extends IOException {
        final String code;
        final int retryAfter;
        Failure(String code) { this(code, 0); }
        Failure(String code, int wait) {
            super(explain(code));
            this.code = code;
            this.retryAfter = wait;
        }
        private static String explain(String code) {
            switch (code) {
                case "token": return "Токен не принят. Скопируйте его целиком из @BotFather.";
                case "webhook": return "У бота настроен webhook. Для Orbit нужен отдельный бот.";
                case "conflict": return "Бот уже используется. Отключите второй клиент или создайте отдельного бота.";
                case "rate": return "Telegram ограничил запросы. Подождите перед повторной попыткой.";
                case "recipient": return "Проверьте бота друга и разрешение Bot-to-Bot у обоих ботов.";
                case "proxy": return "Укажите адрес и порт SOCKS5 в настройках прокси.";
                case "proxyFields": return "Укажите логин и пароль вместе или оставьте оба поля пустыми. До 255 байт на поле.";
                case "proxyAuth": return "Прокси отклонил вход. Проверьте логин и пароль SOCKS5.";
                case "cancel": return "Подключение отменено.";
                case "busy": return "Бот занят. Повторите позже.";
                case "denied": return "Telegram отклонил запрос. Проверьте бота в @BotFather.";
                case "timeout": return "Нет ответа в отведённое время. Проверьте интернет и прокси.";
                case "network": return "Сбой запроса к Telegram. Проверьте интернет и настройки прокси.";
                default: return "Неожиданный ответ Telegram. Проверьте прокси и повторите попытку.";
            }
        }
    }

    static final class Route {
        final String mode, address, user, password, host;
        final int port;
        Route(JSONObject options) throws Failure {
            this(field(options, "mode", "system"), field(options, "address", ""),
                    field(options, "user", ""), field(options, "password", ""));
        }
        private static String field(JSONObject obj, String key, String fallback) throws Failure {
            if (obj == null || !obj.has(key)) return fallback;
            Object value = obj.opt(key);
            if (!(value instanceof String)) throw new Failure("proxy");
            return (String)value;
        }
        Route(String mode, String address, String user, String password) throws Failure {
            this.mode = mode;
            if ("direct".equals(mode) || "system".equals(mode)) {
                this.address = this.user = this.password = this.host = "";
                this.port = 0;
                return;
            }
            if (!"socks5".equals(mode) || address == null || address.length() > 2048) throw new Failure("proxy");
            String raw = address.trim();
            if (!raw.contains("://")) raw = "socks5://" + raw;
            try {
                URI uri = URI.create(raw);
                if (!"socks5".equalsIgnoreCase(uri.getScheme()) || uri.getRawUserInfo() != null ||
                        uri.getHost() == null || uri.getHost().contains("%") || uri.getPort() < 1 || uri.getPort() > 65535 ||
                        uri.getRawQuery() != null || uri.getRawFragment() != null ||
                        !("".equals(uri.getRawPath()) || "/".equals(uri.getRawPath()))) throw new Failure("proxy");
                String server = uri.getHost();
                host = server.startsWith("[") ? server.substring(1, server.length() - 1) : server;
                port = uri.getPort();
            } catch (IllegalArgumentException ex) { throw new Failure("proxy"); }
            if (!credential(user) || !credential(password) || user.isEmpty() != password.isEmpty())
                throw new Failure("proxyFields");
            this.address = raw;
            this.user = user;
            this.password = password;
        }
        private static boolean credential(String value) {
            if (value == null || value.length() > 255 || value.getBytes(StandardCharsets.UTF_8).length > 255)
                return false;
            for (int i = 0; i < value.length(); i++) if (Character.isISOControl(value.charAt(i))) return false;
            return true;
        }
        JSONObject json() { return object("mode", mode, "address", address, "user", user, "password", password); }
    }

    static void probe(Route route) throws Failure {
        if (route == null) throw new Failure("proxy");
        try (var http = new MobileBotHttp(route)) {
            int status = http.request("/", null).status;
            if (status < 200 || status >= 400) throw new Failure("network");
        } catch (Failure e) { throw e; }
        catch (java.net.SocketTimeoutException e) { throw new Failure("timeout"); }
        catch (Exception e) { throw new Failure(Thread.currentThread().isInterrupted() ? "cancel" : "network"); }
    }

    private final String base;
    private final MobileBotHttp http;
    private final AtomicBoolean polling = new AtomicBoolean(), verifying = new AtomicBoolean();
    private final AtomicLong retry = new AtomicLong();
    private final ReentrantLock sender = new ReentrantLock(true);
    private final AtomicInteger sending = new AtomicInteger();
    private final Map<String, Partial> pending = new HashMap<>();
    private final Map<String, Long> seen = new HashMap<>();
    private final Map<Long, Rate> rates = new HashMap<>();
    private volatile Bot identity;
    private volatile String blocked;
    private volatile boolean closed;
    private long offset, nextPoll, nextSend;

    static boolean validToken(String token) {
        return token != null && token.matches("[0-9]{1,16}:[A-Za-z0-9_-]{20,128}");
    }

    MobileBotClient(String token, Route route) throws Failure {
        if (!validToken(token)) throw new Failure("token");
        if (route == null) throw new Failure("proxy");
        base = "/bot" + token + "/";
        http = new MobileBotHttp(route);
    }

    @Override public synchronized void close() {
        closed = true;
        notifyAll();
        http.close();
    }

    private static long now() { return TimeUnit.NANOSECONDS.toMillis(System.nanoTime()); }
    private void check(boolean verified) throws Failure {
        if (closed || Thread.currentThread().isInterrupted()) throw new Failure("cancel");
        String issue = blocked;
        if (issue != null) throw new Failure(issue);
        if (verified && identity == null) throw new Failure("unverified");
    }

    private synchronized void pause(long until) throws Failure {
        try {
            while (true) {
                check(true);
                long delta = until - now();
                if (delta <= 0) return;
                wait(delta);
            }
        } catch (InterruptedException ex) {
            Thread.currentThread().interrupt();
            throw new Failure("cancel");
        }
    }

    private static JSONObject object(Object... fields) {
        JSONObject out = new JSONObject();
        try {
            for (int i = 0; i < fields.length; i += 2) out.put((String)fields[i], fields[i + 1]);
        } catch (JSONException e) { throw new IllegalStateException(); }
        return out;
    }
    private static long number(JSONObject obj, String key) {
        Object value = obj == null ? null : obj.opt(key);
        return (value instanceof Integer || value instanceof Long) ? ((Number)value).longValue() : -1;
    }
    private static String string(JSONObject obj, String key) {
        Object value = obj == null ? null : obj.opt(key);
        return value instanceof String ? (String)value : "";
    }
    private static boolean id(long value) { return value > 0 && value < (1L << 52); }
    private static boolean username(String value) { return value != null && value.matches("[a-zA-Z0-9_]{5,32}"); }
    private static Bot bot(JSONObject obj) {
        long id = number(obj, "id");
        String user = string(obj, "username");
        return id(id) && Boolean.TRUE.equals(obj.opt("is_bot")) && (user.isEmpty() || username(user))
                ? new Bot(id, user) : null;
    }

    private Failure failure(String method, long code, long wait) {
        if (code == 409) return new Failure(blocked = "conflict");
        if (code == 401) return new Failure(blocked = "token");
        if (code == 429 || wait > 0) {
            int seconds = (int)Math.min(Integer.MAX_VALUE, wait > 0 ? wait : 5);
            retry.accumulateAndGet(now() + seconds * 1000L, Math::max);
            return new Failure("rate", seconds);
        }
        if (code == 400 || code == 403) return new Failure("sendMessage".equals(method) ? "recipient" : "denied");
        return new Failure(code >= 500 ? "network" : "protocol");
    }

    // Only return a safe error code. Paths contain tokens and Telegram may
    // echo message content or a webhook URL in its diagnostic fields.
    static volatile java.util.function.BiConsumer<String,String> diagnostic;

    private Object request(String method, JSONObject payload) throws Failure {
        check(false);
        long remaining = retry.get() - now();
        if (remaining > 0) throw new Failure("rate", (int)((remaining + 999) / 1000));
        try {
            var reply = http.request(base + method, payload.toString().getBytes(StandardCharsets.UTF_8));
            check(false);
            JSONObject root;
            try { root = new JSONObject(new String(reply.body, StandardCharsets.UTF_8)); }
            catch (JSONException e) { throw failure(method, reply.status, -1); }
            if (reply.status / 100 != 2 || !Boolean.TRUE.equals(root.opt("ok"))) {
                long code = number(root, "error_code");
                if (reply.status / 100 != 2 || code <= 0) code = reply.status;
                throw failure(method, code, number(root.optJSONObject("parameters"), "retry_after"));
            }
            Object result = root.opt("result");
            if (!(result instanceof JSONObject || result instanceof JSONArray)) throw new Failure("protocol");
            var sink = diagnostic;
            if (sink != null && !"getUpdates".equals(method)) sink.accept(method, "ok");
            return result;
        } catch (Failure e) {
            var sink = diagnostic;
            if (sink != null) sink.accept(method, e.code);
            throw e;
        }
        catch (Exception e) {
            check(false);
            String code = e instanceof java.net.SocketTimeoutException ? "timeout" : "network";
            var sink = diagnostic;
            if (sink != null) sink.accept(method, code);
            throw new Failure(code);
        }
    }

    Bot verify() throws Failure {
        return verify(stage -> {});
    }

    Bot verify(Consumer<Stage> progress) throws Failure {
        check(false);
        if (!verifying.compareAndSet(false, true)) throw new Failure("busy");
        try {
            if (identity != null) return identity;
            progress.accept(Stage.IDENTITY);
            Object me = request("getMe", object());
            Bot current = me instanceof JSONObject ? bot((JSONObject)me) : null;
            if (current == null || current.username.isEmpty()) throw new Failure("protocol");
            progress.accept(Stage.WEBHOOK);
            Object info = request("getWebhookInfo", object());
            if (!(info instanceof JSONObject) || !(((JSONObject)info).opt("url") instanceof String))
                throw new Failure("protocol");
            if (!string((JSONObject)info, "url").isEmpty()) throw new Failure(blocked = "webhook");
            return identity = current;
        } finally { verifying.set(false); }
    }

    private static boolean base64(String text, int start) {
        for (int i = start; i < text.length(); i++) {
            char c = text.charAt(i);
            if (!(c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9'
                    || c == '+' || c == '/' || c == '=')) return false;
        }
        return true;
    }
    private static boolean body(String text) {
        return text.length() > PREFIX.length() && text.length() <= MAX &&
                text.startsWith(PREFIX) && base64(text, PREFIX.length());
    }
    private static String fingerprint(String text) {
        try {
            byte[] hash = MessageDigest.getInstance("SHA-256").digest(text.getBytes(StandardCharsets.US_ASCII));
            String hex = "0123456789ABCDEF";
            var out = new StringBuilder(32);
            for (int i = 0; i < 16; i++) out.append(hex.charAt((hash[i] & 255) >> 4)).append(hex.charAt(hash[i] & 15));
            return out.toString();
        } catch (NoSuchAlgorithmException e) { throw new IllegalStateException(); }
    }

    void send(long botId, String name, String text) throws Failure {
        check(true);
        if (!id(botId) || botId == identity.id || !username(name) || name.equalsIgnoreCase(identity.username))
            throw new Failure("recipient");
        if (text == null || !body(text)) throw new Failure(text != null && text.length() > MAX ? "size" : "invalid");
        long expiry = now() + LIFETIME;
        if (sending.incrementAndGet() > 9) {
            sending.decrementAndGet();
            throw new Failure("busy");
        }
        try {
            while (!sender.tryLock(250, TimeUnit.MILLISECONDS)) {
                check(true);
                if (now() >= expiry) throw new Failure("busy");
            }
            try {
                Object target = "@" + name;
                int count = (text.length() + PART - 1) / PART;
                String hash = count > 1 ? fingerprint(text) : "";
                for (int i = 0; i < count; i++) {
                    long start = Math.max(nextSend, retry.get());
                    if (start >= expiry) throw new Failure("rate", (int)Math.max(1, (start - now() + 999) / 1000));
                    pause(start);
                    if (now() >= expiry) throw new Failure("rate", 1);
                    String message = count == 1 ? text : FRAGMENT + hash + "." + i + "." + count + "." +
                            text.substring(i * PART, Math.min(text.length(), (i + 1) * PART));
                    nextSend = now() + 1050;
                    Object sent = request("sendMessage", object("chat_id", target, "text", message,
                            "disable_notification", true, "protect_content", true,
                            "link_preview_options", object("is_disabled", true)));
                    JSONObject chat = sent instanceof JSONObject ? ((JSONObject)sent).optJSONObject("chat") : null;
                    if (number(chat, "id") != botId || !"private".equals(string(chat, "type")))
                        throw new Failure("recipient");
                    target = botId; // Do not re-resolve a renamed bot during a fragmented send.
                }
            } finally { sender.unlock(); }
        } catch (InterruptedException ex) {
            Thread.currentThread().interrupt();
            throw new Failure("cancel");
        } finally { sending.decrementAndGet(); }
    }

    private static Set<Long> allowed(Collection<Long> ids) throws Failure {
        var trusted = new HashSet<Long>();
        try {
            for (Long n : ids) {
                if (n != null && id(n)) trusted.add(n);
                if (trusted.size() > 256) throw new Failure("invalid");
            }
        } catch (RuntimeException e) { trusted.clear(); }
        return trusted;
    }

    static final class Rate {
        final long start;
        int count;
        Rate(long start) { this.start = start; }
    }

    private void cleanup(Set<Long> allowed) {
        long t = now();
        pending.values().removeIf(p -> p.until <= t || !allowed.contains(p.sender));
        seen.values().removeIf(expiry -> expiry <= t);
        rates.entrySet().removeIf(e -> !allowed.contains(e.getKey()) || t - e.getValue().start >= 60000);
    }

    List<Message> poll(Collection<Long> ids) throws Failure {
        check(true);
        if (!polling.compareAndSet(false, true)) throw new Failure("busy");
        try {
            var trusted = allowed(ids);
            cleanup(trusted);
            if (trusted.isEmpty()) { pause(now() + 1000); return Collections.emptyList(); }
            pause(nextPoll);
            nextPoll = now() + 250;
            Object result = request("getUpdates", object("offset", offset, "limit", 32, "timeout", 25,
                    "allowed_updates", new JSONArray().put("message")));
            if (!(result instanceof JSONArray) || ((JSONArray)result).length() > 32) throw new Failure("protocol");
            JSONArray updates = (JSONArray)result;
            trusted.retainAll(allowed(ids));
            cleanup(trusted);
            var messages = new ArrayList<Message>();
            for (int i = 0; i < updates.length(); i++) {
                JSONObject update = updates.optJSONObject(i);
                long id = number(update, "update_id");
                if (id < offset || id > Integer.MAX_VALUE) continue;
                offset = id + 1;
                JSONObject m = update.optJSONObject("message");
                if (m == null || m.has("forward_origin") || m.has("business_connection_id") ||
                        m.has("via_bot") || m.has("sender_chat")) continue;
                JSONObject chat = m.optJSONObject("chat");
                Bot from = bot(m.optJSONObject("from"));
                long seconds = number(m, "date"), time = System.currentTimeMillis();
                if (seconds < 1 || seconds > time / 1000 + 30 || seconds * 1000 <= time - LIFETIME ||
                        from == null || from.id == identity.id || !trusted.contains(from.id) ||
                        number(chat, "id") != from.id || !"private".equals(string(chat, "type"))) continue;
                String text = string(m, "text");
                if (text.length() > 4096 || !text.startsWith(PREFIX)) continue;
                Rate rate = rates.computeIfAbsent(from.id, k -> new Rate(now()));
                if (rate.count >= 64) continue;
                rate.count++;
                String full = receive(from.id, text, now() + LIFETIME - Math.max(0, time - seconds * 1000));
                if (full != null) messages.add(new Message(from, full));
            }
            return messages;
        } finally { polling.set(false); }
    }

    private static final class Partial {
        final long sender;
        final String[] parts;
        long until;
        int have;
        Partial(long sender, int count, long until) {
            this.sender = sender;
            this.parts = new String[count];
            this.until = until;
        }
    }

    private String receive(long sender, String text, long until) {
        if (seen.size() >= 4096) return null;
        if (!text.startsWith(FRAGMENT)) {
            if (!body(text) || seen.putIfAbsent(sender + ":" + fingerprint(text), now() + LIFETIME) != null)
                return null;
            return text;
        }
        String[] f = text.substring(FRAGMENT.length()).split("\\.", 4);
        if (f.length != 4 || !f[0].matches("[A-Fa-f0-9]{32}") ||
                !f[1].matches("[0-9]{1,2}") || !f[2].matches("[0-9]{1,2}")) return null;
        int index = Integer.parseInt(f[1]), count = Integer.parseInt(f[2]);
        String part = f[3];
        if (count < 2 || count > (MAX + PART - 1) / PART || index >= count ||
                part.isEmpty() || part.length() > PART || index * PART + part.length() > MAX ||
                index < count - 1 && part.length() != PART || !(index == 0 ? body(part) : base64(part, 0))) return null;
        String hash = f[0].toUpperCase(Locale.ROOT);
        String key = sender + ":" + hash;
        if (seen.containsKey(key)) return null;
        Partial p = pending.get(key);
        if (p == null) {
            int active = 0;
            for (Partial item : pending.values()) if (item.sender == sender) active++;
            if (pending.size() >= 16 || active >= 2) return null;
            p = new Partial(sender, count, until);
            pending.put(key, p);
        }
        p.until = Math.min(p.until, until);
        if (p.parts.length != count || p.parts[index] != null && !p.parts[index].equals(part)) {
            pending.remove(key);
            seen.put(key, now() + LIFETIME);
            return null;
        }
        if (p.parts[index] != null) return null;
        p.parts[index] = part;
        if (++p.have != count) return null;
        pending.remove(key);
        seen.put(key, now() + LIFETIME);
        String full = String.join("", p.parts);
        return body(full) && hash.equals(fingerprint(full)) ? full : null;
    }
}
