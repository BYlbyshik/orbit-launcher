package dev.orbit.launcher.mobile;

import android.Manifest;
import android.app.Activity;
import android.content.Context;
import android.content.res.Configuration;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.net.VpnService;
import android.view.Gravity;
import android.view.View;
import android.view.WindowManager;
import android.webkit.ConsoleMessage;
import android.webkit.JsResult;
import android.webkit.JavascriptInterface;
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
import java.util.regex.Pattern;

import org.json.JSONObject;

import lab.orbit.net.Lab;

/** Shared, navigation-locked WebView. Picker and permission results are routed
 * through its owner, so no URI, projection or grant can move to another chat. */
class TransportController extends android.content.ContextWrapper {
    final Activity activity;
    private final boolean grouped;
    final OrbitChatPeers member;
    private final String memberTicket;
    private boolean ready;

    TransportController(Activity activity, OrbitChatPeers member) {
        super(activity);
        this.activity = activity;
        this.member = member;
        grouped = member != null;
        memberTicket = grouped ? member.session : "";
    }

    boolean isFinishing() { return activity.isFinishing() || activity.isDestroyed(); }
    void runOnUiThread(Runnable task) { activity.runOnUiThread(task); }
    void startActivityForResult(Intent intent, int code) { activity.startActivityForResult(intent, code); }
    void requestPermissions(String[] names, int code) { activity.requestPermissions(names, code); }
    void finish() { if (!grouped) activity.finish(); }

    String verifiedMemberTicket() {
        var group = NetworkSession.current();
        return grouped && group != null && member.room.equals(group.state().optString("Room")) &&
                group.hasPeer(member.profile, member.peer, memberTicket, true) ? memberTicket : "";
    }
    String bulkInfo() { return grouped ? Lab.groupPeerBulkInfo(memberTicket) : Lab.bulkInfo(); }

    private static final int MEDIA = 611, VPN = 612;
    private MobileAppearance look;
    private static java.lang.ref.WeakReference<TransportController> direct = new java.lang.ref.WeakReference<>(null);
    private static final String CONTACT = "orbit.contact.id";
    private LanContact contact;
    private ContactCoordinator coordinator;
    private String verifiedSession = "", reportedSession = "";
    private boolean querying;
    private final Runnable monitor = () -> contactRequest(false);
    LinearLayout surface;
    private TextView status;
    private WebView page;
    private String root;
    private TransportExport files;
    private GroupProjection projection;
    private Intent screenConsent;
    private int screenResult;
    private boolean screenPending;
    private PermissionRequest media;
    private TransportVpnService.Peer waiting;
    private OrbitSheet prompt;
    private boolean started, asking, destroyed, released;

    static boolean available(Context context) {
        return new File(context.getApplicationInfo().nativeLibraryDir, "liborbit.so").isFile();
    }

    static void openContact(MainActivity host, String id) {
        var book = NetworkDiscovery.contacts();
        if (book == null || !book.coordinator.approved(book.savedContact(id)) || !host.canOpenContact()) return;
        var current = direct.get();
        if (current != null && !current.destroyed && !current.isFinishing() && !current.released) {
            if (current.contact != null && id.equals(current.contact.id) && current.coordinator.current(current.contact)) host.openDirect();
            else new OrbitSheet.Builder(host).setTitle("Открыто другое подключение")
                    .setMessage("Сначала заверши текущее прямое соединение. Если остался экран приглашения, закрой его кнопкой «Назад».")
                    .setPositiveButton("Открыть", (d, b) -> host.openDirect()).setNegativeButton("Отмена", null).show();
            return;
        }
        try {
            host.startActivity(new Intent(host, TransportActivity.class).putExtra(CONTACT, id)
                    .addFlags(Intent.FLAG_ACTIVITY_REORDER_TO_FRONT));
        } catch (RuntimeException unavailable) {
            Toast.makeText(host, "Не удалось открыть подключение.", Toast.LENGTH_SHORT).show();
        }
    }

    static void checkPin() {
        var current = direct.get();
        if (current != null && current.contact != null && !current.coordinator.current(current.contact))
            revoke(current.contact.id);
    }

    static void revoke(String id) {
        var current = direct.get();
        if (current != null && current.contact != null && current.contact.id.equals(id)) {
            current.detachDirectory();
            current.releaseTransport();
            current.finish();
        }
    }

