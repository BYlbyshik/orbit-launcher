package dev.orbit.launcher.mobile;

import android.content.Context;
import android.content.SharedPreferences;
import android.os.Handler;
import android.os.Looper;
import android.widget.Toast;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.io.File;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.BiConsumer;
import java.util.function.Consumer;

import lab.orbit.net.Lab;

/** One local writer for the selected network. Android keeps the same session when
 * a user copies an invitation to another app or returns through the notification. */
final class NetworkSession implements NetworkDiscovery.Host {
    private static NetworkSession instance;
    private static boolean inboxOpen;
    static NetworkSession current() { return instance; }
    static void inbox(boolean open) {
        if (open == inboxOpen) return;
        inboxOpen = open;
        if (instance == null) return;
        if (open) instance.poll();
        else instance.schedule();
    }

    boolean hasPeer(String profile, String id, String ticket, boolean media) {
        if (!ready || slot == null || !slot.equals(profile) || ticket == null || !MobileCoordination.managed(latest)
                || !MobileCoordinationWire.id(id) || id.equals(latest.optString("Self"))) return false;
        var members = array(latest, "Members");
        for (int i = 0; i < members.length(); i++) {
            var row = members.optJSONObject(i);
            if (row == null || !id.equals(row.optString("ID")) || !ticket.equals(row.optString("Ticket"))) continue;
            if (!row.optBoolean("Approved")) return false;
            if (row.optBoolean("Linked")) return MobileCoordinationWire.id(ticket) && (!media || row.optBoolean("MediaReady"));
            return !media && ticket.isEmpty() && messages.containsKey(id);
        }
        return false;
    }

    boolean pausedCall(OrbitChatPeers member) {
        if (coordination == null || !member.room.equals(latest.optString("Room")) ||
                !hasPeer(member.profile, member.peer, member.session, false)) return false;
        var row = coordination.member(member.peer);
        return row != null && MobileCallRoute.suspendedEdge(member.session, row.optString("Ticket"),
                row.optBoolean("Linked"), row.optBoolean("Approved"), row.optString("Phase"));
    }

    String mediaDirectory(String profile, String id, String ticket) {
        return hasPeer(profile, id, ticket, true) ? directory : null;
    }

    static NetworkSession get(Context activity) {
        if (instance == null) instance = new NetworkSession(activity.getApplicationContext());
        return instance;
    }

    static final ExecutorService worker = Executors.newSingleThreadExecutor();
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final Context app;
    private final SharedPreferences prefs;
    private final File profiles;
    private final NetworkChatHistory history;
    private final Runnable timer = this::poll;
    private int revision;
    private boolean reading;
    private NetworkActivity screen;
    private String slot, directory;
    private JSONObject latest = new JSONObject();
    NetworkDiscovery discovery;
    MobileCoordination coordination;
    ContactCoordinator.Settings server;
    private String appliedServer = "";
    private Set<String> appliedPauses = Collections.emptySet();
    final McpAccount mcp = new McpAccount(this);
    final NetworkAvatars avatars = new NetworkAvatars();
    boolean ready, sending, failed;

    private NetworkSession(Context app) {
        this.app = app;
        profiles = app.getDir("orbit-networks", Context.MODE_PRIVATE);
        prefs = app.getSharedPreferences("orbit-networks-v1", Context.MODE_PRIVATE);
        history = new NetworkChatHistory(app);
    }

    @Override public Context context() { return app; }
    @Override public NetworkActivity activity() { return screen; }
    @Override public JSONObject state() { return latest; }
    @Override public String profileId() { return slot; }
    @Override public void notice(String text) {
        if (screen != null) screen.notice(text);
        else if (text != null && !text.isEmpty()) Toast.makeText(app, text, Toast.LENGTH_SHORT).show();
    }
    @Override public void refresh() { if (screen != null) screen.update(true); }
    @Override public void switchToRoom(String room) {
        if (screen == null || room == null || !room.matches("[0-9a-f]{24}")) return;
        String id = profileFor(room);
        screen.switchProfile(id == null ? fresh() : id);
    }
    @Override public boolean action(String action, String code, String ticket, String alias, String stun, Runnable done) {
        return send(command(action, "Code", code, "Ticket", ticket, "Alias", alias, "Stun", stun), done);
    }

