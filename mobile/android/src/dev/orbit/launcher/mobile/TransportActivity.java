package dev.orbit.launcher.mobile;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.res.Configuration;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Typeface;
import android.net.Uri;
import android.net.VpnService;
import android.os.Bundle;
import android.view.Gravity;
import android.view.View;
import android.view.WindowManager;
import android.webkit.ConsoleMessage;
import android.webkit.JsResult;
import android.webkit.PermissionRequest;
import android.webkit.RenderProcessGoneDetail;
import android.webkit.ValueCallback;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;

import java.io.ByteArrayInputStream;
import java.io.DataInputStream;
import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

import lab.orbit.net.Lab;

/** Separate from the paired PC, LAN messenger and their persistent identities. */
public final class TransportActivity extends Activity {
    private static final int MEDIA = 611, VPN = 612;
    private static final int BACKGROUND = 0xff101822;
    private static final ExecutorService core = Executors.newSingleThreadExecutor();
    private LinearLayout surface;
    private TextView status;
    private WebView page;
    private String root;
    private TransportExport files;
    private PermissionRequest media;
    private TransportVpnService.Peer waiting;
    private AlertDialog prompt;
    private boolean started, asking, destroyed, released;

    static boolean available(Context context) {
        return new File(context.getApplicationInfo().nativeLibraryDir, "liborbit.so").isFile();
    }

