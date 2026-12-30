package dev.orbit.launcher.mobile;

import org.json.JSONException;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.function.BiConsumer;
import java.util.function.Consumer;
import java.util.regex.Pattern;

import static dev.orbit.launcher.mobile.MobileCoordinationWire.id;
import static dev.orbit.launcher.mobile.MobileCoordinationWire.nonce;

/** Main-looper, session-only state. No LAN identities, ordinary chat storage,
 * shared drafts, notifications or additional connections participate here. */
final class McpAccount {
    private static final String CHANGED = "Сеть изменилась. Откройте профиль заново.";
    private static final String BUSY = "Сеть занята. Повторите через несколько секунд.";
    private static final Pattern LOOPBACK = Pattern.compile("http://127\\.0\\.0\\.1:([1-9][0-9]{0,4})/mcp");
    private final NetworkSession host;
    private final Map<String,Peer> peers = new LinkedHashMap<>();
    private long through;
    private String scope = "", endpoint = "";
    private boolean enabled;
    int version;

    McpAccount(NetworkSession host) { this.host = host; }

    static final class Line {
        final String text;
        final boolean self;
        Line(String text, boolean self) { this.text = text; this.self = self; }
    }

    static final class Peer {
        final String id;
        final List<Line> lines = new ArrayList<>();
        String name = "", ticket = "", draft = "";
        int unread;
        boolean sending;
        Peer(String id) { this.id = id; }
        boolean online() { return !ticket.isEmpty(); }
    }

    boolean available() { return !scope.isEmpty(); }
    boolean enabled() { return enabled; }
    String scope() { return scope; }
    String endpoint() { return endpoint; }
    String networkName() { return host.state().optString("Name"); }
    String alias() { return host.state().optString("Alias"); }
    boolean current(Peer peer) { return enabled && peer != null && peers.get(peer.id) == peer; }

    List<Peer> roster() {
        var result = new ArrayList<Peer>();
        for (var peer : peers.values()) {
            if (peer.online() || !peer.lines.isEmpty() || !peer.draft.isEmpty() || peer.sending)
                result.add(peer);
        }
        result.sort((a, b) -> a.online() != b.online() ? a.online() ? -1 : 1 :
                a.name.compareToIgnoreCase(b.name));
        return result;
    }

    void read(Peer peer) {
        if (current(peer) && peer.unread > 0) { peer.unread = 0; version++; }
    }

    private void clear(Peer peer) {
        peer.lines.clear();
        peer.ticket = peer.draft = "";
        peer.unread = 0;
        peer.sending = false;
    }

