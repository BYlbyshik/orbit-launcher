package dev.orbit.launcher.mobile;

import java.io.ByteArrayInputStream;
import java.net.SocketTimeoutException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.TimeUnit;
import java.util.zip.ZipInputStream;

import static dev.orbit.launcher.mobile.MobileJournal.Event;
import static dev.orbit.launcher.mobile.MobileJournal.Status;

final class MobileJournalChecks {
    private static void require(boolean value) {
        if (!value) throw new AssertionError("Mobile diagnostics policy");
    }

    private static String snapshot(MobileJournal journal) throws Exception {
        var result = new CompletableFuture<byte[]>();
        journal.archive(result::complete);
        var data = result.get(10, TimeUnit.SECONDS);
        require(data != null);
        try (var zip = new ZipInputStream(new ByteArrayInputStream(data))) {
            require(zip.getNextEntry().getName().equals("about.txt"));
            String about = new String(zip.readAllBytes(), java.nio.charset.StandardCharsets.US_ASCII);
            require(about.contains("edition=MESSENGER") && about.contains("version=3.0.29") &&
                    !about.contains("PRIVATE"));
            require(zip.getNextEntry().getName().equals("events.tsv"));
            String text = new String(zip.readAllBytes(), java.nio.charset.StandardCharsets.US_ASCII);
            require(zip.getNextEntry() == null && !text.contains("PRIVATE"));
            return text;
        }
    }

    public static void main(String[] args) throws Exception {
        Path home = Files.createTempDirectory("orbit-log-");
        try {
            var log = new MobileJournal(home.toFile(), true, "MESSENGER", "3.0.29", 34, 512);
            log.event(Event.APP_START, Status.OK);
            log.event(Event.SERVER_CHECK, MobileJournal.classify(new SocketTimeoutException("PRIVATE")));
            Thread.sleep(15);
            long now = System.currentTimeMillis();
            log.transport(now, "coord_http", 429);
            log.transport(now, "PRIVATE", 200);
            log.transport(now, "peer_linked", 20000);
            String first = snapshot(log);
            require(first.contains("APP_START") && first.contains("SERVER_CHECK\tTIMEOUT") &&
                    first.contains("coord_http\t429") && !first.contains("peer_linked"));
            log.enable(false);
            long muted = System.currentTimeMillis();
            log.event(Event.APP_VISIBLE, Status.OK);
            log.transport(muted, "peer_lost", 0);
            require(snapshot(log).equals(first));
            Thread.sleep(15);
            log.enable(true);
            log.transport(muted, "peer_lost", 0);
            require(!snapshot(log).contains("peer_lost"));
            for (int i = 0; i < 80; ++i) log.event(Event.LAN_MESSAGE, Status.OK);
            String recent = snapshot(log);
            require(recent.contains("LAN_MESSAGE") && !recent.contains("APP_START"));
            require(Files.size(home.resolve("current.tsv")) <= 512 && Files.size(home.resolve("previous.tsv")) <= 512);
            Files.writeString(home.resolve("other.txt"), "PRIVATE");
            Files.writeString(home.resolve("previous.tsv"), "PRIVATE\n2026-01-01T00:00:00Z\tcoord_http\tPRIVATE\n");
            require(snapshot(log).contains("LAN_MESSAGE"));
            var done = new CompletableFuture<Boolean>();
            log.clear(done::complete);
            require(done.get(10, TimeUnit.SECONDS));
            log.transport(muted, "peer_lost", 0);
            require(snapshot(log).lines().count() == 1 && Files.isRegularFile(home.resolve("other.txt")));
            System.out.println("Mobile diagnostics passed: allowlist, ZIP, rotation, disabled window, queue order and clearing");
        } finally {
            for (String file : new String[]{"other.txt", "current.tsv", "previous.tsv"})
                Files.deleteIfExists(home.resolve(file));
            Files.deleteIfExists(home);
        }
    }
}
