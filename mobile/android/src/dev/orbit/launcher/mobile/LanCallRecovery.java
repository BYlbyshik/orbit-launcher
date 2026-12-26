package dev.orbit.launcher.mobile;

/** One established call link, on the UI thread. All times use elapsedRealtime(). */
final class LanCallRecovery {
    enum Step { WAIT, NEGOTIATE, REJOIN }

    private static final long MIN_INTERVAL = 5000, ANSWER_WAIT = 13000;
    final long deadline;
    private long next, last, rejoinAt;
    private boolean offline;

    LanCallRecovery(long now, boolean offerer) {
        deadline = now + 48000;
        rejoinAt = now + (offerer ? 14000 : 22000);
        next = now + 1800;
        last = now - MIN_INTERVAL;
    }

    static boolean acceptsRequest(int local, int incoming, boolean repairing) {
        // A peer that missed an offer can still be on a previous revision.
        return incoming == local || (repairing && incoming < local);
    }

    void retrySoon(long now) {
        next = Math.min(next, Math.max(now, last + MIN_INTERVAL));
    }

    void negotiating(long now) {
        last = now;
        next = now + ANSWER_WAIT;
        // Don't discard an offer just as the first working route returns.
        rejoinAt = Math.max(rejoinAt, now + MIN_INTERVAL);
    }

    Step tick(long now, boolean listening, boolean direct) {
        if (!listening) {
            offline = true;
            return Step.WAIT;
        }
        if (offline) {
            offline = false;
            // Media can recover by itself before the listener's next refresh.
            next = Math.max(now + 800, last + MIN_INTERVAL);
            rejoinAt = Math.max(rejoinAt, next + MIN_INTERVAL);
        }
        if (direct && now >= rejoinAt) return Step.REJOIN;
        if (now < next) return Step.WAIT;
        negotiating(now);
        return Step.NEGOTIATE;
    }
}
