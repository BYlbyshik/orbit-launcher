package dev.orbit.launcher.mobile;

import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.UUID;

// Owned by the UI thread. Only submitted drafts live here, never a second copy of the PC's history.
final class ChatSendQueue<T> {
    static final int CAPACITY = 32;
    static final int MEDIA_LIMIT = 3;

    static final class Item<T> {
        final String chat, request;
        final T payload;
        final boolean media;
        private int attempts;
        private boolean running;
        private boolean staging;
        private boolean inspecting;
        private boolean awaitingConnection;
        private long next;
        String error;
        long sent;

        private Item(String chat, T payload, boolean media, String request) {
            this.chat = chat;
            this.payload = payload;
            this.media = media;
            this.request = request;
        }

        boolean sending() { return running; }
        boolean staging() { return staging; }
        boolean waitingForPc() { return awaitingConnection; }
        boolean retrying() { return attempts > 0 && !running && error == null; }
    }

    private final ArrayList<Item<T>> rows = new ArrayList<>();
    private int mediaCount;

    int attachments() { return mediaCount; }
    boolean full() { return rows.size() >= CAPACITY; }

    Item<T> add(String chat, T payload, boolean media) {
        return restore(chat, payload, media, UUID.randomUUID().toString(), null);
    }

    Item<T> restore(String chat, T payload, boolean media, String request, String error) {
        if (full() || media && mediaCount >= MEDIA_LIMIT) return null;
        for (var existing : rows) if (existing.request.equals(request)) return null;
        var item = new Item<>(chat, payload, media, request);
        item.error = error;
        rows.add(item);
        if (media) mediaCount++;
        return item;
    }

    boolean stage(Item<T> item) {
        if (item.running || item.staging || !rows.contains(item)) return false;
        item.awaitingConnection = false;
        item.staging = true;
        return true;
    }

    // Do not start a timed retry behind a dialog that still offers cancellation.
    void inspecting(Item<T> item, boolean value) { item.inspecting = value; }

    void staged(Item<T> item, String error) {
        if (!item.staging) return;
        item.staging = false;
        item.error = error;
    }

    List<Item<T>> pending(String chat) {
        var waiting = new ArrayList<Item<T>>();
        for (var item : rows) if (chat == null || chat.equals(item.chat)) waiting.add(item);
        return waiting;
    }

    // One operation per lane. A slow upload cannot block text. Preserve order within a
    // conversation on each lane, including across retries, without stalling other chats.
    Item<T> start(boolean media, long now) {
        Item<T> next = null;
        HashSet<String> held = null;
        for (var row : rows) {
            if (row.media != media) continue;
            if (row.running) return null;
            if (next != null) continue;
            if (row.staging || row.inspecting || row.error != null || row.next > now) {
                if (held == null) held = new HashSet<>();
                held.add(row.chat);
            } else if (held == null || !held.contains(row.chat)) next = row;
        }
        if (next != null) {
            next.attempts++;
            next.running = true;
        }
        return next;
    }

    boolean complete(Item<T> item) {
        if (!rows.remove(item)) return false;
        if (item.media) mediaCount--;
        return true;
    }

    boolean discard(Item<T> item) {
        return !item.running && !item.staging && complete(item);
    }

    long fail(Item<T> item, String reason, boolean transientFailure, long now, boolean networkFailure) {
        if (!item.running || !rows.contains(item)) return 0;
        item.running = false;
        if (transientFailure && item.attempts < 3) {
            long delay = item.attempts == 1 ? 600 : 1800;
            item.next = now + delay;
            return delay;
        }
        item.error = reason;
        // After the two quick retries use one successful authenticated read as the
        // final reconnect signal. Polling a healthy PC must not cause an endless resend loop.
        item.awaitingConnection = networkFailure && item.attempts == 3;
        return 0;
    }

    boolean reconnected() {
        boolean ready = false;
        for (var item : rows) if (item.awaitingConnection) {
            item.awaitingConnection = false;
            item.error = null;
            item.next = 0;
            ready = true;
        }
        return ready;
    }

    boolean retry(Item<T> item) {
        if (!rows.contains(item) || item.staging || item.error == null) return false;
        item.attempts = 0;
        item.awaitingConnection = false;
        item.next = 0;
        item.error = null;
        return true;
    }
}
