package dev.orbit.launcher.mobile;

import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;

// v1 payloads can arrive slowly. Keep stalled peers bounded without expiring an
// active transfer at the same fixed second regardless of the advertised size.
final class LanTransferWatch implements AutoCloseable {
    static final int IDLE_MS = 15_000;
    private final long started;
    private final long budget;
    private volatile long lastProgress;
    private ScheduledFuture<?> timer;

    LanTransferWatch(long bytes, long now) {
        started = lastProgress = now;
        // Allow 16 KiB/s plus setup and verification, capped per exchange.
        // Divide before multiplying: a document's size is a signed 64-bit value.
        long seconds = Math.min(570, bytes / 16384 + (bytes % 16384 == 0 ? 0 : 1));
        budget = TimeUnit.SECONDS.toNanos(30 + seconds);
    }

    static LanTransferWatch start(ScheduledExecutorService scheduler, long bytes, Runnable disconnect) {
        var watch = new LanTransferWatch(bytes, System.nanoTime());
        watch.timer = scheduler.scheduleWithFixedDelay(() -> {
            if (watch.expired(System.nanoTime())) disconnect.run();
        }, 1, 1, TimeUnit.SECONDS);
        return watch;
    }

    void progress() { progress(System.nanoTime()); }
    void progress(long now) { lastProgress = now; }
    boolean expired(long now) {
        return now - started >= budget || now - lastProgress >= TimeUnit.MILLISECONDS.toNanos(IDLE_MS);
    }

    @Override public void close() {
        if (timer != null) timer.cancel(false);
    }
}
