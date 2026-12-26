package lab.orbit.net;

/** Stable JNI names for the optional Transport library in both package variants. */
public final class Lab {
    private Lab() {}

    static { System.loadLibrary("orbit"); }

    public static native String start(String directory);
    public static native void stopLab();
    public static native String networkInfo();
    /** Ownership of the detached descriptor transfers to the core on entry, even on failure. */
    public static native boolean vpnStart(int fd, String session);
    public static native void vpnStop();
}