    private int dp(int size) { return Math.round(size * getResources().getDisplayMetrics().density); }
    private TextView label(String text, int color, int size) {
        var view = new TextView(activity);
        view.setText(text);
        view.setTextColor(color);
        view.setTextSize(size);
        view.setGravity(Gravity.CENTER);
        view.setPadding(dp(10), 0, dp(10), 0);
        return view;
    }

    void initialize(LinearLayout slot) {
        look = MobileConnections.theme(activity);
        surface = new LinearLayout(activity);
        surface.setBackgroundColor(look.background);
        surface.setOrientation(LinearLayout.VERTICAL);
        if (!grouped) {
            activity.getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
            MobileConnections.systemBars(activity, look);
            surface.addView(MobileConnections.header(activity, this::leave), -1, -2);
        }
        status = label("Подключаемся…", look.headerMuted(), 15);
        surface.addView(status, new LinearLayout.LayoutParams(-1, 0, 1));
        if (grouped) slot.addView(surface, new LinearLayout.LayoutParams(-1, dp(58)));
        else activity.setContentView(surface);
        if (!available(activity)) { fail(); return; }
        final String directory;
        if (grouped) {
            var group = NetworkSession.current();
            directory = verifiedMemberTicket().isEmpty() ? null : group.mediaDirectory(member.profile, member.peer, memberTicket);
            if (directory == null) { fail(); return; }
        } else {
            if (activity.getIntent().hasExtra(CONTACT)) {
                var book = NetworkDiscovery.contacts();
                if (book == null || !book.coordinator.approved(contact = book.savedContact(activity.getIntent().getStringExtra(CONTACT)))) {
                    released = true;
                    notice("Открой подключение из чата с подтверждённым контактом.");
                    finish();
                    return;
                }
                coordinator = book.coordinator;
            }
            direct = new java.lang.ref.WeakReference<>(this);
            directory = getDir("transport", MODE_PRIVATE).getAbsolutePath();
        }
        TransportActivity.core.execute(() -> {
            try {
                String styles = asset("direct-theme.css") + "\n" + asset("direct-mobile.css");
                baseStyle = "(()=>{const style=document.createElement('style');style.textContent=" +
                        JSONObject.quote(styles) + ";document.head.append(style)})();\n";
                scripts = (grouped ? "document.documentElement.dataset.orbitGroup='true';document.documentElement.dataset.orbitInline='true';\n" + asset("call-projection.js") + "\n" : "") +
                        asset("direct-mobile.js") + "\n" + asset("direct-photo.js");
                String location = grouped ? Lab.groupPeerOpen(directory, memberTicket) : Lab.start(directory);
                if (!grouped) TransportActivity.panelRoot = location;
                runOnUiThread(() -> attach(location));
            } catch (LinkageError | RuntimeException | IOException unavailable) { runOnUiThread(this::fail); }
        });
    }

    private void attach(String location) {
        if (destroyed || isFinishing()) return;
        if (!ContactApi.validRoot(location)) { fail(); return; }
        root = location;
        try {
            page = new WebView(activity);
            page.setBackgroundColor(look.background);
            page.setAlpha(0f);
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
            if (grouped) {
                projection = new GroupProjection(this, page);
                page.addJavascriptInterface(projection, "OrbitProjection");
            }
            page.addJavascriptInterface(new DirectDirectory(page), "OrbitMobileDirectory");
            surface.addView(page, new LinearLayout.LayoutParams(-1, 0, 1));
            if (contact == null) status.setVisibility(View.GONE);
            else {
                page.setVisibility(View.GONE);
                status.setText("Подключаемся к " + contact.displayName() + "…");
                contactRequest(true);
            }
            page.loadUrl(root);
        } catch (RuntimeException | LinkageError unavailable) { fail(); }
    }

    private void contactRequest(boolean connect) {
        if (contact == null || page == null || querying || destroyed || released || isFinishing()) return;
        if (!coordinator.current(contact)) { revoke(contact.id); return; }
        querying = true;
        status.removeCallbacks(monitor);
        TransportActivity.core.execute(() -> {
            try {
                var result = connect ? coordinator.connect(root, contact)
                        : ContactApi.request(root, "status", new JSONObject());
                runOnUiThread(() -> contactResult(result));
            } catch (Exception | LinkageError error) { runOnUiThread(() -> contactResult(null)); }
        });
    }

