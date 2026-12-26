package dev.orbit.launcher.mobile;

import static dev.orbit.launcher.mobile.LanCallRecovery.Step.*;

public final class LanCallRecoveryChecks {
    private static void check(boolean ok) {
        if (!ok) throw new AssertionError("Unexpected call recovery step");
    }

    public static void main(String[] args) {
        // The first offer missed a disconnected phone. Its older request arrives when back online.
        var offer = new LanCallRecovery(0, true);
        check(offer.tick(1799, true, true) == WAIT);
        check(offer.tick(1800, true, true) == NEGOTIATE);
        check(!LanCallRecovery.acceptsRequest(1, 0, false));
        check(LanCallRecovery.acceptsRequest(1, 0, true));
        check(!LanCallRecovery.acceptsRequest(1, 2, true));
        check(LanCallRecovery.acceptsRequest(1, 1, false));
        offer.retrySoon(3100);
        offer.retrySoon(4200);
        check(offer.tick(6799, true, true) == WAIT);
        check(offer.tick(6800, true, true) == NEGOTIATE);
        offer.retrySoon(12600);
        check(offer.tick(12600, true, true) == NEGOTIATE);
        check(offer.tick(14000, true, true) == WAIT);
        check(offer.tick(17600, true, true) == REJOIN);

        // Route loss must not consume the only opportunity for an in-place restart.
        for (boolean first : new boolean[]{true, false}) {
            var offline = new LanCallRecovery(0, first);
            check(offline.tick(1000, false, true) == WAIT);
            check(offline.tick(24000, false, true) == WAIT);
            check(offline.tick(26000, true, true) == WAIT);
            check(offline.tick(27000, true, true) == NEGOTIATE);
            offline.negotiating(29800);
            check(offline.tick(33000, true, true) == WAIT);
            check(offline.tick(35000, true, true) == REJOIN);
            check(offline.deadline == 48000);
        }

        // A group link must never turn into a direct call, even if a route flaps.
        var group = new LanCallRecovery(0, false);
        check(group.tick(1800, true, false) == NEGOTIATE);
        check(group.tick(2300, false, false) == WAIT);
        check(group.tick(2500, true, false) == WAIT);
        check(group.tick(4500, true, false) == WAIT);
        check(group.tick(6800, true, false) == NEGOTIATE);
        check(group.tick(19799, true, false) == WAIT);
        check(group.tick(27000, true, false) == NEGOTIATE);
        check(group.deadline == 48000);
        System.out.println("Call recovery passed: both roles, lost offers, stale requests, retry limits, group isolation.");
    }
}
