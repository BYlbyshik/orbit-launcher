package dev.orbit.launcher.mobile;

import android.content.pm.PackageManager;
import android.content.Intent;
import android.app.Activity;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.webkit.JavascriptInterface;
import android.webkit.PermissionRequest;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;
import android.view.ViewGroup;

import org.json.JSONObject;

import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.util.Collections;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.Consumer;

final class AssistantVoice {
    private static final String ORIGIN = "https://appassets.androidplatform.net";
    private static final String PAGE = ORIGIN + "/orbit-voice.html";
    private static final String POLICY = "default-src 'none'; script-src 'self'; style-src 'self'; media-src blob:; " +
            "connect-src 'self'; frame-src 'none'; base-uri 'none'; form-action 'none'";
    private final MainActivity activity;
    private final Runnable changed;
    private final Consumer<String> failed;
    private final CallParticipantVolumes volumes;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService io = Executors.newSingleThreadExecutor();
    private Session current;
    private boolean closed;

    private static final class Session {
        final OrbitLink link;
        final String call;
        final String bridge = UUID.randomUUID().toString();
        final boolean withVideo, withScreen, withScreenAudio, withScreenDemand;
        WebView view;
        boolean videoAllowed, camera, rearCamera, viewing, changingVideo, requestedCamera, requestedViewing;
        int videoRevision, screenRevision, projectionSequence, stoppedProjection;
        Map<String, VideoSourcePicker.Feed> sources;
        String target;
        boolean screenAllowed, screenConsent;
        volatile boolean screen;
        volatile ScreenProjectionService.Share projection;
        boolean offered, answer, connected, remoteConnected, interrupted, muted = true;
        Runnable nextKeep;
        long lastSeen = SystemClock.elapsedRealtime();
        final long started = lastSeen;

        Session(OrbitLink link, String call, boolean video, boolean screen, boolean screenAudio, boolean screenDemand) {
            this.link = link;
            this.call = call;
            withVideo = video;
            withScreen = video && screen;
            withScreenAudio = withScreen && screenAudio;
            withScreenDemand = withScreen && screenDemand;
        }
    }

    AssistantVoice(MainActivity activity, Runnable changed, Consumer<String> failed, CallParticipantVolumes volumes) {
        this.activity = activity;
        this.changed = changed;
        this.failed = failed;
        this.volumes = volumes;
    }

    boolean active() { return current != null; }
    boolean connecting() { return current != null && !connected(); }
    boolean interrupted() { return current != null && current.interrupted; }
    boolean microphoneOpen() { return connected() && !current.muted; }
    boolean connected() { return current != null && current.connected && current.remoteConnected; }

    boolean canUseVideo() { return connected() && current.videoAllowed; }
    boolean camera() { return current != null && current.camera; }
    boolean viewing() { return current != null && current.viewing; }
    boolean changingVideo() { return current != null && current.changingVideo; }

    // Only a legacy PC omits the list. An empty list means no participant is sharing.
    Map<String, VideoSourcePicker.Feed> sources() { return canUseVideo() ? current.sources : null; }
    String watching() {
        var active = viewing() && current.sources != null ? current.sources.get(current.target) : null;
        return active == null ? null : active.label;
    }

    private boolean readSources(Session session, JSONObject reply) {
        var items = reply.optJSONArray("videoSources");
        if (items == null && session.sources == null) return false;
        var next = new LinkedHashMap<String, VideoSourcePicker.Feed>();
        for (int i = 0; session.videoAllowed && items != null && i < Math.min(items.length(), 14); i++) {
            var item = items.optJSONObject(i);
            if (item == null) continue;
            String id = item.optString("id");
            try { if (!UUID.fromString(id).toString().equalsIgnoreCase(id)) continue; }
            catch (IllegalArgumentException ex) { continue; }
            String name = item.optString("name", "Участник").replace('\n', ' ').replace('\r', ' ').trim();
            next.put(id, new VideoSourcePicker.Feed(0, item.optBoolean("screen"), name));
        }
        if (next.equals(session.sources)) return false;
        session.sources = Collections.unmodifiableMap(next);
        return true;
    }
    String bridgeId() { return current == null ? "" : current.bridge; }

