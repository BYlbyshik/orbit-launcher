package dev.orbit.launcher.mobile;

import android.content.Context;
import android.os.SystemClock;
import android.util.Base64;

import org.json.JSONException;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.LinkedHashMap;

/**
 * Piggyback one avatar operation on an ordinary room poll. No extra poller,
 * chat message, storage cursor, network permission or independent connection.
 */
final class NetworkAvatars {
    private volatile String selected = "";
    private final LinkedHashMap<String, Long> attempts = new LinkedHashMap<>();

    void select(String key) { selected = key; }

    /** Snapshot identities and permissions on the same thread as the chat roster. */
    Poll poll(NetworkSession session) {
        var book = NetworkDiscovery.contacts();
        var owner = session.coordination;
        if (book == null || owner == null || owner.loading() || owner.storageFailed()) return null;
        String profile = session.profileId(), room = session.state().optString("Room");
        if (!MobileCoordinationWire.id(room) || session.state().optBoolean("Revoked") ||
                session.state().optBoolean("NeedsApproval")) return null;
        var members = NetworkSession.array(session.state(), "Members");
        var poll = new Poll(book, room);
        for (int i = 0; i < members.length(); ++i) {
            var m = members.optJSONObject(i);
            if (m == null || !m.optBoolean("Approved") || !m.optBoolean("Linked")
                    || "recovering".equals(m.optString("Phase"))) continue;
            String id = m.optString("ID"), ticket = m.optString("Ticket");
            if (!MobileCoordinationWire.id(id) || !MobileCoordinationWire.id(ticket)
                    || owner.paused(id) || ChatPeerLinks.blocked(book, profile, id)) continue;
            String local = ChatPeerLinks.lanId(book, profile, id);
            if (!local.isEmpty() && !ChatPeerLinks.canRoute(profile, id, local)) continue;
            var peer = new Peer(room, m, local, profile);
            if (peer.key.equals(selected)) poll.peers.add(0, peer);
            else poll.peers.add(peer);
        }
        return poll.peers.isEmpty() ? null : poll;
    }

    // Share an icon only when the authenticated directory proves the LAN identity.
    // Manually grouped histories and matching names are not identity proofs.
    static String cacheKey(String profile, String room, String id, String local) {
        var network = NetworkSession.current();
        if (!local.isEmpty() && network != null && profile.equals(network.profileId()) &&
                network.coordination != null && network.coordination.chatLinks() != null &&
                local.equals(network.coordination.directoryContact(id))) return "lan:" + local;
        return ChatAvatars.networkKey(room, id);
    }

    private static final class Peer {
        final String id, ticket, key, cacheKey, local, hash;
        final JSONObject state;
        Peer(String room, JSONObject state, String local, String profile) {
            this.state = state;
            this.local = local;
            this.id = state.optString("ID");
            this.ticket = state.optString("Ticket");
            this.key = ChatAvatars.networkKey(room, id);
            this.cacheKey = cacheKey(profile, room, id, local);
            this.hash = state.optString("Avatar");
        }
    }

    // Only the room's serial worker touches the retry budget and avatar files.
    private boolean allow(String action, Peer p, String hash) {
        String key = p.ticket + '/' + action + '/' + hash;
        long now = SystemClock.elapsedRealtime();
        Long previous = attempts.get(key);
        if (previous != null && now - previous < (action.equals("avatar-get") ? 15000 : 3500)) return false;
        attempts.put(key, now);
        if (attempts.size() > 256) attempts.remove(attempts.keySet().iterator().next());
        return true;
    }

    final class Poll {
        private final LanMessenger book;
        private final String room;
        private final ArrayList<Peer> peers = new ArrayList<>();
        private Peer receiving;

        Poll(LanMessenger book, String room) {
            this.book = book;
            this.room = room;
        }

        private boolean permitted(Peer peer) {
            if (peer.local.isEmpty()) return true;
            var contact = book.savedContact(peer.local);
            return contact != null && !contact.blocked;
        }

        private String action(Peer p, String name, String code) throws JSONException {
            return new JSONObject().put("Action", name).put("Peer", p.id).put("Room", room)
                    .put("Ticket", p.ticket).put("Code", code).toString();
        }

        String request(Context app) {
            try {
                String own = ChatAvatars.ownHash(app);
                for (var p : peers) {
                    if (!permitted(p)) continue;
                    var m = p.state;
                    if (m.optBoolean("AvatarKnown") && p.key.equals(selected)) {
                        if (p.hash.isEmpty()) {
                            if (!ChatAvatars.cached(app, p.cacheKey).isEmpty() && p.key.equals(selected) && permitted(p))
                                ChatAvatars.receive(app, p.cacheKey, "", null);
                        } else if (AvatarPolicy.validHash(p.hash) &&
                                !p.hash.equals(ChatAvatars.cached(app, p.cacheKey))) {
                            String name = m.optBoolean("AvatarReady") ? "avatar-read" : "avatar-get";
                            // Disk IO may outlive the open conversation.
                            if (p.key.equals(selected) && permitted(p) && allow(name, p, p.hash)) {
                                if (name.equals("avatar-read")) receiving = p;
                                return action(p, name, p.hash);
                            }
                        }
                    }
                    if (!own.isEmpty() && m.optBoolean("AvatarRequested") && own.equals(m.optString("AvatarOwn")) &&
                            allow("avatar-send", p, own)) {
                        byte[] bytes = ChatAvatars.ownBytes(app);
                        if (AvatarPolicy.matches(own, bytes) && permitted(p))
                            return action(p, "avatar-send", Base64.encodeToString(bytes, Base64.NO_WRAP));
                    }
                }
                for (var p : peers) {
                    if ((!p.state.optBoolean("AvatarOwnKnown") || !own.equals(p.state.optString("AvatarOwn"))) &&
                            permitted(p) && allow("avatar-publish", p, own)) return action(p, "avatar-publish", own);
                }
            } catch (JSONException | RuntimeException unavailable) { receiving = null; }
            return "";
        }

        void consume(Context app, JSONObject value, Object data) {
            var p = receiving;
            if (value == null || p == null || value.optBoolean("Revoked") || value.optBoolean("NeedsApproval") ||
                    !p.key.equals(selected) || !room.equals(value.optString("Room")) ||
                    !(data instanceof String) || ((String)data).length() > ((AvatarPolicy.LIMIT + 2) / 3) * 4) return;
            var members = NetworkSession.array(value, "Members");
            for (int i = 0; i < members.length(); ++i) {
                var m = members.optJSONObject(i);
                if (m == null || !p.id.equals(m.optString("ID")) || !p.ticket.equals(m.optString("Ticket"))
                        || !m.optBoolean("Linked") || !m.optBoolean("Approved") || "recovering".equals(m.optString("Phase"))
                        || !m.optBoolean("AvatarKnown")
                        || !p.hash.equals(m.optString("Avatar")) || !permitted(p)) continue;
                try {
                    byte[] bytes = Base64.decode((String)data, Base64.NO_WRAP);
                    ChatAvatars.receive(app, p.cacheKey, p.hash, bytes);
                } catch (IllegalArgumentException invalid) { /* untrusted input */ }
                return;
            }
        }
    }
}