    private void contactResult(JSONObject result) {
        querying = false;
        if (page == null || destroyed || released || isFinishing()) return;
        if (!coordinator.current(contact)) { revoke(contact.id); return; }
        if (result == null || !result.optBoolean("OK")) {
            String error = result == null ? "" : result.optString("Detail");
            fail();
            if (!error.isEmpty()) status.setText(error);
            return;
        }
        String phase = result.optString("Phase");
        if ("off".equals(phase)) { finish(); return; }
        if (!contact.id.equals(result.optString("Peer"))) { fail(); return; }
        String verified = "online".equals(phase) ? result.optString("Session") : "";
        boolean online = SESSION.matcher(verified).matches();
        verifiedSession = online ? verified : "";
        page.setVisibility(online ? View.VISIBLE : View.GONE);
        status.setVisibility(online ? View.GONE : View.VISIBLE);
        if (online) {
            if (verified.equals(reportedSession) && !verified.equals(directSession)) bindDirectory(page, verified);
            if (visible() && directSession.isEmpty()) page.evaluateJavascript("window.OrbitTransport?.refresh?.()", null);
        } else {
            if (!directSession.isEmpty()) detachDirectory();
            status.setText(contact.displayName() + "\n\n" + result.optString("Detail") +
                    "\n\nДобавьте коды друг друга и откройте контакт на обоих устройствах.\n\nНазад · отменить подключение");
        }
        if (started && (!online || !verified.equals(directSession))) status.postDelayed(monitor, 1200);
    }

    private String baseStyle, scripts;
    private String directSession = "";
    private static final Pattern SESSION = Pattern.compile("[0-9a-f]{24}");
    private static final Pattern PAYLOAD = Pattern.compile("[0-9a-zA-Z_-]{1,43000}");

    private String asset(String name) throws IOException {
        try (var input = new DataInputStream(getAssets().open(name))) {
            var bytes = new byte[input.available()];
            input.readFully(bytes);
            return new String(bytes, StandardCharsets.UTF_8);
        }
    }

    // Apply just the colors on return, keeping the same WebView, drafts and calls.
    private String paletteScript() {
        boolean dark = look.panelText() == MainActivity.PAPER || look.panelText() == android.graphics.Color.WHITE;
        return "(()=>{const root=document.documentElement;root.dataset.orbit='" + (dark ? "dark" : "light") +
                "';root.style.colorScheme=root.dataset.orbit;const id='orbit-mobile-palette';" +
                "const style=document.getElementById(id)||document.createElement('style');style.id=id;" +
                "style.textContent=" + JSONObject.quote(palette()) + ";document.head.append(style)})();\n";
    }

    private String palette() {
        int accent = look.accentOn(look.surface);
        return "\n:root[data-orbit]{--bg:" + MobileAppearance.hex(look.background) +
                ";--surface:" + MobileAppearance.hex(look.surface) +
                ";--inset:" + MobileAppearance.hex(MobileAppearance.blend(look.background, look.surface, .3)) +
                ";--text:" + MobileAppearance.hex(look.panelText()) +
                ";--muted:" + MobileAppearance.hex(look.panelMuted()) +
                ";--control:" + MobileAppearance.hex(MobileAppearance.blend(look.surface, accent, .10)) +
                ";--accent:" + MobileAppearance.hex(accent) +
                ";--ink:" + MobileAppearance.hex(MobileAppearance.textOn(accent)) +
                ";--edge:" + MobileAppearance.hex(look.panelMuted()) +
                ";--danger:" + (look.panelText()==MainActivity.PAPER || look.panelText()==android.graphics.Color.WHITE ?
                "#ffa0aa" : "#8a1530") + "}";
    }

    private void bindDirectory(WebView owner, String id) {
        detachDirectory();
        directSession = id;
        if (contact == null) OrbitChatPeers.connect(id);
        else OrbitChatPeers.identify(id, contact);
        NetworkDiscovery.directReady(this, id, data -> {
            if (destroyed || isFinishing() || owner != page || !root.equals(owner.getUrl())
                    || !directSession.equals(id) || !payload(data)) return false;
            owner.evaluateJavascript("window.OrbitMobilePanel?.send('" + id + "','" + data + "')", null);
            return true;
        });
    }