    private int dp(int size) { return Math.round(size * getResources().getDisplayMetrics().density); }
    private TextView label(String text, int color, int size) {
        var view = new TextView(this);
        view.setText(text);
        view.setTextColor(color);
        view.setTextSize(size);
        view.setGravity(Gravity.CENTER);
        view.setPadding(dp(10), 0, dp(10), 0);
        return view;
    }

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        getWindow().setStatusBarColor(BACKGROUND);
        getWindow().setNavigationBarColor(BACKGROUND);
        surface = new LinearLayout(this);
        surface.setBackgroundColor(BACKGROUND);
        surface.setOrientation(LinearLayout.VERTICAL);
        var top = new LinearLayout(this);
        var back = label("‹  Orbit", MainActivity.MINT, 16);
        back.setContentDescription("Вернуться в Orbit");
        back.setFocusable(true);
        back.setOnClickListener(v -> leave());
        var heading = label("Прямая связь", MainActivity.PAPER, 16);
        heading.setTypeface(Typeface.DEFAULT_BOLD);
        heading.setSingleLine(true);
        heading.setAutoSizeTextTypeUniformWithConfiguration(11, 16, 1, android.util.TypedValue.COMPLEX_UNIT_SP);
        top.addView(back, new LinearLayout.LayoutParams(dp(85), -1));
        top.addView(heading, new LinearLayout.LayoutParams(0, -1, 1));
        top.addView(new View(this), new LinearLayout.LayoutParams(dp(85), -1));
        surface.addView(top, new LinearLayout.LayoutParams(-1, dp(46)));
        status = label("Открываем прямую связь…", MainActivity.MUTED, 15);
        surface.addView(status, new LinearLayout.LayoutParams(-1, 0, 1));
        setContentView(surface);
        if (!available(this)) { fail(); return; }
        String directory = getDir("transport", MODE_PRIVATE).getAbsolutePath();
        core.execute(() -> {
            try {
                try (var asset = new DataInputStream(getAssets().open("direct-photo.js"))) {
                    var bytes = new byte[asset.available()];
                    asset.readFully(bytes);
                    photoBridge = new String(bytes, StandardCharsets.UTF_8);
                }
                String location = Lab.start(directory);
                runOnUiThread(() -> attach(location));
            } catch (LinkageError | RuntimeException | IOException unavailable) { runOnUiThread(this::fail); }
        });
    }

    private void attach(String location) {
        if (destroyed || isFinishing()) return;
        if (location == null || !location.matches("http://127\\.0\\.0\\.1:[1-9][0-9]{0,4}/[A-Za-z0-9_-]{20,128}/") ||
                Uri.parse(location).getPort() > 65535) { fail(); return; }
        root = location;
        try {
            page = new WebView(this);
            page.setBackgroundColor(BACKGROUND);
            page.setSaveEnabled(false);
            page.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO_EXCLUDE_DESCENDANTS);
            var settings = page.getSettings();
            settings.setJavaScriptEnabled(true);
            settings.setJavaScriptCanOpenWindowsAutomatically(false);
            settings.setAllowFileAccess(false);
            // Only the system file picker can grant a single content URI.
            settings.setAllowContentAccess(true);
            settings.setDomStorageEnabled(false);
            settings.setSaveFormData(false);
            settings.setCacheMode(WebSettings.LOAD_NO_CACHE);
            settings.setGeolocationEnabled(false);
            settings.setMediaPlaybackRequiresUserGesture(false);
            page.setWebViewClient(new LocalPage(root));
            page.setWebChromeClient(new Controls());
            files = new TransportExport(this);
            page.addJavascriptInterface(files, "OrbitExport");
            surface.addView(page, new LinearLayout.LayoutParams(-1, 0, 1));
            status.setVisibility(View.GONE);
            page.loadUrl(root);
        } catch (RuntimeException | LinkageError unavailable) { fail(); }
    }

    private String photoBridge;

    void photoScript(String call, ValueCallback<String> result) {
        if (visible()) page.evaluateJavascript("window.OrbitDirectPhoto?." + call, result);
        else if (result != null) result.onReceiveValue("false");
    }

    private final class LocalPage extends WebViewClient {
        private final String base;
        LocalPage(String base) { this.base = base; }

        @Override public void onPageFinished(WebView view, String url) {
            if (page == view && base.equals(url) && base.equals(view.getUrl()))
                view.evaluateJavascript(photoBridge, null);
        }

        @Override public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
            return !request.isForMainFrame() || !base.equals(request.getUrl().toString());
        }

        @Override public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest request) {
            String url = request.getUrl().toString();
            if (url.startsWith(base)) {
                String action = url.substring(base.length());
                boolean read = "GET".equals(request.getMethod());
                boolean post = "POST".equals(request.getMethod());
                if (request.isForMainFrame() && read && action.isEmpty()) return null;
                if (!request.isForMainFrame() && (read && ("state".equals(action) || "exchange".equals(action) || "licenses".equals(action)) ||
                        post && ("command".equals(action) || "bulk".equals(action)) || (read || post) &&
                        ("extensions".equals(action) || "network".equals(action)))) return null;
            }
            return new WebResourceResponse("text/plain", "utf-8", 403, "Blocked", Collections.emptyMap(),
                    new ByteArrayInputStream(new byte[0]));
        }

        @Override public void onReceivedError(WebView view, WebResourceRequest request, WebResourceError error) {
            if (request.isForMainFrame()) fail();
        }
        @Override public boolean onRenderProcessGone(WebView view, RenderProcessGoneDetail detail) {
            if (page == view) fail();
            return true;
        }
    }

    private final class Controls extends WebChromeClient {
        @Override public boolean onConsoleMessage(ConsoleMessage message) { return true; }
        @Override public void onPermissionRequest(PermissionRequest request) { requestMedia(request); }
        @Override public void onPermissionRequestCanceled(PermissionRequest request) {
            if (request != media) return;
            media = null;
            if (prompt != null) prompt.dismiss();
        }
        @Override public boolean onShowFileChooser(WebView view, ValueCallback<Uri[]> reply, FileChooserParams params) {
            if (files == null) reply.onReceiveValue(null);
            else files.choose(reply, params);
            return true;
        }
        @Override public boolean onJsConfirm(WebView view, String url, String message, JsResult result) {
            if (!visible() || !root.equals(url) || message == null || message.length() > 1200) result.cancel();
            else confirm(message, "Продолжить", result::confirm, result::cancel);
            return true;
        }
    }

    boolean visible() {
        return started && !destroyed && !isFinishing() && page != null && root.equals(page.getUrl());
    }
    void notice(String message) {
        if (!destroyed) Toast.makeText(this, message, Toast.LENGTH_SHORT).show();
    }

    void confirm(String message, String action, Runnable accepted, Runnable cancelled) {
        if (!visible() || prompt != null || asking || waiting != null) { cancelled.run(); return; }
        var dialog = new AlertDialog.Builder(this).setTitle("Прямая связь").setMessage(message)
                .setPositiveButton(action, (d, which) -> {
                    if (visible()) accepted.run(); else cancelled.run();
                }).setNegativeButton("Отмена", (d, which) -> cancelled.run())
                .setOnCancelListener(d -> cancelled.run()).create();
        dialog.setOnDismissListener(d -> { if (prompt == d) prompt = null; });
        prompt = dialog;
        dialog.show();
    }

    private boolean sameOrigin(PermissionRequest request) {
        if (!visible()) return false;
        Uri origin = request.getOrigin();
        return origin != null && "http".equals(origin.getScheme()) && "127.0.0.1".equals(origin.getHost()) &&
                origin.getPort() == Uri.parse(root).getPort();
    }

    private void requestMedia(PermissionRequest request) {
        if (!sameOrigin(request) || media != null || request.getResources().length == 0) { request.deny(); return; }
        var permissions = new ArrayList<String>();
        for (String resource : request.getResources()) {
            if (PermissionRequest.RESOURCE_AUDIO_CAPTURE.equals(resource)) permissions.add(Manifest.permission.RECORD_AUDIO);
            else if (PermissionRequest.RESOURCE_VIDEO_CAPTURE.equals(resource)) permissions.add(Manifest.permission.CAMERA);
            else { request.deny(); return; }
        }
        String devices = permissions.size() == 2 ? "камеру и микрофон" :
                permissions.contains(Manifest.permission.CAMERA) ? "камеру" : "микрофон";
        media = request;
        String purpose = permissions.contains(Manifest.permission.CAMERA)
                ? " для этого звонка? При выходе с экрана звонок завершится."
                : " для звонка или голосового сообщения? При выходе с экрана микрофон отключится.";
        confirm("Включить " + devices + purpose, "Включить", () -> {
            if (media != request) return;
            permissions.removeIf(p -> checkSelfPermission(p) == PackageManager.PERMISSION_GRANTED);
            if (permissions.isEmpty()) finishMedia(true);
            else {
                asking = true;
                try { requestPermissions(permissions.toArray(new String[0]), MEDIA); }
                catch (RuntimeException unavailable) { asking = false; finishMedia(false); }
            }
        }, () -> { if (media == request) finishMedia(false); });
    }

    private void finishMedia(boolean allowed) {
        var request = media;
        media = null;
        if (request == null) return;
        if (allowed && sameOrigin(request)) request.grant(request.getResources()); else request.deny();
    }

    @Override public void onRequestPermissionsResult(int code, String[] names, int[] results) {
        super.onRequestPermissionsResult(code, names, results);
        if (code == TransportPhoto.CAMERA && files != null) {
            files.permission(results.length == 1 && results[0] == PackageManager.PERMISSION_GRANTED);
            return;
        }
        if (code != MEDIA) return;
        asking = false;
        boolean granted = results.length > 0 && results.length == names.length;
        for (int result : results) granted &= result == PackageManager.PERMISSION_GRANTED;
        finishMedia(granted);
    }

    void connect(String session) {
        if (!visible()) return;
        var peer = TransportVpnService.Peer.ready(session);
        if (peer == null) { notice("Сначала подтвердите игровую сеть на обоих устройствах."); return; }
        confirm("Подключить игровую сеть с собеседником? Разрешён только адрес " + peer.remote +
                ". Другие адреса через Orbit не пойдут. Android может отключить предыдущий VPN.", "Подключить", () -> {
            if (!peer.matches()) { notice("Подключение изменилось. Повторите выбор."); return; }
            try {
                Intent consent = VpnService.prepare(this);
                if (consent == null) TransportVpnService.start(this, peer);
                else {
                    waiting = peer;
                    startActivityForResult(consent, VPN);
                }
            } catch (RuntimeException unavailable) { waiting = null; notice("Android не разрешил игровую сеть."); }
        }, () -> {});
    }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (request == VPN) {
            var peer = waiting;
            waiting = null;
            if (result == RESULT_OK && peer != null && visible() && peer.matches()) TransportVpnService.start(this, peer);
            else notice("Игровая сеть не подключена.");
        } else if (files != null) files.result(request, result, data);
    }

    private void leave() {
        if (!visible()) { finish(); return; }
        confirm("Вернуться в Orbit? Звонок и игровая сеть завершатся. Локальные чаты останутся на телефоне.",
                "Вернуться", this::finish, () -> {});
    }
    @Override public void onBackPressed() { leave(); }

    @Override protected void onStart() { super.onStart(); started = true; }

    @Override protected void onResume() {
        super.onResume();
        if (page != null) page.onResume();
        if (visible()) page.evaluateJavascript("window.OrbitTransport?.refresh?.()", null);
    }

    @Override public void onConfigurationChanged(Configuration config) {
        super.onConfigurationChanged(config);
        if (files != null) files.resize();
    }

    @Override protected void onStop() {
        if (files != null) files.background();
        if (page != null && root.equals(page.getUrl())) page.evaluateJavascript("if(window.OrbitTransport?.background) window.OrbitTransport.background();" +
                " else window.OrbitCall?.background?.()", null);
        started = false;
        if (prompt != null) prompt.cancel();
        finishMedia(false);
        if (page != null) page.onPause();
        super.onStop();
    }

    private void fail() {
        if (destroyed) return;
        disposePage();
        releaseTransport();
        status.setVisibility(View.VISIBLE);
        status.setText("Прямая связь сейчас недоступна. Вернитесь в Orbit и попробуйте ещё раз.");
    }

    private void disposePage() {
        if (page == null) return;
        if (prompt != null) prompt.cancel();
        finishMedia(false);
        if (files != null) files.close();
        files = null;
        var old = page;
        page = null;
        surface.removeView(old);
        old.removeJavascriptInterface("OrbitExport");
        old.destroy();
    }

    private void releaseTransport() {
        if (released) return;
        released = true;
        waiting = null;
        TransportVpnService.end(this);
        core.execute(() -> {
            try { Lab.stopLab(); }
            catch (LinkageError | RuntimeException ignored) { }
        });
    }

    @Override protected void onDestroy() {
        destroyed = true;
        disposePage();
        if (!isChangingConfigurations()) releaseTransport();
        super.onDestroy();
    }
}
