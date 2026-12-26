package dev.orbit.launcher.mobile;

import java.util.HashMap;
import java.util.HashSet;

/** JOIN is silent. An INVITE must only ever come from the original call action. */
final class LanGroupJoinRetry {
    static final long WINDOW = 40000;
    private static final long INTERVAL = 6500;
    private final HashMap<String, Long> next = new HashMap<>(), recovery = new HashMap<>();
    private final HashSet<String> inFlight = new HashSet<>();
    private long joinUntil;
    private final boolean joining;
    private boolean retrying;

    LanGroupJoinRetry(boolean inviting, long now) {
        // A participant can lose the very first JOIN, before any WebRTC link exists.
        // A new host waits for a participant to accept the original invitation.
        joining = !inviting;
        if (joining) joinUntil = now + WINDOW;
    }

    boolean joining() { return joining; }
    boolean retrying() { return retrying; }

    void connected(long now) {
        if (joinUntil == 0) joinUntil = now + WINDOW;
    }

    void lost(String peer, long now) {
        // Only a previously established link gets a fresh window after ICE repair.
        recovery.put(peer, now + WINDOW);
    }

    boolean begin(String peer, long now, boolean linked, boolean declined) {
        if (linked || declined || now >= recovery.getOrDefault(peer, joinUntil) ||
                now < next.getOrDefault(peer, 0L) || !inFlight.add(peer)) return false;
        if (next.put(peer, now + INTERVAL) != null) retrying = true;
        return true;
    }

    // Neither a failed send nor a transport ACK proves that READY arrived.
    void finished(String peer) { inFlight.remove(peer); }
}
