package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Intent;
import android.net.Uri;
import android.provider.MediaStore;
import android.content.Context;
import android.content.res.Configuration;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.content.res.ColorStateList;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.text.Editable;
import android.text.InputFilter;
import android.text.TextWatcher;
import android.text.InputType;
import android.text.TextUtils;
import android.view.Gravity;
import android.view.View;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.IOException;
import java.net.Socket;
import java.net.SocketTimeoutException;
import java.util.HashMap;
import java.util.HashSet;
import java.util.concurrent.Callable;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

import javax.net.ssl.SSLHandshakeException;

import static dev.orbit.launcher.mobile.MobileJournal.Event;
import static dev.orbit.launcher.mobile.MobileJournal.Status;

public final class MainActivity extends Activity {
    static final int PAPER = Color.rgb(229, 244, 244);
    static final int MUTED = Color.rgb(150, 178, 185);
    static final int MINT = Color.rgb(153, 235, 203);
    private static final int INK = Color.rgb(15, 36, 36);
    private static final int SURFACE = Color.rgb(23, 43, 52);
    static final int STROKE = Color.rgb(47, 76, 80);
    private static final int[] TILE_COLORS = { 0xFF285A56, 0xFF325971, 0xFF5C4E75, 0xFF765A43 };

    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService io = Executors.newSingleThreadExecutor();
    private final ExecutorService telemetryIo = Executors.newSingleThreadExecutor();
    private final ExecutorService presenceIo = Executors.newSingleThreadExecutor();
    private Socket presenceSocket, metricsSocket;
    private final ExecutorService recoveryIo = Executors.newSingleThreadExecutor();
    private MobilePcDiscovery recovery;
    private LinkStore store;
    private MobileMusicRemote musicRemote;
    private OrbitLink link;
    private OrbitLink pending;
    private JSONObject panel;
    private PhoneAppearance appearance;
    private String device;
    private String computer = "Компьютер";
    private String comparison = "";
    private String feedback = "";
    private String nameDraft = "";
    private String codeDraft = "";
    private long waitUntil;
    private volatile int generation;
    private boolean busy;
    private boolean foreground;
    private boolean closing;
    private TextView status;
    private BoardHeader boardHeader;
    private Boolean pcOnline;
    private final HashMap<String, MobileWidgetCard> readingViews = new HashMap<>();
    private final HashMap<String, Runnable> gameTiles = new HashMap<>();
    private boolean accessRevoked;
    private String gameRevision, gameShortcut;
    private boolean gameStarting;
    private String pendingLaunch;
    private boolean showLaunchWait;
    private int panelDraw;
    private final PanelIcons panelIcons = new PanelIcons();
    private CharSequence appName;
    private final int[] boardScrollY = new int[2];
    private OrbitLink.PanelSize panelSize = new OrbitLink.PanelSize();
    private String lastBoard = "";
    private MobileChatScreen assistantChat, localChatScreen;
    private LanMessenger localMessenger;
    private LanCalls localCalls;
    private boolean localVisible, localOpening;
    private Intent incomingCallAction;
    private static final String LOCAL_BACKGROUND_CALLS = "local-background-calls";
    private AssistantCalls assistantCalls;
    private AssistantIncoming assistantIncoming;
    private static final String PC_BACKGROUND_CALLS = "pc-background-calls";
    private boolean chatVisible;
    private static final int PICK_CHAT_PHOTO = 7607;
    private static final int CAPTURE_CHAT_PHOTO = 7608;
    private static final int REQUEST_CALL_MEDIA = 7609;
    private static final int REQUEST_CALL_SCREEN = 7610;
    private static final int PICK_CHAT_AUDIO = 7611;
    private static final int PICK_CHAT_FILE = 7612;
    private static final int SAVE_CHAT_FILE = 7613;
    private static final int SCAN_PAIR_CODE = 7614, SCAN_CONTACT = 7615;
    private java.util.function.Consumer<String> contactScan;
    private java.util.function.Consumer<Intent> screenConsentResult;
    private java.util.function.Consumer<Boolean> mediaPermissionResult;
    private static final int CAPTURE_FLAGS = Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_WRITE_URI_PERMISSION;
    private java.util.function.BiConsumer<Uri, Runnable> photoResult;
    private Uri captureUri;
    private MobileUpdates updates;
    boolean directAvailable;
    private boolean loadingLocalProfile;

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        MobileDiagnostics.init(this);
        appName = getApplicationInfo().loadLabel(getPackageManager());
        directAvailable = MobileEdition.CHAT && TransportActivity.available(this);
        appearance = new PhoneAppearance(this);
        updates = new MobileUpdates(this);
        if (MobileEdition.CURRENT == MobileEdition.COMPLETE) {
            assistantCalls = new AssistantCalls(this);
            assistantIncoming = new AssistantIncoming(this);
        }
        if (directAvailable) {
            NetworkDiscovery.onLanVisibility(this::onNetworkDirectoryChanged);
            NetworkSession.get(this).restore();
            onNetworkDirectoryChanged();
        }
        // Messenger never reads a pairing store or opens the PC control board.
        if (!MobileEdition.PANEL) {
            openLocalChats();
            return;
        }
        store = new LinkStore(this);
        musicRemote = new MobileMusicRemote(this);
        device = store.device();
        nameDraft = Build.MODEL == null ? "Телефон" : Build.MODEL.substring(0, Math.min(48, Build.MODEL.length()));
        busy = true;
        // Avoid building and tearing down a disabled form during link restoration.
        var loading = column();
        loading.setGravity(Gravity.CENTER);
        var mark = new ImageView(this);
        mark.setImageResource(getApplicationInfo().icon);
        loading.addView(mark, dp(68), dp(68));
        showThemedRoot(loading);
        run(store::load, restored -> {
            link = restored;
            appearance.restoreLink(restored);
            if (MobileEdition.CHAT && restored == null) AssistantOutbox.purge(this, null);
            busy = false;
            draw();
            if (resumeChats()) openLocalChats();
            else if (link != null) refresh();
        }, failure -> {
            forgetLink();
            if (MobileEdition.CHAT) AssistantOutbox.purge(this, null);
            busy = false;
            feedback = "Сохранённое подключение недоступно. Привяжите телефон заново.";
            draw();
            if (resumeChats()) openLocalChats();
        });
    }

    private boolean resumeChats() {
        return MobileEdition.CHAT && (MobileConnections.takeChatsRequest() ||
                getPreferences(MODE_PRIVATE).getBoolean("local-mode", false));
    }

    @Override protected void onStart() {
        super.onStart();
        MobileDiagnostics.note(Event.APP_VISIBLE);
        foreground = true;
        if (localVisible) EmbeddedMemberMedia.resumed(this);
        updates.foreground(true);
        schedulePresence(3500);
        syncCallControls();
        if (localVisible && localChatScreen != null) {
            localCalls.foreground(true);
            syncLocalAvailability();
            localChatScreen.active(true);
        } else if (chatVisible && assistantChat != null) assistantChat.active(true);
        else if (pending != null) schedulePairCheck(0);
        else if (link != null && !busy) refresh();
        else if (pendingLaunch != null) {
            scheduleMetrics(0);
            schedulePresence(0);
        }
    }

    @Override protected void onResume() {
        super.onResume();
        if (localVisible) EmbeddedMemberMedia.resumed(this);
    }

    @Override protected void onStop() {
        MobileDiagnostics.note(Event.APP_BACKGROUND);
        EmbeddedMemberMedia.stopped(this);
        foreground = false;
        updates.foreground(false);
        stopRecovery();
        stopPresence();
        if (musicRemote != null) musicRemote.dismiss();
        syncCallControls();
        ui.removeCallbacks(checkPair);
        stopMetrics();
        if (assistantChat != null) assistantChat.active(false);
        if (localChatScreen != null) localChatScreen.active(false);
        if (localCalls != null) localCalls.foreground(false);
        refreshLocalNetwork();
        super.onStop();
    }

    @Override protected void onDestroy() {
        if (isFinishing()) MobileDiagnostics.note(Event.APP_EXIT);
        closing = true;
        EmbeddedMemberMedia.destroyed(this);
        if (directAvailable) NetworkDiscovery.onLanVisibility(null);
        contactScan = null;
        generation++;
        ui.removeCallbacksAndMessages(null);
        panelIcons.close();
        io.shutdownNow();
        telemetryIo.shutdownNow();
        stopMetrics();
        stopPresence();
        presenceIo.shutdownNow();
        stopRecovery();
        recoveryIo.shutdownNow();
        if (assistantChat != null) assistantChat.close();
        if (localChatScreen != null) localChatScreen.close();
        if (localCalls != null) localCalls.close();
        if (localMessenger != null) {
            NetworkDiscovery.closed(localMessenger);
            localMessenger.close();
        }
        if (assistantIncoming != null) assistantIncoming.close();
        if (assistantCalls != null) assistantCalls.close();
        if (musicRemote != null) musicRemote.close();
        updates.close();
        appearance.close();
        if (captureUri != null) releaseCapture(captureUri);
        super.onDestroy();
    }

    @Override public void onConfigurationChanged(Configuration configuration) {
        super.onConfigurationChanged(configuration);
        draw();
        EmbeddedMemberMedia.resized(this);
        if (musicRemote != null) musicRemote.resize();
        if (assistantCalls != null) assistantCalls.resize();
        if (localCalls != null) localCalls.resize();
    }

    @Override public void onWindowFocusChanged(boolean focused) {
        super.onWindowFocusChanged(focused);
        if (focused) syncBars();
    }

    private boolean landscape() {
        return getResources().getConfiguration().orientation == Configuration.ORIENTATION_LANDSCAPE;
    }

    @SuppressWarnings("deprecation")
    private void syncBars() {
        boolean wide = MobileEdition.PANEL && landscape() && !chatVisible && !localVisible;
        var look = appearance.style();
        var window = getWindow();
        if (Build.VERSION.SDK_INT >= 28) {
            var params = window.getAttributes();
            int mode = !wide ? WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_DEFAULT :
                    Build.VERSION.SDK_INT >= 30 ? WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS :
                            WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
            if (params.layoutInDisplayCutoutMode != mode) {
                params.layoutInDisplayCutoutMode = mode;
                window.setAttributes(params);
            }
        }
        window.setStatusBarColor(wide ? Color.TRANSPARENT : look.background);
        window.setNavigationBarColor(wide ? Color.TRANSPARENT : look.background);
        if (Build.VERSION.SDK_INT >= 29) {
            window.setNavigationBarContrastEnforced(!wide);
            window.setStatusBarContrastEnforced(!wide);
        }
        boolean light = !wide && look.headerText() != PAPER && look.headerText() != Color.WHITE;
        if (Build.VERSION.SDK_INT >= 30) {
            window.setDecorFitsSystemWindows(!wide);
            var controller = window.getDecorView().getWindowInsetsController();
            if (controller == null) return;
            int contrast = WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS |
                    WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS;
            controller.setSystemBarsAppearance(light ? contrast : 0, contrast);
            if (wide) {
                controller.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                controller.hide(WindowInsets.Type.systemBars());
            } else {
                controller.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_DEFAULT);
                controller.show(WindowInsets.Type.systemBars());
            }
        } else {
            int flags = wide ? View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION |
                    View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY | View.SYSTEM_UI_FLAG_LAYOUT_STABLE |
                    View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION : 0;
            if (light) flags |= View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR | View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR;
            window.getDecorView().setSystemUiVisibility(flags);
        }
    }

    private void padBoard(LinearLayout board) {
        if (!landscape()) {
            board.setPadding(dp(19), dp(17), dp(19), 0);
            return;
        }
        // The wallpaper goes underneath the camera cutout. Only the controls need safe insets.
        int side = dp(14), top = dp(6), bottom = dp(4);
        board.setPadding(side, top, side, bottom);
        board.setOnApplyWindowInsetsListener((view, insets) -> {
            int left = side, right = side, above = top, below = bottom;
            if (Build.VERSION.SDK_INT >= 28 && insets.getDisplayCutout() != null) {
                var cutout = insets.getDisplayCutout();
                left = Math.max(left, cutout.getSafeInsetLeft() + dp(4));
                right = Math.max(right, cutout.getSafeInsetRight() + dp(4));
                above = Math.max(above, cutout.getSafeInsetTop());
                below = Math.max(below, cutout.getSafeInsetBottom());
            }
            if (Build.VERSION.SDK_INT >= 30)
                below = Math.max(below, insets.getInsets(WindowInsets.Type.ime()).bottom);
            view.setPadding(left, above, right, below);
            return insets;
        });
    }

    private void syncCallControls() {
        if (assistantCalls == null) return;
        assistantCalls.configure(!localVisible && panel != null && panel.optBoolean("canControlCalls") ? link : null, foreground,
                panel != null && panel.optBoolean("canUseCallAudio"), panel != null && panel.optBoolean("canUseCallVideo"),
                panel != null && panel.optBoolean("canShareCallScreen"), panel != null && panel.optBoolean("phoneScreenAudio"),
                panel != null && panel.optBoolean("phoneScreenDemand"));
        syncAssistantAvailability();
    }

    void addCallButton(LinearLayout header, String peer, String name) {
        if (assistantCalls != null && panel != null && panel.optBoolean("canControlCalls")) {
            var bounds = new LinearLayout.LayoutParams(dp(47), dp(44));
            bounds.setMarginEnd(dp(6));
            header.addView(assistantCalls.button(peer, name), bounds);
        }
    }

    @Override protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        if (!MobileEdition.CHAT) return;
        String action = intent.getAction();
        if (CallAudioService.Mode.LOCAL.openAction.equals(action) || CallAudioService.Mode.ASSISTANT.openAction.equals(action) ||
                IncomingCallService.OPEN.equals(action) || IncomingCallService.ANSWER.equals(action))
            incomingCallAction = intent;
    }

    @Override protected void onPostResume() {
        super.onPostResume();
        if (!MobileEdition.CHAT) return;
        if (!busy && MobileConnections.takeChatsRequest()) {
            if (localVisible && localChatScreen != null) localChatScreen.showRequestedChat();
            else openLocalChats();
        }
        var action = incomingCallAction;
        incomingCallAction = null;
        if (action == null) return;
        if (CallAudioService.Mode.LOCAL.openAction.equals(action.getAction())) {
            if (localVisible && localCalls != null) localCalls.openActive();
            return;
        }
        if (CallAudioService.Mode.ASSISTANT.openAction.equals(action.getAction())) {
            if (!localVisible && assistantCalls != null) assistantCalls.openActive();
            return;
        }
        String ticket = action.getStringExtra(IncomingCallService.TICKET);
        boolean answer = IncomingCallService.ANSWER.equals(action.getAction());
        if (localVisible && localCalls != null) localCalls.openIncoming(ticket, answer);
        else if (assistantCalls != null) assistantCalls.openIncoming(assistantIncoming.opened(ticket), answer);
    }

    void moveCallToBackground(java.util.function.BooleanSupplier stillActive) {
        Runnable minimize = () -> { if (!closing && stillActive.getAsBoolean()) moveTaskToBack(true); };
        var preferences = getPreferences(MODE_PRIVATE);
        String permission = android.Manifest.permission.POST_NOTIFICATIONS;
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                checkSelfPermission(permission) != android.content.pm.PackageManager.PERMISSION_GRANTED &&
                !preferences.getBoolean("asked-call-notifications", false)) {
            preferences.edit().putBoolean("asked-call-notifications", true).apply();
            requestCallMedia(permission, allowed -> minimize.run());
        } else minimize.run();
    }

    void refreshLocalNetwork() {
        if (closing || localMessenger == null || localCalls == null) return;
        boolean inUse = localVisible && foreground;
        boolean liveCall = localCalls.holdsNetwork();
        boolean listeningInBackground = localVisible && localCalls.availableInBackground();
        localMessenger.setActive(inUse || liveCall || listeningInBackground || NetworkDiscovery.lanVisible(),
                !inUse && !liveCall);
    }

    private void onNetworkDirectoryChanged() {
        if (closing) return;
        if (localMessenger == null && NetworkDiscovery.lanVisible()
                && getSharedPreferences("standalone-chat", MODE_PRIVATE).getBoolean("network", false)) {
            loadLocalProfile();
        } else refreshLocalNetwork();
    }

    boolean localBackgroundCallsEnabled() {
        return getPreferences(MODE_PRIVATE).getBoolean(LOCAL_BACKGROUND_CALLS, false);
    }

    void setLocalBackgroundCalls(boolean requested, java.util.function.Consumer<Boolean> applied) {
        if (!requested) {
            saveLocalBackgroundCalls(false);
            syncLocalAvailability();
            applied.accept(false);
            return;
        }
        java.util.function.Consumer<Boolean> permitted = granted -> {
            if (!granted || !localVisible || !IncomingCallService.canNotify(this)) {
                if (localVisible) localCallNotice("Разрешите входящие уведомления Orbit в настройках Android.");
                applied.accept(false);
                return;
            }
            saveLocalBackgroundCalls(true);
            boolean running = syncLocalAvailability();
            boolean enabled = running || !localMessenger.enabled();
            if (!enabled) {
                saveLocalBackgroundCalls(false);
                localCallNotice("Не удалось включить локальные звонки в фоне.");
            }
            applied.accept(enabled);
        };
        requestIncomingNotifications(permitted);
    }

    private void requestIncomingNotifications(java.util.function.Consumer<Boolean> permitted) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU)
            requestCallMedia(android.Manifest.permission.POST_NOTIFICATIONS, permitted);
        else permitted.accept(true);
    }

    private boolean canReceivePcCalls() {
        return assistantIncoming != null && !localVisible && link != null && panel != null && panel.optBoolean("canWatchCalls");
    }

    private boolean pcBackgroundCallsEnabled() {
        return getPreferences(MODE_PRIVATE).getBoolean(PC_BACKGROUND_CALLS, false);
    }

    private boolean syncAssistantAvailability() {
        if (assistantIncoming == null) return false;
        boolean enabled = canReceivePcCalls() && pcBackgroundCallsEnabled() && IncomingCallService.canNotify(this);
        return assistantIncoming.configure(enabled ? link : null, foreground);
    }

    private void setPcBackgroundCalls(boolean requested) {
        if (!requested) {
            savePcBackgroundCalls(false);
            syncAssistantAvailability();
            return;
        }
        var target = link;
        requestIncomingNotifications(granted -> {
            if (closing || target != link || !canReceivePcCalls()) return;
            if (!granted || !IncomingCallService.canNotify(this)) {
                localCallNotice("Разрешите входящие уведомления Orbit в настройках Android.");
                return;
            }
            savePcBackgroundCalls(true);
            if (!syncAssistantAvailability()) {
                savePcBackgroundCalls(false);
                localCallNotice("Не удалось включить звонки с ПК в фоне.");
            }
        });
    }

    private void savePcBackgroundCalls(boolean enabled) {
        getPreferences(MODE_PRIVATE).edit().putBoolean(PC_BACKGROUND_CALLS, enabled).apply();
    }

    private void forgetLink() {
        MobileDiagnostics.note(Event.PANEL_UNPAIR);
        // Never queue removal behind a network request. onDestroy can discard queued work.
        store.forget();
        appearance.forgetComputer();
        savePcBackgroundCalls(false);
    }

    void assistantAvailabilityStopped(boolean requested) {
        if (requested) savePcBackgroundCalls(false);
        else if (foreground && !localVisible) localCallNotice("Ожидание звонков с ПК в фоне остановлено.");
    }

    boolean syncLocalAvailability() {
        if (localCalls == null) return false;
        boolean available = localCalls.setAvailability(localVisible && localMessenger.enabled() &&
                localBackgroundCallsEnabled() && IncomingCallService.canNotify(this));
        refreshLocalNetwork();
        return available;
    }

    void localAvailabilityStopped(boolean requested) {
        if (requested) saveLocalBackgroundCalls(false);
        else if (foreground && localVisible) localCallNotice("Локальная сеть в фоне остановлена.");
        refreshLocalNetwork();
    }

    private void saveLocalBackgroundCalls(boolean enabled) {
        getPreferences(MODE_PRIVATE).edit().putBoolean(LOCAL_BACKGROUND_CALLS, enabled).apply();
    }

    private void localCallNotice(String message) {
        android.widget.Toast.makeText(this, message, android.widget.Toast.LENGTH_SHORT).show();
    }

    TextView addLanCallButton(LinearLayout header, String peer, String name) {
        if (localCalls == null) return null;
        var call = localCalls.button(peer, name);
        header.addView(call, new LinearLayout.LayoutParams(dp(46), dp(44)));
        return call;
    }

    boolean openLanCallIfActive() {
        if (localCalls == null || !localCalls.hasSession()) return false;
        localCalls.openActive();
        return true;
    }

    void dialLanContact(String id) {
        if (localCalls != null && localVisible && foreground) localCalls.openOrDial(id);
    }

    Runnable networkRedial(String id) {
        return localVisible && foreground && directAvailable && localChatScreen != null
                ? localChatScreen.networkRedial(id) : null;
    }

    private final class BoardHeader extends LinearLayout {
        private final boolean wide = landscape(), linked = link != null;
        private final ImageView brand = new ImageView(MainActivity.this);
        private final LinearLayout names = column();
        private final LinearLayout actions = new LinearLayout(MainActivity.this);
        private final TextView title = label("", 19, PAPER, true);
        private final TextView state = label("", 11, MUTED, false);
        private int mode = -1;

        BoardHeader() {
            super(MainActivity.this);
            setGravity(Gravity.CENTER_VERTICAL);
            setBaselineAligned(false);
            var look = appearance.style();
            if (MobileEdition.CURRENT == MobileEdition.ASSISTANT) {
                brand.setImageResource(getApplicationInfo().icon);
            } else {
                brand.setImageResource(getResources().getIdentifier("orbit_glyph", "drawable", getPackageName()));
                brand.setImageTintList(ColorStateList.valueOf(look.accentOn(look.surface)));
                brand.setBackground(shape(SURFACE, 13, STROKE));
            }
            brand.setScaleType(ImageView.ScaleType.FIT_CENTER);
            addView(brand, new LinearLayout.LayoutParams(dp(42), dp(40)));
            names.setGravity(Gravity.CENTER_VERTICAL);
            names.setBaselineAligned(false);
            addView(names);
            paintHeader(title, PAPER);
            title.setSingleLine(true);
            title.setEllipsize(TextUtils.TruncateAt.END);
            title.setIncludeFontPadding(false);
            names.addView(title);
            state.setSingleLine(true);
            state.setEllipsize(TextUtils.TruncateAt.MIDDLE);
            state.setIncludeFontPadding(false);
            names.addView(state, new LinearLayout.LayoutParams(-2, -2));
            addView(actions);
            if (linked) {
                if (MobileEdition.CHAT && panel != null && panel.optBoolean("canUseChats")) {
                    var openChats = button("Чаты", false, view -> openChats());
                    actions.addView(openChats, new LinearLayout.LayoutParams(dp(62), dp(44)));
                }
                if (wide && canControlMusic()) {
                    var music = button("♫", false, view -> openMusicRemote());
                    music.setContentDescription("Музыка на ПК");
                    var position = new LinearLayout.LayoutParams(dp(46), dp(44));
                    position.setMargins(dp(6), 0, dp(6), 0);
                    actions.addView(music, position);
                }
                addCallButton(actions, null, null);
                var options = button("⋯", false, view -> options(view));
                options.setContentDescription("Действия с подключением");
                actions.addView(options, new LinearLayout.LayoutParams(dp(48), dp(44)));
            } else {
                var appearance = button("⚙", false, view -> showAppearance());
                appearance.setContentDescription("Оформление");
                actions.addView(appearance, new LinearLayout.LayoutParams(dp(48), dp(44)));
            }
        }

        void paint() {
            boolean compact = mode > 0;
            CharSequence identity = compact ? computer : appName;
            if (!TextUtils.equals(identity, title.getText())) title.setText(identity);
            String status = pcOnline == null ? "Подключение…" : !pcOnline ? "Нет связи" :
                    !busy ? "На связи" : pendingLaunch == null ? "Обновляем…" : "Ждём ПК…";
            String full = linked ? computer + " · " + status : directAvailable ? "Связь и пульт ПК" : "Ассистент";
            String shown = compact ? status : full;
            if (!TextUtils.equals(shown, state.getText())) state.setText(shown);
            if (!TextUtils.equals(full, state.getContentDescription())) state.setContentDescription(full);
            paintHeader(state, Boolean.TRUE.equals(pcOnline) && linked ? MINT : MUTED);
        }

        @Override protected void onMeasure(int widthSpec, int heightSpec) {
            // Use the actual padded width, including split screen and camera cutouts.
            int width = MeasureSpec.getSize(widthSpec);
            int next = !linked ? 0 : width < dp(wide ? 320 : 260) ? 2 : width < dp(wide ? 430 : 370) ? 1 : 0;
            if (next != mode) {
                mode = next;
                boolean stacked = mode == 2;
                setOrientation(stacked ? VERTICAL : HORIZONTAL);
                brand.setVisibility(mode == 0 ? VISIBLE : GONE);
                names.setOrientation(stacked ? HORIZONTAL : VERTICAL);
                var identity = stacked ? new LinearLayout.LayoutParams(-1, dp(32)) : new LinearLayout.LayoutParams(0, -2, 1);
                identity.leftMargin = mode == 0 ? dp(11) : 0;
                identity.rightMargin = stacked ? 0 : dp(6);
                names.setLayoutParams(identity);
                title.setTextSize(sp(mode == 0 ? (wide || width < dp(310) ? 19 : 23) : 16));
                title.setLayoutParams(stacked ? new LinearLayout.LayoutParams(0, -2, 1) : new LinearLayout.LayoutParams(-1, -2));
                title.setImportantForAccessibility(mode == 0 ? IMPORTANT_FOR_ACCESSIBILITY_AUTO : IMPORTANT_FOR_ACCESSIBILITY_NO);
                actions.setGravity(Gravity.CENTER_VERTICAL | Gravity.END);
                actions.setLayoutParams(new LinearLayout.LayoutParams(stacked ? -1 : -2, dp(stacked ? 48 : 44)));
                paint();
            }
            int height = dp(mode == 2 ? 80 : wide ? 47 : 54);
            super.onMeasure(widthSpec, MeasureSpec.makeMeasureSpec(height, MeasureSpec.EXACTLY));
        }
    }

    private void draw() {
        stopMetrics();
        syncBars();
        boardHeader = null;
        status = null;
        panelDraw++;
        panelIcons.reset();
        gameTiles.clear();
        readingViews.clear();
        syncCallControls();
        if (localVisible && localChatScreen != null) {
            localChatScreen.draw();
            return;
        }
        if (chatVisible && assistantChat != null) {
            assistantChat.draw();
            return;
        }
        if (!MobileEdition.PANEL) {
            // A failed profile read stays recoverable without exposing pairing.
            var shell = column();
            shell.setGravity(Gravity.CENTER);
            shell.setPadding(dp(24),dp(10),dp(24),dp(10));
            var title = label("Orbit Messenger", 24, PAPER, true);
            title.setGravity(Gravity.CENTER);
            add(shell, title, 0);
            status = label(feedback,14,MUTED,false);
            status.setGravity(Gravity.CENTER);
            add(shell, status, 10);
            if (!localOpening) {
                add(shell, button("Повторить",true,v -> openLocalChats()),20);
                add(shell, button("Обновления",false,v -> showUpdates()),8);
                add(shell, button("Диагностика",false,v -> showDiagnostics()),8);
            }
            showThemedRoot(shell);
            return;
        }
        var backdrop = new LinearLayout(this);
        backdrop.setOrientation(LinearLayout.VERTICAL);
        padBoard(backdrop);
        showThemedRoot(backdrop);

        boardHeader = new BoardHeader();
        backdrop.addView(boardHeader, new LinearLayout.LayoutParams(-1, -2));

        status = label(feedback, 12, MUTED, false);
        paintHeader(status, MUTED);
        var statusLayout = new LinearLayout.LayoutParams(-1, -2);
        statusLayout.topMargin = dp(5);
        statusLayout.bottomMargin = dp(6);
        backdrop.addView(status, statusLayout);
        status.setVisibility(feedback.isEmpty() ? View.GONE : View.VISIBLE);

        var scroll = new BoardScroll();
        scroll.setClipToPadding(false);
        scroll.setFillViewport(true);
        backdrop.addView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        if (link != null) {
            boolean wide = landscape();
            if (panel != null && !accessRevoked)
                scroll.addOnLayoutChangeListener((view, l, t, r, b, ll, tt, rr, bb) ->
                        measureBoard(backdrop, wide, r - l));
            drawPanel(scroll);
            if (!landscape() && canControlMusic()) {
                var music = button("♪  Музыка на ПК", false, view -> openMusicRemote());
                var footer = new LinearLayout.LayoutParams(-1, dp(42));
                footer.setMargins(0, dp(5), 0, dp(6));
                backdrop.addView(music, footer);
            }
        } else if (pending != null) drawPending(scroll);
        else drawPairForm(scroll);
    }

    private void drawPairForm(ScrollView scroll) {
        var config = getResources().getConfiguration();
        boolean split = rawDp(config.screenWidthDp) >= dp(620);
        boolean compact = rawDp(config.screenHeightDp) < dp(split ? 505 : 650);
        boolean assistant = MobileEdition.CURRENT == MobileEdition.ASSISTANT;
        var center = column();
        center.setGravity(Gravity.CENTER_HORIZONTAL);
        scroll.addView(center);
        var sections = column();
        int max = dp(split ? 940 : 535);
        int width = rawDp(config.screenWidthDp) > max + dp(48) ? max : -1;
        center.addView(sections, new LinearLayout.LayoutParams(width, -2));
        sections.setPadding(0, dp(compact ? 4 : split ? 6 : 12), 0, dp(compact ? 4 : 12));
        var navigation = split ? column() : sections;
        if (split) {
            sections.setOrientation(LinearLayout.HORIZONTAL);
            sections.setGravity(Gravity.CENTER_VERTICAL);
            var left = new LinearLayout.LayoutParams(0,-2,.93f);
            left.setMarginEnd(dp(15));
            sections.addView(navigation,left);
        }
        if (directAvailable)
            add(navigation, MobileConnections.home(this, !busy && !localOpening, this::openLocalChats), 0);
        if (assistant) add(navigation, MobileConnections.pairingIntro(this, split), 0);

        var card = card();
        card.setBackground(MobileConnections.glass(this, appearance.style(), 22, false));
        if (compact) card.setPadding(dp(13), dp(9), dp(13), dp(10));
        if (split) sections.addView(card, new LinearLayout.LayoutParams(0, -2, 1));
        else add(sections, card, compact ? 8 : assistant ? 19 : 13);
        if (!assistant || !compact) add(card, label(assistant ? "Подключение" : "Пульт для ПК", compact ? 17 : 20, PAPER, true), 0);
        add(card, label("На ПК откройте «Телефон» в Orbit и создайте код подключения.", compact ? 13 : 14, MUTED, false), compact ? 2 : 5);
        var name = field("Имя этого телефона", nameDraft, 48, false);
        name.setImeOptions(android.view.inputmethod.EditorInfo.IME_ACTION_NEXT);
        name.setId(View.generateViewId());
        var nameLabel = label("Имя телефона", 12, MINT, true);
        nameLabel.setLabelFor(name.getId());
        add(card, nameLabel, compact ? 6 : 14);
        add(card, name, compact ? 3 : 5);
        var scan = button("Сканировать QR", true, view -> openPairScanner());
        scan.setMinHeight(dp(compact ? 46 : 49));
        add(card, scan, compact ? 6 : 10);

        var code = field("Код Orbit", codeDraft, 900, true);
        code.setImeOptions(android.view.inputmethod.EditorInfo.IME_ACTION_DONE |
                android.view.inputmethod.EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING);
        code.setId(View.generateViewId());
        name.setNextFocusForwardId(code.getId());
        var codeLabel = label("Или введите код вручную", 12, MUTED, false);
        codeLabel.setLabelFor(code.getId());
        if (!compact || !split) add(card, codeLabel, compact ? 8 : 16);
        var input = new LinearLayout(this);
        input.setGravity(Gravity.CENTER_VERTICAL);
        input.setBaselineAligned(false);
        var paste = button("Вставить", false, view -> {
            var clipboard = (ClipboardManager)getSystemService(Context.CLIPBOARD_SERVICE);
            var clip = clipboard == null ? null : clipboard.getPrimaryClip();
            CharSequence value = clip != null && clip.getItemCount() > 0 ? clip.getItemAt(0).getText() : null;
            if (TextUtils.isEmpty(value)) {
                update("Скопируйте текст кода на телефоне.");
                return;
            }
            code.setText(value.toString().trim());
            code.setSelection(code.length());
        });
        input.addView(code, new LinearLayout.LayoutParams(0, -2, 1));
        var pasteBounds = new LinearLayout.LayoutParams(-2, dp(47));
        pasteBounds.leftMargin = dp(7);
        paste.setPadding(dp(13), 0, dp(13), 0);
        input.addView(paste,pasteBounds);
        add(card,input,6);
        var connect = button(busy ? "Подключаем…" : "Подключиться", false, view -> pair());
        add(card, connect, compact ? 6 : 9);
        Runnable valid = () -> {
            boolean canScan = !busy && !localOpening && !nameDraft.trim().isEmpty();
            boolean canConnect = canScan && !codeDraft.trim().isEmpty();
            scan.setEnabled(canScan);
            scan.setAlpha(canScan ? 1f : .52f);
            connect.setEnabled(canConnect);
            connect.setAlpha(canConnect || busy ? 1f : .58f);
        };
        watch(name, value -> { nameDraft = value; valid.run(); });
        watch(code, value -> { codeDraft = value; valid.run(); });
        valid.run();
        code.setOnEditorActionListener((v, action, event) -> {
            if (action != android.view.inputmethod.EditorInfo.IME_ACTION_DONE || !connect.isEnabled()) return false;
            return connect.performClick();
        });
        if (MobileEdition.CHAT && !directAvailable) {
            var local = button(localOpening ? "Открываем чаты…" : "Локальные чаты", false, view -> openLocalChats());
            local.setEnabled(!busy && !localOpening);
            add(navigation, local, 12);
        }
        var updates = button("Обновления", false, view -> showUpdates());
        paintHeader(updates, MUTED);
        updates.setBackground(touch(Color.TRANSPARENT, 14, 0));
        add(navigation, updates, 8);
        var support = button("Диагностика", false, view -> showDiagnostics());
        paintHeader(support, MUTED);
        support.setBackground(touch(Color.TRANSPARENT, 14, 0));
        add(navigation, support, 2);
    }

    @SuppressWarnings("deprecation")
    private void openPairScanner() {
        if (busy || pending != null || link != null || localVisible) return;
        try {
            var intent = new Intent(this, PairScannerActivity.class)
                    .putExtra(PairScannerActivity.ACCENT, appearance.style().accent);
            startActivityForResult(intent, SCAN_PAIR_CODE);
        } catch (RuntimeException error) { update("Не удалось открыть сканер. Вставьте код Orbit вручную."); }
    }

    void scanContact(java.util.function.Consumer<String> result) {
        if (closing || !localVisible || contactScan != null) return;
        contactScan = result;
        try {
            var intent = new Intent(this, PairScannerActivity.class)
                    .putExtra(PairScannerActivity.CONTACT, true)
                    .putExtra(PairScannerActivity.ACCENT, appearance.style().accent);
            startActivityForResult(intent, SCAN_CONTACT);
        } catch (RuntimeException failure) {
            contactScan = null;
            localCallNotice("Не удалось открыть сканер. Вставь код контакта вручную.");
        }
    }

    void renderContactCode(String code, java.util.function.Consumer<android.graphics.Bitmap> ready) {
        run(() -> ContactQr.encode(code), ready, error -> ready.accept(null));
    }

    private void drawPending(ScrollView scroll) {
        var card = card();
        scroll.addView(card);
        add(card, label("Подтвердите на ПК", 21, PAPER, true), 0);
        var digits = label(comparison, 36, MINT, true);
        digits.setLetterSpacing(0.13f);
        add(card, digits, 12);
        add(card, label("Сверьте этот номер с тем, который показывает Orbit на компьютере.", 14, MUTED, false), 6);
        add(card, button("Отменить", false, view -> {
            generation++;
            pending = null;
            busy = false;
            ui.removeCallbacks(checkPair);
            forgetLink();
            update("");
            draw();
        }), 13);
    }

    // The grid is filled asynchronously, one layout after its width is available.
    // Restoring before that pass would make ScrollView clamp the saved offset to zero.
    private final class BoardScroll extends ScrollView {
        private final int axis = landscape() ? 1 : 0;
        private boolean restore, tracking;

        BoardScroll() { super(MainActivity.this); }

        void contentReady() {
            tracking = false;
            restore = true;
            requestLayout();
        }

        @Override protected void onLayout(boolean changed, int l, int t, int r, int b) {
            super.onLayout(changed, l, t, r, b);
            if (restore) {
                restore = false;
                scrollTo(0, boardScrollY[axis]);
                boardScrollY[axis] = getScrollY();
                tracking = true;
            }
        }

        @Override protected void onScrollChanged(int x, int y, int previousX, int previousY) {
            super.onScrollChanged(x, y, previousX, previousY);
            if (tracking && isAttachedToWindow()) boardScrollY[axis] = y;
        }
    }

    private void measureBoard(LinearLayout board, boolean wide, int gridWidth) {
        if (gridWidth <= 0 || !board.isAttachedToWindow() || wide != landscape() ||
                panel == null || chatVisible || localVisible || link == null || accessRevoked) return;
        var insets = board.getRootWindowInsets();
        if (Build.VERSION.SDK_INT >= 30 && insets != null && insets.isVisible(WindowInsets.Type.ime())) return;
        // Remove extra cutout insets, but leave the ordinary themed padding for the
        // desktop to recompute as the user drags its UI scale slider.
        int width = gridWidth + 2 * dp(wide ? 14 : 19);
        int height = board.getHeight() - board.getPaddingTop() - board.getPaddingBottom()
                + dp(wide ? 6 : 17) + dp(wide ? 4 : 0);
        if (height <= 0) return;
        var remote = appearance.computerStyle();
        int scale = appearance.ownSelected() || remote == null || interfaceScale() != remote.scale ? interfaceScale() : 0;
        var next = panelSize.measured(wide, width, height, getResources().getDisplayMetrics().densityDpi, scale);
        if (next == panelSize) return;
        panelSize = next;
        if (foreground && Boolean.TRUE.equals(pcOnline)) {
            // Do not wait for a long poll to finish on first rotation. Coalesce
            // successive cutout and multi-window resize events on the same watch.
            stopPresence();
            schedulePresence(240);
        }
    }

    private void drawPanel(BoardScroll scroll) {
        var body = column();
        scroll.addView(body);
        if (accessRevoked) {
            var notice = card();
            add(notice, label("Доступ отозван", 20, PAPER, true), 0);
            add(notice, label("Чтобы подключиться снова, забудьте этот ПК и создайте новый код в Orbit на компьютере.", 14, MUTED, false), 6);
            add(notice, button("Забыть этот ПК", true, view -> forget()), 14);
            body.addView(notice);
            return;
        }
        var tiles = panel == null ? null : panel.optJSONArray("tiles");
        var layout = panel == null ? null : panel.optJSONArray(landscape() ? "landscape" : "portrait");
        if (layout == null) layout = tiles;
        boolean enabled = panel != null && panel.optBoolean("canLaunch");
        if (layout == null || layout.length() == 0) {
            var blank = card();
            add(blank, label("Панель телефона", 20, PAPER, true), 0);
            add(blank, label(panel == null ? "Обновите подключение, чтобы получить панель с ПК." :
                    "Выберите приложения или показатели в настройках Orbit на ПК.", 14, MUTED, false), 6);
            add(blank, button("Обновить", true, view -> refresh()), 12);
            body.addView(blank);
            return;
        }
        var apps = new HashMap<String, JSONObject>();
        if (tiles != null) {
            for (int i = 0; i < tiles.length(); i++) {
                JSONObject tile = tiles.optJSONObject(i);
                if (tile != null) apps.put(tile.optString("id"), tile);
            }
        }
        if (!enabled && !apps.isEmpty())
            add(body, label("Запуск приложений отключён на ПК.", 12, MUTED, false), 3);
        var grid = new FrameLayout(this);
        body.addView(grid, new LinearLayout.LayoutParams(-1, -2));
        // Use the real width after insets, even in split-screen and on reverse rotation.
        final JSONArray cells = layout;
        int viewId = panelDraw;
        var options = panel.optJSONObject(landscape() ? "landscapeGrid" : "portraitGrid");
        int cols = options == null ? 0 : options.optInt("columns");
        int rows = options == null ? 0 : options.optInt("rows");
        int scale = options == null ? 100 : options.optInt("iconScale", 100);
        int[] previousSize = {-1, -1};
        Runnable fill = () -> {
            if (!grid.isAttachedToWindow() || panelDraw != viewId) return;
            int width = grid.getWidth();
            int height = scroll.getHeight() - scroll.getPaddingBottom() - scroll.getPaddingTop() - grid.getTop();
            if (width <= 0 || height <= 0 || (previousSize[0] == width && previousSize[1] == height)) return;
            previousSize[0] = width;
            previousSize[1] = height;
            panelIcons.reset();
            grid.removeAllViews();
            readingViews.clear();
            gameTiles.clear();
            int gap = dp(8);
            var geometry = new MobileGrid.Geometry(width, height, Math.min(landscape() ? 6 : 4, width / dp(105)),
                    cols, rows, scale, gap, rawDp(48), dp(6));
            var placement = new MobileGrid(geometry.columns);
            for (int i = 0; i < cells.length(); i++) {
                JSONObject tile = cells.optJSONObject(i);
                if (tile == null) continue;
                String id = tile.optString("id");
                if (id.isEmpty()) continue;
                JSONObject app = apps.get(id);
                if (app == null && !tile.has("title")) continue;
                var slot = placement.add(tile.optInt("columns", 1), tile.optInt("rows", 1));
                int w = geometry.pitchX * slot.columns - gap, h = geometry.pitchY * slot.rows - gap;
                View card;
                if (app != null) card = appCard(id, app, enabled, w, h, geometry.iconScale);
                else {
                    var widget = new MobileWidgetCard(this, appearance.style(), tile, w, h);
                    readingViews.put(id, widget);
                    card = widget;
                }
                var position = new FrameLayout.LayoutParams(w, h);
                position.leftMargin = slot.column * geometry.pitchX;
                position.topMargin = slot.row * geometry.pitchY + dp(6);
                position.bottomMargin = gap;
                grid.addView(card, position);
            }
            panelIcons.load(link, panel.optString("panelRevision"));
            scroll.contentReady();
            scheduleMetrics(0);
        };
        View.OnLayoutChangeListener resize = (v, l, t, r, b, oldL, oldT, oldR, oldB) -> {
            if (panelDraw != viewId) return;
            grid.removeCallbacks(fill);
            grid.post(fill);
        };
        scroll.addOnLayoutChangeListener(resize);
        grid.addOnLayoutChangeListener(resize);
        // The layout can contain Base64 icons on older PCs. Don't serialize them
        // on the main thread just to decide whether to animate the grid.
        StringBuilder key = new StringBuilder(landscape() ? "wide:" : "tall:").append(interfaceScale())
                .append(':').append(cols).append('x').append(rows).append(':').append(scale);
        for (int i = 0; i < cells.length(); i++) {
            var cell = cells.optJSONObject(i);
            if (cell != null) key.append('/').append(cell.optString("id"))
                    .append(':').append(cell.optInt("columns", 1)).append('x').append(cell.optInt("rows", 1));
        }
        String scene = key.toString();
        if (!scene.equals(lastBoard)) {
            lastBoard = scene;
            if (motionEnabled()) {
                grid.setAlpha(0f);
                grid.setTranslationY(dp(8));
                grid.animate().alpha(1f).translationY(0f).setDuration(210)
                        .setInterpolator(new android.view.animation.DecelerateInterpolator()).start();
            }
        }
    }

    boolean motionEnabled() {
        return android.animation.ValueAnimator.areAnimatorsEnabled() &&
                getPreferences(MODE_PRIVATE).getBoolean("panel-motion", true);
    }

    private View appCard(String id, JSONObject app, boolean enabled, int width, int height, int iconScale) {
        String label = app.optString("title");
        String action = app.optString("imAction");
        String badge = "launch".equals(action) ? "Сборка" : "join".equals(action) ? "Войти" :
                "host".equals(action) ? "Свой сервер" : "";
        int separator = label.indexOf(" · ");
        String title = !badge.isEmpty() && separator >= 0 ? label.substring(separator + 3) : label;
        String verb = "launch".equals(action) ? "Запустить сборку " : "join".equals(action) ? "Войти на сервер " :
                "host".equals(action) ? "Запустить сервер " : "Запустить ";
        var square = column();
        square.setGravity(Gravity.CENTER);
        boolean compact = height < dp(96);
        int padding = dp(compact ? 4 : 6);
        square.setPadding(padding, padding, padding, padding);
        if (title.isEmpty()) return square;
        View icon = appIcon(app.optString("icon"), app.optString("iconHash"), title, id);
        int edge = Math.min(width, height);
        int iconSize = Math.max(1, Math.min(Math.min(dp(144), edge - 2 * padding),
                Math.round(edge * .54f * iconScale / 100f)));
        square.addView(icon, new LinearLayout.LayoutParams(iconSize, iconSize));
        var caption = label(title, compact ? 10 : 12, PAPER, true);
        caption.setIncludeFontPadding(false);
        int captionGap = compact ? 2 : 4;
        boolean named = height >= dp(64) && width >= dp(58) &&
                height - 2 * padding >= caption.getLineHeight() + dp(captionGap + 24);
        if (!named) {
            caption.setVisibility(View.GONE);
            square.setTooltipText(title);
        }
        caption.setGravity(Gravity.CENTER);
        caption.setMaxLines(2);
        caption.setEllipsize(TextUtils.TruncateAt.END);
        add(square, caption, captionGap);
        var state = label("", 10, INK, true);
        state.setIncludeFontPadding(false);
        state.setGravity(Gravity.CENTER);
        state.setSingleLine(true);
        state.setPadding(dp(4), dp(1), dp(4), dp(1));
        add(square, state, 4);
        final var look = appearance.style();
        final int[] previous = {-1};
        Runnable paint = () -> {
            boolean online = Boolean.TRUE.equals(pcOnline);
            boolean active = online && enabled && id.equals(gameShortcut);
            boolean waiting = enabled && online && id.equals(pendingLaunch);
            boolean pending = active && gameStarting;
            boolean blocked = busy && !waiting && !pending;
            boolean actionable = online && enabled && !pending && !busy;
            int visual = (online ? 1 : 0) | (active ? 2 : 0) | (waiting ? 4 : 0) | (pending ? 8 : 0)
                    | (busy ? 16 : 0) | (waiting && showLaunchWait ? 32 : 0) | (blocked && pendingLaunch != null ? 64 : 0);
            if (visual == previous[0]) return;
            int old = previous[0];
            previous[0] = visual;
            if (square.isEnabled() && !actionable) square.cancelPendingInputEvents();
            square.setEnabled(actionable);
            square.setFocusable(actionable);
            square.setAlpha(enabled && online && !blocked ? 1f : .52f);
            if (old < 0 || ((old ^ visual) & 2) != 0) {
                var glass = MobileConnections.glass(this, look, 19, active);
                square.setBackground(new RippleDrawable(ColorStateList.valueOf(MobileAppearance.alpha(look.accent, 24)), glass, null));
                state.setTextColor(active ? look.accentText() : look.accentOn(look.surface));
                state.setBackground(active ? shape(MINT, 8, 0) : null);
            }
            square.setContentDescription(!online ? title + " · нет связи с ПК" :
                    !enabled ? title + " · запуск отключён на ПК" :
                    blocked ? title + (pendingLaunch == null ? " · обновляем панель" : " · ожидаем ответ ПК") :
                    (pending ? "Запускается " : waiting ? "Ожидаем ответ ПК, " : active ? "Продолжить " : verb) + title);
            boolean marked = pending || waiting && showLaunchWait || active || !badge.isEmpty();
            String marker = pending ? "Запуск…" : waiting && showLaunchWait ? "Ждём ПК…" : active ? "Продолжить" : badge;
            if (!marker.contentEquals(state.getText())) state.setText(marker);
            int available = height - 2 * padding;
            int line = Math.max(dp(compact ? 14 : 16), caption.getLineHeight());
            int badgeHeight = Math.max(dp(14), state.getLineHeight() + 2 * dp(1)) + dp(4);
            boolean showBadge = named && marked && !compact && available >= line + dp(captionGap + 24) + badgeHeight;
            state.setVisibility(showBadge ? View.VISIBLE : View.GONE);
            if (showBadge) available -= badgeHeight;
            if (named) {
                int lines = compact || available < line * 2 + dp(captionGap + 32) ? 1 : 2;
                if (caption.getMaxLines() != lines) caption.setMaxLines(lines);
                available -= lines * line + dp(captionGap);
            }
            int size = Math.max(1, Math.min(iconSize, available));
            var params = icon.getLayoutParams();
            if (params.height != size) {
                params.width = params.height = size;
                icon.setLayoutParams(params);
            }
        };
        gameTiles.put(id, paint);
        paint.run();
        if (enabled) {
            square.setOnClickListener(view -> {
                if (view.isEnabled() && gameTiles.get(id) == paint) launch(id, title, action);
            });
            if (motionEnabled()) square.setOnTouchListener((view, event) -> {
                int touchAction = event.getActionMasked();
                boolean press = touchAction == android.view.MotionEvent.ACTION_DOWN;
                if (press || touchAction == android.view.MotionEvent.ACTION_UP || touchAction == android.view.MotionEvent.ACTION_CANCEL) {
                    float scale = press ? .965f : 1f;
                    view.animate().scaleX(scale).scaleY(scale).setDuration(press ? 85 : 145)
                            .setInterpolator(new android.view.animation.DecelerateInterpolator()).start();
                }
                return false;
            });
        }
        return square;
    }

    private void readGame(JSONObject reply) {
        var game = reply != null && panel != null && panel.optBoolean("canLaunch") ? reply.optJSONObject("game") : null;
        gameRevision = game == null ? null : game.optString("revision", null);
        gameShortcut = game == null ? null : game.optString("shortcut", null);
        gameStarting = game != null && game.optBoolean("starting");
    }

    private void repaintGame(String id) {
        Runnable paint = gameTiles.get(id);
        if (paint != null) paint.run();
    }


    private boolean metricsVisible() {
        return foreground && !closing && !chatVisible && !localVisible && Boolean.TRUE.equals(pcOnline) &&
                link != null && panel != null && panel.optBoolean("canReadMetrics") && !readingViews.isEmpty();
    }

    private void stopMetrics() {
        ui.removeCallbacks(checkMetrics);
        var socket = metricsSocket;
        metricsSocket = null;
        if (socket != null) try { socket.close(); } catch (IOException ignored) { }
    }

    private void scheduleMetrics(long delay) {
        ui.removeCallbacks(checkMetrics);
        if (metricsSocket == null && metricsVisible()) ui.postDelayed(checkMetrics, delay);
    }

    private final Runnable checkMetrics = () -> readMetrics();

    private void readMetrics() {
        if (!metricsVisible() || metricsSocket != null) return;
        OrbitLink computer = link;
        var socket = new Socket();
        metricsSocket = socket;
        int view = panelDraw;
        boolean horizontal = landscape();
        // A slow launch or tray restore must not pause the widgets. The socket
        // also identifies this board even after reconnecting to the same PC.
        run(telemetryIo, () -> {
            try (socket) { return computer.metrics(horizontal, socket); }
        }, response -> {
            if (metricsSocket != socket) return;
            metricsSocket = null;
            if (computer == link && view == panelDraw && metricsVisible()) {
                String state = response.optString("state");
                if ("denied".equals(state) || "changed".equals(state)) {
                    readingViews.values().forEach(MobileWidgetCard::clear);
                    if (panelRevision() == null && !busy) refresh();
                    else if (presenceSocket == null) schedulePresence(0);
                    scheduleMetrics(3200);
                    return;
                }
                JSONArray readings = response.optJSONArray("readings");
                if (readings != null) {
                    var updated = new HashSet<String>();
                    for (int i = 0; i < readings.length(); i++) {
                        JSONObject item = readings.optJSONObject(i);
                        if (item == null) continue;
                        String id = item.optString("id");
                        var field = readingViews.get(id);
                        if (field == null) continue;
                        updated.add(id);
                        double number = item.optDouble("value", Double.NaN);
                        field.update(number, item.optString("text", "—"));
                    }
                    readingViews.forEach((id, field) -> { if (!updated.contains(id)) field.clear(); });
                }
            }
            scheduleMetrics(view == panelDraw ? 3200 : 0);
        }, error -> {
            if (metricsSocket != socket) return;
            metricsSocket = null;
            if (computer == link && view == panelDraw) readingViews.values().forEach(MobileWidgetCard::clear);
            scheduleMetrics(4200);
        });
    }


    private View appIcon(String encoded, String hash, String title, String id) {
        var initial = label(title.substring(0, title.offsetByCodePoints(0, 1)).toUpperCase(java.util.Locale.ROOT),
                landscape() ? 22 : 24, PAPER, true);
        initial.setGravity(Gravity.CENTER);
        var look = appearance.style();
        int fallback = look.originalSurface() && look.accent == MobileAppearance.DEFAULT.accent
                ? TILE_COLORS[Math.floorMod(id.hashCode(), TILE_COLORS.length)] : 0xFF2C5154;
        initial.setBackground(shape(fallback, 13, 0));
        initial.setTextColor(MobileAppearance.textOn(look.material(fallback)));
        if (hash.length() != 64 && (encoded.isEmpty() || encoded.length() > 3600)) return initial;
        var frame = new FrameLayout(this);
        frame.addView(initial, -1, -1);
        var image = new ImageView(this);
        image.setScaleType(ImageView.ScaleType.FIT_CENTER);
        frame.addView(image, -1, -1);
        panelIcons.show(image, encoded, hash, id, () -> initial.setVisibility(View.INVISIBLE));
        return frame;
    }

    private void pair() {
        if (busy || nameDraft.trim().isEmpty()) { update("Введите имя телефона."); return; }
        OrbitLink wanted;
        try { wanted = OrbitLink.invite(codeDraft, device); }
        catch (Exception error) {
            MobileDiagnostics.note(Event.PANEL_PAIR, Status.INVALID);
            update("Вставьте действующий код привязки Orbit.");
            return;
        }
        MobileDiagnostics.note(Event.PANEL_PAIR, Status.START);
        busy = true;
        update("Подключаемся к компьютеру…");
        draw();
        run(() -> wanted.begin(nameDraft.trim()), response -> {
            busy = false;
            if (!"pending".equals(response.optString("state"))) {
                MobileDiagnostics.note(Event.PANEL_REJECTED, Status.DENIED);
                update("Код занят или истёк. Создайте новый на ПК.");
                draw();
                return;
            }
            pending = wanted;
            MobileDiagnostics.note(Event.PANEL_APPROVAL, Status.PENDING);
            comparison = response.optString("comparison");
            waitUntil = SystemClock.elapsedRealtime() + 120000;
            update("");
            draw();
            schedulePairCheck(900);
        }, this::networkFailure);
    }

    private final Runnable checkPair = () -> {
        OrbitLink wanted = pending;
        if (wanted == null || !foreground) return;
        if (SystemClock.elapsedRealtime() >= waitUntil) {
            MobileDiagnostics.note(Event.PANEL_TIMED_OUT, Status.TIMEOUT);
            pending = null;
            update("Время подтверждения вышло. Создайте новый код на ПК.");
            draw();
            return;
        }
        long ticket = store.saveTicket();
        run(() -> {
            JSONObject result = wanted.pairStatus();
            if ("paired".equals(result.optString("state"))) store.save(wanted, ticket);
            return result;
        }, response -> {
            switch (response.optString("state")) {
                case "paired":
                    MobileDiagnostics.note(Event.PANEL_LINKED);
                    discardAssistantChat();
                    savePcBackgroundCalls(false);
                    link = wanted;
                    appearance.restoreLink(wanted);
                    pending = null;
                    codeDraft = "";
                    computer = response.optString("name", "Компьютер");
                    pcOnline = true;
                    if (response.has("tiles")) {
                        setPanel(response);
                        update("");
                        draw();
                    } else { draw(); refresh(); }
                    schedulePresence(panelRevision() == null ? 22000 : 0);
                    break;
                case "pending":
                    schedulePairCheck(1000);
                    break;
                default:
                    pending = null;
                    MobileDiagnostics.note(Event.PANEL_REJECTED, Status.DENIED);
                    update("Компьютер завершил запрос. При необходимости создайте новый код.");
                    draw();
            }
        }, error -> {
            MobileDiagnostics.failure(Event.PANEL_APPROVAL, error);
            update(networkMessage(error));
            if (error instanceof SSLHandshakeException) {
                pending = null;
                draw();
            } else schedulePairCheck(2200);
        });
    };

    private void schedulePairCheck(long delay) {
        ui.removeCallbacks(checkPair);
        if (foreground) ui.postDelayed(checkPair, delay);
    }

    private void paintConnection() {
        if (boardHeader != null) boardHeader.paint();
    }

    private void paintBoardState() {
        paintConnection();
        for (var paint : gameTiles.values()) paint.run();
    }

    private void schedulePresence(long delay) {
        ui.removeCallbacks(checkPresence);
        if (foreground && !localVisible && link != null && !accessRevoked) ui.postDelayed(checkPresence, delay);
    }

    private void stopPresence() {
        ui.removeCallbacks(checkPresence);
        var socket = presenceSocket;
        presenceSocket = null;
        if (socket != null) try { socket.close(); } catch (IOException ignored) { }
    }

    private String panelRevision() {
        return chatVisible || panel == null ? null : panel.optString("panelRevision", null);
    }

    private boolean receivePresence(OrbitLink target, Socket socket) {
        if (presenceSocket != socket) return false;
        presenceSocket = null;
        return foreground && !localVisible && link == target;
    }

    private final Runnable checkPresence = () -> {
        OrbitLink target = link;
        if (!foreground || localVisible || localOpening || target == null) return;
        if (presenceSocket != null) return;
        // Keep listening for permission changes while the launch has its own request in flight.
        if (busy && (pendingLaunch == null || !Boolean.TRUE.equals(pcOnline)) || recovery != null) {
            schedulePresence(1200);
            return;
        }
        if (Boolean.FALSE.equals(pcOnline) && panel != null && !chatVisible) { refresh(); return; }
        String revision = panelRevision();
        String knownGame = revision == null ? null : gameRevision;
        var size = panelSize;
        var socket = new Socket();
        presenceSocket = socket;
        run(presenceIo, () -> {
            try (socket) { return target.presence(revision, knownGame, socket, size); }
        }, reply -> {
            if (!receivePresence(target, socket)) return;
            String state = reply.optString("state");
            if ("activity".equals(state)) {
                if (!Boolean.TRUE.equals(pcOnline)) {
                    if (!busy) refresh(); else schedulePresence(800);
                    return;
                }
                if (!chatVisible && revision != null && revision.equals(panelRevision()) &&
                        revision.equals(reply.optString("panelRevision")) && reply.has("game")) {
                    String previous = gameShortcut;
                    readGame(reply);
                    repaintGame(previous);
                    if (gameShortcut != null && !gameShortcut.equals(previous)) repaintGame(gameShortcut);
                    schedulePresence(0);
                } else schedulePresence(800);
                return;
            }
            if ("panel".equals(state)) {
                if ((!busy || pendingLaunch != null) && !chatVisible && revision != null && revision.equals(panelRevision())) useAddress(target, reply);
                else schedulePresence(800);
                return;
            }
            if ("online".equals(state)) {
                stopRecovery();
                if (!Boolean.TRUE.equals(pcOnline) || panel == null) {
                    if (!busy) refresh();
                    else schedulePresence(3500);
                    return;
                }
                pcOnline = true;
                if (reply.has("appearance") && appearance.remote(link, reply)) draw();
                paintConnection();
                schedulePresence(panelRevision() == null ? 25000 : 0);
                return;
            }
            if ("denied".equals(state)) panelDenied();
            else schedulePresence(1800);
        }, error -> {
            if (!receivePresence(target, socket)) return;
            MobileDiagnostics.failure(Event.PANEL_OFFLINE, error);
            pcOnline = false;
            stopMetrics();
            readingViews.values().forEach(MobileWidgetCard::clear);
            paintBoardState();
            schedulePresence(9000);
            recoverAddress(target);
        });
    };

    private void stopRecovery() {
        if (recovery != null) recovery.close();
        recovery = null;
    }

    private void recoverAddress(OrbitLink previous) {
        if (closing || !foreground || localVisible || localOpening || recovery != null || link != previous) return;
        var search = new MobilePcDiscovery(this);
        MobileDiagnostics.note(Event.PANEL_RECOVERY, Status.START);
        recovery = search;
        long ticket = store.saveTicket();
        run(recoveryIo, () -> search.find(previous), result -> {
            if (recovery != search) return;
            stopRecovery();
            MobileDiagnostics.note(Event.PANEL_RECOVERY, result == null ? Status.UNREACHABLE : Status.OK);
            if (result == null || busy || link != previous || !foreground || localVisible || localOpening) return;
            useAddress(result.link, result.panel);
            run(() -> { store.save(result.link, ticket); return true; }, saved -> {}, error -> {
                if (link == result.link) update("Новый адрес используется, но сохранить его не удалось.");
            });
        }, error -> {
            if (recovery == search) {
                MobileDiagnostics.failure(Event.PANEL_RECOVERY, error);
                stopRecovery();
            }
        });
    }

    private void useAddress(OrbitLink next, JSONObject response) {
        stopPresence();
        if (assistantChat != null && panel != null && !OrbitLink.grantOf(panel).equals(OrbitLink.grantOf(response)))
            discardAssistantChat();
        if (link != next && assistantChat != null) assistantChat.changeLink(next.forChats(response));
        link = next;
        setPanel(response);
        if (!Boolean.TRUE.equals(pcOnline)) MobileDiagnostics.note(Event.PANEL_ONLINE);
        pcOnline = true;
        computer = response.optString("name", "Компьютер");
        if (assistantCalls != null && panel.optBoolean("canControlCalls")) assistantCalls.permissionRefreshed();
        if (assistantIncoming != null && panel.optBoolean("canWatchCalls")) assistantIncoming.permissionRefreshed();
        update("");
        draw();
        schedulePresence(panelRevision() == null ? 25000 : 0);
    }

    private void refresh() {
        OrbitLink selected = link;
        if (selected == null || busy) return;
        MobileDiagnostics.note(Event.PANEL_REFRESH, Status.START);
        stopPresence();
        busy = true;
        paintBoardState();
        update("Получаем панель с компьютера…");
        var size = panelSize;
        run(() -> selected.panel(size), response -> {
            busy = false;
            stopRecovery();
            switch (response.optString("state")) {
                case "panel": useAddress(selected, response); break;
                case "denied": panelDenied(); break;
                default:
                    paintBoardState();
                    update("Компьютер ещё обрабатывает запрос. Пробуем снова…");
                    scheduleMetrics(0);
                    schedulePresence(1400);
            }
        }, error -> {
            networkFailure(error);
            schedulePresence(9000);
            recoverAddress(selected);
        });
    }

    private void panelDenied() {
        MobileDiagnostics.note(Event.PANEL_DENIED, Status.DENIED);
        stopPresence();
        stopRecovery();
        setPanel(null);
        accessRevoked = true;
        pcOnline = false;
        update("");
        draw();
    }

    private void launch(String id, String title, String action) {
        OrbitLink selected = link;
        if (selected == null || busy || !foreground || chatVisible || localVisible || !Boolean.TRUE.equals(pcOnline) ||
                panel == null || !panel.optBoolean("canLaunch") || id.equals(gameShortcut) && gameStarting) return;
        MobileDiagnostics.note(Event.PANEL_LAUNCH, Status.START);
        boolean resume = id.equals(gameShortcut);
        String resumeRevision = resume ? gameRevision : null;
        busy = true;
        pendingLaunch = id;
        update("");
        paintBoardState();
        // Don't resize the artwork for fast local acknowledgements.
        Runnable waiting = () -> {
            if (link == selected && id.equals(pendingLaunch)) {
                showLaunchWait = true;
                repaintGame(id);
            }
        };
        ui.postDelayed(waiting, 180);
        Runnable finish = () -> {
            ui.removeCallbacks(waiting);
            busy = false;
            pendingLaunch = null;
            showLaunchWait = false;
            paintBoardState();
        };
        run(() -> selected.launch(id, resumeRevision), response -> {
            finish.run();
            if (link != selected || panel == null || !panel.optBoolean("canLaunch")) return;
            MobileDiagnostics.note(Event.PANEL_LAUNCH, "accepted".equals(response.optString("state")) ?
                    Status.OK : "busy".equals(response.optString("state")) ? Status.PENDING : Status.REFUSED);
            switch (response.optString("state")) {
                case "accepted":
                    update("");
                    String message = resume ? "Возврат к «" : "join".equals(action) ? "Вход на сервер «" :
                            "host".equals(action) ? "Запуск сервера «" : "launch".equals(action) ? "Запуск сборки «" : "Запуск «";
                    android.widget.Toast.makeText(this, message + title + "»",
                            android.widget.Toast.LENGTH_SHORT).show();
                    break;
                case "duplicate": update("Эта команда уже отправлена."); break;
                case "changed":
                    android.widget.Toast.makeText(this, "Состояние игры изменилось. Обновляем панель.",
                            android.widget.Toast.LENGTH_SHORT).show();
                    refresh();
                    break;
                case "busy": update("Компьютер ещё обрабатывает предыдущую команду."); break;
                case "unavailable":
                    update(resume ? "Не удалось вернуть окно. Проверьте приложение на ПК." :
                            action.isEmpty() ? "Не удалось открыть приложение на ПК. Проверьте его значок в трее." :
                            "Действие недоступно. Проверьте сборку или сервер в ImLauncher на ПК.");
                    schedulePresence(650);
                    break;
                case "denied": panelDenied(); break;
                default:
                    update("Запуск недоступен. Проверьте разрешение на ПК.");
                    schedulePresence(650);
            }
        }, error -> {
            finish.run();
            if (link != selected || panel == null || !panel.optBoolean("canLaunch")) return;
            networkFailure(error);
            stopPresence();
            schedulePresence(6000);
            recoverAddress(selected);
        });
    }

    private void openLocalChats() {
        if (!MobileEdition.CHAT || closing || busy || localOpening) return;
        stopRecovery();
        stopPresence();
        if (localMessenger != null) { showLocalChats(); return; }
        localOpening = true;
        update("Открываем чаты…");
        draw();
        loadLocalProfile();
    }

    // A visible network directory may need contacts before the user visits
    // Chats. Share one load with a simultaneous request to open the list.
    private void loadLocalProfile() {
        if (!MobileEdition.CHAT || loadingLocalProfile || closing || localMessenger != null) return;
        loadingLocalProfile = true;
        io.execute(() -> {
            try {
                var prepared = new LanMessenger(this);
                ui.post(() -> {
                    if (closing) { prepared.close(); return; }
                    loadingLocalProfile = false;
                    if (!localOpening && !NetworkDiscovery.lanVisible()) { prepared.close(); return; }
                    localMessenger = prepared;
                    NetworkDiscovery.opened(prepared);
                    localCalls = new LanCalls(this, localMessenger);
                    if (localOpening) {
                        localOpening = false;
                        showLocalChats();
                    } else refreshLocalNetwork();
                });
            } catch (Exception error) {
                ui.post(() -> {
                    loadingLocalProfile = false;
                    if (closing || !localOpening) return;
                    localOpening = false;
                    MobileDiagnostics.failure(Event.CHAT_PROFILE_FAILURE, error);
                    update("Не удалось открыть хранилище локальных чатов.");
                    draw();
                    schedulePresence(0);
                });
            }
        });
    }

    private void showLocalChats() {
        MobileDiagnostics.note(Event.CHAT_OPEN);
        if (localChatScreen == null)
            localChatScreen = new MobileChatScreen(this, localMessenger, this::leaveLocalChats, this::leaveLocalChats);
        if (assistantChat != null) assistantChat.active(false);
        chatVisible = false;
        localVisible = true;
        syncCallControls();
        ui.removeCallbacks(checkMetrics);
        stopPresence();
        getPreferences(MODE_PRIVATE).edit().putBoolean("local-mode", true).apply();
        localCalls.foreground(foreground);
        syncLocalAvailability();
        localChatScreen.active(foreground);
        draw();
        if (foreground) localChatScreen.showRequestedChat();
    }

    private void leaveLocalChats() {
        if (!MobileEdition.PANEL) {
            moveTaskToBack(true);
            return;
        }
        localVisible = false;
        localChatScreen.releaseMemberMedia();
        localChatScreen.active(false);
        localCalls.leave();
        refreshLocalNetwork();
        getPreferences(MODE_PRIVATE).edit().putBoolean("local-mode", false).apply();
        update("");
        draw();
        if (link != null) refresh();
    }

    private void openChats() {
        if (!MobileEdition.CHAT || link == null || panel == null || !panel.optBoolean("canUseChats")) return;
        if (assistantChat == null) assistantChat = new MobileChatScreen(this, link.forChats(panel), this::leaveChats, this::chatsDenied);
        chatVisible = true;
        ui.removeCallbacks(checkMetrics);
        stopPresence();
        schedulePresence(0);
        draw();
        assistantChat.active(foreground);
    }

    void requestCallMedia(String permission, java.util.function.Consumer<Boolean> reply) {
        if (checkSelfPermission(permission) == android.content.pm.PackageManager.PERMISSION_GRANTED) {
            reply.accept(true);
            return;
        }
        if (mediaPermissionResult != null) { reply.accept(false); return; }
        mediaPermissionResult = reply;
        requestPermissions(new String[] { permission }, REQUEST_CALL_MEDIA);
    }

    @Override public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] results) {
        super.onRequestPermissionsResult(requestCode, permissions, results);
        if (EmbeddedMemberMedia.permission(this, requestCode, permissions, results)) return;
        if (requestCode == REQUEST_CALL_MEDIA && mediaPermissionResult != null) {
            var reply = mediaPermissionResult;
            mediaPermissionResult = null;
            reply.accept(results.length == 1 && results[0] == android.content.pm.PackageManager.PERMISSION_GRANTED);
        }
    }

    @SuppressWarnings("deprecation")
    void requestCallScreen(boolean soundAvailable, java.util.function.BiConsumer<Intent, Boolean> reply) {
        if (screenConsentResult != null) { reply.accept(null, false); return; }
        if (soundAvailable && Build.VERSION.SDK_INT >= 29 &&
                checkSelfPermission(android.Manifest.permission.RECORD_AUDIO) == android.content.pm.PackageManager.PERMISSION_GRANTED) {
            new OrbitSheet.Builder(this).setTitle("Показ экрана")
                    .setMessage("Со звуком можно показать весь экран и передать разрешённый звук игр и приложений. Зрители слышат его, пока смотрят показ.")
                    .setNegativeButton("Без звука", (dialog, button) -> openScreenConsent(false, reply))
                    .setPositiveButton("Экран со звуком", (dialog, button) -> openScreenConsent(true, reply))
                    .setOnCancelListener(dialog -> reply.accept(null, false))
                    .show();
        } else openScreenConsent(false, reply);
    }

    @SuppressWarnings("deprecation")
    private void openScreenConsent(boolean audio, java.util.function.BiConsumer<Intent, Boolean> reply) {
        if (screenConsentResult != null) { reply.accept(null, false); return; }
        try {
            var manager = getSystemService(android.media.projection.MediaProjectionManager.class);
            screenConsentResult = result -> reply.accept(result, audio);
            Intent consent = audio && Build.VERSION.SDK_INT >= 34
                    ? manager.createScreenCaptureIntent(android.media.projection.MediaProjectionConfig.createConfigForDefaultDisplay())
                    : manager.createScreenCaptureIntent();
            startActivityForResult(consent, REQUEST_CALL_SCREEN);
        } catch (RuntimeException error) {
            screenConsentResult = null;
            reply.accept(null, false);
        }
    }

    boolean canUseChatPhotos() {
        return panel != null && panel.optBoolean("canSendPhotos");
    }

    boolean canUseChatSound() {
        return panel != null && panel.optBoolean("canUseChatSound");
    }

    boolean canUseChatFiles() { return panel != null && panel.optBoolean("canUseChatFiles"); }

    boolean canDeleteChatMessages() {
        return panel != null && panel.optBoolean("canDeleteMessages");
    }

    boolean pickChatPhoto(boolean camera, java.util.function.BiConsumer<Uri, Runnable> result) {
        if (photoResult != null) return false;
        try {
            Intent intent;
            if (camera) {
                captureUri = PhotoCaptureProvider.create(this);
                intent = new Intent(MediaStore.ACTION_IMAGE_CAPTURE);
                intent.putExtra(MediaStore.EXTRA_OUTPUT, captureUri);
                intent.setClipData(ClipData.newRawUri("Фото Orbit", captureUri));
                intent.addFlags(CAPTURE_FLAGS);
            } else {
                intent = new Intent(Intent.ACTION_OPEN_DOCUMENT);
                intent.addCategory(Intent.CATEGORY_OPENABLE);
                intent.setType("image/*");
                intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
            }
            photoResult = result;
            startActivityForResult(intent, camera ? CAPTURE_CHAT_PHOTO : PICK_CHAT_PHOTO);
            return true;
        } catch (Exception error) {
            photoResult = null;
            if (captureUri != null) releaseCapture(captureUri);
            captureUri = null;
            return false;
        }
    }

    boolean pickChatAudio(java.util.function.BiConsumer<Uri, Runnable> result) {
        return selectChatDocument(new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("audio/*"), PICK_CHAT_AUDIO, result);
    }

    boolean pickChatFile(java.util.function.BiConsumer<Uri, Runnable> result) {
        return selectChatDocument(new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("*/*"), PICK_CHAT_FILE, result);
    }

    boolean saveChatFile(String name, java.util.function.BiConsumer<Uri, Runnable> result) {
        int dot = name.lastIndexOf('.');
        String mime = dot < 0 ? null : android.webkit.MimeTypeMap.getSingleton()
                .getMimeTypeFromExtension(name.substring(dot + 1).toLowerCase(java.util.Locale.ROOT));
        var intent = new Intent(Intent.ACTION_CREATE_DOCUMENT).setType(mime == null ? "application/octet-stream" : mime)
                .putExtra(Intent.EXTRA_TITLE, name).addFlags(Intent.FLAG_GRANT_WRITE_URI_PERMISSION);
        return selectChatDocument(intent, SAVE_CHAT_FILE, result);
    }

    private boolean selectChatDocument(Intent intent, int request, java.util.function.BiConsumer<Uri, Runnable> result) {
        if (photoResult != null) return false;
        try {
            intent.addCategory(Intent.CATEGORY_OPENABLE);
            if (request != SAVE_CHAT_FILE) intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
            photoResult = result;
            startActivityForResult(intent, request);
            return true;
        } catch (RuntimeException error) {
            photoResult = null;
            return false;
        }
    }

    @Override protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (MobileDiagnostics.result(this, requestCode, resultCode, data)) return;
        if (EmbeddedMemberMedia.result(this, requestCode, resultCode, data)) return;
        if (requestCode == SCAN_CONTACT) {
            var result = contactScan;
            contactScan = null;
            if (result != null && !closing && localVisible && resultCode == RESULT_OK && data != null) {
                String value = data.getStringExtra(PairScannerActivity.CONTACT_CODE);
                if (value != null) result.accept(value);
            }
            return;
        }
        if (requestCode == SCAN_PAIR_CODE) {
            if (resultCode != RESULT_OK || data == null || link != null || pending != null || localVisible) return;
            String value = data.getStringExtra(PairScannerActivity.CODE);
            if (value == null || !OrbitLink.isPairCode(value)) return;
            codeDraft = value;
            if (busy || nameDraft.trim().isEmpty()) draw();
            else pair();
            return;
        }
        if (requestCode == REQUEST_CALL_SCREEN) {
            var reply = screenConsentResult;
            screenConsentResult = null;
            if (reply != null) reply.accept(resultCode == RESULT_OK ? data : null);
            return;
        }
        if (requestCode != CAPTURE_CHAT_PHOTO && requestCode != PICK_CHAT_PHOTO && requestCode != PICK_CHAT_AUDIO &&
                requestCode != PICK_CHAT_FILE && requestCode != SAVE_CHAT_FILE) return;
        var callback = photoResult;
        photoResult = null;
        Uri camera = captureUri;
        captureUri = null;
        Uri selected = resultCode != RESULT_OK ? null :
                requestCode == CAPTURE_CHAT_PHOTO ? camera : data != null ? data.getData() : null;
        if (camera != null) revokeUriPermission(camera, CAPTURE_FLAGS);
        if (callback != null) callback.accept(selected, () -> {
            if (camera != null) PhotoCaptureProvider.remove(this, camera);
        });
        else if (camera != null) PhotoCaptureProvider.remove(this, camera);
    }

    private void releaseCapture(Uri uri) {
        revokeUriPermission(uri, CAPTURE_FLAGS);
        PhotoCaptureProvider.remove(this, uri);
    }

    private void leaveChats() {
        if (assistantChat != null) assistantChat.active(false);
        chatVisible = false;
        stopPresence();
        schedulePresence(0);
        draw();
    }

    private boolean chatQueueCleared;

    private void discardAssistantChat() {
        if (MobileEdition.CURRENT != MobileEdition.COMPLETE) return;
        if (assistantChat != null) assistantChat.close();
        if (!chatQueueCleared) AssistantOutbox.purge(this, link);
        chatQueueCleared = true;
        assistantChat = null;
        chatVisible = false;
    }

    private void chatsDenied() {
        discardAssistantChat();
        if (panel != null) panel.remove("canUseChats");
        update("Доступ к чатам выключен на ПК.");
        draw();
        if (panel != null) {
            stopPresence();
            schedulePresence(0);
        }
    }

    @Override public void onBackPressed() {
        if (localVisible && localChatScreen != null) localChatScreen.back();
        else if (chatVisible && assistantChat != null) assistantChat.back();
        else super.onBackPressed();
    }

    private boolean canControlMusic() {
        return panel != null && panel.optBoolean("canControlMusic");
    }

    private void openMusicRemote() {
        if (link != null && canControlMusic()) musicRemote.open(link);
    }

    private void options(View anchor) {
        var menu = new OrbitSheet.Builder(this).setTitle("Панель компьютера");
        menu.add("Обновить панель", OrbitSymbol.REFRESH, this::refresh).setEnabled(!busy);
        menu.add("Изменить адрес ПК", OrbitSymbol.DISPLAY, this::changeAddress).setEnabled(!busy);
        if (MobileEdition.CHAT)
            menu.add("Чаты на телефоне", OrbitSymbol.CHAT, this::openLocalChats).setEnabled(!busy);
        if (directAvailable) menu.add("Сети", OrbitSymbol.NETWORK, this::openNetworks);
        if (canControlMusic()) menu.add("Музыка на ПК", OrbitSymbol.AUDIO, this::openMusicRemote);
        menu.divider();
        boolean motion = getPreferences(MODE_PRIVATE).getBoolean("panel-motion", true);
        menu.toggle("Анимации пульта", motion).setOnCheckedChangeListener((button, on) -> {
            getPreferences(MODE_PRIVATE).edit().putBoolean("panel-motion", on).apply();
            draw();
        });
        if (canReceivePcCalls()) {
            var calls = menu.toggle("Звонки с ПК в фоне", pcBackgroundCallsEnabled());
            calls.setOnCheckedChangeListener((button, on) -> {
                menu.dismiss();
                setPcBackgroundCalls(on);
            });
        }
        menu.add("Оформление", OrbitSymbol.LOOK, this::showAppearance);
        menu.add("Обновления", OrbitSymbol.UPDATE, this::showUpdates);
        menu.add("Диагностика", OrbitSymbol.FILE, this::showDiagnostics);
        menu.add("Забыть ПК на телефоне", OrbitSymbol.DELETE, this::forget);
        menu.show();
    }

    boolean canOpenContact() { return !closing && foreground && localVisible && directAvailable; }

    void openDirect() {
        if (closing || !foreground || !directAvailable) return;
        MobileConnections.open(this, false, null);
    }

    void openNetworks() {
        if (closing || !foreground || !directAvailable) return;
        MobileConnections.open(this, true, null);
    }

    MobileAppearance connectionTheme() { return appearance.style(); }

    void showUpdates() { updates.show(); }
    void showDiagnostics() { MobileDiagnostics.show(this); }

    void showAppearance() { appearance.edit(); }


    void appearanceChanged() { if (!closing) draw(); }

    void showThemedRoot(View content) { appearance.show(content); }

    int themeColor(int color) { return appearance.style().label(color); }

    void paintHeader(TextView text, int color) {
        var look = appearance.style();
        text.setTextColor(color == MINT ? look.accentOn(look.background) : color == MUTED ? look.headerMuted() : look.headerText());
        if (appearance.image() != null) {
            boolean light = look.headerText() == PAPER || look.headerText() == Color.WHITE;
            text.setShadowLayer(rawDp(4), 0, rawDp(1), light ? Color.BLACK : Color.WHITE);
        }
    }

    private int interfaceScale() { return appearance.scale(); }

    private void setPanel(JSONObject next) {
        if (next == null) {
            panelIcons.clear();
            panelSize = new OrbitLink.PanelSize();
            boardScrollY[0] = boardScrollY[1] = 0;
        }
        // Revocation also applies to a chat left behind the remote or the local client.
        if (next == null || !next.optBoolean("canUseChats")) discardAssistantChat();
        else chatQueueCleared = false;
        accessRevoked = false;
        panel = next;
        gameTiles.clear();
        readGame(next);
        appearance.remote(link, next);
    }

    private void changeAddress() {
        if (busy || link == null) return;
        OrbitLink previous = link;
        var address = field("IP:порт", previous.host + ":" + previous.port, 25, false);
        new OrbitSheet.Builder(this).setTitle("Адрес компьютера").setView(address)
                .setNegativeButton("Отмена", null).setPositiveButton("Проверить", (dialog, button) -> {
                    String[] parts = address.getText().toString().trim().split(":", -1);
                    OrbitLink next;
                    try {
                        if (parts.length > 2) throw new IllegalArgumentException();
                        next = previous.withAddress(parts[0], parts.length == 1 ? previous.port : Integer.parseInt(parts[1]));
                    }
                    catch (Exception error) { update("Введите IPv4 и порт, указанные в Orbit на ПК."); return; }
                    stopRecovery();
                    stopPresence();
                    busy = true;
                    paintBoardState();
                    update("Проверяем новый адрес…");
                    var size = panelSize;
                    long ticket = store.saveTicket();
                    run(() -> {
                        JSONObject result = next.panel(size);
                        if ("panel".equals(result.optString("state"))) store.save(next, ticket);
                        return result;
                    }, result -> {
                        busy = false;
                        if (!"panel".equals(result.optString("state"))) {
                            paintBoardState();
                            update("На новом адресе доступ недоступен.");
                            schedulePresence(0);
                            return;
                        }
                        useAddress(next, result);
                    }, error -> {
                        networkFailure(error);
                        schedulePresence(1800);
                    });
                }).show();
    }

    private void forget() {
        new OrbitSheet.Builder(this).setTitle("Забыть этот компьютер?")
                .setMessage("Очередь неотправленных сообщений этого ПК будет удалена. Для нового подключения потребуется подтверждение.")
                .setNegativeButton("Отмена", null).destructive(OrbitSheet.BUTTON_POSITIVE, "Забыть", (dialog, button) -> {
                    stopRecovery();
                    stopPresence();
                    generation++;
                    pendingLaunch = null;
                    showLaunchWait = false;
                    readingViews.clear();
                    stopMetrics();
                    forgetLink();
                    discardAssistantChat();
                    link = null;
                    setPanel(null);
                    busy = false;
                    computer = "Компьютер";
                    update("");
                    draw();
                }).show();
    }

    private void networkFailure(Exception error) {
        MobileDiagnostics.failure(Event.PANEL_OFFLINE, error);
        busy = false;
        if (link != null) pcOnline = false;
        update(networkMessage(error));
        draw();
    }

    static String networkMessage(Exception error) {
        if (error instanceof SSLHandshakeException) return "Не удалось подтвердить сертификат ПК. Проверьте адрес и привязку.";
        if (error instanceof SocketTimeoutException) return "ПК не ответил. Проверьте локальную сеть или VPN.";
        return "Не удалось подключиться. Проверьте адрес и откройте Orbit на ПК.";
    }

    private void update(String text) {
        feedback = text;
        if (status != null) {
            if (!TextUtils.equals(status.getText(), text)) status.setText(text);
            status.setVisibility(text.isEmpty() ? View.GONE : View.VISIBLE);
        }
    }

    private <T> void run(Callable<T> work, java.util.function.Consumer<T> done,
                         java.util.function.Consumer<Exception> fail) {
        run(io, work, done, fail);
    }

    private <T> void run(ExecutorService executor, Callable<T> work, java.util.function.Consumer<T> done,
                         java.util.function.Consumer<Exception> fail) {
        int request = generation;
        executor.execute(() -> {
            try {
                T value = work.call();
                ui.post(() -> { if (!closing && request == generation) done.accept(value); });
            } catch (Exception error) {
                ui.post(() -> { if (!closing && request == generation) fail.accept(error); });
            }
        });
    }

    private LinearLayout card() {
        var box = column();
        box.setPadding(dp(15), dp(16), dp(15), dp(16));
        box.setBackground(shape(0xFF1B363C, 22, STROKE));
        return box;
    }

    LinearLayout column() {
        var layout = new LinearLayout(this);
        layout.setOrientation(LinearLayout.VERTICAL);
        return layout;
    }

    void add(LinearLayout parent, View child, int margin) {
        var place = new LinearLayout.LayoutParams(-1, -2);
        place.topMargin = dp(margin);
        parent.addView(child, place);
    }

    void watch(EditText field, java.util.function.Consumer<String> changed) {
        field.addTextChangedListener(new TextWatcher() {
            @Override public void beforeTextChanged(CharSequence value, int start, int count, int after) { }
            @Override public void onTextChanged(CharSequence value, int start, int before, int count) {
                changed.accept(value.toString());
            }
            @Override public void afterTextChanged(Editable value) { }
        });
    }

    private EditText field(String hint, String value, int limit, boolean code) {
        var edit = new EditText(this);
        edit.setSingleLine(true);
        edit.setFilters(new InputFilter[] { new InputFilter.LengthFilter(limit) });
        edit.setInputType(InputType.TYPE_CLASS_TEXT | (code ? InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD : 0));
        edit.setText(value);
        edit.setHint(hint);
        edit.setTextSize(sp(15));
        edit.setTextColor(themeColor(PAPER));
        edit.setHintTextColor(themeColor(MUTED));
        edit.setPadding(dp(12), dp(8), dp(12), dp(8));
        edit.setMinHeight(dp(47));
        edit.setBackground(shape(0xFF122931, 12, STROKE));
        return edit;
    }

    TextView label(String value, int size, int color, boolean bold) {
        var text = new TextView(this);
        text.setText(value);
        text.setTextColor(themeColor(color));
        text.setTextSize(sp(size));
        text.setTypeface(Typeface.create("sans-serif", bold ? Typeface.BOLD : Typeface.NORMAL));
        return text;
    }

    TextView button(String title, boolean primary, View.OnClickListener action) {
        var view = label(title, 14, primary ? INK : PAPER, true);
        var look = appearance.style();
        if (primary) view.setTextColor(look.accentText());
        view.setGravity(Gravity.CENTER);
        view.setMinHeight(dp(46));
        view.setPadding(dp(7), dp(5), dp(7), dp(5));
        var base = primary ? shape(MINT, 15, 0) : MobileConnections.glass(this, look, 15, false);
        if (primary) {
            base.setOrientation(GradientDrawable.Orientation.TL_BR);
            base.setColors(new int[] { MobileAppearance.blend(look.accent, Color.WHITE, .16), look.accent });
        }
        int highlight = MobileAppearance.alpha(primary ? look.accentText() : look.accent, 21);
        view.setBackground(new RippleDrawable(ColorStateList.valueOf(highlight), base, null));
        view.setFocusable(true);
        view.setOnClickListener(action);
        return view;
    }

    RippleDrawable touch(int color, int radius, int stroke) {
        return new RippleDrawable(ColorStateList.valueOf(MobileAppearance.alpha(appearance.style().accent, 22)), shape(color, radius, stroke),
                shape(Color.WHITE, radius, 0));
    }

    GradientDrawable shape(int color, int radius, int stroke) {
        var shape = new GradientDrawable();
        var look = appearance.style();
        shape.setColor(look.material(color));
        shape.setCornerRadius(dp(radius));
        if (stroke != 0) shape.setStroke(dp(1), stroke == STROKE ? look.edge() : stroke);
        return shape;
    }

    float sp(float value) { return value * interfaceScale() / 100f; }

    int dp(float value) { return rawDp(value * interfaceScale() / 100f); }

    int rawDp(float value) { return Math.round(value * getResources().getDisplayMetrics().density); }
}