    private void detachDirectory() {
        if (directSession.isEmpty()) return;
        OrbitChatPeers.disconnect(directSession);
        directSession = "";
        NetworkDiscovery.directClosed(this);
    }

    private static boolean payload(String value) {
        return value != null && value.length() <= 43000 && PAYLOAD.matcher(value).matches();
    }

    // Keep an authenticated session available while the user is in Networks.
    // Network announcements never grant microphone, camera, or VPN permissions.
    private final class DirectDirectory {
        private final WebView owner;
        DirectDirectory(WebView owner) { this.owner = owner; }

        private boolean current() {
            return !destroyed && !isFinishing() && owner == page && root.equals(owner.getUrl());
        }

        @JavascriptInterface public void session(String id) {
            if (id == null || !id.isEmpty() && !SESSION.matcher(id).matches()) return;
            runOnUiThread(() -> {
                if (grouped || !current() || reportedSession.equals(id)) return;
                reportedSession = id;
                detachDirectory();
                if (!id.isEmpty() && (contact == null || id.equals(verifiedSession))) bindDirectory(owner, id);
                else if (contact != null) contactRequest(false);
            });
        }

        @JavascriptInterface public void unread(String id, int count) {
            if (id == null || !SESSION.matcher(id).matches() || count < 0 || count > 100) return;
            runOnUiThread(() -> {
                if (current() && directSession.equals(id)) OrbitChatPeers.unread(id, count);
            });
        }

        @JavascriptInterface public void receive(String id, String data) {
            if (id == null || !SESSION.matcher(id).matches() || !payload(data)) return;
            runOnUiThread(() -> {
                if (current() && directSession.equals(id))
                    NetworkDiscovery.directReceive(TransportController.this, id, data);
            });
        }
    }

    void photoScript(String call, ValueCallback<String> result) {
        if (visible()) page.evaluateJavascript("window.OrbitDirectPhoto?." + call, result);
        else if (result != null) result.onReceiveValue("false");
    }

    private final class LocalPage extends WebViewClient {
        private final String base;
        LocalPage(String base) { this.base = base; }

        @Override public void onPageStarted(WebView view, String url, android.graphics.Bitmap icon) {
            if (page == view) { ready = false; reportedSession = ""; detachDirectory(); }
        }

        @Override public void onPageFinished(WebView view, String url) {
            if (page == view && base.equals(url) && base.equals(view.getUrl()))
                view.evaluateJavascript(baseStyle + paletteScript() + scripts, result -> {
                    if (page != view) return;
                    view.setAlpha(1f);
                    ready = true;
                    if (grouped) pageReady();
                });
        }

        @Override public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
            return !request.isForMainFrame() || !base.equals(request.getUrl().toString());
        }