    @Override public boolean watchingContacts() { return coordination != null && coordination.watchingContacts(); }
    @Override public void receiveResume(String contact, NetworkSignal signal) {
        if (coordination != null) coordination.receive(contact, signal);
    }
    @Override public void linkedContact(String contact, String member, String ticket) {
        if (coordination != null) coordination.linked(contact, member, ticket);
    }

    // Restore only the last saved room. Opening a transport does not request
    // Android VPN consent, install routes, create a room or start discovery.
    void restore() {
        if (slot != null) return;
        String id = prefs.getString("last", null);
        if (validSlot(id) && prefs.contains(id) && prefs.getBoolean("restore." + id, true)
                && !prefs.getBoolean("offline." + id, false)
                && prefs.getString("room." + id, "").matches("[0-9a-f]{24}")) open(id);
    }
    boolean automatic() { return slot != null && prefs.getBoolean("restore." + slot, true); }
    void automatic(boolean on) {
        if (slot != null) prefs.edit().putBoolean("restore." + slot, on).apply();
    }

    static String fresh() { return UUID.randomUUID().toString(); }
    private static boolean validSlot(String id) { return id != null && id.matches("[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}"); }
    @Override public String profileFor(String room) {
        for (String id : saved().keySet()) if (room.equals(prefs.getString("room." + id, ""))) return id;
        return null;
    }

    Map<String, String> saved() {
        var result = new LinkedHashMap<String, String>();
        for (var entry : prefs.getAll().entrySet()) {
            String id = entry.getKey();
            if (validSlot(id) && entry.getValue() instanceof String) result.put(id, (String) entry.getValue());
        }
        return result;
    }

    void attach(NetworkActivity activity) {
        screen = activity;
        if (slot == null) {
            String last = prefs.getString("last", null);
            open(validSlot(last) && !prefs.getBoolean("offline." + last,false)
                    && (!activity.coordinationOnly() || prefs.getBoolean("restore." + last, true)) ? last : fresh());
        } else {
            if (discovery != null) discovery.update();
            refresh();
            poll();
        }
    }

    void detach(NetworkActivity activity) {
        if (screen != activity) return;
        screen = null;
        if (discovery != null) discovery.update();
        schedule();
    }

    void close() {
        MobileDiagnostics.note(MobileJournal.Event.NETWORK_CLOSE);
        if (slot != null) prefs.edit().putBoolean("offline." + slot, true).apply();
        release();
    }

    private void release() {
        if (slot == null) return;
        revision++;
        avatars.select("");
        ready = false;  // A VPN shutdown callback must not re-poll the old slot.
        ui.removeCallbacks(timer);
        NetworkVpnService.end(app);
        if (coordination != null) coordination.close();
        coordination = null;
        if (discovery != null) discovery.close();
        discovery = null;
        String old = directory;
        worker.execute(() -> {
            try { Lab.groupClose(old); }
            catch (RuntimeException | LinkageError ignored) { }
        });
        slot = directory = null;
        appliedServer = "";
        appliedPauses = Collections.emptySet();
        latest = new JSONObject();
        mcp.sync();
        reading = sending = failed = false;
        clearMessages();
        OrbitChatPeers.changed();
    }

    void open(String id) {
        // Only a locally generated UUID may select an on-disk directory.
        if (!validSlot(id)) return;
        release();
        MobileDiagnostics.note(MobileJournal.Event.NETWORK_OPEN, MobileJournal.Status.START);
        slot = id;
        // Opening an empty "Add network" form must not replace the room
        // restored on the next launch. Remember a slot only after joining.
        if (prefs.contains(id)) prefs.edit().putString("last",id).remove("offline." + id).apply();
        directory = new File(profiles, id).getAbsolutePath();
        run(null, null);
        refresh();
    }

