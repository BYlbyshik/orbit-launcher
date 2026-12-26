package lab.orbit.net;

/** Stable JNI names for the optional Transport library in both package variants. */
public final class Lab {
    private Lab() {}

    static { System.loadLibrary("orbit"); }

    public static native String start(String directory);
    public static native void stopLab();
    public static native String networkInfo();

    /** Base64-encoded UTF-8 metadata only. Document data stays in the descriptors. */
    public static native String bulkInfo();
    /** Both calls take ownership of the supplied descriptor, including on failure. */
    public static native boolean bulkChoose(String session, String encodedName, long size, int fd);
    /** Worker thread only. Completion runs on the same thread after closing fd. */
    public static native boolean bulkAccept(String session, String id, int fd, Receipt sink);
    public interface Receipt {
        boolean finish(boolean verified);
    }
    /** Ownership of the detached descriptor transfers to the core on entry, even on failure. */
    public static native boolean vpnStart(int fd, String session);
    public static native void vpnStop();
}
