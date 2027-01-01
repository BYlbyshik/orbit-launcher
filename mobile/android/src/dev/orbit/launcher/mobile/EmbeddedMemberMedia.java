package dev.orbit.launcher.mobile;

import android.content.Intent;
import android.os.SystemClock;
import android.util.SparseIntArray;
import android.view.WindowManager;
import android.widget.LinearLayout;

import java.lang.ref.WeakReference;

/**
 * One lazily attached member channel inside the visible native conversation.
 * A new peer, ticket, profile or room always gets a fresh WebView and new
 * Android result codes. A delayed picker must never target another chat.
 */
final class EmbeddedMemberMedia extends TransportController {
    enum Focus { INBOX, AUDIO, VIDEO, SCREEN, FILE, VOICE }

    private static WeakReference<EmbeddedMemberMedia> current = new WeakReference<>(null);
    private static int nextCode = 0x3000;
    private final SparseIntArray requests = new SparseIntArray();
    private final LinearLayout slot;
    private boolean secured;
    private final java.util.ArrayDeque<Runnable> returns = new java.util.ArrayDeque<>();
    private final Runnable deliverReturns = this::restorePicker;
    private boolean closed, running, inCall, busy;
    private int contentHeight = 58;
    private Focus pending;
    private long deadline;
    private final Runnable deliver = this::deliverPending;

    EmbeddedMemberMedia(MainActivity host, LinearLayout slot, OrbitChatPeers peer) {
        super(host, peer);
        this.slot = slot;
        var previous = current.get();
        if (previous != null) previous.close();
        current = new WeakReference<>(this);
        secureWindow(true);
        running = true;
        onStart();
        initialize(slot);
    }

    boolean isClosed() { return closed; }
    boolean activeCall() { return !closed && inCall; }
    boolean waitingForSameCall(LanMessenger lan, String chat) {
        if (!activeCall() || lan == null) return false;
        var group = NetworkSession.current();
        if (group == null || !group.pausedCall(member) || ChatPeerLinks.blocked(lan, member.profile, member.peer))
            return false;
        if (member.lanId.isEmpty()) return member.key().equals(chat);
        return member.lanId.equals(chat) && lan.callContact(chat) != null &&
                chat.equals(ChatPeerLinks.lanId(lan, member.profile, member.peer));
    }
    boolean needsAttention() { return !closed && (busy || inCall || !returns.isEmpty() || requests.size() > 0 ||
            pending != null && pending != Focus.INBOX); }

    boolean matches(OrbitChatPeers peer) {
        return !closed && peer != null && peer.mediaReady && member.profile.equals(peer.profile)
                && member.room.equals(peer.room) && member.peer.equals(peer.peer)
                && member.session.equals(peer.session) && !verifiedMemberTicket().isEmpty();
    }

    void open(Focus focus) {
        if (closed || !running || focus == null || verifiedMemberTicket().isEmpty()) return;
        // A refresh of a pending offer cannot replace an explicit user action.
        if (focus == Focus.INBOX && pending != null) return;
        pending = focus;
        deadline = SystemClock.elapsedRealtime() + 12000;
        deliverPending();
    }

    @Override void pageReady() { deliverPending(); }
    @Override void inlineCall(boolean active) { inCall = active; refreshProtection(); }
    @Override void inlineBusy(boolean active) { busy = active; refreshProtection(); }

    private void refreshProtection() {
        secureWindow(!closed && (contentHeight > 0 || busy || inCall));
    }

    private void secureWindow(boolean secure) {
        var window = activity.getWindow();
        int flag = WindowManager.LayoutParams.FLAG_SECURE;
        if (secure && (window.getAttributes().flags & flag) == 0) {
            window.addFlags(flag);
            secured = true;
        } else if (!secure && secured) {
            window.clearFlags(flag);
            secured = false;
        }
    }

    @Override void inlineHeight(int pixels) {
        contentHeight = Math.max(0, Math.min(3000, pixels));
        refreshProtection();
        layoutMedia();
    }

    private void layoutMedia() {
        if (closed || surface == null) return;
        var params = surface.getLayoutParams();
        if (params == null) return;
        var display = getResources().getDisplayMetrics();
        // Keep a 1px viewport when empty. GONE would suspend incoming offers.
        int max = Math.round(getResources().getConfiguration().screenHeightDp * display.density * .45f);
        int height = Math.max(1, Math.min(max, Math.round(contentHeight * display.density)));
        if (height == params.height) return;
        params.height = height;
        surface.setLayoutParams(params);
    }

