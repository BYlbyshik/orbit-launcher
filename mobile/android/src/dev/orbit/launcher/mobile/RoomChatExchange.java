package dev.orbit.launcher.mobile;

import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import org.json.JSONObject;

import java.util.HashMap;
import java.util.Map;
import java.util.concurrent.Executors;
import java.util.concurrent.ExecutorService;

/** Per-room identity exchange. All edge selection runs on the main looper.
 * One bounded worker operation at a time keeps certificate work off the UI. */
final class RoomChatExchange {
    private static final ExecutorService worker = Executors.newSingleThreadExecutor();
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final MobileCoordination owner;
    private final Map<String,Edge> edges = new HashMap<>();
    private boolean working, pending;

    private static final class Edge {
        final String member, ticket, binding;
        final long started = SystemClock.elapsedRealtime();
        String incoming = "", contact = "", outgoing = "";
        long retry;
        boolean sent;
        Edge(JSONObject row) {
            member = row.optString("ID");
            ticket = row.optString("Ticket");
            binding = row.optString("ChatBinding");
        }
        boolean matches(JSONObject row) {
            return row != null && row.optBoolean("Linked") && row.optBoolean("Approved") &&
                    !"recovering".equals(row.optString("Phase")) && ticket.equals(row.optString("Ticket")) &&
                    binding.equals(row.optString("ChatBinding"));
        }
        boolean suspended(JSONObject row) {
            return row != null && MobileCallRoute.suspendedEdge(ticket, row.optString("Ticket"),
                    row.optBoolean("Linked"), row.optBoolean("Approved"), row.optString("Phase"));
        }
    }

    RoomChatExchange(MobileCoordination owner) { this.owner = owner; }
    boolean pending() { return pending; }

    private boolean current(Edge edge) {
        return owner.chatLinks() != null && edges.get(edge.member) == edge && edge.matches(owner.member(edge.member));
    }

    boolean confirmed(String member, String contact) {
        var edge = edges.get(member);
        return edge != null && current(edge) && !contact.isEmpty() && contact.equals(edge.contact) &&
                edge.incoming.equals(owner.member(member).optString("ChatProof"));
    }

    void update() {
        pending = false;
        // The core temporarily omits proofs while it waits for the same
        // authenticated pipe. Keep the last check, never use it to route
        // until matches() and confirmed() see the live proof again.
        edges.values().removeIf(edge -> {
            var row = owner.member(edge.member);
            return !edge.matches(row) && !edge.suspended(row);
        });
        var members = NetworkSession.array(owner.host.state(), "Members");
        long now = SystemClock.elapsedRealtime();
        for (int i = 0; i < members.length(); ++i) {
            var row = members.optJSONObject(i);
            if (row == null || !row.optBoolean("Approved") || !row.optBoolean("Linked") ||
                    "recovering".equals(row.optString("Phase")) || !MobileCoordinationWire.id(row.optString("Ticket"))) continue;
            String member = row.optString("ID");
            if (member.equals(owner.self)) continue;
            var edge = edges.computeIfAbsent(member, k -> new Edge(row));
            if ((!edge.sent || edge.incoming.isEmpty()) && now - edge.started < 30000) pending = true;
            if (!RoomChatProof.edge(edge.binding, owner.room, owner.self, member)) continue;
            String proof = row.optString("ChatProof");
            if (!edge.incoming.equals(proof)) edge.contact = "";
            if (!edge.contact.isEmpty()) owner.pinChat(member, edge.contact);
            if (working || now < edge.retry) continue;
            if (!edge.incoming.equals(proof) || !edge.sent && edge.outgoing.isEmpty()) {
                examine(edge, proof);
            } else if (!edge.sent && owner.host.idle()) {
                var request = owner.host.command("chat-proof", "Peer", member, "Ticket", edge.ticket,
                        "Session", edge.binding, "Code", edge.outgoing);
                owner.host.coordinate(request, () -> {
                    if (!current(edge)) return;
                    edge.sent = owner.host.state().optString("Error").isEmpty();
                    if (edge.sent) edge.outgoing = "";
                    else edge.retry = SystemClock.elapsedRealtime() + 3000;
                });
            }
        }
    }

    private void examine(Edge edge, String proof) {
        working = true;
        boolean sign = !edge.sent && edge.outgoing.isEmpty();
        worker.execute(() -> {
            String contact = RoomChatProof.verify(proof, edge.binding, owner.room, owner.self, edge.member);
            String answer = "";
            if (sign) try {
                answer = RoomChatProof.sign(LanIdentity.existing(), edge.binding, owner.room, owner.self, edge.member);
            } catch (Exception unavailable) { /* KeyStore may still be locked. */ }
            String signed = answer;
            ui.post(() -> {
                working = false;
                if (owner.chatLinks() == null) return;
                if (current(edge)) {
                    if (proof.equals(owner.member(edge.member).optString("ChatProof"))) {
                        edge.incoming = proof;
                        edge.contact = contact;
                    }
                    if (sign) {
                        edge.outgoing = signed;
                        if (signed.isEmpty()) edge.retry = SystemClock.elapsedRealtime() + 10000;
                    }
                }
                update();
                OrbitChatPeers.changed();
            });
        });
    }
}
