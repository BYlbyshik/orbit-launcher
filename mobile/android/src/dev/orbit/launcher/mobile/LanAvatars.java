package dev.orbit.launcher.mobile;

import android.content.Context;
import android.os.SystemClock;
import org.json.JSONObject;

import java.util.ArrayDeque;
import java.util.Base64;
import java.util.HashMap;
import java.util.LinkedHashSet;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.ScheduledThreadPoolExecutor;
import java.util.concurrent.TimeUnit;

/** Conditional photo requests over the existing authenticated LAN path.
 * Only hints are piggybacked on presence. Unknown legacy peers never clear
 * a cached picture. Neither this request nor its reply enters chat history. */
final class LanAvatars {
    static final String GET = "avatar-get-v1", RESULT = "avatar-v1";
    private final Context app;
    private final LanMessenger lan;
    private final ScheduledThreadPoolExecutor worker = new ScheduledThreadPoolExecutor(1);
    private final Map<String, ArrayDeque<Long>> perPeer = new HashMap<>();
    private final ArrayDeque<Long> inbound = new ArrayDeque<>();
    private final LinkedHashSet<String> requests = new LinkedHashSet<>();
    private ScheduledFuture<?> queued;
    private String open = "", hint, activeRequest;
    private long revision, next;
    private volatile String ownHash;

    LanAvatars(Context app, LanMessenger lan) {
        this.app = app;
        this.lan = lan;
        ownHash = ChatAvatars.ownHash(app);
        worker.setRemoveOnCancelPolicy(true);
        worker.setKeepAliveTime(15, TimeUnit.SECONDS);
        worker.allowCoreThreadTimeOut(true);
    }

    String revision() { return ownHash; }
    synchronized void changed() {
        if (!worker.isShutdown()) worker.execute(() -> {
            String digest = ChatAvatars.ownHash(app);
            if (!digest.equals(ownHash)) {
                ownHash = digest;
                lan.announceAll();
            }
        });
    }

    synchronized void open(String peer) {
        if (open.equals(peer)) return;
        open = peer;
        update(null);
    }
    synchronized void revoke(String peer) {
        if (open.equals(peer)) open("");
        perPeer.remove(peer);
    }
    synchronized void routeChanged() { update(null); }

    synchronized void observe(String peer, JSONObject frame) {
        if (!peer.equals(open)) return;
        String kind = frame.optString("Kind");
        if (!"ping".equals(kind) && !"ack".equals(kind)) return;
        String hash = digest(frame, "AvatarHash");
        if (hash != null && !hash.equals(hint)) update(hash);
    }

    private void update(String hash) {
        revision++;
        hint = hash;
        activeRequest = null;
        if (queued != null) queued.cancel(false);
        if (!worker.isShutdown() && !open.isEmpty() && lan.canLoadAvatar(open)) {
            long cycle = revision;
            String peer = open;
            queued = worker.schedule(() -> fetch(cycle, peer, hash),
                    Math.max(160L, next - SystemClock.elapsedRealtime()), TimeUnit.MILLISECONDS);
        }
    }

    synchronized boolean current(String peer, String requestId) {
        return requestId.equals(activeRequest) && peer.equals(open) && lan.canLoadAvatar(peer);
    }

    private static String digest(JSONObject frame, String name) {
        Object field = frame.opt(name);
        if (!(field instanceof String)) return null;
        String hash = (String) field;
        return hash.isEmpty() || AvatarPolicy.validHash(hash) ? hash : null;
    }

    private static boolean plain(JSONObject packet) {
        for (String name : new String[]{"File", "GroupId", "Members", "CallId", "CallAction",
                "CallProposal", "CallMember", "CallTarget"})
            if (!packet.isNull(name)) return false;
        return packet.optInt("CallRevision") == 0 && !packet.optBoolean("CallReserved") && !packet.optBoolean("CallScreenAudio");
    }

    private void fetch(long cycle, String peer, String advertised) {
        String requestId = UUID.randomUUID().toString();
        String key = "lan:" + peer;
        String accepted = null;
        try {
            String cached = ChatAvatars.cached(app,key);
            if (cached.equals(advertised)) { accepted = cached; return; }
            synchronized (this) {
                if (revision != cycle || !lan.canLoadAvatar(peer)) return;
                activeRequest = requestId;
                next = SystemClock.elapsedRealtime() + 1500;
            }
            // LanMessenger checks the certificate, request ID, expiry and reply
            // kind. Re-check the active chat after the asynchronous round trip.
            JSONObject reply = lan.fetchAvatar(peer,requestId,cached);
            if (reply == null || !plain(reply) || !current(peer,requestId)) return;
            String hash = digest(reply,"AvatarHash");
            if (hash == null) return;
            byte[] data = null;
            if (hash.isEmpty() || hash.equals(cached)) {
                if (!reply.isNull("Text")) return;
            } else {
                if (!(reply.opt("Text") instanceof String)) return;
                String code = reply.getString("Text");
                if (code.length() > (AvatarPolicy.LIMIT * 4 + 2)/3 || code.indexOf('=') >= 0) return;
                data = Base64.getUrlDecoder().decode(code);
                if (!AvatarPolicy.matches(hash,data)) return;
            }
            if (!current(peer,requestId)) return;
            if (hash.equals(cached) || ChatAvatars.receive(app,key,hash,data)) accepted = hash;
        } catch (Exception ignored) {
            // A later presence update may retry. A failed transfer never clears a picture.
        } finally {
            synchronized (this) {
                if (revision == cycle) {
                    activeRequest = null;
                    hint = accepted;
                }
            }
        }
    }

    private synchronized boolean admit(String peer, String id) {
        long cutoff = SystemClock.elapsedRealtime() - 20000;
        var bucket = perPeer.computeIfAbsent(peer, ignored -> new ArrayDeque<>());
        while (!bucket.isEmpty() && bucket.peekFirst() <= cutoff) bucket.removeFirst();
        while (!inbound.isEmpty() && inbound.peekFirst() <= cutoff) inbound.removeFirst();
        if (bucket.size() >= 8 || inbound.size() >= 64 || !requests.add(peer + "/" + id)) return false;
        if (requests.size() > 512) requests.remove(requests.iterator().next());
        bucket.addLast(cutoff + 20000);
        inbound.addLast(cutoff + 20000);
        return true;
    }

    JSONObject reply(String peer, String id, JSONObject request) throws Exception {
        String cached = digest(request,"Text");
        if (cached == null || !plain(request) || !lan.canLoadAvatar(peer) || !admit(peer,id)) return null;
        String hash = ChatAvatars.ownHash(app);
        var packet = new JSONObject().put("Version",1).put("Kind",RESULT).put("Id",id).put("AvatarHash",hash);
        if (!hash.isEmpty() && !hash.equals(cached)) {
            byte[] data = ChatAvatars.ownBytes(app);
            if (!AvatarPolicy.matches(hash,data)) return null;
            packet.put("Text",Base64.getUrlEncoder().withoutPadding().encodeToString(data));
        }
        return lan.canLoadAvatar(peer) && hash.equals(ChatAvatars.ownHash(app)) ? packet : null;
    }

    synchronized void close() {
        open = "";
        update(null);
        worker.shutdownNow();
    }
}
