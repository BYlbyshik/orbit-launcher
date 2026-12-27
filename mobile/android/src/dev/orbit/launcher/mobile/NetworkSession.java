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
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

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
        if (!ready || slot == null || !slot.equals(profile) || id == null || id.isEmpty() || ticket == null) return false;
        var members = array(latest, "Members");
        for (int i = 0; i < members.length(); i++) {
            var row = members.optJSONObject(i);
            if (row == null || !id.equals(row.optString("ID")) || !ticket.equals(row.optString("Ticket"))) continue;
            if (media) return row.optBoolean("Linked") && row.optBoolean("MediaReady") && ticket.matches("[0-9a-f]{24}");
            return row.optBoolean("Linked") || messages.containsKey(id);
        }
        return false;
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
    private final Runnable timer = this::poll;
    private int revision;
    private boolean reading;
    private NetworkActivity screen;
    private String slot, directory;
    private JSONObject latest = new JSONObject();
    NetworkDiscovery discovery;
    MobileCoordination coordination;
    boolean ready, sending, failed;

    private NetworkSession(Context app) {
        this.app = app;
        profiles = app.getDir("orbit-networks", Context.MODE_PRIVATE);
        prefs = app.getSharedPreferences("orbit-networks-v1", Context.MODE_PRIVATE);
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
            open(validSlot(last) && !prefs.getBoolean("offline." + last,false) ? last : fresh());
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
        if (slot != null) prefs.edit().putBoolean("offline." + slot, true).apply();
        release();
    }

    private void release() {
        if (slot == null) return;
        revision++;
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
        latest = new JSONObject();
        reading = sending = failed = false;
        messages.clear();
        received.clear();
        unread.clear();
        OrbitChatPeers.changed();
    }

    void open(String id) {
        // Only a locally generated UUID may select an on-disk directory.
        if (!validSlot(id)) return;
        release();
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
        if (screen != null || chatting || pending || discovery.busy() || discovery.isPublishing() || NetworkVpnService.inUse()
                || coordination != null && coordination.active())
            ui.postDelayed(timer, screen != null || chatting ? pending ? 510 : 1050 : pending || NetworkVpnService.inUse() ? 1300 : 4000);
    }

    void poll() {
        if (ready && !reading && !sending && slot != null) run("", null);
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
            notice("Состояние сети меняется. Повторите действие.");
            return false;
        }
        if (coordination != null && !coordination.manual(request)) return false;
        run(request.toString(), () -> {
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
        ui.removeCallbacks(timer);
        boolean write = body != null && !body.isEmpty();
        if (write) sending = true;
        else reading = true;
        int previous = revision;
        String path = directory;
        worker.execute(() -> {
            JSONObject answer = null;
            try {
                if (body != null || new File(path).mkdirs() || new File(path).isDirectory()) {
                    String result = body == null ? Lab.groupOpen(path) : Lab.groupCommand(path, body);
                    if (result != null && !result.isEmpty()) answer = new JSONObject(result);
                }
            } catch (JSONException | RuntimeException | LinkageError ignored) { }
            var value = answer;
            ui.post(() -> {
                if (previous != revision) return;
                if (write) sending = false;
                else reading = false;
                if (value == null || !value.has("Room")) {
                    failed = true;
                    ready = false;
                    if (coordination != null) coordination.close();
                    coordination = null;
                    OrbitChatPeers.changed();
                    NetworkVpnService.end(app);
                    refresh();
                    return;
                }
                latest = value;
                ready = true;
                failed = false;
                String room = latest.optString("Room");
                if (!room.isEmpty() && !latest.optBoolean("Joining") && !latest.optString("Self").isEmpty() &&
                    (!room.equals(prefs.getString("room." + slot, "")) || !latest.optString("Name").equals(prefs.getString(slot, "")))) {
                    prefs.edit().putString(slot, latest.optString("Name")).putString("room." + slot, room)
                            .putString("last",slot).remove("offline." + slot).apply();
                }
                if (discovery == null) discovery = new NetworkDiscovery(this);
                if (coordination == null && MobileCoordination.managed(latest))
                    coordination = new MobileCoordination(this, slot, room, latest.optString("Self"));
                collect();
                NetworkVpnService.observe(latest);
                if (done != null) done.run();
                if (previous != revision) return;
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
        prefs.edit().remove(slot).remove("room." + slot).remove("restore." + slot).remove("offline." + slot).apply();
        open(fresh());
    }

    static JSONArray array(JSONObject status, String field) {
        var a = status.optJSONArray(field);
        return a == null ? new JSONArray() : a;
    }

    static final class Line {
        final String text;
        final boolean self;
        Line(String text, boolean self) { this.text = text; this.self = self; }
    }
    final Map<String, List<Line>> messages = new HashMap<>();
    final Map<String, Integer> unread = new HashMap<>();
    private final Map<String, Boolean> received = new LinkedHashMap<>();
    int messageVersion;

    void forget(String id) { messages.remove(id); unread.remove(id); }
    void append(String id, String text, boolean self) {
        var lines = messages.computeIfAbsent(id, k -> new ArrayList<>());
        if (lines.size() >= 64) lines.remove(0);
        lines.add(new Line(text, self));
        if (!self) unread.put(id, unread.getOrDefault(id, 0) + 1);
        messageVersion++;
    }

    private void collect() {
        collect("Messages", false);
        collect("SentMessages", true);
    }

    private void collect(String field, boolean self) {
        var incoming = array(latest, field);
        for (int i = 0; i < incoming.length(); i++) {
            var line = incoming.optJSONObject(i);
            if (line == null) continue;
            String id = line.optString("Peer"), key = field + "/" + id + "/" + line.optString("ID");
            if (received.put(key, true) != null) continue;
            if (received.size() > 256) received.remove(received.keySet().iterator().next());
            append(id, line.optString("Text"), self);
        }
    }
}