    boolean canShareScreen() { return connected() && current.screenAllowed; }
    boolean sharingScreen() { return current != null && current.projection != null && current.projection.open(); }
    boolean requestingScreen() { return current != null && current.screenConsent; }
    boolean screenFlow() { return requestingScreen() || sharingScreen(); }

    void start(OrbitLink link, String call, boolean video, boolean screen, boolean screenAudio, boolean screenDemand) {
        if (current != null || closed || call.isEmpty()) return;
        var session = new Session(link, call, video, screen, screenAudio, screenDemand);
        current = session;
        try {
            var view = new WebView(activity);
            session.view = view;
            var settings = view.getSettings();
            settings.setJavaScriptEnabled(true);
            settings.setAllowFileAccess(false);
            settings.setAllowContentAccess(false);
            settings.setMixedContentMode(android.webkit.WebSettings.MIXED_CONTENT_NEVER_ALLOW);
            settings.setMediaPlaybackRequiresUserGesture(false);
            view.addJavascriptInterface(new BrowserPort(session), "OrbitPhoneVoice");
            view.setWebViewClient(new WebViewClient() {
                @Override public boolean shouldOverrideUrlLoading(WebView unused, WebResourceRequest request) {
                    return true;
                }

                @Override public WebResourceResponse shouldInterceptRequest(WebView unused, WebResourceRequest request) {
                    String url = request.getUrl().toString();
                    if ("GET".equals(request.getMethod())) {
                        switch (url) {
                            case PAGE: return asset("orbit-voice.html", "text/html");
                            case ORIGIN + "/orbit-voice.js": return asset("orbit-voice.js", "text/javascript");
                            case ORIGIN + "/orbit-voice.css": return asset("orbit-voice.css", "text/css");
                            case ORIGIN + "/voice-ice.js": return asset("voice-ice.js", "text/javascript");
                            case ORIGIN + "/call-projection.js": return asset("call-projection.js", "text/javascript");
                            default:
                                if ((ORIGIN + "/projection/frame").equals(request.getUrl().buildUpon().clearQuery().build().toString()))
                                    return ProjectionFrames.read(() -> session.screen ? session.projection : null,
                                            request.getUrl().getQueryParameter("after"));
                                if ((ORIGIN + "/projection/audio").equals(request.getUrl().buildUpon().clearQuery().build().toString()))
                                    return ProjectionFrames.readAudio(() -> session.screen ? session.projection : null,
                                            request.getUrl().getQueryParameter("after"));
                                break;
                        }
                    }
                    return blocked();
                }

                @Override public boolean onRenderProcessGone(WebView unused, android.webkit.RenderProcessGoneDetail detail) {
                    if (current == session) fail("Модуль звука телефона закрылся.");
                    return true;
                }
            });
            view.setWebChromeClient(new WebChromeClient() {
                @Override public void onPermissionRequest(PermissionRequest request) {
                    ui.post(() -> {
                        String[] resources = request.getResources();
                        String origin = request.getOrigin().toString();
                        if (current != session || (!ORIGIN.equals(origin) && !(ORIGIN + "/").equals(origin)) || resources.length != 1) {
                            request.deny();
                            return;
                        }
                        boolean mic = PermissionRequest.RESOURCE_AUDIO_CAPTURE.equals(resources[0]) &&
                                activity.checkSelfPermission(android.Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED;
                        boolean camera = session.camera && session.videoAllowed &&
                                PermissionRequest.RESOURCE_VIDEO_CAPTURE.equals(resources[0]) &&
                                activity.checkSelfPermission(android.Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED;
                        if (mic || camera) request.grant(new String[] { resources[0] });
                        else request.deny();
                    });
                }
            });
            view.setImportantForAccessibility(WebView.IMPORTANT_FOR_ACCESSIBILITY_NO);
            view.setFocusable(false);
            view.setAlpha(0f);
            ((FrameLayout) activity.getWindow().getDecorView()).addView(view, new FrameLayout.LayoutParams(1, 1));
            view.loadUrl(PAGE);
            changed.run();
            ui.postDelayed(tick, 1000);
        } catch (RuntimeException error) {
            fail("Для звука на телефоне нужен рабочий Android System WebView.");
        }
    }

    private WebResourceResponse asset(String name, String type) {
        try {
            var headers = new HashMap<String, String>();
            headers.put("Content-Security-Policy", POLICY);
            headers.put("Cache-Control", "no-store");
            headers.put("Permissions-Policy", "microphone=(self), camera=(self)");
            return new WebResourceResponse(type, "UTF-8", 200, "OK", headers, activity.getAssets().open(name));
        } catch (IOException error) { return blocked(); }
    }

    private WebResourceResponse blocked() {
        return new WebResourceResponse("text/plain", "UTF-8", 403, "Blocked", Collections.emptyMap(),
                new ByteArrayInputStream(new byte[0]));
    }

    private final class BrowserPort {
        private final Session session;
        BrowserPort(Session session) { this.session = session; }

        @JavascriptInterface public void send(String kind, String data) {
            if (kind == null || data == null || data.length() > 12000) return;
            ui.post(() -> {
                if (current != session) return;
                switch (kind) {
                    case "ready":
                        session.view.evaluateJavascript("startOrbitVoice(" + session.withVideo + "," + session.withScreen +
                                "," + session.withScreenAudio + "," + session.withScreenDemand + ")", null);
                        break;
                    case "offer":
                        if (!session.offered) open(session, data);
                        break;
                    case "connected":
                        session.interrupted = false;
                        session.connected = true;
                        changed.run();
                        break;
                    case "interrupted":
                        session.interrupted = true;
                        suspendVideo();
                        stopScreen();
                        changed.run();
                        break;
                    case "camera-error":
                        setVideo(false, session.viewing);
                        failed.accept("Камера телефона недоступна.");
                        break;
                    case "screen-error":
                        stopScreen();
                        failed.accept("Не удалось передать экран телефона.");
                        break;
                    case "capture-denied":
                        fail("Микрофон телефона недоступен.");
                        break;
                    case "failed":
                        fail("Не удалось передать звук между телефоном и ПК.");
                        break;
                    default: break;
                }
            });
        }
    }

    private void open(Session session, String offer) {
        session.offered = true;
        JSONObject levels = volumes.snapshot();
        io.execute(() -> {
            try {
                JSONObject reply = session.link.voice("voice-open", session.call, session.bridge, offer,
                        session.withVideo, false, false, session.withScreen, levels, session.withScreenAudio, session.withScreenDemand);
                ui.post(() -> {
                    if (current != session) return;
                    if (!"voice-answer".equals(reply.optString("state"))) {
                        String state = reply.optString("state");
                        if (session.withVideo && "video-denied".equals(state)) {
                            stopSession();
                            start(session.link, session.call, false, false, false, false);
                            failed.accept("Видео выключено в настройках Orbit на ПК.");
                            return;
                        }
                        if (session.withScreen && "screen-denied".equals(state)) {
                            stopSession();
                            start(session.link, session.call, true, false, false, false);
                            failed.accept("Показ экрана выключен в настройках Orbit на ПК.");
                            return;
                        }
                        fail("denied".equals(state) ? "Разреши перенос звука в настройках Orbit на ПК." :
                                "busy".equals(state) ? "Звук уже переносится на другое устройство." :
                                        "Звук этого звонка сейчас недоступен.");
                        return;
                    }
                    session.answer = true;
                    session.videoAllowed = reply.optBoolean("canUseCallVideo");
                    readSources(session, reply);
                    session.screenAllowed = reply.optBoolean("canShareCallScreen");
                    session.lastSeen = SystemClock.elapsedRealtime();
                    session.view.evaluateJavascript("answerOrbitVoice(" + JSONObject.quote(reply.optString("sdp")) +
                            "," + JSONObject.quote(session.link.host) + ")", null);
                    keep(session);
                });
            } catch (Exception error) {
                ui.post(() -> { if (current == session) fail(MainActivity.networkMessage(error)); });
            }
        });
    }

    private final Runnable tick = new Runnable() {
        @Override public void run() {
            if (current == null) return;
            long now = SystemClock.elapsedRealtime();
            if ((!connected() && now - current.started > 15000) || now - current.lastSeen > 11000) {
                fail("Не удалось удержать звук на телефоне.");
                return;
            }
            ui.postDelayed(this, 1000);
        }
    };

    void refreshVolumes() {
        if (current != null && current.nextKeep != null) {
            ui.removeCallbacks(current.nextKeep);
            ui.postDelayed(current.nextKeep, 120);
        }
    }

    private void keep(Session session) {
        if (current != session || !session.answer) return;
        session.nextKeep = null;
        int revision = session.videoRevision;
        int stopped = session.stoppedProjection;
        int volumeRevision = volumes.revision();
        JSONObject levels = volumes.snapshot();
        io.execute(() -> {
            JSONObject reply;
            try { reply = session.link.voice("voice-keep", session.call, session.bridge, null, false, false, false, false, levels); }
            catch (Exception error) { reply = null; }
            final var response = reply;
            ui.post(() -> {
                if (current != session) return;
                if (response != null) {
                    if (!"voice".equals(response.optString("state"))) {
                        fail("Звук возвращён на ПК.");
                        return;
                    }
                    session.lastSeen = SystemClock.elapsedRealtime();
                    boolean wasConnected = connected();
                    session.remoteConnected = response.optBoolean("voiceConnected");
                    boolean listChanged = revision == session.videoRevision && !session.changingVideo && readSources(session, response);
                    if (!response.optBoolean("canUseCallVideo") && session.videoAllowed) {
                        session.videoAllowed = false;
                        session.sources = Collections.emptyMap();
                        session.videoRevision++;
                        session.changingVideo = false;
                        session.screenAllowed = false;
                        releaseProjection(session);
                        applyVideo(session, false, false);
                        changed.run();
                    } else if (session.videoAllowed && revision == session.videoRevision && !session.changingVideo &&
                            (session.camera != (session.requestedCamera && response.optBoolean("camera")) ||
                                    session.viewing != (session.requestedViewing && response.optBoolean("viewing")) ||
                                    session.screen != response.optBoolean("screen") || session.screenAllowed != response.optBoolean("canShareCallScreen"))) {
                        session.screenAllowed = response.optBoolean("canShareCallScreen");
                        if (!session.screenAllowed || session.screen && !response.optBoolean("screen")) releaseProjection(session);
                        applyVideo(session, response.optBoolean("camera"), response.optBoolean("viewing"));
                        changed.run();
                    } else if (wasConnected != connected() || listChanged) changed.run();
                    // A missed close reply must not keep a demo or camera running behind a closed panel.
                    if (revision == session.videoRevision && !session.changingVideo && canUseVideo() &&
                            (!session.requestedViewing && response.optBoolean("viewing") ||
                             !session.requestedCamera && response.optBoolean("camera"))) {
                        setVideo(session.requestedCamera, session.requestedViewing);
                    }
                    // Control and WebRTC can recover independently. Only retry an OFF
                    // for the same finished projection, never for a new consent.
                    if (stopped > 0 && stopped == session.stoppedProjection && session.projection == null &&
                            response.optBoolean("screen")) sendScreenStop(session, stopped);
                }
                session.nextKeep = () -> keep(session);
                ui.postDelayed(session.nextKeep, volumeRevision == volumes.revision() ? 2100 : 120);
            });
        });
    }

    void bindVideo(FrameLayout slot) {
        if (current == null || current.view == null) return;
        WebView view = current.view;
        FrameLayout host = slot == null ? (FrameLayout) activity.getWindow().getDecorView() : slot;
        if (view.getParent() == host) return;
        if (view.getParent() instanceof ViewGroup) ((ViewGroup) view.getParent()).removeView(view);
        view.setAlpha(slot == null ? 0f : 1f);
        int size = slot == null ? 1 : FrameLayout.LayoutParams.MATCH_PARENT;
        host.addView(view, new FrameLayout.LayoutParams(size, size));
    }

    void requestScreen() {
        var session = current;
        if (!canShareScreen() || screenFlow()) return;
        session.screenConsent = true;
        int revision = ++session.screenRevision;
        changed.run();
        activity.requestCallScreen(session.withScreenAudio, (data, withAudio) -> {
            if (current != session || revision != session.screenRevision) return;
            session.screenConsent = false;
            if (data == null || !session.screenAllowed) { changed.run(); return; }
            startScreen(session, data, withAudio, revision);
        });
    }

    private void startScreen(Session session, Intent consent, boolean withAudio, int revision) {
        session.projection = ScreenProjectionService.start(activity, Activity.RESULT_OK, consent, withAudio, () -> {
            if (current == session && revision == session.screenRevision) stopScreen();
        });
        if (session.projection == null) {
            failed.accept("Не удалось открыть захват экрана Android.");
            return;
        }
        session.projectionSequence = revision;
        session.stoppedProjection = 0;
        changed.run();
        io.execute(() -> {
            JSONObject reply;
            try { reply = session.link.screenControl(session.call, session.bridge, revision, true); }
            catch (Exception error) { reply = null; }
            var response = reply;
            ui.post(() -> {
                if (current != session || revision != session.screenRevision) return;
                if (response != null && "voice".equals(response.optString("state")) && response.optBoolean("screen") &&
                        session.projection != null && session.projection.open()) {
                    session.screen = true;
                    session.view.evaluateJavascript("screenOrbitVoice(true," + withAudio + ")", null);
                    changed.run();
                } else {
                    stopScreen();
                    failed.accept("Показ экрана не запустился. Проверь разрешение на ПК.");
                }
            });
        });
    }

    void stopScreen() {
        var session = current;
        if (session == null || !session.screen && !session.screenConsent && session.projection == null) return;
        int sequence = session.projectionSequence;
        releaseProjection(session);
        if (sequence > 0) {
            session.stoppedProjection = sequence;
            sendScreenStop(session, sequence);
        }
        changed.run();
    }

    private void sendScreenStop(Session session, int sequence) {
        io.execute(() -> {
            try { session.link.screenControl(session.call, session.bridge, sequence, false); }
            catch (Exception ignored) { }
        });
    }

    private void releaseProjection(Session session) {
        session.screenRevision++;
        session.screenConsent = false;
        session.projectionSequence = 0;
        if (session.screen) {
            session.screen = false;
            session.view.evaluateJavascript("screenOrbitVoice(false)", null);
        }
        var projection = session.projection;
        session.projection = null;
        if (projection != null) projection.stop();
    }

    void startCamera(boolean rear) {
        if (!canUseVideo()) return;
        current.rearCamera = rear;
        setVideo(true, viewing());
    }

    void setVideo(boolean camera, boolean viewing) {
        setVideo(camera, viewing, viewing && current != null ? current.target : null);
    }

    void selectSource(String target) {
        if (target != null && sources() != null && sources().containsKey(target) && !changingVideo())
            setVideo(camera(), true, target);
    }

    private void setVideo(boolean camera, boolean viewing, String target) {
        Session session = current;
        if (session == null || !canUseVideo()) return;
        if (viewing && session.sources != null && !session.sources.containsKey(target)) return;
        boolean switching = session.viewing && viewing && !java.util.Objects.equals(session.target, target);
        if (switching) session.view.evaluateJavascript("watchOrbitVideo(false)", null);
        session.target = target;
        session.requestedCamera = camera;
        session.requestedViewing = viewing;
        int revision = ++session.videoRevision;
        session.changingVideo = true;
        // A stop tap releases local capture before the network response.
        if (!camera || !viewing) applyVideo(session, session.camera && camera, session.viewing && viewing);
        changed.run();
        io.execute(() -> {
            JSONObject reply;
            try { reply = session.link.selectVideo(session.call, session.bridge, camera, viewing, target); }
            catch (Exception error) { reply = null; }
            final var response = reply;
            ui.post(() -> {
                if (current != session || revision != session.videoRevision) return;
                session.changingVideo = false;
                if (response != null && "voice".equals(response.optString("state"))) {
                    session.videoAllowed = response.optBoolean("canUseCallVideo");
                    readSources(session, response);
                    session.screenAllowed = response.optBoolean("canShareCallScreen");
                    if (!session.screenAllowed) releaseProjection(session);
                    applyVideo(session, response.optBoolean("camera"), response.optBoolean("viewing"));
                    if (switching && session.viewing) session.view.evaluateJavascript("watchOrbitVideo(true)", null);
                    changed.run();
                } else {
                    session.requestedCamera = session.requestedViewing = false;
                    if (response != null && "video-denied".equals(response.optString("state"))) session.videoAllowed = false;
                    if (response != null && "screen-denied".equals(response.optString("state"))) session.screenAllowed = false;
                    applyVideo(session, false, false);
                    failed.accept(response == null ? "ПК не ответил на команду видео." : "Видео этого звонка недоступно.");
                }
            });
        });
    }

    void suspendVideo() {
        var session = current;
        if (session == null) return;
        if (session.camera || session.viewing || session.requestedCamera || session.requestedViewing) {
            if (canUseVideo()) setVideo(false, false);
            else {
                session.requestedCamera = session.requestedViewing = false;
                applyVideo(session, false, false);
            }
        }
    }

    private void applyVideo(Session session, boolean camera, boolean viewing) {
        camera &= session.requestedCamera;
        viewing &= session.requestedViewing;
        if (session.camera != camera) {
            session.camera = camera;
            session.view.evaluateJavascript("cameraOrbitVoice(" + camera + "," + session.rearCamera + ")", null);
        }
        if (session.viewing != viewing) {
            session.viewing = viewing;
            session.view.evaluateJavascript("watchOrbitVideo(" + viewing + ")", null);
        }
        if (!viewing && !session.changingVideo) {
            session.target = null;
            session.requestedViewing = false;
        }
    }

    void setCall(String id, boolean muted) {
        var session = current;
        if (session == null) return;
        if (!session.call.equals(id)) { stop(); return; }
        if (!connected() || session.muted == muted) return;
        session.muted = muted;
        session.view.evaluateJavascript("muteOrbitVoice(" + muted + ")", null);
    }

    private void fail(String message) {
        stop();
        failed.accept(message);
    }

    void stop() {
        if (!active()) return;
        stopSession();
        changed.run();
    }

    private void stopSession() {
        var session = current;
        current = null;
        session.screen = false;
        releaseProjection(session);
        ui.removeCallbacks(tick);
        if (session.nextKeep != null) ui.removeCallbacks(session.nextKeep);
        if (session.view != null) {
            session.view.removeJavascriptInterface("OrbitPhoneVoice");
            if (session.view.getParent() instanceof android.view.ViewGroup)
                ((android.view.ViewGroup) session.view.getParent()).removeView(session.view);
            session.view.stopLoading();
            session.view.destroy();
        }
        if (session.offered && !closed) io.execute(() -> {
            try { session.link.voice("voice-close", session.call, session.bridge, null, false, false, false, false); }
            catch (Exception ignored) { }
        });
    }

    void close() {
        stop();
        closed = true;
        ui.removeCallbacksAndMessages(null);
        io.shutdown();
    }
}
