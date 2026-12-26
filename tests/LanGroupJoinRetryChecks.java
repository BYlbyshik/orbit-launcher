package dev.orbit.launcher.mobile;

public final class LanGroupJoinRetryChecks {
    private static void check(boolean passed, String caseName) {
        if (!passed) throw new AssertionError(caseName);
    }

    public static void main(String[] args) {
        long start = 102000;
        var joins = new LanGroupJoinRetry(false, start);
        check(joins.joining() && !joins.retrying(), "joining status before first attempt");
        for (String id : new String[] { "host", "guest" }) {
            check(joins.begin(id, start, false, false), "initial JOIN");
            joins.finished(id);
            check(!joins.begin(id, start + 6000, false, false), "no flood after loss");
            check(joins.begin(id, start + 7000, false, false), "first JOIN lost before any link");
        }
        check(joins.retrying(), "retrying status only after the second attempt");
        joins.finished("host");
        joins.connected(start + 8200);
        check(!joins.begin("host", start + 15000, true, false), "existing link is untouched");
        check(!joins.begin("guest", start + 15000, false, false), "slow route still in flight");
        joins.finished("guest");
        check(!joins.begin("guest", start + 16000, false, true), "declined contact");
        check(!joins.begin("guest", start + 41000, false, false), "connected peer does not extend entry window");
        check(!joins.begin("host", start + 64000, false, false), "no permanent polling");

        // A subsequent real JOIN from the guest may form a new link. Only a
        // previously established link that then fails gets another retry budget.
        joins.connected(start + 71000);
        joins.lost("guest", start + 123000);
        check(!joins.begin("host", start + 123000, false, false), "other peer stays idle");
        check(joins.begin("guest", start + 123000, false, false), "return after ICE recovery timed out");
        joins.finished("guest");
        check(!joins.begin("guest", start + 130000, false, true), "explicit leave wins over recovery");
        check(!joins.begin("guest", start + 163000, false, false), "recovery expiry");

        var host = new LanGroupJoinRetry(true, start);
        check(!host.joining(), "caller still waiting for an answer");
        check(!host.begin("guest", start, false, false), "no JOIN alongside INVITE");
        check(!host.begin("guest", start + 10000, false, false), "wait for first acceptance");
        host.connected(start + 12000);
        check(!host.begin("guest", start + 13000, false, true), "do not contact declined user");
        check(host.begin("other", start + 13000, false, false), "find a missing group member");
        host.finished("other");
        check(!host.begin("other", start + 52000, false, false), "bounded host discovery");

        var offline = new LanGroupJoinRetry(false, start);
        check(offline.begin("peer", start + 25000, false, false), "network returns before timeout");
        offline.finished("peer");
        check(!offline.begin("peer", start + 40000, false, false), "offline time does not extend timeout");
        var next = new LanGroupJoinRetry(false, start + 41000);
        check(next.begin("peer", start + 41000, false, false), "manual re-entry uses fresh state");
        System.out.println("Group JOIN retries passed: lost initial packets, in-flight limit, declines, re-entry and expiry.");
    }
}
