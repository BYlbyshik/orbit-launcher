package dev.orbit.launcher.mobile;

import org.json.JSONException;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;

/** UI thread projection. The local and network databases keep their own cursors. */
final class OrbitInbox {
    private List<OrbitChatPeers> peers = new ArrayList<>();
    private final HashMap<String, OrbitChatPeers> routes = new HashMap<>();
    private int revision = -1;
    private List<JSONObject> timeline;
    private String timelineKey = "";

    boolean update(LanMessenger lan) {
        var next = OrbitChatPeers.snapshot();
        for (var peer : next) if (!peer.profile.isEmpty()) {
            peer.lanId = ChatPeerLinks.lanId(lan, peer.profile, peer.peer);
            peer.awaitingProof = peer.online() && !peer.lanId.isEmpty() &&
                    !ChatPeerLinks.canRoute(peer.profile, peer.peer, peer.lanId);
        }
        var session = NetworkSession.current();
        int version = session == null ? -1 : session.messageVersion;
        if (version == revision && OrbitChatPeers.same(peers, next)) return false;
        revision = version;
        peers = next;
        routes.clear();
        for (var peer : peers) {
            if (peer.profile.isEmpty()) continue;
            routes.put(peer.key(), peer);
            // An offline pin can display history. Never lend a LAN draft,
            // receipt or file to a replacement edge before its proof arrives.
            if (!peer.lanId.isEmpty() && !peer.awaitingProof) routes.put(peer.lanId, peer);
        }
        invalidate();
        return true;
    }

    List<OrbitChatPeers> extras(List<JSONObject> locals) {
        var result = new ArrayList<OrbitChatPeers>();
        for (var peer : peers) {
            if (!peer.lanId.isEmpty() && locals.stream().anyMatch(row -> peer.lanId.equals(row.optString("id"))))
                continue;
            result.add(peer);
        }
        return result;
    }

    OrbitChatPeers peer(JSONObject row) {
        if (row == null || row.optBoolean("group")) return null;
        return routes.get(row.optString("id"));
    }

    JSONObject resolve(LanMessenger lan, OrbitChatPeers requested) {
        var peer = routes.get(requested.key());
        if (peer == null || !peer.current()) return null;
        try {
            if (!peer.lanId.isEmpty()) {
                var contact = lan.savedContact(peer.lanId);
                if (contact == null) return null;
                return new JSONObject().put("id", contact.id).put("name", contact.displayName())
                        .put("canSend", !contact.blocked);
            }
            return new JSONObject().put("id", peer.key()).put("networkOnly", true)
                    .put("name", peer.name).put("canSend", peer.online());
        } catch (JSONException impossible) { throw new IllegalStateException(impossible); }
    }

    boolean hasOlder(JSONObject row) {
        var peer = peer(row);
        return peer != null && peer.current() && NetworkSession.current().hasOlder(peer.profile, peer.peer, peer.session);
    }

    void invalidate() { timeline = null; }

    List<JSONObject> display(JSONObject row, List<JSONObject> local) {
        var peer = peer(row);
        if (peer == null) return local;
        if (timeline != null && timelineKey.equals(peer.key())) return timeline;
        var merged = new ArrayList<>(local);
        if (peer.current()) {
            var lines = NetworkSession.current().snapshot(peer.profile, peer.peer, peer.session);
            var positions = new HashMap<String,Integer>();
            if (!lines.isEmpty() && !peer.lanId.isEmpty() && peer.lanId.equals(row.optString("id"))) {
                for (int i = 0; i < local.size(); i++) {
                    var item = local.get(i);
                    String key = ChatPeerIndex.roomLineId(item.optString("wireId"), item.optBoolean("outgoing"));
                    if (!key.isEmpty()) positions.put(key, i);
                }
            }
            for (var line : lines) {
                try {
                    // A LAN ACK may have been lost before the sender retried via OG3.
                    // Keep the LAN cursor for paging and the second key for read/delete.
                    Integer pos = positions.get(line.id);
                    if (pos != null && line.text.equals(local.get(pos).optString("text"))) {
                        merged.set(pos, new JSONObject(local.get(pos).toString())
                                .put("mirrorLine", line.id).put("mirrorPeer", peer.key()));
                        continue;
                    }
                    merged.add(new JSONObject().put("key", peer.key() + "/" + line.id).put("networkLine", line.id)
                            .put("text", line.text).put("time", line.time).put("outgoing", line.self));
                } catch (JSONException impossible) { throw new IllegalStateException(impossible); }
            }
        }
        merged.sort(java.util.Comparator.comparingLong(item -> item.optLong("time")));
        timeline = merged;
        timelineKey = peer.key();
        return merged;
    }
}
