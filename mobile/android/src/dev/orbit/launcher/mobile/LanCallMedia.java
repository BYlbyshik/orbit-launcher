package dev.orbit.launcher.mobile;

import android.content.pm.PackageManager;
import android.os.Handler;
import android.os.Looper;
import android.view.View;
import android.view.ViewGroup;
import android.webkit.PermissionRequest;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;
import org.json.JSONObject;

import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.function.BiConsumer;

final class LanCallMedia implements AutoCloseable {
    private static final String ORIGIN = "https://orbit.lan-call.invalid";
    private static final String PAGE = ORIGIN + "/lan-call.html";
    private static final String POLICY = "default-src 'none'; script-src 'self'; style-src 'self'; media-src blob:; " +
            "base-uri 'none'; form-action 'none'; frame-src 'none'; connect-src 'self'";
    private final MainActivity activity;
    private final WebView view;
    private final BiConsumer<String, JSONObject> event;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ArrayList<String> initial = new ArrayList<>();
    private boolean ready, closed, microphone, camera, shown, monitoring;
    private int microphoneRevision, cameraRevision;
    private Integer watching, focusCamera;
    private boolean grid;
    private volatile ScreenProjectionService.Share projection;

    LanCallMedia(MainActivity activity, BiConsumer<String, JSONObject> event) {
        this.activity = activity;
        this.event = event;
        view = new WebView(activity);
        var settings = view.getSettings();
        settings.setJavaScriptEnabled(true);
        settings.setAllowContentAccess(false);
        settings.setAllowFileAccess(false);
        settings.setMixedContentMode(android.webkit.WebSettings.MIXED_CONTENT_NEVER_ALLOW);
        settings.setMediaPlaybackRequiresUserGesture(false);
        view.addJavascriptInterface(new Port(), "OrbitLanCall");
        view.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        view.setFocusable(false);
        view.setWebViewClient(new WebViewClient() {
            @Override public boolean shouldOverrideUrlLoading(WebView unused, WebResourceRequest request) {
                return true;
            }

            @Override public WebResourceResponse shouldInterceptRequest(WebView unused, WebResourceRequest request) {
                if (!"GET".equals(request.getMethod())) return blocked();
                switch (request.getUrl().toString()) {
                    case PAGE: return asset("lan-call.html", "text/html");
                    case ORIGIN + "/lan-call.css": return asset("lan-call.css", "text/css");
                    case ORIGIN + "/lan-call.js": return asset("lan-call.js", "text/javascript");
                    case ORIGIN + "/voice-ice.js": return asset("voice-ice.js", "text/javascript");
                    case ORIGIN + "/call-output.js": return asset("call-output.js", "text/javascript");
                    case ORIGIN + "/call-projection.js": return asset("call-projection.js", "text/javascript");
                    default:
                        if ((ORIGIN + "/projection/frame").equals(request.getUrl().buildUpon().clearQuery().build().toString()))
                            return ProjectionFrames.read(() -> projection, request.getUrl().getQueryParameter("after"));
                        if ((ORIGIN + "/projection/audio").equals(request.getUrl().buildUpon().clearQuery().build().toString()))
                            return ProjectionFrames.readAudio(() -> projection, request.getUrl().getQueryParameter("after"));
                        return blocked();
                }
            }

            @Override public boolean onRenderProcessGone(WebView unused, android.webkit.RenderProcessGoneDetail detail) {
                if (!closed) event.accept("setup-error", new JSONObject());
                return true;
            }
        });
        view.setWebChromeClient(new WebChromeClient() {
            @Override public void onPermissionRequest(PermissionRequest request) {
                ui.post(() -> {
                    String origin = request.getOrigin().toString();
                    String[] resources = request.getResources();
                    boolean valid = !closed && (ORIGIN.equals(origin) || (ORIGIN + "/").equals(origin)) && resources.length == 1;
                    if (valid && (microphone && permitted(resources[0], PermissionRequest.RESOURCE_AUDIO_CAPTURE, android.Manifest.permission.RECORD_AUDIO) ||
                        camera && permitted(resources[0], PermissionRequest.RESOURCE_VIDEO_CAPTURE, android.Manifest.permission.CAMERA)))
                        request.grant(resources);
                    else request.deny();
                });
            }
        });
        bind(null, null, null, false);
        view.loadUrl(PAGE);
    }

    private boolean permitted(String type, String expected, String permission) {
        return expected.equals(type) && activity.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED;
    }

