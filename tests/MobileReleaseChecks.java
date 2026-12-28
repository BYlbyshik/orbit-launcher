package dev.orbit.launcher.mobile;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.net.URL;
import java.nio.charset.StandardCharsets;

public final class MobileReleaseChecks {
    static void check(boolean value) {
        if (!value) throw new AssertionError();
    }

    static void expectRejection(MobileRelease release, String data) {
        try {
            release.copy(new ByteArrayInputStream(data.getBytes(StandardCharsets.UTF_8)), new ByteArrayOutputStream(), p -> {});
            throw new AssertionError("Invalid download accepted");
        } catch (IOException expected) { }
    }

    public static void main(String[] args) throws Exception {
        String tag = "android-3.0.15";
        String link = MobileRelease.HOME + "/releases/download/" + tag + "/" + MobileRelease.ASSET;
        String sha = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        check(MobileRelease.compare("3.0.10", "3.0.9") > 0);
        String testTag = "android-3.0.14-preview.3";
        String edition = args.length == 0 ? "Complete" : args[0];
        check(MobileEdition.CURRENT.name().equalsIgnoreCase(edition));
        check(MobileEdition.CHAT == !edition.equals("Assistant"));
        check(MobileEdition.PANEL == !edition.equals("Messenger"));
        String profile = edition.equals("Complete") && !MobileReleaseChecks.class.getName().endsWith(".preview.MobileReleaseChecks")
                ? "Classic" : edition;
        check(MobileRelease.ASSET.equals("Orbit-" + profile + ".apk"));
        check(MobileRelease.compare("3.0.15", MobileRelease.installedBase("3.0.14-preview.3")) > 0);
        check(MobileRelease.installedBase("3.0.15").equals("3.0.15"));
        for (String other : new String[]{"Mobile", "Classic", "Complete", "Assistant", "Messenger"}) {
            if (!other.equals(profile)) check(MobileRelease.parse(tag, link.replace(MobileRelease.ASSET, "Orbit-" + other + ".apk"), sha, 3) == null);
        }
        for (String ignored : new String[]{testTag, "v3.0.16", "android-3.0.015", "android-3.0.16-rc.1", "3.0.16", ""}) {
            check(!MobileRelease.stableTag(ignored));
            check(MobileRelease.parse(ignored, link.replace(tag, ignored), sha, 3) == null);
        }
        check(!MobileRelease.stableTag(null));
        check(MobileRelease.stableTag(tag));
        check(MobileRelease.compare("3.0.0", "3.0.0") == 0);
        check(MobileRelease.compare("3.3.50", "4.0.0") < 0);
        check(MobileRelease.parse(tag + "-rc1", link, sha, 3) == null);
        check(MobileRelease.parse(tag, link + "?download=1", sha, 3) == null);
        check(MobileRelease.parse(tag, link.replace("/BYlbyshik/", "/other/"), sha, 3) == null);
        check(MobileRelease.parse(tag, link, "", 3) == null);
        check(MobileRelease.parse(tag, link, sha, Long.MAX_VALUE) == null);
        check(!MobileRelease.assetRedirect(new URL("http://release-assets.githubusercontent.com/file")));
        check(!MobileRelease.assetRedirect(new URL("https://release-assets.githubusercontent.com.example.org/file")));
        check(MobileRelease.assetRedirect(new URL("https://release-assets.githubusercontent.com/file")));
        MobileRelease sample = MobileRelease.parse(tag, link, sha, 3);
        check(sample != null);
        expectRejection(sample, "ab");
        expectRejection(sample, "abcd");
        expectRejection(sample, "abd");
        ByteArrayOutputStream output = new ByteArrayOutputStream();
        sample.copy(new ByteArrayInputStream("abc".getBytes(StandardCharsets.UTF_8)), output, p -> check(p == 100));
        check(output.toString("UTF-8").equals("abc"));
        System.out.println("Mobile release checks passed");
    }
}
