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
    static final String ASSET = "Orbit-Mobile.apk";
    private static final Pattern VERSION = Pattern.compile("(0|[1-9][0-9]{0,5})\\.(0|[1-9][0-9]{0,5})\\.(0|[1-9][0-9]{0,5})");
    private static final Pattern PREVIEW = Pattern.compile(VERSION.pattern() + "-preview\\.([1-9][0-9]{0,5})");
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

    static MobileRelease parse(String tag, String url, String digest, long bytes) {
        if (tag == null || !tag.startsWith("v") || !VERSION.matcher(tag.substring(1)).matches() ||
                !(HOME + "/releases/download/" + tag + "/" + ASSET).equals(url) ||
                digest == null || !digest.matches("sha256:[0-9a-fA-F]{64}") || bytes <= 0 || bytes > 128L * 1024 * 1024)
            return null;
        return new MobileRelease(tag.substring(1), url, digest.substring(7).toLowerCase(Locale.ROOT), bytes);
    }

    static int compare(String a, String b, boolean preview) {
        if (!preview) return compare(a, b);
        var left = PREVIEW.matcher(a);
        var right = PREVIEW.matcher(b);
        if (!left.matches() || !right.matches()) throw new IllegalArgumentException();
        int base = compare(a.substring(0, a.indexOf('-')), b.substring(0, b.indexOf('-')));
        return base != 0 ? base : Integer.compare(Integer.parseInt(left.group(4)), Integer.parseInt(right.group(4)));
    }

    static String previewFile(String tag) {
        if (tag == null || !tag.startsWith("android-")) return null;
        String version = tag.substring(8);
        if (!PREVIEW.matcher(version).matches()) return null;
        return MobileEdition.CURRENT.releasePrefix + "-" + version.replace("-preview.", "-Preview.") + ".apk";
    }

    static MobileRelease parsePreview(String tag, String url, String digest, long bytes) {
        String name = previewFile(tag);
        if (name == null || !(HOME + "/releases/download/" + tag + "/" + name).equals(url) ||
                digest == null || !digest.matches("sha256:[0-9a-fA-F]{64}") || bytes <= 0 || bytes > 128L * 1024 * 1024)
            return null;
        return new MobileRelease(tag.substring(8), url, digest.substring(7).toLowerCase(Locale.ROOT), bytes);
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
