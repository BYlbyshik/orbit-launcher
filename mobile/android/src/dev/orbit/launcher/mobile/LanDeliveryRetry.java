package dev.orbit.launcher.mobile;

import java.util.HashMap;
import java.util.Map;
import java.util.Set;

/** Accessed under the messenger lock. A route recovery never shortens a peer's rate limit. */
final class LanDeliveryRetry {
    private static final long[] OFFLINE = { 1500, 4500, 13000 };
    private static final long REJECTED = 13000;
    private static final class Delay {
        final long until;
        final int attempt;
        final boolean limited;

        Delay(long until, int attempt, boolean limited) {
            this.until = until;
            this.attempt = attempt;
            this.limited = limited;
        }
    }

    private final Map<String, Delay> waits = new HashMap<>();

    long due(String key) {
        Delay delay = waits.get(key);
        return delay == null ? 0 : delay.until;
    }

    void failed(String key, long now, boolean limited) {
        Delay previous = waits.get(key);
        int attempt = previous == null || previous.limited ? 0 : Math.min(previous.attempt + 1, OFFLINE.length - 1);
        waits.put(key, new Delay(now + (limited ? REJECTED : OFFLINE[attempt]), attempt, limited));
    }

    void delivered(String key) { waits.remove(key); }

    void retain(Set<String> pending) { waits.keySet().retainAll(pending); }

    boolean reachable(String peer) {
        return waits.entrySet().removeIf(entry -> !entry.getValue().limited &&
                (peer == null || entry.getKey().startsWith(peer + "/")));
    }
}