    private void schedule() {
        ui.removeCallbacks(timer);
        if (!ready || slot == null || failed || sending || reading) return;
        boolean pending = latest.optJSONObject("Pending") != null;
        boolean chatting = inboxOpen && array(latest, "Members").length() > 0;
        if (screen != null || chatting || pending || mcp.enabled() || discovery.busy() || discovery.isPublishing() || NetworkVpnService.inUse()
                || coordination != null && coordination.active()
                || serverWatching())
            ui.postDelayed(timer, screen != null || chatting ? pending ? 510 : 1050 : pending || NetworkVpnService.inUse() ? 1300 : 4000);
    }

    private boolean serverWatching() {
        if (appliedServer.isEmpty() || !MobileCoordination.managed(latest)) return false;
        var members = array(latest, "Members");
        for (int i = 0; i < members.length(); i++) {
            var m = members.optJSONObject(i);
            if (m != null && m.optBoolean("Approved") && !appliedPauses.contains(m.optString("ID"))) return true;
        }
        return false;
    }

    void poll() {
        if (ready && !reading && !sending && slot != null && !syncServer()) run("", null);
    }

    void serverChanged() {
        syncServer();
        refresh();
    }

    // Reconcile after every completed command so a setting changed during a
    // handshake or profile load is applied exactly once on the same writer.
    // Never use the chat key for a network, or start a VPN from this path.
    private boolean syncServer() {
        if (!ready || slot == null || server == null || sending || reading) return false;
        String origin = automatic() && MobileCoordination.managed(latest) && coordination != null &&
                !coordination.loading() && !coordination.storageFailed() ? server.networkServer() : "";
        if (origin.isEmpty() && appliedServer.isEmpty()) return false;
        Set<String> paused = origin.isEmpty() ? Collections.emptySet() : coordination.pausedMembers();
        if (origin.equals(appliedServer) && paused.equals(appliedPauses)) return false;
        appliedServer = origin;
        MobileDiagnostics.note(origin.isEmpty() ? MobileJournal.Event.SERVER_DISABLED : MobileJournal.Event.SERVER_ENABLED);
        appliedPauses = paused;
        run(command("coordinator", "Code", origin, "Paused", new JSONArray(paused)).toString(), null);
        return true;
    }

    JSONObject command(String action, Object... fields) {
        var body = new JSONObject();
        try {
            body.put("Room", latest.optString("Room")).put("Action", action);
            for (int i = 0; i < fields.length; i += 2) body.put((String) fields[i], fields[i + 1]);
        } catch (JSONException impossible) { throw new IllegalStateException(impossible); }
        return body;
    }

    boolean send(JSONObject request, Runnable done) {
        if (!ready || sending || !latest.optString("Room").equals(request.optString("Room"))) {
            MobileDiagnostics.note(MobileJournal.Event.NETWORK_REFUSED, MobileJournal.Status.PENDING);
            notice("Состояние сети меняется. Повторите действие.");
            return false;
        }
        if (coordination != null && !coordination.manual(request)) return false;
        MobileDiagnostics.note(MobileJournal.Event.NETWORK_ACTION, MobileJournal.Status.START);
        run(request.toString(), () -> {
            MobileDiagnostics.note(MobileJournal.Event.NETWORK_ACTION, latest.optString("Error").isEmpty() ?
                    MobileJournal.Status.OK : MobileJournal.Status.FAILED);
            if (coordination != null && latest.optString("Error").isEmpty()) coordination.applied(request);
            if (done != null) done.run();
        });
        return true;
    }

    boolean coordinate(JSONObject request, Runnable done) {
        if (!ready || sending || reading || !latest.optString("Room").equals(request.optString("Room"))) return false;
        run(request.toString(), done);
        return true;
    }

