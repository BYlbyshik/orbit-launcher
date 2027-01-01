package dev.orbit.launcher.mobile;

import static dev.orbit.launcher.mobile.MobileCallRoute.Path.*;
import static dev.orbit.launcher.mobile.MobileCallRoute.Probe.*;

public final class MobileCallRouteChecks {
    private static void expect(MobileCallRoute.Path expected, MobileCallRoute.Path actual) {
        if (expected != actual) throw new AssertionError(expected + " != " + actual);
    }

    public static void main(String[] args) {
        if (!MobileCallRoute.suspendedEdge("T", "T", true, true, "recovering") ||
                MobileCallRoute.suspendedEdge("T", "U", true, true, "recovering") ||
                MobileCallRoute.suspendedEdge("T", "T", false, true, "recovering") ||
                MobileCallRoute.suspendedEdge("T", "T", true, false, "recovering") ||
                MobileCallRoute.suspendedEdge("", "", true, true, "recovering") ||
                MobileCallRoute.suspendedEdge("T", "T", true, true, "offline"))
            throw new AssertionError("only the original approved recovering edge can resume");
        if (MobileCallRoute.probeWindow(1200, 3, 450) != 400 ||
                MobileCallRoute.probeWindow(1200, 2, 450) != 450 ||
                MobileCallRoute.probeWindow(800, 1, 450) != 800 ||
                MobileCallRoute.probeWindow(0, 1, 450) != 0)
            throw new AssertionError("a stale address could starve the next route");
        var first = new MobileCallRoute("ticket");
        expect(LAN, first.finish(ACK, "ticket", true, true));
        expect(CANCEL, first.finish(UNREACHABLE, "ticket", true, true));
        var expired = new MobileCallRoute("ticket");
        expect(ORBIT, expired.finish(UNREACHABLE, "ticket", true, true));
        expect(CANCEL, expired.finish(ACK, "ticket", true, true));
        expect(ORBIT, new MobileCallRoute("ticket").finish(ACK, "ticket", true, false));
        expect(CANCEL, new MobileCallRoute("ticket").finish(DENIED, "ticket", true, true));
        for (var result : MobileCallRoute.Probe.values()) {
            expect(CANCEL, new MobileCallRoute("ticket").finish(result, "other", true, true));
            expect(CANCEL, new MobileCallRoute("ticket").finish(result, "ticket", false, true));
            expect(CANCEL, new MobileCallRoute("").finish(result, "", true, true));
        }
        System.out.println("PASS: single invitation, authorized route, late replies and revocation");
    }
}