        @Override public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest request) {
            String url = request.getUrl().toString();
            if (grouped && !request.isForMainFrame() && "GET".equals(request.getMethod()) &&
                    url.startsWith(Uri.parse(base).getScheme() + "://" + Uri.parse(base).getAuthority() + "/projection/frame?after=")) {
                return projection.frame(request.getUrl().getQueryParameter("after"));
            }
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

    void pageReady() {}
    void inlineHeight(int height) {}
    void inlineCall(boolean active) {}
    void inlineBusy(boolean active) {}

    boolean runAction(String name, long remaining) {
        if (!grouped || !ready || !visible() || verifiedMemberTicket().isEmpty()) return false;
        page.evaluateJavascript("window.OrbitMobilePanel?.openAction?.(" + JSONObject.quote(name) + "," + remaining + ")", null);
        return true;
    }

    boolean visible() {
        return started && !destroyed && !isFinishing() && page != null && root.equals(page.getUrl());
    }
    void notice(String message) {
        if (!destroyed) Toast.makeText(this, message, Toast.LENGTH_SHORT).show();
    }

    void confirm(String message, String action, Runnable accepted, Runnable cancelled) {
        if (!visible() || prompt != null || asking || waiting != null) { cancelled.run(); return; }
        var dialog = new OrbitSheet.Builder(activity).setTitle("Сеть Orbit").setMessage(message)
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
        Runnable proceed = () -> {
            if (media != request) return;
            permissions.removeIf(p -> checkSelfPermission(p) == PackageManager.PERMISSION_GRANTED);
            if (permissions.isEmpty()) finishMedia(true);
            else {
                asking = true;
                try { requestPermissions(permissions.toArray(new String[0]), MEDIA); }
                catch (RuntimeException unavailable) { asking = false; finishMedia(false); }
            }
        };
        Runnable promptUser = () -> confirm("Включить " + devices + purpose, "Включить", proceed,
                () -> { if (media == request) finishMedia(false); });
        // A confirmed, single-use gesture is scoped to the current foreground
        // member and exact devices. Android still controls every runtime grant.
        if (grouped && permissions.contains(Manifest.permission.RECORD_AUDIO)) {
            boolean camera = permissions.contains(Manifest.permission.CAMERA);
            page.evaluateJavascript("window.OrbitMobilePanel?.consumeConsent?.(" + camera + ")", result -> {
                if (media != request) return;
                if (!sameOrigin(request) || verifiedMemberTicket().isEmpty()) { finishMedia(false); return; }
                if ("true".equals(result)) proceed.run();
                else promptUser.run();
            });
        } else promptUser.run();
    }

    private void finishMedia(boolean allowed) {
        var request = media;
        media = null;
        if (request == null) return;
        if (allowed && sameOrigin(request) && (!grouped || !verifiedMemberTicket().isEmpty())) request.grant(request.getResources()); else request.deny();
    }

    void permissionResult(int code, String[] names, int[] results) {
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
        if (grouped || contact != null || !visible()) return;
        var peer = TransportVpnService.Peer.ready(session);
        if (peer == null) { notice("Сначала подтвердите игровую сеть на обоих устройствах."); return; }
        confirm("Подключить игровую сеть с собеседником? Разрешён только адрес " + peer.remote +
                ". Другие адреса через Orbit не пойдут. Android может отключить предыдущий VPN.", "Подключить", () -> {
            if (!peer.matches()) { notice("Подключение изменилось. Повторите выбор."); return; }
            try {
                Intent consent = VpnService.prepare(activity);
                if (consent == null) TransportVpnService.start((TransportActivity)activity, peer);
                else {
                    waiting = peer;
                    startActivityForResult(consent, VPN);
                }
            } catch (RuntimeException unavailable) { waiting = null; notice("Android не разрешил игровую сеть."); }
        }, () -> {});
    }

    void activityResult(int request, int result, Intent data) {
        if (request == GroupProjection.PICK && projection != null) {
            screenPending = true;
            screenConsent = data;
            screenResult = result;
        } else if (request == VPN) {
            var peer = waiting;
            waiting = null;
            if (result == Activity.RESULT_OK && peer != null && visible() && peer.matches()) TransportVpnService.start((TransportActivity)activity, peer);
            else notice("Игровая сеть не подключена.");
        } else if (files != null) files.result(request, result, data);
    }

    void showChats() {
        if (asking || waiting != null || prompt != null) return;
        if (!visible()) { goToChats(); return; }
        page.evaluateJavascript("window.OrbitMobilePanel?.route()", result -> {
            if (!visible()) return;
            if ("\"call\"".equals(result))
                confirm("При переходе к списку чатов звонок завершится. Перейти?", "Перейти",
                        this::goToChats, () -> {});
            else goToChats();
        });
    }

    private void goToChats() {
        MobileConnections.chats(activity);
    }

    private void goToNetworks(String code) {
        MobileConnections.open(activity, true, code);
    }

    void showNetworks() {
        if (asking || waiting != null || prompt != null) return;
        if (!visible()) { goToNetworks(null); return; }
        page.evaluateJavascript("window.OrbitMobilePanel?.route()", result -> {
            if (!visible()) return;
            if ("\"call\"".equals(result)) {
                confirm("При переходе к сетям звонок завершится. Перейти?", "Перейти",
                        () -> goToNetworks(null), () -> {});
            } else if (result != null && result.length() <= 28002 && result.matches("\"(?:OG3|GA3)\\.[0-9a-zA-Z_-]+\"")) {
                goToNetworks(result.substring(1, result.length() - 1));
            } else goToNetworks(null);
        });
    }

    void leave() {
        if (contact != null && verifiedSession.isEmpty()) { finish(); return; }
        // A verified WebView stays in this task, with the same pairing and
        // session. Only the explicit End action disconnects the peer.
        if (!directSession.isEmpty()) { showChats(); return; }
        if (!visible()) { finish(); return; }
        page.evaluateJavascript("window.OrbitMobilePanel?.route()", result -> {
            if (!visible()) return;
            if ("\"home\"".equals(result)) { finish(); return; }
            String message = "\"draft\"".equals(result) || result != null &&
                    (result.startsWith("\"OG3.") || result.startsWith("\"GA3."))
                    ? "Закрыть ввод приглашения? Вставленный код не сохранится."
                    : "Завершить прямую связь? Текущий звонок и временный VPN с другом будут отключены.";
            confirm(message, "Закрыть", this::finish, () -> {});
        });
    }
    void onStart() { started = true; }

    void onResume() {
        if (contact != null) contactRequest(false);
        if (page != null) page.onResume();
        if (screenPending && projection != null) {
            screenPending = false;
            projection.result(screenResult, screenConsent);
            screenConsent = null;
        }
        var next = MobileConnections.theme(activity);
        if (!next.same(look)) {
            look = next;
            surface.setBackgroundColor(look.background);
            if (!grouped) {
                MobileConnections.systemBars(activity, look);
                surface.removeViewAt(0);
                surface.addView(MobileConnections.header(activity, this::leave), 0, new LinearLayout.LayoutParams(-1, -2));
            }
            status.setTextColor(look.headerMuted());
            if (page != null) page.setBackgroundColor(look.background);
            if (visible()) page.evaluateJavascript(paletteScript(), null);
        }
        if (visible()) page.evaluateJavascript("window.OrbitMobilePanel?.seen();window.OrbitTransport?.refresh?.()", null);
    }

    void resize() {
        if (files != null) files.resize();
    }

    void onStop() {
        status.removeCallbacks(monitor);
        if (files != null) files.background();
        started = false;
        if (prompt != null) prompt.cancel();
        finishMedia(false);
        if (projection == null || !projection.active()) projectionStopped();
    }

    void projectionStopped() {
        if (started || page == null) return;
        if (root.equals(page.getUrl())) page.evaluateJavascript("if(window.OrbitTransport?.background) window.OrbitTransport.background();" +
                " else window.OrbitCall?.background?.()", null);
        page.onPause();
    }

    void fail() {
        if (destroyed) return;
        MobileDiagnostics.note(MobileJournal.Event.TRANSPORT_PANEL, MobileJournal.Status.FAILED);
        disposePage();
        releaseTransport();
        status.setVisibility(View.VISIBLE);
        status.setText("Подключение сейчас недоступно. Вернитесь в Orbit и попробуйте ещё раз.");
    }

    private void disposePage() {
        if (page == null) return;
        ready = false;
        detachDirectory();
        if (prompt != null) prompt.cancel();
        finishMedia(false);
        if (projection != null) projection.close();
        screenConsent = null;
        if (files != null) files.close();
        files = null;
        var old = page;
        page = null;
        surface.removeView(old);
        old.removeJavascriptInterface("OrbitExport");
        if (grouped) old.removeJavascriptInterface("OrbitProjection");
        old.removeJavascriptInterface("OrbitMobileDirectory");
        old.destroy();
    }

    private void releaseTransport() {
        if (released) return;
        released = true;
        status.removeCallbacks(monitor);
        waiting = null;
        if (grouped) {
            if (!memberTicket.isEmpty()) TransportActivity.core.execute(() -> {
                try { Lab.groupPeerClose(memberTicket); }
                catch (RuntimeException | LinkageError ignored) {}
            });
            return;
        }
        TransportVpnService.end(this);
        if (direct.get() == this) direct.clear();
        TransportActivity.core.execute(() -> {
            TransportActivity.panelRoot = null;
            if (contact != null && root != null) {
                try { ContactApi.request(root, "stop", new JSONObject()); }
                catch (Exception ignored) { }
            }
            try { Lab.stopLab(); }
            catch (LinkageError | RuntimeException ignored) { }
        });
    }

    void finishing() {
        if (contact != null) releaseTransport();
    }

    void dispose() {
        if (destroyed) return;
        destroyed = true;
        disposePage();
        if (grouped || !activity.isChangingConfigurations()) releaseTransport();
    }
}