    boolean idle() { return ready && !sending && !reading && discovery != null && !discovery.busy(); }

    private void run(String body, Runnable done) {
        run(body, done, null, null);
    }

    private void run(String body, Runnable done, Line outbound, Consumer<String> sent) {
        run(body, done, outbound, sent, null);
    }

    // Keep MCP responses out of the regular chat outbox, diagnostics and
    // disk-backed history. Only the requesting UI can consume a one-time key.
    boolean mcpCommand(JSONObject request, BiConsumer<String,String> reply) {
        if (!ready || sending || !MobileCoordination.managed(latest) ||
                !latest.optString("Room").equals(request.optString("Room"))) return false;
        run(request.toString(), null, null, null, reply);
        return true;
    }

    private void run(String body, Runnable done, Line outbound, Consumer<String> sent, BiConsumer<String,String> mcpReply) {
        ui.removeCallbacks(timer);
        boolean write = body != null && !body.isEmpty();
        if (write) sending = true;
        else reading = true;
        int previous = revision;
        String path = directory, profile = slot, identity = NetworkChatHistory.identity(latest);
        var avatarPoll = "".equals(body) ? avatars.poll(this) : null;
        worker.execute(() -> {
            if (outbound != null) {
                String retry;
                try { retry = history.previousSend(profile, identity, outbound); }
                catch (RuntimeException error) { retry = STORAGE_ERROR; }
                if (retry != null) {
                    String result = retry;
                    ui.post(() -> {
                        if (previous == revision) sending = false;
                        sent.accept(result);
                        if (previous == revision && !syncServer()) schedule();
                    });
                    return;
                }
            }
            JSONObject answer = null;
            var settings = body == null ? ContactCoordinator.Settings.open(app) : null;
            try {
                if (body != null || new File(path).mkdirs() || new File(path).isDirectory()) {
                    String action = avatarPoll == null ? body : avatarPoll.request(app);
                    String result = action == null ? Lab.groupOpen(path) : Lab.groupCommand(path, action);
                    if (result != null && !result.isEmpty()) answer = new JSONObject(result);
                }
            } catch (JSONException | RuntimeException | LinkageError ignored) {
                MobileDiagnostics.failure(MobileJournal.Event.NETWORK_ERROR, ignored);
            }
            var value = answer;
            if (value != null) MobileDiagnostics.take(value);
            // Image data is a request-specific reply. Never retain it in a snapshot or chat history.
            Object avatarData = value == null ? null : value.remove("AvatarData");
            if (avatarPoll != null) avatarPoll.consume(app, value, avatarData);
            Object token = value == null ? null : value.remove("MCPToken");
            String secret = mcpReply != null && token instanceof String ? (String)token : "";
            String mcpError = mcpReply == null || value == null ? "" : value.optString("Error");
            if (mcpReply != null && value != null) value.remove("Error");
            boolean accepted = outbound != null && value != null && MobileCoordination.managed(value)
                    && identity.equals(NetworkChatHistory.identity(value)) && "".equals(value.optString("Error", null));
            if (outbound != null) MobileDiagnostics.note(MobileJournal.Event.ORBIT_MESSAGE,
                    accepted ? MobileJournal.Status.OK : MobileJournal.Status.FAILED);
            var changes = syncHistory(profile, value, body == null, accepted ? outbound : null);
            ui.post(() -> {
                if (previous != revision) {
                    if (sent != null) sent.accept(accepted ? "" : DISCONNECTED);
                    return;
                }
                if (write) sending = false;
                else reading = false;
                if (settings != null) server = settings;
                if (value == null || !value.has("Room")) {
                    MobileDiagnostics.note(MobileJournal.Event.NETWORK_ERROR, MobileJournal.Status.INVALID);
                    failed = true;
                    ready = false;
                    mcp.sync();
                    if (coordination != null) coordination.close();
                    coordination = null;
                    clearMessages();
                    OrbitChatPeers.changed();
                    NetworkVpnService.end(app);
                    refresh();
                    if (sent != null) sent.accept(DISCONNECTED);
                    return;
                }
                latest = value;
                if (!ready) MobileDiagnostics.note(MobileJournal.Event.NETWORK_READY);
                ready = true;
                failed = false;
                mcp.sync();
                String room = latest.optString("Room");
                if (!room.isEmpty() && !latest.optBoolean("Joining") && !latest.optString("Self").isEmpty() &&
                    (!room.equals(prefs.getString("room." + slot, "")) || !latest.optString("Name").equals(prefs.getString(slot, "")))) {
                    prefs.edit().putString(slot, latest.optString("Name")).putString("room." + slot, room)
                            .putString("last",slot).remove("offline." + slot).apply();
                }
                if (discovery == null) discovery = new NetworkDiscovery(this);
                if (coordination == null && MobileCoordination.managed(latest))
                    coordination = new MobileCoordination(this, slot, room, latest.optString("Self"));
                applyHistory(changes);
                NetworkVpnService.observe(latest);
                if (mcpReply != null) mcpReply.accept(mcpError, secret);
                if (done != null) done.run();
                if (sent != null) {
                    String error = latest.optString("Error");
                    sent.accept(accepted ? "" : error.isEmpty() ? DISCONNECTED : error);
                }
                if (previous != revision) return;
                syncServer();
                if (coordination != null) coordination.update();
                discovery.update();
                if (screen != null) screen.update(false);
                OrbitChatPeers.changed();
                schedule();
            });
        });
    }