    private void deliverPending() {
        slot.removeCallbacks(deliver);
        if (!running || closed || pending == null) return;
        long remaining = deadline - SystemClock.elapsedRealtime();
        if (remaining <= 0 || verifiedMemberTicket().isEmpty()) {
            pending = null;
            notice("Соединение изменилось. Повторите действие в чате.");
            return;
        }
        if (slot.isShown() && slot.isAttachedToWindow() && runAction(pending.name(), remaining)) {
            pending = null;
            return;
        }
        slot.postDelayed(deliver, 150);
    }

    @Override boolean visible() {
        return running && !closed && slot.isShown() && slot.isAttachedToWindow() && super.visible();
    }

    @Override void fail() {
        if (closed) return;
        notice("Канал звонков и файлов недоступен. Повторите действие в чате.");
        close();
    }

    void close() {
        if (closed) return;
        closed = true;
        if (current.get() == this) current.clear();
        slot.removeCallbacks(deliver);
        slot.removeCallbacks(deliverReturns);
        returns.clear();
        pending = null;
        requests.clear();
        dispose();
        if (surface != null) slot.removeView(surface);
        secureWindow(false);
    }

    private int track(int internalCode) {
        if (closed) throw new IllegalStateException("Media view is closed");
        if (++nextCode > 0x7fff) nextCode = 0x3000;
        requests.put(nextCode, internalCode);
        return nextCode;
    }

    private int take(int code) {
        int value = requests.get(code, -1);
        requests.delete(code);
        return value;
    }

    @Override void requestPermissions(String[] names, int internalCode) {
        int code = track(internalCode);
        try { super.requestPermissions(names, code); }
        catch (RuntimeException unavailable) { take(code); throw unavailable; }
    }

    @Override void startActivityForResult(Intent intent, int internalCode) {
        int code = track(internalCode);
        try { super.startActivityForResult(intent, code); }
        catch (RuntimeException unavailable) { take(code); throw unavailable; }
    }

    private static EmbeddedMemberMedia find(MainActivity host) {
        var media = current.get();
        return media != null && media.activity == host && !media.closed ? media : null;
    }

    // Android can dispatch a picker result before resuming the Activity.
    // Wait for this exact slot to reattach. A closed or replaced chat cannot
    // receive another conversation's URI, picker grant or media consent.
    private void afterReturn(Runnable action) {
        returns.addLast(action);
        slot.removeCallbacks(deliverReturns);
        slot.post(deliverReturns);
    }

    private void restorePicker() {
        slot.removeCallbacks(deliverReturns);
        if (closed || !running || returns.isEmpty()) return;
        if (!visible()) {
            slot.postDelayed(deliverReturns, 150);
            return;
        }
        if (verifiedMemberTicket().isEmpty()) { fail(); return; }
        while (!returns.isEmpty() && !closed) returns.removeFirst().run();
    }

    static boolean permission(MainActivity host, int code, String[] names, int[] results) {
        var media = find(host);
        int inner = media == null ? -1 : media.take(code);
        if (inner < 0) return false;
        media.afterReturn(() -> media.permissionResult(inner, names, results));
        return true;
    }

    static boolean result(MainActivity host, int code, int result, Intent data) {
        var media = find(host);
        int inner = media == null ? -1 : media.take(code);
        if (inner < 0) return false;
        // Projection has a separate system dialog and is consumed onResume.
        if (inner == GroupProjection.PICK) media.activityResult(inner, result, data);
        else media.afterReturn(() -> media.activityResult(inner, result, data));
        return true;
    }

    static void resumed(MainActivity host) {
        var media = find(host);
        if (media == null) return;
        media.running = true;
        media.onStart();
        media.onResume();
        media.layoutMedia();
        media.restorePicker();
        media.deliverPending();
    }

    static void stopped(MainActivity host) {
        var media = find(host);
        if (media == null) return;
        media.running = false;
        media.pending = null;
        media.slot.removeCallbacks(media.deliver);
        media.onStop();
    }

    static void resized(MainActivity host) {
        var media = find(host);
        if (media == null) return;
        media.resize();
        media.layoutMedia();
    }

    static void destroyed(MainActivity host) {
        var media = find(host);
        if (media != null) media.close();
    }
}
