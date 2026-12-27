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

    /** Group operations run on a worker thread. Use a private, absolute directory per profile.
     *  groupOpen selects one profile and closes any other group. An empty command reads state.
     *  JSON uses the desktop group schema plus Session, Routes and MTU for Android VpnService.
     *  An empty result means no matching profile or a failed native call. */
    public static native String groupOpen(String directory);
    public static native String groupCommand(String directory, String json);
    public static native void groupClose(String directory);
    /** A loopback media page scoped to a verified member in the active profile. */
    public static native String groupPeerOpen(String directory, String ticket);
    public static native void groupPeerClose(String ticket);
    public static native String groupPeerBulkInfo(String ticket);
    /** Always takes ownership of the detached fd. The ticket is for this exact route snapshot. */
    public static native boolean groupVpnStart(int fd, String session);
    public static native void groupVpnStop(String session);
}