    void left() {
        if (coordination != null) coordination.erase();
        String profile = slot;
        worker.execute(() -> {
            try { history.erase(profile); }
            catch (RuntimeException error) { ui.post(() -> notice("Не удалось удалить переписку сети.")); }
        });
        prefs.edit().remove(slot).remove("room." + slot).remove("restore." + slot).remove("offline." + slot).apply();
        open(fresh());
    }

    static JSONArray array(JSONObject status, String field) {
        var a = status.optJSONArray(field);
        return a == null ? new JSONArray() : a;
    }

    static final class Line {
        final String peer, id, text;
        final long time, sequence;
        final boolean self;
        Line(String peer, String id, String text, long time, long sequence) {
            this.peer = peer;
            this.id = id;
            this.text = text;
            this.time = time;
            this.sequence = sequence;
            self = id.startsWith("out/");
        }
    }
    private static final String DISCONNECTED = "Соединение с собеседником изменилось. Проверьте подключение.";
    private static final String STORAGE_ERROR = "Не удалось обновить историю чата на телефоне.";
    final Map<String, List<Line>> messages = new HashMap<>();
    final Map<String, Integer> unread = new HashMap<>();
    private final Set<String> more = new HashSet<>();
    private boolean historyFailed;
    int messageVersion;

    private void clearMessages() {
        messages.clear();
        unread.clear();
        more.clear();
        messageVersion++;
    }

    // Native forget/revoke removes the member. sync() has already erased its
    // stored rows before the successful action reaches the activity.
    void forget(String id) {
        if (messages.remove(id) != null) messageVersion++;
        unread.remove(id);
        more.remove(id);
    }

    private NetworkChatHistory.Changes syncHistory(String profile, JSONObject value, boolean opening, Line sent) {
        if (value == null || !value.has("Room")) return null;
        try { return history.sync(profile, value, opening, sent); }
        catch (RuntimeException error) {
            history.reset();
            return null;
        }
    }

