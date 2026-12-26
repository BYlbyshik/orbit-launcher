package dev.orbit.launcher.mobile;

import java.io.IOException;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicReference;

// Run on a JVM with the compiled mobile classes. No Android context, keystore or sockets.
public final class LinkStoreChecks {
    public static void main(String[] args) throws Exception {
        var writes = new LinkStore.Lifecycle();
        var saved = new AtomicReference<>("existing");
        long original = writes.ticket();
        var started = new CountDownLatch(1);
        var resume = new CountDownLatch(1);
        var io = Executors.newSingleThreadExecutor();
        try {
            var delayed = io.submit(() -> {
                started.countDown();
                if (!resume.await(5, TimeUnit.SECONDS)) throw new AssertionError("Missing address reply");
                try {
                    writes.save(original, () -> { throw new AssertionError("Stale commit ran"); });
                    throw new AssertionError("Stale save reported success");
                } catch (IOException expected) { return true; }
            });
            if (!started.await(5, TimeUnit.SECONDS)) throw new AssertionError("Worker unavailable");
            writes.forget(() -> saved.set(null));
            if (saved.get() != null) throw new AssertionError("Removal waited for the network worker");
            long replacement = writes.ticket();
            writes.save(replacement, () -> saved.compareAndSet(null, "new"));
            resume.countDown();
            delayed.get(5, TimeUnit.SECONDS);
            writes.save(replacement, () -> saved.compareAndSet("new", "new address"));
            if (!"new address".equals(saved.get())) throw new AssertionError("Replacement pairing lost");
            try {
                writes.save(replacement, () -> false);
                throw new AssertionError("Storage failure reported success");
            } catch (IOException expected) { }
            writes.forget(() -> saved.set(null));
            if (saved.get() != null) throw new AssertionError("Forgotten pairing restored");
            System.out.println("Forget during address recovery, late commit, fresh pairing and storage errors passed.");
        } finally {
            resume.countDown();
            io.shutdownNow();
        }
    }
}
