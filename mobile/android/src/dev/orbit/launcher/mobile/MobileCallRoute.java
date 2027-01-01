package dev.orbit.launcher.mobile;

/** One outgoing tap. Never send a second invite on a different path after dialing. */
final class MobileCallRoute {
    enum Probe { ACK, UNREACHABLE, DENIED }
    enum Path { LAN, ORBIT, CANCEL }

    private final String ticket;
    private boolean done;

    MobileCallRoute(String ticket) { this.ticket = ticket; }

    // One stale Wi-Fi or VPN address must not consume the whole recovery
    // window. Unused time carries forward to the next address.
    static long probeWindow(long remaining, int addresses, long cap) {
        if (remaining <= 0 || addresses <= 0) return 0;
        if (addresses == 1) return remaining;
        return Math.min(cap, Math.max(1L, remaining / addresses));
    }

    // Holding on to a suspended call is distinct from granting new access.
    static boolean suspendedEdge(String ticket, String reported, boolean linked, boolean approved, String phase) {
        return linked && approved && "recovering".equals(phase) && !ticket.isEmpty() && ticket.equals(reported);
    }

    // Main looper. The deadline and the worker completion can race.
    Path finish(Probe result, String current, boolean authorized, boolean listening) {
        if (done) return Path.CANCEL;
        done = true;
        if (!authorized || ticket.isEmpty() || !ticket.equals(current) || result == Probe.DENIED)
            return Path.CANCEL;
        return result == Probe.ACK && listening ? Path.LAN : Path.ORBIT;
    }
}
