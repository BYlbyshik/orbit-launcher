package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.content.Intent;
import android.media.projection.MediaProjectionManager;
import android.webkit.JavascriptInterface;
import android.webkit.WebResourceResponse;
import android.webkit.WebView;

/** Android's screen picker is bound to a single live member call. No URI, file,
 * permission result or projection token crosses the WebView boundary. */
final class GroupProjection {
    static final int PICK = 625;
    private final TransportController host;
    private final WebView view;
    private volatile ScreenProjectionService.Share source;
    private String token, picker;
    private boolean closed;

    GroupProjection(TransportController host, WebView view) {
        this.host = host;
        this.view = view;
    }

    boolean active() { return !closed && token != null; }

    private boolean eligible() {
        return !closed && host.visible() && !host.verifiedMemberTicket().isEmpty();
    }

    @JavascriptInterface public void request(String id) {
        if (id == null || !id.matches("[0-9a-f]{24}")) return;
        host.runOnUiThread(() -> {
            if (closed) return;
            if (token != null || picker != null || !eligible()) { signal(id, false); return; }
            token = id;
            try {
                var manager = host.getSystemService(MediaProjectionManager.class);
                picker = id;
                host.startActivityForResult(manager.createScreenCaptureIntent(), PICK);
            } catch (RuntimeException unavailable) {
                picker = null;
                end(id);
            }
        });
    }

    void result(int result, Intent data) {
        String id = picker;
        picker = null;
        if (id == null || !id.equals(token)) return;
        if (result != Activity.RESULT_OK || data == null || !eligible()) { end(id); return; }
        // Never start a service on a late approval after hangup or a route change.
        view.evaluateJavascript("window.OrbitMobilePanel?.awaitingProjection?.('" + id + "')", valid -> {
            if (!id.equals(token)) return;
            if (!eligible() || !"true".equals(valid)) { end(id); return; }
            source = ScreenProjectionService.start(host, result, data, false, () -> end(id));
            if (source == null) end(id);
            else signal(id, true);
        });
    }

    WebResourceResponse frame(String number) {
        return ProjectionFrames.read(() -> source, number);
    }

    private void signal(String id, boolean started) {
        if (!closed) view.evaluateJavascript("window.OrbitMobilePanel?.projectionResult?.('" + id + "'," + started + ")", null);
    }

    @JavascriptInterface public void stop(String id) {
        if (id != null && id.length() == 24) host.runOnUiThread(() -> end(id));
    }

    private void end(String id) {
        if (id == null || !id.equals(token)) return;
        token = null;
        var old = source;
        source = null;
        if (old != null) old.stop();
        signal(id, false);
        if (!closed) host.projectionStopped();
    }

    void close() {
        closed = true;
        end(token);
    }
}
