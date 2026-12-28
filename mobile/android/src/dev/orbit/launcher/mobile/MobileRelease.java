package dev.orbit.launcher.mobile;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.URL;
import java.security.MessageDigest;
import java.util.Locale;
import java.util.function.IntConsumer;
import java.util.regex.Pattern;

// Only versioned, public assets from the Orbit repository are install candidates.
final class MobileRelease {
    static final String HOME = "https://github.com/BYlbyshik/orbit-launcher";
    // The original stable profile and Complete share features, but not app data or package IDs.
    static final String ASSET = MobileEdition.CURRENT == MobileEdition.COMPLETE &&
            !MobileRelease.class.getName().endsWith(".preview.MobileRelease")
            ? "Orbit-Classic.apk" : MobileEdition.CURRENT.releasePrefix + ".apk";
    private static final String ANDROID = "android-";
    private static final Pattern VERSION = Pattern.compile("(0|[1-9][0-9]{0,5})\\.(0|[1-9][0-9]{0,5})\\.(0|[1-9][0-9]{0,5})");
    final String version, url, sha;
    final long bytes;

    private MobileRelease(String version, String url, String sha, long bytes) {
        this.version = version;
        this.url = url;
        this.sha = sha;
        this.bytes = bytes;
    }

    static int compare(String a, String b) {
        if (!VERSION.matcher(a).matches() || !VERSION.matcher(b).matches()) throw new IllegalArgumentException();
        String[] left = a.split("\\."), right = b.split("\\.");
        for (int i = 0; i < 3; i++) {
            int order = Integer.compare(Integer.parseInt(left[i]), Integer.parseInt(right[i]));
            if (order != 0) return order;
        }
        return 0;
    }

    static boolean stableTag(String tag) {
        return tag != null && tag.startsWith(ANDROID) && VERSION.matcher(tag.substring(ANDROID.length())).matches();
    }

    static String installedBase(String version) {
        // Preview 3 is the one-time handoff from the Preview updater to stable Android releases.
        return "3.0.14-preview.3".equals(version) ? "3.0.14" : version;
    }

    static MobileRelease parse(String tag, String url, String digest, long bytes) {
        if (!stableTag(tag) || !(HOME + "/releases/download/" + tag + "/" + ASSET).equals(url) ||
                digest == null || !digest.matches("sha256:[0-9a-fA-F]{64}") || bytes <= 0 || bytes > 128L * 1024 * 1024)
            return null;
        return new MobileRelease(tag.substring(ANDROID.length()), url, digest.substring(7).toLowerCase(Locale.ROOT), bytes);
    }

    static boolean assetRedirect(URL address) {
        return "https".equals(address.getProtocol()) && address.getUserInfo() == null &&
                (address.getPort() == -1 || address.getPort() == 443) &&
                ("release-assets.githubusercontent.com".equals(address.getHost()) ||
                 "objects.githubusercontent.com".equals(address.getHost()));
    }

    void copy(InputStream input, OutputStream output, IntConsumer progress) throws IOException {
        MessageDigest hash;
        try { hash = MessageDigest.getInstance("SHA-256"); }
        catch (java.security.NoSuchAlgorithmException e) { throw new IOException(e); }
        byte[] buffer = new byte[32768];
        long received = 0;
        int previous = -1;
        for (int n; (n = input.read(buffer)) != -1;) {
            received += n;
            if (Thread.currentThread().isInterrupted() || received > bytes) throw new IOException();
            hash.update(buffer, 0, n);
            output.write(buffer, 0, n);
            int percent = (int)(received * 100 / bytes);
            if (percent != previous) { progress.accept(percent); previous = percent; }
        }
        StringBuilder actual = new StringBuilder(64);
        for (byte b : hash.digest()) actual.append(String.format(Locale.ROOT, "%02x", b & 255));
        if (received != bytes || !sha.contentEquals(actual)) throw new IOException("Incorrect release digest");
    }
}
