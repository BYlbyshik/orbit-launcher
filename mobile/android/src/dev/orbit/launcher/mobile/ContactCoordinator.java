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
    private final LanMessenger lan;
    final Settings settings;

    ContactCoordinator(Context context, LanMessenger messenger) {
        lan = messenger;
        settings = Settings.open(context);
    }

    String server() { return settings.server(); }
    String key() { return settings.key; }
    boolean enabled() { return settings.enabled(); }

    boolean accepts(InternetContact card) {
        return enabled() && card.server.equals(server()) && !card.key.equals(key()) && !card.peer.id.equals(lan.id());
    }

    boolean approved(LanContact peer) {
        return peer != null && !peer.blocked && enabled() && server().equals(peer.internetServer)
                && !key().equals(peer.internetKey) && !lan.id().equals(peer.id) && InternetContact.validKey(peer.internetKey);
    }

    boolean current(LanContact pin) {
        var peer = pin == null ? null : lan.savedContact(pin.id);
        return approved(peer) && pin.internetKey.equals(peer.internetKey) && pin.internetServer.equals(peer.internetServer);
    }

    JSONObject connect(String root, LanContact pin) throws Exception {
        var profile = settings.read();
        if (profile == null || !current(pin) || !pin.internetServer.equals(profile.getString("Server"))
                || !key().equals(profile.getString("Key"))) throw new IOException();
        return ContactApi.request(root, "connect", new JSONObject().put("Secret", profile.getString("Secret"))
                .put("Self", lan.id()).put("Server", pin.internetServer).put("Peer", pin.id)
                .put("Key", pin.internetKey).put("Stun", "stun:stun.l.google.com:19302"));
    }

    // Both entry points use the same protected device record. Restoring a network
    // may precede opening the chat database. It must not create a LAN identity.
    static final class Settings {
        private static Settings shared;
        static synchronized Settings open(Context context) {
            if (shared == null) shared = new Settings(context);
            return shared;
        }

        private final Context app;
        private final MobileBotStore vault;
        private String slot;
        private volatile CoordinatorOptions options = CoordinatorOptions.OFF;
        private volatile String key = "";
        private boolean locked;

        private Settings(Context context) {
            app = context.getApplicationContext();
            vault = new MobileBotStore(app);
            try {
                var entry = LanIdentity.existing();
                if (entry == null) return;
                slot = "orbit.direct-contacts.v1/" + LanIdentity.fingerprint(entry.getCertificate());
                var profile = read();
                if (profile == null) return;
                key = profile.getString("Key");
                options = CoordinatorOptions.read(profile);
            } catch (Exception unavailable) { locked = true; }
        }

        private JSONObject read() throws Exception {
            if (slot == null) return null;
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
        String saved() { return options.saved; }
        String server() { return options.server; }
        String networkServer() { return options.networkServer(); }
        boolean networks() { return options.networks; }
        boolean enabled() { return !options.server.isEmpty(); }

        // Sharing TransportActivity's single worker keeps native start/stop lifetimes ordered.
        // Configuration does not attach a WebView, replace an active session or open a VPN.
        void configure(String requested, boolean useNetworks, AtomicBoolean cancelled, Consumer<String> result) {
            MobileDiagnostics.note(MobileJournal.Event.SERVER_CHECK, MobileJournal.Status.START);
            var ui = new Handler(Looper.getMainLooper());
            TransportActivity.core.execute(() -> {
                String error;
                try { error = configureOnWorker(requested, useNetworks, cancelled); }
                catch (Exception | LinkageError unavailable) {
                    MobileDiagnostics.failure(MobileJournal.Event.SERVER_CHECK, unavailable);
                    error = "Не удалось проверить координатор или сохранить ключ. Проверь адрес и подключение.";
                }
                if (cancelled.get()) MobileDiagnostics.note(MobileJournal.Event.SERVER_CHECK, MobileJournal.Status.CANCELLED);
                else if (error.isEmpty()) MobileDiagnostics.note(enabled() ? MobileJournal.Event.SERVER_ENABLED :
                        MobileJournal.Event.SERVER_DISABLED);
                else MobileDiagnostics.note(MobileJournal.Event.SERVER_CHECK, MobileJournal.Status.FAILED);
                String note = error;
                ui.post(() -> {
                    if (note.isEmpty()) {
                        TransportActivity.checkPin();
                        var group = NetworkSession.current();
                        if (group != null) group.serverChanged();
                    }
                    if (!cancelled.get()) result.accept(note);
                });
            });
        }

        private String configureOnWorker(String requested, boolean useNetworks, AtomicBoolean cancelled) throws Exception {
            if (locked) throw new IOException();
            var next = options.change(requested, useNetworks);
            String origin = next.server;
            var profile = read();
            if (cancelled.get()) return "";
            boolean disablingNetworks = origin.equals(options.server) && !useNetworks && options.networks;
            if (!origin.isEmpty() && !disablingNetworks) {
                boolean temporary = TransportActivity.panelRoot == null;
                String root = temporary ? Lab.start(app.getDir("transport", Context.MODE_PRIVATE).getAbsolutePath())
                        : TransportActivity.panelRoot;
                try {
                    var check = ContactApi.request(root, "check", new JSONObject().put("Server", origin));
                    if (!check.optBoolean("OK")) return check.optString("Detail", "Сервер не ответил.");
                    if (cancelled.get()) return "";
                    if (profile == null) {
                        if (slot == null) slot = "orbit.direct-contacts.v1/" + LanIdentity.open(peer -> false).id;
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
            next.write(profile);
            byte[] data = profile.toString().getBytes(StandardCharsets.UTF_8);
            try { vault.write(slot, data); }
            finally { java.util.Arrays.fill(data, (byte) 0); }
            key = profile.getString("Key");
            options = next;
            return "";
        }
    }
}