    private WebResourceResponse asset(String name, String type) {
        try {
            var headers = new HashMap<String, String>();
            headers.put("Content-Security-Policy", POLICY);
            headers.put("Permissions-Policy", "microphone=(self), camera=(self)");
            headers.put("Cache-Control", "no-store");
            return new WebResourceResponse(type, "UTF-8", 200, "OK", headers, activity.getAssets().open(name));
        } catch (IOException error) { return blocked(); }
    }

    private static WebResourceResponse blocked() {
        return new WebResourceResponse("text/plain", "UTF-8", 403, "Blocked", Collections.emptyMap(), new ByteArrayInputStream(new byte[0]));
    }

    void negotiate(int link, String type, String sdp, java.util.List<String> addresses, int revision, boolean screenAudio, int volume) {
        try {
            var command = new JSONObject().put("link", link).put("type", type).put("sdp", sdp).put("addresses", new org.json.JSONArray(addresses))
                    .put("revision", revision).put("screenAudio", screenAudio).put("volume", volume);
            run("negotiate(" + command + ")");
        } catch (org.json.JSONException invalid) { event.accept("setup-error", new JSONObject()); }
    }

    void monitor(boolean enabled) {
        if (monitoring == enabled) return;
        monitoring = enabled;
        run("monitor(" + enabled + ")");
    }

    void connectMicrophone(boolean startMuted) {
        microphone = true;
        run("connectMicrophone(" + (++microphoneRevision) + "," + startMuted + ")");
    }

    void mute(boolean value) { run("mute(" + value + ")"); }
    void level(int link, int value) { run("level(" + link + "," + value + ")"); }
    void drop(int link) { run("drop(" + link + ")"); }

    void camera(boolean value) { camera(value, false); }

    void camera(boolean value, boolean rear) {
        camera = value;
        run("useCamera(" + value + "," + rear + "," + (++cameraRevision) + ")");
    }

    void share(ScreenProjectionService.Share value) {
        projection = value;
        run("shareScreen(" + (value != null) + "," + (value != null && value.withAudio) + ")");
    }

    void bind(FrameLayout slot, Integer screen, Integer focus, boolean cameras) {
        FrameLayout host = slot == null ? (FrameLayout)activity.getWindow().getDecorView() : slot;
        if (view.getParent() != host) {
            if (view.getParent() instanceof ViewGroup) ((ViewGroup)view.getParent()).removeView(view);
            int size = slot == null ? 1 : FrameLayout.LayoutParams.MATCH_PARENT;
            view.setAlpha(slot == null ? 0f : 1f);
            host.addView(view, new FrameLayout.LayoutParams(size, size));
        }
        boolean visible = slot != null;
        if (shown != visible || !java.util.Objects.equals(watching, screen) ||
                !java.util.Objects.equals(focusCamera, focus) || grid != cameras) {
            shown = visible;
            watching = screen;
            focusCamera = focus;
            grid = cameras;
            run("viewing(" + shown + "," + watching + "," + focus + "," + cameras + ")");
        }
    }

    private void run(String script) {
        if (closed) return;
        if (ready) view.evaluateJavascript(script, null);
        else initial.add(script);
    }

    private final class Port {
        @android.webkit.JavascriptInterface public void send(String kind, String data) {
            if (kind == null || kind.length() > 25 || data == null || data.length() > 48000) return;
            ui.post(() -> {
                if (closed) return;
                if ("ready".equals(kind)) {
                    if (ready) return;
                    ready = true;
                    for (String script : initial) view.evaluateJavascript(script, null);
                    initial.clear();
                } else {
                    try {
                        var payload = data.isEmpty() ? new JSONObject() : new JSONObject(data);
                        // A newer user action can precede delivery of a WebView callback to Android.
                        if ("mic-ready".equals(kind) || "mic-lost".equals(kind)) {
                            if (!microphone || payload.optInt("revision", -1) != microphoneRevision) return;
                            if ("mic-lost".equals(kind)) microphone = false;
                        } else if ("camera-error".equals(kind)) {
                            if (!camera || payload.optInt("revision", -1) != cameraRevision) return;
                            camera = false;
                        }
                        event.accept(kind, payload);
                    }
                    catch (org.json.JSONException ignored) { }
                }
            });
        }
    }

    @Override public void close() {
        if (closed) return;
        closed = true;
        projection = null;
        ui.removeCallbacksAndMessages(null);
        initial.clear();
        view.removeJavascriptInterface("OrbitLanCall");
        if (view.getParent() instanceof ViewGroup) ((ViewGroup)view.getParent()).removeView(view);
        view.stopLoading();
        view.destroy();
    }
}
