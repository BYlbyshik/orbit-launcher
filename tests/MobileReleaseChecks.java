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
        String tag = "v3.0.10";
        String link = MobileRelease.HOME + "/releases/download/" + tag + "/Orbit-Mobile.apk";
        String sha = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        check(MobileRelease.compare("3.0.10", "3.0.9") > 0);
        String testTag = "android-3.0.8-preview.1";
        String edition = args.length == 0 ? "Complete" : args[0];
        check(MobileEdition.CURRENT.name().equalsIgnoreCase(edition));
        check(MobileEdition.CHAT == !edition.equals("Assistant"));
        check(MobileEdition.PANEL == !edition.equals("Messenger"));
        String prefix = edition.equals("Complete") ? "Mobile" : edition;
        String testUrl = MobileRelease.HOME + "/releases/download/" + testTag + "/Orbit-" + prefix + "-3.0.8-Preview.1.apk";
        for (String other : new String[]{"Mobile", "Assistant", "Messenger"}) {
            if (!other.equals(prefix)) check(MobileRelease.parsePreview(testTag,
                    testUrl.replace("Orbit-" + prefix, "Orbit-" + other), sha, 3) == null);
        }
        check(MobileRelease.parsePreview(testTag, testUrl, sha, 3).version.equals("3.0.8-preview.1"));
        check(MobileRelease.compare("3.0.8-preview.10", "3.0.8-preview.9", true) > 0);
        check(MobileRelease.compare("3.0.8-preview.1", "3.0.9-preview.1", true) < 0);
        check(MobileRelease.parse(testTag, testUrl, sha, 3) == null);
        check(MobileRelease.parsePreview(tag, link, sha, 3) == null);
        check(MobileRelease.parsePreview(testTag, testUrl + "?x", sha, 3) == null);
        check(MobileRelease.parsePreview(testTag, testUrl, "", 3) == null);
        check(MobileRelease.previewFile("android-3.0.8-preview.01") == null);
        check(MobileRelease.previewFile("android-3.0.8-preview.0") == null);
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
