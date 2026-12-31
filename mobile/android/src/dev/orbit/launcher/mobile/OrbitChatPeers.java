package dev.orbit.launcher.mobile;

import android.widget.Toast;

import java.util.ArrayList;
import java.util.List;

// UI-thread snapshots for verified connections only. Never identify peers by
// display name or IP and never inject these records into the LAN address book.
final class OrbitChatPeers {
    private static String direct = "";
    private static LanContact identified;
    private static int directUnread;
    private static Runnable listener;
    private static Runnable overview;

    static void connect(String session) {
        identified = null;
        direct = session;
        directUnread = 0;
        changed();
    }

    static void identify(String session, LanContact pin) {
        if (session.equals(direct) && identified == pin) return;
        direct = session;
        identified = pin;
        directUnread = 0;
        changed();
    }

    static boolean activeContact(String id) { return paired() && identified != null && identified.id.equals(id); }
    static int contactUnread(String id) { return activeContact(id) ? directUnread : 0; }

    static void disconnect(String session) {
        if (direct.equals(session)) connect("");
    }

    static void unread(String session, int count) {
        if (direct.equals(session) && directUnread != count) {
            directUnread = count;
            changed();
        }
    }

    static boolean paired() { return !direct.isEmpty(); }
    static void changed() {
        if (listener != null) listener.run();
        if (overview != null) overview.run();
    }

    // The launcher only observes existing snapshots. It must not turn on the
    // more frequent foreground-chat polling while nobody is reading a chat.
    static void preview(Runnable target, boolean enable) {
        if (enable) overview = target;
        else if (overview == target) overview = null;
    }

    static void watch(Runnable target, boolean enable) {
        if (enable) listener = target;
        else if (listener == target) listener = null;
        NetworkSession.inbox(listener != null);
    }

    final String name, detail, session, profile, peer;
    final int unread;
    final boolean media, mediaReady;
    final String room;
    String lanId = "";
    boolean awaitingProof;

    String key() { return "network/" + profile + "/" + room + "/" + peer; }
    boolean online() { return !session.isEmpty() && !awaitingProof; }
    boolean current() {
        var group = NetworkSession.current();
        return group != null && room.equals(group.state().optString("Room"))
                && group.hasPeer(profile, peer, session, false);
    }
    private OrbitChatPeers(String name, String detail, int unread, String session,
                           String profile, String room, String peer, boolean mediaReady, boolean media) {
        this.room = room;
        this.mediaReady = mediaReady;
        this.name = name;
        this.detail = detail;
        this.unread = unread;
        this.session = session;
        this.profile = profile;
        this.peer = peer;
        this.media = media;
    }

    static List<OrbitChatPeers> snapshot() {
        var list = new ArrayList<OrbitChatPeers>();
        if (paired()) {
            var peer = new OrbitChatPeers(identified == null ? "Собеседник Orbit" : identified.displayName(),
                    "В сети  ·  Чат, звонки и файлы", directUnread, direct, "", "", "", false, false);
            if (identified != null) peer.lanId = identified.id;
            list.add(peer);
        }
        var group = NetworkSession.current();
        if (group == null || !group.ready || !MobileCoordination.managed(group.state()) ||
                group.coordination != null && group.coordination.loading()) return list;
        var state = group.state();
        var members = NetworkSession.array(state, "Members");
        for (int i = 0; i < members.length(); i++) {
            var member = members.optJSONObject(i);
            if (member == null) continue;
            String id = member.optString("ID"), ticket = member.optString("Ticket");
            if (id.isEmpty() || id.equals(state.optString("Self"))) continue;
            boolean linked = member.optBoolean("Linked");
            if (!member.optBoolean("Approved") || !MobileCoordinationWire.id(id)) continue;
            if (linked ? !MobileCoordinationWire.id(ticket) : !ticket.isEmpty() || !group.messages.containsKey(id)) continue;
            boolean recovering = linked && "recovering".equals(member.optString("Phase"));
            boolean media = linked && !recovering && member.optBoolean("MediaReady");
            String status = !linked ? "Нет соединения" : recovering ? "Восстанавливаем связь…" :
                    media && member.optBoolean("IncomingCall") ? "Входящий звонок" :
                    media && member.optBoolean("IncomingFile") ? "Входящий файл" :
                    member.optBoolean("Active") ? "В сети  ·  VPN" : "В сети  ·  Orbit Network";
            list.add(new OrbitChatPeers(member.optString("Name"), status + "  ·  " + state.optString("Name"),
                    group.unread.getOrDefault(id, 0), ticket, group.profileId(), state.optString("Room"), id, media,
                    media && (member.optBoolean("IncomingCall") || member.optBoolean("IncomingFile"))));
        }
        return list;
    }

    static boolean same(List<OrbitChatPeers> a, List<OrbitChatPeers> b) {
        if (a.size() != b.size()) return false;
        for (int i = 0; i < a.size(); i++) {
            var x = a.get(i);
            var y = b.get(i);
            if (!x.session.equals(y.session) || !x.profile.equals(y.profile) || !x.peer.equals(y.peer) ||
                    x.awaitingProof != y.awaitingProof || !x.lanId.equals(y.lanId) || !x.room.equals(y.room) || x.mediaReady != y.mediaReady ||
                    !x.name.equals(y.name) || !x.detail.equals(y.detail) || x.unread != y.unread || x.media != y.media)
                return false;
        }
        return true;
    }

    void openMedia(MainActivity host, GroupConversationActivity.Focus focus) {
        if (mediaReady && current()) GroupConversationActivity.open(host, profile, peer, session, name, media ? GroupConversationActivity.Focus.INBOX : focus);
        else Toast.makeText(host, "Канал звонков и файлов пока недоступен.", Toast.LENGTH_SHORT).show();
    }

    void open(MainActivity host) {
        if (profile.isEmpty() && paired() && direct.equals(session)) { host.openDirect(); return; }
        if (!profile.isEmpty() && current()) { MobileConnections.conversation(host, this); return; }
        Toast.makeText(host, "Подключение изменилось. Выберите собеседника ещё раз.", Toast.LENGTH_SHORT).show();
        changed();
    }
}