    private void applyHistory(NetworkChatHistory.Changes changes) {
        if (changes == null) {
            clearMessages();
            if (!historyFailed) notice(STORAGE_ERROR);
            historyFailed = true;
            return;
        }
        historyFailed = false;
        if (changes.reset && !messages.isEmpty()) clearMessages();
        for (String id : changes.removed) forget(id);
        for (String id : changes.messages.keySet()) {
            messages.put(id, changes.messages.get(id));
            int count = changes.unread.get(id);
            if (count == 0) unread.remove(id);
            else unread.put(id, count);
            if (changes.more.contains(id)) more.add(id);
            else more.remove(id);
            messageVersion++;
        }
    }

    // Lists and lines are immutable. Never return another profile's cache or
    // let a stale ticket address a new connection to the same member.
    List<Line> snapshot(String profile, String id, String ticket) {
        return hasPeer(profile, id, ticket, false) ? messages.getOrDefault(id, Collections.emptyList())
                : Collections.emptyList();
    }

    boolean hasOlder(String profile, String id, String ticket) {
        return hasPeer(profile, id, ticket, false) && more.contains(id);
    }

    void loadOlder(String profile, String id, String ticket, Runnable done) {
        if (!hasOlder(profile, id, ticket)) { done.run(); return; }
        editHistory(id, 0, null, error -> {
            if (!error.isEmpty()) notice(error);
            done.run();
        });
    }

    void markRead(String profile, String id, String ticket) {
        if (hasPeer(profile, id, ticket, false)) markRead(id);
    }

    private void markRead(String id) {
        var lines = messages.get(id);
        if (lines == null || lines.isEmpty() || unread.remove(id) == null) return;
        // A poll may be ahead of this write on the worker. Only mark through
        // the last line actually visible at the time of this call.
        editHistory(id, lines.get(lines.size() - 1).sequence, null, error -> {
            if (!error.isEmpty()) notice(error);
        });
    }

    void delete(String profile, String id, String ticket, String lineId, Consumer<String> done) {
        for (var line : snapshot(profile, id, ticket)) if (line.id.equals(lineId)) {
            editHistory(id, 0, lineId, done);
            return;
        }
        done.accept("Сообщение уже недоступно.");
    }

    private void editHistory(String id, long through, String delete, Consumer<String> done) {
        int previous = revision;
        String profile = slot, scope = NetworkChatHistory.identity(latest);
        worker.execute(() -> {
            NetworkChatHistory.Changes changes;
            try { changes = history.edit(profile, scope, id, through, delete); }
            catch (RuntimeException error) {
                history.reset();
                ui.post(() -> done.accept(STORAGE_ERROR));
                return;
            }
            ui.post(() -> {
                if (changes == null || previous != revision || !ready || !scope.equals(NetworkChatHistory.identity(latest))) {
                    done.accept(DISCONNECTED);
                    return;
                }
                applyHistory(changes);
                done.accept("");
                if (screen != null) screen.update(false);
                OrbitChatPeers.changed();
            });
        });
    }

    void sendText(String profile, String id, String ticket, String text, String requestId, Consumer<String> done) {
        if (!hasPeer(profile, id, ticket, false) || ticket.isEmpty()) { done.accept(DISCONNECTED); return; }
        if (sending) { done.accept("Канал занят. Повторите отправку чуть позже."); return; }
        if (text == null || text.trim().isEmpty() || text.length() > 1000) {
            done.accept("Введите текст до 1000 символов.");
            return;
        }
        String key = requestId == null ? "" : requestId.replace("-", "").toLowerCase(Locale.ROOT);
        if (!MobileCoordinationWire.nonce(key)) { done.accept("Некорректный номер сообщения."); return; }
        var line = new Line(id, "out/" + key, text, System.currentTimeMillis(), 0);
        try {
            String payload = new JSONObject().put("ID", key).put("Text", text).toString();
            var request = command("text", "Ticket", ticket, "Peer", id, "Code", payload);
            if (coordination != null && !coordination.manual(request)) { done.accept(DISCONNECTED); return; }
            run(request.toString(), null, line, done);
        } catch (JSONException e) { done.accept("Не удалось отправить сообщение."); }
    }
}
