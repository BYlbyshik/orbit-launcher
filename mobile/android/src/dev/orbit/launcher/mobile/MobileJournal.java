package dev.orbit.launcher.mobile;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.LinkOption;
import java.nio.file.StandardCopyOption;
import java.time.Instant;
import java.util.Arrays;
import java.util.HashSet;
import java.util.Set;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.function.Consumer;
import java.util.zip.ZipEntry;
import java.util.zip.ZipOutputStream;
import javax.net.ssl.SSLException;

/** Bounded, single-writer diagnostics. No free-form messages, payloads, endpoints or exception text. */
final class MobileJournal {
    enum Event {
        APP_START, APP_VISIBLE, APP_BACKGROUND, APP_EXIT, NETWORK_SCREEN, CHAT_OPEN, CHAT_PROFILE_FAILURE,
        PANEL_PAIR, PANEL_APPROVAL, PANEL_TIMED_OUT, PANEL_REJECTED, PANEL_LINKED, PANEL_REFRESH,
        PANEL_ONLINE, PANEL_OFFLINE, PANEL_RECOVERY, PANEL_DENIED, PANEL_LAUNCH, PANEL_UNPAIR,
        NETWORK_OPEN, NETWORK_READY, NETWORK_ERROR, NETWORK_CLOSE, NETWORK_ACTION, NETWORK_REFUSED,
        SERVER_CHECK, SERVER_ENABLED, SERVER_DISABLED, BOT_CHECK, BOT_WEBHOOK, BOT_POLL, BOT_SEND, VPN_START, VPN_STOP,
        LAN_START, LAN_STOP, LAN_BIND, LAN_ROUTES, LAN_NO_ROUTE, LAN_TCP, LAN_TLS, LAN_EXCHANGE, LAN_MESSAGE, LAN_ATTACHMENT,
        ORBIT_MESSAGE, TRANSPORT_PANEL, INCOMING_CALL, DIAL_LOCAL, DIAL_ORBIT, CALL_ANSWER, CALL_MEDIA,
        CALL_CONNECTED, CALL_REPAIR, CALL_ENDED, CAMERA_TOGGLE, SHARE_TOGGLE, UPDATE_CHECK, UPDATE_DOWNLOAD,
        DIAGNOSTICS_ENABLED, QUEUE_FULL
    }
    enum Status {
        START, OK, FAILED, DENIED, CANCELLED, REFUSED, DNS, TIMEOUT, TLS, UNREACHABLE, BIND, IO,
        LIMITED, PENDING, INVALID, CLOSED, DISABLED, NO_PERMISSION, OFFLINE, PROXY, CONFLICT
    }
    // Must stay in sync with Transport. Unknown labels (including future fields) are discarded.
    private static final Set<String> CORE = new HashSet<>(Arrays.asList((
            "queue_overflow coord_on coord_off coord_invalid coord_start coord_match coord_wait coord_http " +
            "coord_retry coord_dns coord_tcp coord_tls coord_timeout coord_dns_timeout coord_tcp_timeout " +
            "coord_tls_timeout coord_response_timeout coord_read_error coord_incompatible coord_busy coord_rejected " +
            "coord_invalid_mail coord_mode_mismatch coord_cancelled coord_no_contact coord_no_path coord_error " +
            "direct_start direct_wait direct_connect direct_verify direct_online direct_lost direct_stop og3_offer " +
            "og3_answer og3_recover og3_rejected og3_invalid og3_mismatch og3_busy og3_denied og3_route_failed " +
            "og3_expired og3_cancelled og3_verify og3_verified og3_permission og3_allowed og3_failed ice_start " +
            "ice_checking ice_connected ice_failed ice_no_local_stun ice_no_remote_stun ice_no_response " +
            "peer_linked peer_paused peer_restored peer_lost peer_disconnect peer_revoked peer_denied " +
            "recovery_scheduled recovery_started recovery_wait recovery_success recovery_failed vpn_allowed vpn_denied"
    ).split(" ")));

    static final int LIMIT = 256 * 1024;
    private static final int MAX_PENDING = 192;
    private final File directory, current, previous;
    private final int limit;
    private final ThreadPoolExecutor writer = new ThreadPoolExecutor(0, 1, 15, TimeUnit.SECONDS,
            new LinkedBlockingQueue<>(), task -> {
                Thread thread = new Thread(task, "Orbit diagnostics");
                thread.setDaemon(true);
                thread.setPriority(Thread.MIN_PRIORITY);
                return thread;
            });
    private final String build;
    private volatile boolean recording;
    private long since;
    private boolean dropped;
    private boolean storageError;
    private long nextAttempt;
    private final long[] last = new long[Event.values().length];
    private final Status[] outcome = new Status[Event.values().length];

    MobileJournal(File directory, boolean enabled, String edition, String version, int sdk, int limit) {
        this.directory = directory;
        current = new File(directory, "current.tsv");
        previous = new File(directory, "previous.tsv");
        this.limit = limit;
        if (!edition.matches("COMPLETE|CLASSIC|ASSISTANT|MESSENGER")) edition = "UNKNOWN";
        if (version == null || !version.matches("[0-9]{1,6}(\\.[0-9]{1,6}){1,3}(-preview\\.[0-9]{1,6})?"))
            version = "unknown";
        build = "platform=Android\nsdk=" + sdk + "\nedition=" + edition + "\nversion=" + version + "\n";
        since = System.currentTimeMillis();
        recording = enabled;
    }

