package dev.orbit.launcher.mobile;

import java.util.concurrent.TimeUnit;

public final class LanTransferWatchChecks {
    private static long second(long value) { return TimeUnit.SECONDS.toNanos(value); }
    private static void check(boolean value, String message) {
        if (!value) throw new AssertionError(message);
    }

    public static void main(String[] args) {
        // A 60-second voice clip sent over a throttled link used to be cut at 18 s.
        var voice = new LanTransferWatch(1_920_000, 0);
        for (int i = 1; i <= 24; i++) {
            check(!voice.expired(second(i)), "Healthy voice transfer expired");
            voice.progress(second(i));
        }
        check(!voice.expired(second(39) - 1), "Too early");
        check(voice.expired(second(39)), "Stalled sender held a slot");

        var drip = new LanTransferWatch(8192, 0);
        drip.progress(second(30));
        check(drip.expired(second(31)), "Trickling bytes kept the connection forever");
        var large = new LanTransferWatch(Long.MAX_VALUE, 0);
        large.progress(second(599));
        check(!large.expired(second(599)) && large.expired(second(600)), "Document budget overflow");
        var wrap = new LanTransferWatch(65536, Long.MAX_VALUE - second(1));
        check(!wrap.expired(Long.MIN_VALUE + second(1)), "Nano time rollover");
        System.out.println("Transfer checks passed: slow voice, idle, trickle, large document, monotonic wrap.");
    }
}
