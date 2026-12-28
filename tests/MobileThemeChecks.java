package dev.orbit.launcher.mobile;

import dev.orbit.launcher.mobile.PhoneAppearance.Source;

/** Source selection and pairing checks without Android UI or a live PC. */
public final class MobileThemeChecks {
    private static void check(boolean value, String test) {
        if (!value) throw new AssertionError(test);
    }

    public static void main(String[] args) {
        boolean panel = args.length == 0 || !args[0].equalsIgnoreCase("Messenger");
        check(Source.follows(false, true) == panel, "cached PC look while offline");
        check(!Source.follows(false, false), "no PC look");
        check(!Source.follows(true, true), "manual theme overrides a cached PC");
        check(!Source.follows(true, false), "manual theme without PC");

        String paired = "A8".repeat(32);
        String same = "a8".repeat(32);
        String other = "B0".repeat(32);
        for (String state : new String[]{"paired", "panel", "online"}) {
            check(Source.accepts(paired, same, state) == panel, "same certificate after address change");
            check(!Source.accepts(paired, other, state), "different certificate");
            check(!Source.accepts(null, paired, state), "forgotten pairing");
            check(!Source.accepts(paired, null, state), "missing sender");
        }
        for (String state : new String[]{null, "pending", "denied", "invite", "activity", ""})
            check(!Source.accepts(paired, same, state), "unexpected state " + state);
        check(!Source.matches("", ""), "empty origin cannot grant access");
        System.out.println("Mobile theme preference, offline selection, edition and paired source checks passed.");
    }
}