    static Status classify(Throwable error) {
        if (error instanceof UnknownHostException) return Status.DNS;
        if (error instanceof SocketTimeoutException) return Status.TIMEOUT;
        if (error instanceof SSLException) return Status.TLS;
        if (error instanceof ConnectException) return Status.REFUSED;
        if (error instanceof NoRouteToHostException) return Status.UNREACHABLE;
        if (error instanceof BindException) return Status.BIND;
        if (error instanceof SecurityException) return Status.NO_PERMISSION;
        if (error instanceof IOException) return Status.IO;
        return Status.FAILED;
    }

    boolean enabled() { return recording; }

    synchronized void enable(boolean on) {
        if (recording == on) return;
        recording = on;
        since = System.currentTimeMillis();
        dropped = false;
        Arrays.fill(last, 0);
        if (on) event(Event.DIAGNOSTICS_ENABLED, Status.OK);
    }

    synchronized void event(Event event, Status status) {
        if (!recording) return;
        long at = System.currentTimeMillis();
        // Limit repetitive polling errors. Explicit UI actions remain separate.
        int index = event.ordinal();
        if (status != Status.OK && status != Status.START && outcome[index] == status &&
                at >= last[index] && at - last[index] < 3000) return;
        last[index] = at;
        outcome[index] = status;
        submit(at, event.name(), status.name());
    }

    synchronized void transport(long at, String label, int http) {
        if (!recording || at <= since || at > System.currentTimeMillis() + 1000 ||
                label == null || !CORE.contains(label) || http != 0 && (http < 100 || http > 599)) return;
        submit(at, label, http == 0 ? "-" : Integer.toString(http));
    }

    private void submit(long at, String event, String result) {
        if (writer.getQueue().size() >= MAX_PENDING) { dropped = true; return; }
        boolean overflow = dropped;
        dropped = false;
        writer.execute(() -> {
            if (System.nanoTime() < nextAttempt && storageError) return;
            try {
                String time = Instant.ofEpochMilli(at).toString();
                String row = time + "\t" + event + "\t" + result + "\n";
                if (overflow) row = time + "\tQUEUE_FULL\tLIMITED\n" + row;
                byte[] bytes = row.getBytes(StandardCharsets.US_ASCII);
                if (!directory.isDirectory() && !directory.mkdirs()) throw new IOException();
                if (Files.isSymbolicLink(current.toPath()) || Files.isSymbolicLink(previous.toPath())) throw new IOException();
                if (current.length() + bytes.length > limit)
                    Files.move(current.toPath(), previous.toPath(), StandardCopyOption.REPLACE_EXISTING);
                try (var stream = new FileOutputStream(current, true)) { stream.write(bytes); }
                storageError = false;
            } catch (IOException | RuntimeException error) {
                storageError = true;
                nextAttempt = System.nanoTime() + TimeUnit.SECONDS.toNanos(20);
            }
        });
    }

    synchronized void clear(Consumer<Boolean> done) {
        since = System.currentTimeMillis();
        dropped = false;
        Arrays.fill(last, 0);
        writer.execute(() -> {
            boolean ok = true;
            for (File file : new File[] { previous, current }) {
                try { Files.deleteIfExists(file.toPath()); }
                catch (IOException | RuntimeException failure) { ok = false; }
            }
            storageError = !ok;
            nextAttempt = 0;
            done.accept(ok);
        });
    }

    // Only read these two app-owned files. Reject broken or unknown lines on export.
    private void copy(File file, ZipOutputStream zip) throws IOException {
        if (!Files.isRegularFile(file.toPath(), LinkOption.NOFOLLOW_LINKS) || file.length() > limit) return;
        try (var input = Files.newBufferedReader(file.toPath(), StandardCharsets.US_ASCII)) {
            String line;
            while ((line = input.readLine()) != null) {
                if (line.length() > 100) continue;
                String[] parts = line.split("\t", -1);
                if (parts.length != 3) continue;
                try {
                    if (!Instant.parse(parts[0]).toString().equals(parts[0])) continue;
                    if (CORE.contains(parts[1])) {
                        if (!parts[2].equals("-") && !parts[2].matches("[1-5][0-9]{2}")) continue;
                    } else {
                        Event.valueOf(parts[1]);
                        Status.valueOf(parts[2]);
                    }
                } catch (IllegalArgumentException | java.time.DateTimeException unknown) { continue; }
                zip.write((line + "\n").getBytes(StandardCharsets.US_ASCII));
            }
        }
    }

    synchronized void archive(Consumer<byte[]> result) {
        boolean enabled = recording;
        writer.execute(() -> {
            byte[] data = null;
            try {
                var out = new ByteArrayOutputStream();
                try (var zip = new ZipOutputStream(out)) {
                    zip.putNextEntry(new ZipEntry("about.txt"));
                    zip.write((build + "generated_utc=" + Instant.now() + "\nrecording=" + enabled +
                            "\nwrite_error=" + storageError + "\n").getBytes(StandardCharsets.US_ASCII));
                    zip.closeEntry();
                    zip.putNextEntry(new ZipEntry("events.tsv"));
                    zip.write("utc\tevent\tresult_or_http\n".getBytes(StandardCharsets.US_ASCII));
                    copy(previous, zip);
                    copy(current, zip);
                    zip.closeEntry();
                }
                data = out.toByteArray();
            } catch (IOException | RuntimeException failed) { /* Return a local failure to the settings UI. */ }
            result.accept(data);
        });
    }
}
