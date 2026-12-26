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
        check(delays.due(chat) == 0);
        for (long expected : new long[]{1500, 4500, 13000, 13000}) {
            delays.failed(chat, now, false);
            check(delays.due(chat) == now + expected);
            now += expected;
        }
        delays.failed(group, now, true);
        delays.failed(other, now, false);
        check(delays.reachable("one"));
        check(!delays.reachable("one"));
        check(delays.due(chat) == 0 && delays.due(group) == now + 13000 && delays.due(other) == now + 1500);
        check(delays.reachable(null) && delays.due(other) == 0 && delays.due(group) == now + 13000);
        delays.delivered(group);
        check(delays.due(group) == 0);
        delays.failed(chat, now, false);
        delays.failed(other, now, false);
        delays.retain(Set.of(other));
        check(delays.due(chat) == 0 && delays.due(other) == now + 1500);
        delays.retain(Set.of());
        check(!delays.reachable(null));
        System.out.println("Delivery retries: capped backoff, route recovery, throttling, deletion and peer isolation passed.");
    }
}
