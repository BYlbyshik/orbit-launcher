package dev.orbit.launcher.mobile;

import static dev.orbit.launcher.mobile.NetworkRoster.Kind.*;
import static dev.orbit.launcher.mobile.NetworkRoster.Request.*;
import static dev.orbit.launcher.mobile.NetworkRoster.*;

public final class NetworkRosterChecks {
    private static void check(boolean value, String message) {
        if (!value) throw new AssertionError(message);
    }

    public static void main(String[] args) {
        var roster = new NetworkRoster<String>("self");
        roster.add(MEMBER, "self", "Local", "ignored");
        roster.add(MEMBER, "admin", "Someone", "linked");
        roster.add(OFFER, "offered", "someone", "incoming");
        roster.add(HINT, "admin", "Someone", "ignored");
        roster.add(HINT, "offered", "someone", "ignored");
        roster.add(HINT, "known", "Known", "shared");
        roster.add(DIRECTORY, "known", "", "hidden");
        roster.add(DIRECTORY, "known", "Other", "ignored");
        roster.add(DIRECTORY, "different", " ", "hidden");
        roster.add(DIRECTORY, "", "", "ignored");
        var rows = roster.entries().iterator();
        check(rows.next().kind == MEMBER && rows.next().kind == OFFER && rows.next().kind == HINT, "deduplicate by ID");
        check(roster.repeated("SomeOne") && !roster.repeated("Known"), "same name is not a shared identity");
        check(rows.next().name.isEmpty() && rows.next().name.isEmpty() && !rows.hasNext(), "anonymous handles stay distinct");
        check(introduction(true, true, "ticket", "", false, false) == ASK, "request chat");
        check(introduction(true, false, "ticket", "", false, false) == NONE, "old client");
        check(introduction(false, true, "ticket", "run", true, false) == NONE, "offline");
        check(introduction(true, true, "ticket", "run", true, false) == ACCEPT, "review consent");
        check(introduction(true, true, "ticket", "run", false, true) == WAIT, "cancel pending request");
        check(introduction(true, true, "ticket", "", true, false) == NONE, "missing run");
        check(introduction(true, true, "ticket", "run", true, true) == NONE, "conflicting request");
        check(vpn(false, true, "t", true, "n", false, "") == NONE, "unverified");
        check(vpn(true, false, "t", true, "n", false, "") == NONE, "disconnected");
        check(vpn(true, true, "", true, "n", false, "") == NONE, "missing connection");
        check(vpn(true, true, "t", false, "", false, "") == NONE, "unsupported");
        check(vpn(true, true, "t", true, "", false, "") == ASK, "request VPN");
        check(vpn(true, true, "t", true, "n", true, "") == ACCEPT, "review incoming even when crossed");
        check(vpn(true, true, "t", true, "", true, "") == WAIT, "pending");
        check(vpn(true, true, "t", true, "", false, "accepted") == ACCEPTED, "accepted");
        check(vpn(true, true, "t", true, "", false, "declined") == DECLINED, "declined");
        check(vpn(true, true, "t", true, "", false, "expired") == EXPIRED, "expired");
        System.out.println("NetworkRosterChecks passed");
    }
}
