package dev.orbit.launcher.mobile;

/** Package-private install identity. Never trust a deep link to select an edition. */
enum MobileEdition {
    COMPLETE("Orbit Complete", "Orbit-Complete"),
    ASSISTANT("Orbit Mobile", "Orbit-Assistant"),
    MESSENGER("Orbit Messenger", "Orbit-Messenger");

    final String label;
    final String releasePrefix;

    MobileEdition(String label, String releasePrefix) {
        this.label = label;
        this.releasePrefix = releasePrefix;
    }

    static final MobileEdition CURRENT = fromPackage(MobileEdition.class.getName());
    static final boolean CHAT = CURRENT != ASSISTANT;
    static final boolean PANEL = CURRENT != MESSENGER;

    private static MobileEdition fromPackage(String name) {
        if (name.endsWith(".assistant.preview.MobileEdition")) return ASSISTANT;
        if (name.endsWith(".messenger.preview.MobileEdition")) return MESSENGER;
        return COMPLETE;
    }
}