    void sync() {
        var state = host.state();
        boolean ready = host.ready && host.profileId() != null && MobileCoordination.managed(state);
        String selected = ready ? host.profileId() + "/" + state.optString("Room") + "/" + state.optString("Self") : "";
        boolean active = ready && state.optBoolean("MCPEnabled");
        if (!selected.equals(scope) || enabled != active) {
            for (var peer : peers.values()) clear(peer);
            peers.clear();
            through = 0;
            scope = selected;
            enabled = active;
            endpoint = "";
            version++;
        }
        var events = state.optJSONArray("MCPEvents");
        state.remove("MCPEvents");
        if (!enabled) return;
        String url = state.optString("MCPEndpoint");
        var match = LOOPBACK.matcher(url);
        if (!match.matches() || Integer.parseInt(match.group(1)) > 65535) url = "";
        if (!url.equals(endpoint)) { endpoint = url; version++; }
        var members = NetworkSession.array(state, "Members");
        var approved = new HashSet<String>();
        for (int i = 0; i < members.length(); i++) {
            var row = members.optJSONObject(i);
            if (row == null || !row.optBoolean("Approved")) continue;
            String member = row.optString("ID");
            if (!id(member) || member.equals(state.optString("Self")) || !approved.add(member)) continue;
            var peer = peers.get(member);
            if (peer == null) { peer = new Peer(member); peers.put(member, peer); version++; }
            String name = row.optString("Name"), ticket = row.optString("Ticket");
            if (!row.optBoolean("Linked") || !row.optBoolean("MCPReady") || !id(ticket)) ticket = "";
            if (!peer.name.equals(name) || !peer.ticket.equals(ticket)) {
                peer.name = name;
                peer.ticket = ticket;
                version++;
            }
        }
        if (peers.values().removeIf(peer -> {
            if (approved.contains(peer.id)) return false;
            clear(peer);
            return true;
        })) version++;
        if (events == null) return;
        // The native ring repeats the newest events and may include a final
        // message from the previous ticket after a transient reconnect.
        for (int i = 0; i < events.length(); i++) {
            var event = events.optJSONObject(i);
            if (event == null || event.optLong("Seq") <= through) continue;
            through = event.optLong("Seq");
            var peer = peers.get(event.optString("Peer"));
            if (peer == null || !nonce(event.optString("ID")) || !id(event.optString("Ticket")) ||
                    !(event.opt("Text") instanceof String)) continue;
            String text = event.optString("Text");
            if (text.trim().isEmpty() || text.length() > 1000) continue;
            boolean self = event.optBoolean("Self");
            if (peer.lines.size() == 64) peer.lines.remove(0);
            peer.lines.add(new Line(text, self));
            if (!self) peer.unread = Math.min(64, peer.unread + 1);
            version++;
        }
    }

    private void command(JSONObject request, BiConsumer<String,String> done) {
        String selected = scope;
        if (!available()) { done.accept(CHANGED, ""); return; }
        if (!host.mcpCommand(request, (error, token) -> {
            if (selected.equals(scope)) done.accept(error, token);
            else done.accept(CHANGED, "");
        })) done.accept(BUSY, "");
    }

    void enable(boolean on, Consumer<String> done) {
        if (enabled == on) { done.accept(""); return; }
        command(host.command(on ? "mcp-on" : "mcp-off"), (error, ignored) ->
                done.accept(!error.isEmpty() || enabled == on ? error : "Не удалось переключить профиль MCP."));
    }

    void api(boolean on, Consumer<String> done) {
        if (!enabled) { done.accept(CHANGED); return; }
        if (on == !endpoint.isEmpty()) { done.accept(""); return; }
        command(host.command(on ? "mcp-api-on" : "mcp-api-off"), (error, ignored) ->
                done.accept(!error.isEmpty() || on == !endpoint.isEmpty() ? error : "Локальный доступ недоступен."));
    }

    void token(BiConsumer<String,String> done) {
        String expected = endpoint;
        if (!enabled || expected.isEmpty()) { done.accept(CHANGED, ""); return; }
        command(host.command("mcp-api-token"), (error, token) -> {
            if (!error.isEmpty() || !expected.equals(endpoint) || token.isEmpty())
                done.accept("Ключ недоступен. Проверьте локальный доступ.", "");
            else done.accept("", token);
        });
    }

    void send(Peer peer, String ticket, Consumer<String> done) {
        if (!current(peer) || !peer.online() || !peer.ticket.equals(ticket)) {
            done.accept("Собеседник отключился от MCP. Черновик сохранён.");
            return;
        }
        if (peer.sending) return;
        String draft = peer.draft, text = draft.trim();
        if (text.isEmpty() || text.length() > 1000) { done.accept("Введите текст до 1000 символов."); return; }
        try {
            String code = new JSONObject().put("ID", MobileCoordinationWire.run()).put("Text", text).toString();
            peer.sending = true;
            command(host.command("mcp-text", "Peer", peer.id, "Ticket", ticket, "Code", code), (error, ignored) -> {
                peer.sending = false;
                if (!current(peer)) { done.accept(CHANGED); return; }
                if (error.isEmpty() && draft.equals(peer.draft)) peer.draft = "";
                done.accept(error);
            });
        } catch (JSONException invalid) { done.accept("Не удалось подготовить сообщение."); }
    }
}
