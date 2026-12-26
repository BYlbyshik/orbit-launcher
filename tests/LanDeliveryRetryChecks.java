package dev.orbit.launcher.mobile;

import java.util.Set;

public final class LanDeliveryRetryChecks {
    private static void check(boolean ok) {
        if (!ok) throw new AssertionError("Unexpected delivery deadline");
    }

    public static void main(String[] args) {
        var delays = new LanDeliveryRetry();
        long now = 1_000_000;
        String chat = "one/one", group = "one/group", other = "two/group";
        check(delays.due(chat, 10) == 0);
        for (long expected : new long[]{1500, 4500, 13000, 13000}) {
            delays.failed(chat, 10, now, false);
            check(delays.due(chat, 10) == now + expected);
            now += expected;
        }
        // The outstanding route reports a failure for the deleted row after row 11 becomes head.
        delays.failed(chat, 10, now, false);
        check(delays.due(chat, 11) == 0);
        delays.failed(chat, 11, now, false);
        check(delays.due(chat, 11) == now + 1500);
        delays.failed(group, 12, now, true);
        delays.failed(other, 12, now, false);
        check(delays.reachable("one"));
        check(!delays.reachable("one"));
        check(delays.due(chat, 11) == 0 && delays.due(group, 12) == now + 13000 && delays.due(other, 12) == now + 1500);
        // Deleting a rate-limited message and reconnecting must not bypass the receiver's limit.
        delays.retain(Set.of(other), now);
        check(delays.reachable(null) && delays.due(other, 12) == 0 && delays.due(group, 13) == now + 13000);
        delays.delivered(group);
        check(delays.due(group, 13) == 0);
        delays.failed(chat, 14, now, false);
        delays.failed(other, 15, now, false);
        delays.retain(Set.of(other), now);
        check(delays.due(chat, 14) == 0 && delays.due(other, 15) == now + 1500);
        delays.failed(group, 16, now, true);
        delays.retain(Set.of(), now + 13000);
        check(!delays.reachable(null) && delays.due(group, 17) == 0);
        System.out.println("Delivery retries: capped backoff, route recovery, throttling, deletion and peer isolation passed.");
    }
}
