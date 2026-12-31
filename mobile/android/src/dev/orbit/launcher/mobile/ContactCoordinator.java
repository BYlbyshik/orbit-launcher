package dev.orbit.launcher.mobile;

import android.content.Context;
import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.Base64;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.function.Consumer;

import lab.orbit.net.Lab;

/** Opt-in direct contacts. Only public data goes in address-book rows or contact cards. */
final class ContactCoordinator {
    private final Context app;
    private final MobileBotStore vault;
    private final LanMessenger lan;
    private final String slot;
    private volatile String server = "", key = "";
    private volatile boolean locked;

    ContactCoordinator(Context context, LanMessenger messenger) {
        app = context.getApplicationContext();
        vault = new MobileBotStore(app);
        lan = messenger;
        slot = "orbit.direct-contacts.v1/" + lan.id();
        // The address book is opened by the profile loader, off the UI thread.
        try {
            var profile = read();
            if (profile == null) return;
            key = profile.getString("Key");
            String saved = profile.getString("Server");
            if (!saved.isEmpty()) server = InternetContact.origin(saved);
        } catch (Exception unavailable) { locked = true; }
    }

    private JSONObject read() throws Exception {
        var data = vault.read(slot);
        if (data == null) return null;
        try {
            var json = new JSONObject(new String(data, StandardCharsets.UTF_8));
            if (!InternetContact.validKey(json.getString("Key")) || !InternetContact.validKey(json.getString("Secret")))
                throw new IOException();
            return json;
        } finally { java.util.Arrays.fill(data, (byte) 0); }
    }

    boolean locked() { return locked; }
    String server() { return server; }
    String key() { return key; }
    boolean enabled() { return !locked && !server.isEmpty() && !key.isEmpty(); }

    boolean accepts(InternetContact card) {
        return enabled() && card.server.equals(server) && !card.key.equals(key) && !card.peer.id.equals(lan.id());
    }

    boolean approved(LanContact peer) {
        return peer != null && !peer.blocked && enabled() && server.equals(peer.internetServer)
                && !key.equals(peer.internetKey) && !lan.id().equals(peer.id) && InternetContact.validKey(peer.internetKey);
    }

    boolean current(LanContact pin) {
        var peer = pin == null ? null : lan.savedContact(pin.id);
        return approved(peer) && pin.internetKey.equals(peer.internetKey) && pin.internetServer.equals(peer.internetServer);
    }

    // Sharing TransportActivity's single worker keeps native start/stop lifetimes ordered.
    // Configuration does not attach a WebView, replace an active session or open a VPN.
    void configure(String requested, AtomicBoolean cancelled, Consumer<String> result) {
        var ui = new Handler(Looper.getMainLooper());
        TransportActivity.core.execute(() -> {
            String error;
            try { error = configureOnWorker(requested, cancelled); }
            catch (Exception | LinkageError unavailable) {
                error = "Не удалось проверить координатор или сохранить ключ. Проверь адрес и подключение.";
            }
            String note = error;
            ui.post(() -> {
                if (note.isEmpty()) TransportActivity.checkPin();
                if (!cancelled.get()) result.accept(note);
            });
        });
    }

    private String configureOnWorker(String requested, AtomicBoolean cancelled) throws Exception {
        String origin = requested.isEmpty() ? "" : InternetContact.origin(requested);
        var profile = read();
        if (cancelled.get()) return "";
        if (!origin.isEmpty()) {
            boolean temporary = TransportActivity.panelRoot == null;
            String root = temporary ? Lab.start(app.getDir("transport", Context.MODE_PRIVATE).getAbsolutePath())
                    : TransportActivity.panelRoot;
            try {
                var check = ContactApi.request(root, "check", new JSONObject().put("Server", origin));
                if (!check.optBoolean("OK")) return check.optString("Detail", "Сервер не ответил.");
                if (cancelled.get()) return "";
                if (profile == null) {
                    byte[] secret = new byte[32];
                    new SecureRandom().nextBytes(secret);
                    profile = new JSONObject().put("Secret", Base64.getEncoder().encodeToString(secret));
                    java.util.Arrays.fill(secret, (byte) 0);
                }
                var reply = ContactApi.request(root, "key", new JSONObject().put("Secret", profile.getString("Secret")));
                String pub = reply.optString("Key");
                if (!reply.optBoolean("OK") || !InternetContact.validKey(pub) ||
                        profile.has("Key") && !pub.equals(profile.getString("Key"))) throw new IOException();
                profile.put("Key", pub);
            } finally { if (temporary) Lab.stopLab(); }
        }
        if (profile == null || cancelled.get()) return "";
        byte[] data = profile.put("Server", origin).toString().getBytes(StandardCharsets.UTF_8);
        try { vault.write(slot, data); }
        finally { java.util.Arrays.fill(data, (byte) 0); }
        key = profile.getString("Key");
        server = origin;
        locked = false;
        return "";
    }

    JSONObject connect(String root, LanContact pin) throws Exception {
        var profile = read();
        if (profile == null || !current(pin) || !pin.internetServer.equals(profile.getString("Server"))
                || !key.equals(profile.getString("Key"))) throw new IOException();
        return ContactApi.request(root, "connect", new JSONObject().put("Secret", profile.getString("Secret"))
                .put("Self", lan.id()).put("Server", pin.internetServer).put("Peer", pin.id)
                .put("Key", pin.internetKey).put("Stun", "stun:stun.l.google.com:19302"));
    }
}
