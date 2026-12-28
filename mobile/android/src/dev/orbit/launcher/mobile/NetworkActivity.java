package dev.orbit.launcher.mobile;

import android.animation.ValueAnimator;
import android.app.Activity;
import android.app.Dialog;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Intent;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.RadialGradient;
import android.graphics.Shader;
import android.graphics.Typeface;
import android.graphics.drawable.ColorDrawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.net.VpnService;
import android.os.Build;
import android.os.Bundle;
import android.os.PersistableBundle;
import android.text.InputFilter;
import android.text.InputType;
import android.util.Base64;
import android.view.Gravity;
import android.view.View;
import android.view.WindowManager;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputMethodManager;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import org.json.JSONException;
import org.json.JSONObject;

import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.Locale;
import java.util.UUID;

/** Group transport uses its own profile. A LAN contact, an invitation or
 * a network announcement alone never grants VPN access. */
public final class NetworkActivity extends Activity {
    static final int PAPER = 0xffe5f4f4, MINT = 0xff99ebcb, MUTED = 0xffa4bdc3, FLARE = 0xffffaaa8;
    private static final int BG = 0xff101c25, EDGE = 0xff2f4c50, INK = 0xff0f2a28;
    private static final int VPN = 821;
    private static final String DEFAULT_STUN = "stun:stun.l.google.com:19302";
    private NetworkSession session;
    private NetworkCoordinationUi coordinationUi;
    private MobileAppearance look;
    private LinearLayout root;
    private FrameLayout backdrop;
    private android.graphics.Bitmap wallpaper;
    private NetworkVpnService.Grant waiting;
    private ScrollView scroll;
    private LinearLayout body;
    private TextView error, time;
    private Dialog sheet;
    private String page = "home", drawn = "", route = "", incoming = "", chatPeer = "", lastRoom = "";
    private String requestedProfile, requestedPeer, requestedTicket;
    private boolean fromInbox;
    private int directoryChanges;
    private EditText draft, answer;
    private String answerTicket = "";
    private LinearLayout transcript, composer;
    private int shownSeconds = -1;
    private int drawnMessages = -1;

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        root = vertical();
        backdrop = new FrameLayout(this);
        refreshTheme();
        error = label("", 14, FLARE, false);
        error.setPadding(dp(18), dp(6), dp(18), dp(6));
        error.setVisibility(View.GONE);
        root.addView(error);
        scroll = new ScrollView(this);
        scroll.setClipToPadding(false);
        scroll.setFillViewport(true);
        var stage = new FrameLayout(this);
        body = vertical();
        body.setPadding(dp(16), dp(6), dp(16), dp(24));
        var layout = new FrameLayout.LayoutParams(-1, -2, Gravity.TOP | Gravity.CENTER_HORIZONTAL);
        stage.addView(body, layout);
        stage.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob) -> {
            int width = Math.min(dp(690), r-l);
            if (width > 0 && width != layout.width) { layout.width = width; body.setLayoutParams(layout); }
        });
        scroll.addView(stage, new ScrollView.LayoutParams(-1, -2));
        root.addView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        composer = new LinearLayout(this);
        composer.setGravity(Gravity.CENTER_VERTICAL);
        composer.setPadding(dp(16),dp(6),dp(16),dp(12));
        composer.setVisibility(View.GONE);
        var bar = new LinearLayout.LayoutParams(Math.min(dp(690), getResources().getDisplayMetrics().widthPixels), -2);
        bar.gravity = Gravity.CENTER_HORIZONTAL;
        root.addView(composer, bar);
        root.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob) -> {
            int width = Math.min(dp(690), r-l);
            if (width > 0 && width != bar.width) { bar.width = width; composer.setLayoutParams(bar); }
        });
        getWindow().setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE);
        backdrop.addView(root, new FrameLayout.LayoutParams(-1,-1));
        setContentView(backdrop);
        session = NetworkSession.get(this);
        coordinationUi = new NetworkCoordinationUi(this, session);
        readIntent(getIntent());
    }

    private void readIntent(Intent intent) {
        String code = intent == null ? null : intent.getStringExtra("code");
        if (intent != null) {
            requestedProfile = intent.getStringExtra("chatProfile");
            requestedPeer = intent.getStringExtra("chatPeer");
            requestedTicket = intent.getStringExtra("chatTicket");
            intent.removeExtra("chatProfile");
            intent.removeExtra("chatPeer");
            intent.removeExtra("chatTicket");
            intent.removeExtra("code");
            if (requestedProfile == null && page.equals("chat")) {
                fromInbox = false;
                page = "home";
            }
        }
        if (code != null && code.length() <= 30000) incoming = clean(code);
    }
    @Override protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        dismiss();
        readIntent(intent);
        if (session.activity() == this) update(true);
    }
    // The Networks screen is reordered to the front, often without a new onCreate.
    private void refreshTheme() {
        var next = MobileConnections.theme(this);
        var image = PhoneAppearance.displayedWallpaper(next);
        if (next.same(look) && image == wallpaper) return;
        boolean first = look == null;
        look = next;
        wallpaper = image;
        MobileConnections.systemBars(this, look);
        if (!first) {
            backdrop.removeViewAt(0);
            root.removeViewAt(0);
            error.setTextColor(look.headerText() == PAPER || look.headerText() == Color.WHITE ? FLARE : 0xffa22038);
            drawn = "theme"; // force repaint while retaining the current route, draft and scroll
        }
        backdrop.addView(PhoneAppearance.background(this, look, image), 0, new FrameLayout.LayoutParams(-1,-1));
        root.addView(MobileConnections.header(this, this::onBackPressed), 0);
    }

    @Override protected void onStart() { super.onStart(); refreshTheme(); session.attach(this); }
    @Override protected void onStop() { session.detach(this); super.onStop(); }
    @Override protected void onDestroy() { dismiss(); super.onDestroy(); }
    @Override public void onConfigurationChanged(android.content.res.Configuration config) {
        super.onConfigurationChanged(config);
        if (sheet != null && sheet.isShowing()) sizeSheet();
    }
    @Override public void onBackPressed() {
        if (page.equals("chat") && fromInbox) finish();
        else if (!page.equals("home") && !page.equals("revoked")) navigate("home");
        else finish();
    }

    void notice(String text) {
        if (text != null && !text.isEmpty()) Toast.makeText(this, text, Toast.LENGTH_SHORT).show();
    }
    int dp(int n) { return Math.round(n * getResources().getDisplayMetrics().density); }
    LinearLayout vertical() {
        var box = new LinearLayout(this);
        box.setOrientation(LinearLayout.VERTICAL);
        box.setLayoutParams(new LinearLayout.LayoutParams(-1, -2));
        return box;
    }
    private GradientDrawable glass(int top, int base, int edge, int radius) {
        if (!look.originalSurface() || look.accent != MINT) {
            boolean bright = top == 0xffc4f9e3;
            boolean inset = top == BG || top == 0xff10212a;
            double mix = top == 0xff20413f || top == 0xff28564f ? .21 : .08;
            top = bright ? look.accent : MobileAppearance.blend(look.surface,inset ? look.background : look.accent,mix);
            base = bright ? look.accent : MobileAppearance.blend(look.surface,inset ? look.background : look.accent,mix * .35);
            if (edge != 0) edge = bright || edge == MINT ? look.accent : look.edge();
        }
        var bg = new GradientDrawable(GradientDrawable.Orientation.TL_BR, new int[]{top, base});
        bg.setCornerRadius(dp(radius));
        if (edge != 0) bg.setStroke(dp(1), edge);
        return bg;
    }
    LinearLayout card() {
        var box = vertical();
        box.setBackground(MobileConnections.glass(this, look, 22, false));
        box.setPadding(dp(16), dp(12), dp(16), dp(14));
        ((LinearLayout.LayoutParams)box.getLayoutParams()).bottomMargin = dp(12);
        return box;
    }
    TextView label(String text, int sp, int color, boolean bold) {
        var v = new TextView(this);
        v.setText(text);
        if (color == PAPER) color = look.panelText();
        else if (color == MINT) color = look.accentOn(look.surface);
        else if (color == MUTED) color = look.panelMuted();
        else if (color == INK) color = look.accentText();
        else if (color == FLARE && look.panelText() != PAPER && look.panelText() != Color.WHITE) color = 0xffa22038;
        v.setTextColor(color);
        v.setTextSize(sp);
        if (bold) v.setTypeface(Typeface.DEFAULT_BOLD);
        v.setLineSpacing(0, 1.07f);
        v.setPadding(0,dp(3),0,dp(3));
        return v;
    }
    TextView button(String text, boolean primary, Runnable click) {
        var v = label(text, 15, primary ? INK : PAPER, true);
        v.setGravity(Gravity.CENTER);
        v.setMinHeight(dp(48));
        v.setPadding(dp(10),dp(10),dp(10),dp(10));
        var shape = primary ? glass(0xffc4f9e3,0xff85e1c2,0xffceffef,15)
                : glass(0xff25444c,0xff1b343d,0xff36545b,15);
        v.setBackground(new RippleDrawable(android.content.res.ColorStateList.valueOf(
                primary ? 0x30000000 : 0x30ffffff), shape, null));
        v.setFocusable(true);
        v.setContentDescription(text);
        v.setAccessibilityDelegate(new View.AccessibilityDelegate() {
            @Override public void onInitializeAccessibilityNodeInfo(View host, android.view.accessibility.AccessibilityNodeInfo info) {
                super.onInitializeAccessibilityNodeInfo(host, info);
                info.setClassName("android.widget.Button");
            }
        });
        var lp = new LinearLayout.LayoutParams(-1, -2);
        lp.topMargin = dp(9);
        v.setLayoutParams(lp);
        v.setOnClickListener(x -> click.run());
        return v;
    }
    LinearLayout row(View... items) {
        var box = new LinearLayout(this);
        var lp = new LinearLayout.LayoutParams(-1, -2);
        lp.topMargin = dp(9);
        box.setLayoutParams(lp);
        for (int i = 0; i < items.length; i++) {
            var params = new LinearLayout.LayoutParams(0, -1, 1);
            if (i > 0) params.setMarginStart(dp(8));
            box.addView(items[i], params);
        }
        return box;
    }
    TextView title(String text) { return label(text, 21, PAPER, true); }
    TextView hint(String text) { return label(text, 14, MUTED, false); }
    TextView danger(String text, Runnable click) {
        var v = button(text, false, click);
        v.setTextColor(look.panelText() == PAPER || look.panelText() == Color.WHITE ? FLARE : 0xffa22038);
        return v;
    }
    EditText field(LinearLayout parent, String title, String prompt, String value, int length) {
        var v = new EditText(this);
        v.setId(View.generateViewId());
        if (title != null) {
            var name = label(title, 14, MINT, true);
            name.setPadding(0,dp(12),0,dp(6));
            name.setLabelFor(v.getId());
            parent.addView(name);
        }
        v.setSaveEnabled(false);
        v.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        v.setTextColor(look.panelText());
        v.setTextSize(16);
        v.setHintTextColor(look.panelMuted());
        v.setHint(prompt);
        v.setSingleLine(true);
        v.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS |
                (length > 10000 ? InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD : 0));
        v.setImeOptions(EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING | EditorInfo.IME_FLAG_NO_EXTRACT_UI | EditorInfo.IME_ACTION_DONE);
        v.setFilters(new InputFilter[]{new InputFilter.LengthFilter(length)});
        v.setText(value);
        v.setPadding(dp(13),dp(11),dp(13),dp(11));
        v.setMinHeight(dp(49));
        v.setBackground(glass(0xff10212a,0xff10202b,EDGE,14));
        v.setOnFocusChangeListener((item, focus) -> item.setBackground(
                glass(0xff10212a,0xff10202b,focus ? MINT : EDGE,14)));
        parent.addView(v, new LinearLayout.LayoutParams(-1,-2));
        return v;
    }
    CheckBox option(LinearLayout p, String title, boolean on) {
        var box = new CheckBox(this);
        box.setText(title);
        box.setTextSize(15);
        box.setTextColor(look.panelText());
        box.setButtonTintList(android.content.res.ColorStateList.valueOf(look.accentOn(look.surface)));
        box.setMinHeight(dp(48));
        box.setChecked(on);
        box.setPadding(dp(6),dp(5),0,dp(5));
        p.addView(box, new LinearLayout.LayoutParams(-1,-2));
        return box;
    }
    void dismiss() { if (sheet != null) { sheet.dismiss(); sheet = null; } }
    private void sizeSheet() {
        int width = getResources().getDisplayMetrics().widthPixels;
        sheet.getWindow().setLayout(Math.min(dp(460), width - dp(28)), -2);
    }
    Dialog present(LinearLayout card) {
        dismiss();
        sheet = new Dialog(this);
        sheet.requestWindowFeature(android.view.Window.FEATURE_NO_TITLE);
        var wrapper = new ScrollView(this);
        wrapper.addView(card, new ScrollView.LayoutParams(-1, -2));
        sheet.setContentView(wrapper);
        var w = sheet.getWindow();
        w.addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        w.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE);
        w.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
        sheet.show();
        sizeSheet();
        return sheet;
    }
    void ask(String title, String text, String accept, Runnable confirmed) {
        var card = card();
        card.addView(title(title));
        card.addView(hint(text));
        card.addView(button(accept, true, () -> { dismiss(); confirmed.run(); }));
        card.addView(button("Отмена", false, this::dismiss));
        present(card);
    }

    void navigate(String next) {
        getSystemService(InputMethodManager.class).hideSoftInputFromWindow(body.getWindowToken(), 0);
        dismiss();
        page = next;
        fromInbox = false;
        drawn = "";
        update(false);
    }

    private JSONObject state() { return session.state(); }
    private boolean connected() { return !state().optString("Room").isEmpty() && !state().optBoolean("Joining"); }
    boolean valid() { return !isFinishing() && session.activity() == this && session.ready; }
    boolean coordinationVisible() { return page.equals("coordination"); }
    private void send(JSONObject cmd, Runnable done) {
        if (!valid()) return;
        session.send(cmd, () -> {
            if (state().optString("Error").isEmpty() && done != null) done.run();
        });
    }

    private String signature(JSONObject s, JSONObject p) {
        String key = session.profileId() + "/" + page + "/" + s.optString("Room") + (page.equals("chat") ? "/" + chatPeer : "");
        // Directory updates and other rooms must not steal focus from the composer.
        if (page.equals("chat")) {
            var members = NetworkSession.array(s, "Members");
            for (int i=0; i<members.length(); ++i) {
                var m = members.optJSONObject(i);
                if (m == null || !chatPeer.equals(m.optString("ID"))) continue;
                return key + "/" + s.optString("Name") + "/" + m.optString("Name") + "/" + m.optString("Ticket")
                        + "/" + m.optBoolean("Linked") + m.optBoolean("Active") + m.optBoolean("MediaReady")
                        + m.optBoolean("IncomingCall") + m.optBoolean("IncomingFile");
            }
            return key + "/gone";
        }
        if (p != null) return key + "/" + p.optString("Ticket") + "/" + p.optString("Stage") + "/" +
                p.optBoolean("Recovery") + "/" + p.optBoolean("Allowed") + "/" +
                p.optBoolean("Bridged") + "/" + p.optString("ViaName") + "/" +
                p.optBoolean("Local") + "/" + p.optBoolean("Remote") + "/" + p.optBoolean("Capable") + "/" +
                p.optString("Verify") + "/" + p.optString("Session") + "/" + p.optString("PathHint") +
                "/" + session.discovery.automatic(p.optString("Ticket")) + "/" + NetworkVpnService.inUse();
        if (!page.equals("home") && !page.equals("chat") && !page.equals("coordination")) return key;
        var signature = new StringBuilder(key).append('/').append(s.optBoolean("Ready"))
                .append(s.optBoolean("Active")).append(NetworkVpnService.inUse()).append(s.optString("Stun"))
                .append(s.optString("Alias")).append(s.optString("Name"))
                .append(NetworkSession.array(s, "Hints")).append('/').append(directoryChanges);
        if (page.equals("home")) signature.append('/').append(NetworkSession.array(s, "Offers")).append(session.messageVersion)
                .append(session.discovery.isPublishing()).append(session.discovery.busy())
                .append(s.optBoolean("CanInvite")).append(s.optBoolean("NeedsApproval"))
                .append(NetworkSession.array(s, "Forgotten"));
        if (!page.equals("chat")) coordinationUi.signature(signature);
        var members = NetworkSession.array(s, "Members");
        for (int i = 0; i < members.length(); i++) {
            var m = members.optJSONObject(i);
            if (m == null) continue;
            signature.append('|').append(m.optString("ID")).append(m.optString("Name")).append(m.optString("Ticket"))
                    .append(m.optBoolean("Linked")).append(m.optBoolean("Allowed")).append(m.optBoolean("Remote")).append(m.optBoolean("Active"))
                    .append(m.optBoolean("MediaReady")).append(m.optBoolean("IncomingCall")).append(m.optBoolean("IncomingFile"))
                    .append(m.optBoolean("Approved")).append(m.optBoolean("CanRevoke")).append(m.optBoolean("Founder"));
            if (!page.equals("chat")) coordinationUi.memberSignature(signature, m);
        }
        return signature.toString();
    }

    void update(boolean directory) {
        if (isFinishing() || session.activity() != this) return;
        if (directory) directoryChanges++;
        var s = state();
        var pending = s.optJSONObject("Pending");
        if (!session.ready) {
            dismiss();
            String key = session.failed ? "error" : "loading";
            if (drawn.equals(key)) return;
            drawn = key;
            composer.removeAllViews();
            composer.setVisibility(View.GONE);
            draft = null;
            transcript = null;
            body.removeAllViews();
            error.setVisibility(View.GONE);
            var card = card();
            card.addView(title(session.failed ? "Сеть недоступна" : "Открываем сеть…"));
            if (session.failed) {
                card.addView(hint("Проверьте, что установлена версия Orbit с сетевым модулем."));
                card.addView(button("Повторить",true, () -> session.open(session.profileId())));
            }
            body.addView(card);
            return;
        }
        if (!lastRoom.equals(s.optString("Room"))) { lastRoom = s.optString("Room"); page = "home"; dismiss(); }
        if (requestedProfile != null) {
            boolean valid = session.hasPeer(requestedProfile, requestedPeer, requestedTicket, false);
            requestedProfile = null;
            if (valid) {
                if (!chatPeer.equals(requestedPeer)) draft = null;
                chatPeer = requestedPeer;
                page = "chat";
                fromInbox = true;
                incoming = "";
                dismiss();
            } else notice("Собеседник отключился. Проверьте подключение в сети.");
        }
        if (s.optBoolean("Revoked")) {
            if (!page.equals("revoked")) { dismiss(); page = "revoked"; }
            pending = null;
            incoming = "";
        }
        // A reconnect is owned by the session, not a second manual exchange.
        // Keep ongoing chats, configuration fields and their drafts untouched.
        if (page.equals("chat") || coordinationUi.automaticTicket(pending)) pending = null;
        if (pending != null) page = "home";
        if (!incoming.isEmpty() && pending == null && incoming.startsWith("OG3.")) page = "join";
        String message = s.optString("Error");
        if (message.startsWith("Прямая связь прервана.")) {
            // Legacy transport advice always requests new codes, even for
            // trusted peers. Keep the route-specific guidance on their cards.
            message = page.equals("home") && pending == null
                    ? "Соединение прервано. Проверьте автосвязь в разделе «Координация»." : "";
        }
        if (!android.text.TextUtils.equals(message,error.getText())) error.setText(message);
        error.setVisibility(message.isEmpty() ? View.GONE : View.VISIBLE);
        String key = signature(s, pending);
        if (!key.equals(drawn)) {
            boolean change = drawn.isEmpty() || !route.equals(pending == null ? page : pending.optString("Stage"));
            int top = change ? 0 : scroll.getScrollY();
            String oldDraft = draft == null ? "" : draft.getText().toString();
            route = pending == null ? page : pending.optString("Stage");
            drawn = key;
            boolean restoreFocus = draft != null && draft.hasFocus() && page.equals("chat");
            draft = null;
            transcript = null;
            composer.removeAllViews();
            composer.setVisibility(View.GONE);
            shownSeconds = -1;
            time = null;
            body.removeAllViews();
            if (page.equals("revoked")) revoked();
            else if (pending != null) pending(pending);
            else if (page.equals("chat")) chat(oldDraft);
            else if (page.equals("coordination")) coordinationUi.show(body);
            else if (!page.equals("home")) form(page);
            else home();
            if (restoreFocus && draft != null) draft.requestFocus();
            if (pending == null || !route.equals("offer")) { answer = null; answerTicket = ""; }
            if (change && ValueAnimator.areAnimatorsEnabled()) {
                body.animate().cancel();
                body.setAlpha(.78f);
                body.setTranslationY(dp(7));
                body.animate().alpha(1f).translationY(0).setDuration(155).start();
            }
            if (!page.equals("chat")) scroll.post(() -> scroll.scrollTo(0, top));
        }
        if (time != null && pending != null) {
            int seconds = pending.optInt("Seconds");
            if (seconds != shownSeconds) time.setText(seconds > 0 ? String.format(Locale.ROOT, "Код действует ещё %d:%02d", seconds/60, seconds%60) : "Ждём соединения…");
            shownSeconds = seconds;
        }
        if (transcript != null) fillTranscript();
    }

    private View orbit() {
        var scene = new View(this) {
            private final Paint p = new Paint(Paint.ANTI_ALIAS_FLAG);
            @Override protected void onDraw(Canvas c) {
                float x = getWidth() / 2f, y = getHeight() / 2f, r = Math.min(getWidth() / 6f, getHeight() * .28f);
                c.save();
                c.translate(x,y);
                c.rotate(-14);
                p.setStyle(Paint.Style.STROKE);
                p.setStrokeWidth(dp(1));
                for (int i = 0; i < 3; i++) {
                    p.setColor(MobileAppearance.alpha(look.accent,45 - 12*i));
                    float a = r*(1.68f+i*.53f), b = r*(.73f+i*.19f);
                    c.drawOval(-a,-b,a,b,p);
                }
                p.setStyle(Paint.Style.FILL);
                p.setShader(new RadialGradient(-r*.47f,-r*.52f,r*1.63f,new int[]{PAPER, look.accent,
                        MobileAppearance.blend(look.accent,0xff0c202a,.63), BG},null,Shader.TileMode.CLAMP));
                c.drawCircle(0,0,r,p);
                p.setShader(null);
                p.setColor(look.accent);
                c.drawCircle(-2.2f*r,.16f*r,r*.18f,p);
                c.drawCircle(2.31f*r,-.6f*r,r*.24f,p);
                c.drawCircle(1.38f*r,.4f*r,r*.105f,p);
                c.restore();
            }
        };
        scene.setLayoutParams(new LinearLayout.LayoutParams(-1, dp(115)));
        return scene;
    }

    static String tag(String id) { return id.substring(0, Math.min(8, id.length())).toUpperCase(Locale.ROOT); }

    void heading(LinearLayout card, String caption, String name) {
        var line = new LinearLayout(this);
        line.setGravity(Gravity.CENTER_VERTICAL);
        var text = vertical();
        text.addView(label(caption, 13, MINT, true));
        text.addView(label(name, 24, PAPER, true));
        line.addView(text, new LinearLayout.LayoutParams(0, -2, 1));
        var symbol = orbit();
        symbol.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        line.addView(symbol, new LinearLayout.LayoutParams(dp(72), dp(54)));
        line.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob) -> {
            int visible = r-l >= dp(315) ? View.VISIBLE : View.GONE;
            if (symbol.getVisibility() != visible) symbol.setVisibility(visible);
        });
        card.addView(line, new LinearLayout.LayoutParams(-1, -2));
    }

    static boolean admin(JSONObject state) {
        return state.optBoolean("Founder") && state.optBoolean("Managed") && state.optBoolean("CanInvite")
                && !state.optBoolean("NeedsApproval") && !state.optBoolean("Revoked");
    }

    /** Keep identity and live status visible even when the action row wraps. */
    void person(LinearLayout card, String name, String detail, boolean online) {
        person(card, name, detail, online, null);
    }

    void person(LinearLayout card, String name, String detail, boolean online, String route) {
        var line = new LinearLayout(this);
        line.setGravity(Gravity.CENTER_VERTICAL);
        String initial = name.trim();
        if (initial.startsWith("@")) initial = initial.substring(1);
        if (!initial.isEmpty()) initial = initial.substring(0, initial.offsetByCodePoints(0, 1)).toUpperCase(Locale.ROOT);
        var badge = label(initial.isEmpty() ? "•" : initial, 19, online ? INK : PAPER, true);
        badge.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        badge.setGravity(Gravity.CENTER);
        badge.setBackground(online ? glass(0xffc4f9e3, 0xff85e1c2, 0xffceffef, 22)
                : glass(0xff25444c, 0xff1b343d, 0xff36545b, 22));
        line.addView(badge, new LinearLayout.LayoutParams(dp(44), dp(44)));
        var info = vertical();
        info.addView(label(name, 17, PAPER, true));
        if (route != null && online) {
            var mode = label(route, 12, MINT, true);
            mode.setBackground(glass(0xff244d47,0xff1a373b,0xff397462,11));
            mode.setPadding(dp(9),dp(3),dp(9),dp(3));
            var bounds = new LinearLayout.LayoutParams(-2,-2);
            bounds.topMargin = dp(4);
            info.addView(mode, bounds);
        }
        if (!detail.isEmpty()) info.addView(label(detail, 13, online ? MINT : MUTED, false));
        var rest = new LinearLayout.LayoutParams(0, -2, 1);
        rest.setMarginStart(dp(11));
        line.addView(info, rest);
        card.addView(line, new LinearLayout.LayoutParams(-1, -2));
    }

    LinearLayout spotlight() {
        var highlight = card();
        highlight.setBackground(MobileConnections.glass(this, look, 22, true));
        return highlight;
    }

    private void pairCard() {
        var pair = card();
        pair.addView(label("Подключить друга", 19, PAPER, true));
        pair.addView(hint("Для чата, звонков и файлов достаточно обменяться кодами. VPN не нужен."));
        pair.addView(button(OrbitChatPeers.paired() ? "Открыть чат с другом" : "Обменяться кодами", !connected(),
                () -> MobileConnections.open(this, false, null)));
        body.addView(pair);
    }

    private void revoked() {
        var panel = card();
        panel.addView(title(state().optString("Name")));
        panel.addView(label("Доступ отозван", 16, FLARE, true));
        panel.addView(hint("Администратор исключил телефон из этой сети. Для повторного входа запросите новое приглашение."));
        panel.addView(button("Сменить сеть", true, this::profiles));
        panel.addView(danger("Удалить профиль сети", this::leave));
        body.addView(panel);
    }

    private void leave() {
        var s = state();
        String room = s.optString("Room"), self = s.optString("Self");
        String effect = admin(s) ?
                "Вы потеряете ключ администратора и возможность менять состав сети. Подтверждённые соединения других участников сохранятся. Чтобы временно уйти офлайн, нажмите «Отключиться»." :
                "Адрес телефона и локальные настройки этой сети будут удалены. Для повторного входа понадобится приглашение.";
        ask("Удалить профиль?", effect, "Удалить", () -> {
            if (room.equals(state().optString("Room")) && self.equals(state().optString("Self")))
                send(session.command("leave"), () -> { page = "home"; session.left(); });
        });
    }

    private void home() {
        var s = state();
        boolean joined = connected(), owner = admin(s);
        if (!joined) pairCard();
        if (joined || !session.saved().isEmpty()) {
            var networks = label("Мои сети",20,PAPER,true);
            networks.setGravity(Gravity.CENTER_VERTICAL);
            body.addView(row(networks, button("Сменить сеть",false,this::profiles)));
        }
        if (joined) {
            var card = spotlight();
            ((LinearLayout.LayoutParams)card.getLayoutParams()).topMargin = dp(12);
            boolean vpn = NetworkVpnService.inUse(), approval = s.optBoolean("NeedsApproval");
            String route = s.optString("Stun").isEmpty() ? "Локальная сеть" : "Через интернет";
            heading(card, (s.optBoolean("Active") ? "●  VPN включён" : vpn ? "VPN подключается…" : "VPN выключен")
                    + "   ·   " + route, s.optString("Name"));
            card.addView(hint(s.optString("Alias") + "   ·   " + (owner ? "Администратор" : approval ? "Нужна сверка" : "Участник")
                    + "   ·   ID " + tag(s.optString("Self"))));
            if (approval) {
                card.addView(label("Подтвердите участие", 17, PAPER, true));
                card.addView(hint("Обновите оба устройства, обменяйтесь кодами с администратором и сверьте цифры. Сохраните этот профиль, чтобы оставить прежний адрес."));
                if (!s.optString("OwnerID").isEmpty())
                    card.addView(button("Код для администратора", true, () -> prepareOffer(s.optString("OwnerID"))));
                card.addView(button("Ввести код",false,() -> navigate("join")));
                card.addView(button("Настройки сети",false,() -> navigate("settings")));
                body.addView(card);
                return;
            }
            String ip = s.optString("Address");
            var address = label(ip,16,PAPER,true);
            address.setGravity(Gravity.CENTER_VERTICAL);
            card.addView(row(address, button("Копировать IP",false,() -> copy(ip))));
            if (vpn) card.addView(button("Выключить VPN",false,() -> NetworkVpnService.end(this)));
            else if (NetworkVpnService.Grant.read(s) != null)
                card.addView(button("Включить VPN",true,this::requestVpn));
            if (!coordinationUi.automaticTicket(s.optJSONObject("Pending"))) {
                card.addView(row(button(owner ? "Пригласить" : "Код для участника", !s.optBoolean("Ready"), () -> prepareOffer("")),
                        button("Ввести код",false,() -> navigate("join"))));
            }
            card.addView(row(button("Настройки сети",false,() -> navigate("settings")),
                    button("Координация",false,() -> navigate("coordination"))));
            coordinationUi.summary(card);
            body.addView(card);
        }
        var extra = session.discovery.panel();
        if (extra != null) body.addView(extra);
        if (!joined) {
            if (session.discovery.busy()) return;
            var first = spotlight();
            heading(first, "Orbit Network", "Общая сеть");
            first.addView(hint("Добавьте нескольких участников. Каждый выбирает, кому разрешить доступ по VPN."));
            first.addView(row(button("Создать сеть", true, () -> navigate("create")),
                    button("Войти по коду", false, () -> navigate("join"))));
            body.addView(first);
            body.addView(hint("После сверки собеседники появятся в «Чатах». VPN каждый включает отдельно."));
            return;
        }
        var members = NetworkSession.array(s, "Members");
        var forgotten = NetworkSession.array(s, "Forgotten");
        var seenNames = new HashSet<String>();
        var repeated = new HashSet<String>();
        for (var list : new org.json.JSONArray[]{members,forgotten}) {
            for (int i = 0; i < list.length(); i++) {
                var member = list.optJSONObject(i);
                if (member == null) continue;
                String name = member.optString("Name").trim().toLowerCase(Locale.ROOT);
                if (!seenNames.add(name)) repeated.add(name);
            }
        }
        body.addView(title("Участники   ·   " + (1 + members.length() + forgotten.length())));
        body.addView(hint(owner ? "Вы управляете составом сети. Доступ по VPN каждый даёт отдельно." :
                "Новых участников приглашает администратор. С уже принятыми можно связаться и без него."));
        if (members.length() == 0 && forgotten.length() == 0)
            body.addView(hint("Пока здесь только вы. Обменяйтесь кодами с другом и выберите доступ на каждом устройстве."));
        for (int i = 0; i < members.length(); i++) {
            var m = members.optJSONObject(i);
            if (m == null) continue;
            String id = m.optString("ID");
            boolean linked = m.optBoolean("Linked"), approved = m.optBoolean("Approved");
            String route = !linked || !approved ? null : m.optBoolean("Active") ? "VPN активен" : "Orbit Network";
            var notes = new java.util.ArrayList<String>();
            if (m.optBoolean("Founder")) notes.add("Администратор");
            if (!approved) notes.add("Нужна повторная сверка");
            else if (!linked) notes.add("Нет соединения");
            if (m.optBoolean("Allowed") && !m.optBoolean("Active")) notes.add("VPN разрешён");
            if (repeated.contains(m.optString("Name").trim().toLowerCase(Locale.ROOT))) notes.add("ID " + tag(id));
            var card = card();
            person(card, m.optString("Name"), String.join("  ·  ",notes), linked && approved, route);
            coordinationUi.memberNote(card, m);
            int unread = session.unread.getOrDefault(id, 0);
            var chat = button("Чат" + (unread == 0 ? "" : "   ·   " + unread),true,() -> openChat(id));
            if (approved && (linked || session.messages.containsKey(id))) {
                card.addView(row(chat, button("Доступ",false,() -> memberMenu(m))));
            } else {
                card.addView(row(button("Связаться",true,() -> {
                    if (approved) recoveryMenu(m); else prepareOffer(id);
                }),
                        button("Доступ",false,() -> memberMenu(m))));
            }
            body.addView(card);
        }
        for (int i = 0; i < forgotten.length(); i++) {
            var m = forgotten.optJSONObject(i);
            if (m == null || !owner || !m.optBoolean("CanRevoke") || m.optBoolean("Founder")) continue;
            var card = card();
            person(card, m.optString("Name"), "Забыто на телефоне   ·   ID " + tag(m.optString("ID")), false);
            card.addView(row(button("Связаться", false, () -> prepareOffer(m.optString("ID"))),
                    danger("Исключить", () -> revoke(m))));
            body.addView(card);
        }
        var offers = NetworkSession.array(state(), "Offers");
        for (int i = 0; i < offers.length(); i++) {
            var offer = offers.optJSONObject(i);
            if (offer == null || offer.optString("Peer").isEmpty() || offer.optString("Ticket").isEmpty() ||
                    offer.optString("Run").isEmpty()) continue;
            var proposal = card();
            proposal.addView(label(offer.optString("Alias") + " хочет подключиться", 18, PAPER, true));
            proposal.addView(hint("Общий участник " + offer.optString("ViaName") +
                    " увидит адреса подключения при обмене кодами. Затем сверьте код с собеседником лично."));
            proposal.addView(row(button("Принять", true, () -> reply(offer, true)),
                    button("Отклонить", false, () -> reply(offer, false))));
            body.addView(proposal);
        }
        var known = NetworkSession.array(state(),"Hints");
        if (known.length() > 0) {
            var hints = card();
            hints.addView(title("Знакомые участников"));
            hints.addView(hint("Доступ откроется только после личной сверки."));
            for (int i=0; i<known.length(); i++) {
                var h = known.optJSONObject(i);
                if (h == null || h.optString("ID").isEmpty()) continue;
                String nickname = h.optString("Alias");
                String id = h.optString("ID"), ticket = h.optString("Ticket");
                if (!ticket.isEmpty() && !h.optString("Via").isEmpty()) {
                    hints.addView(button("Связаться с " + nickname, false, () -> ask("Пригласить " + nickname + "?",
                            "Общий участник " + h.optString("ViaName") +
                            " передаст коды и увидит адреса подключения. После обмена нужна личная сверка.",
                            "Отправить", () -> send(session.command("bridge-offer", "Peer", id, "Ticket", ticket), null))));
                } else hints.addView(button("Пригласить " + nickname, false, () -> prepareOffer(id)));
            }
            body.addView(hints);
        }
        pairCard();
        body.addView(button("Отключиться",false,() -> ask("Отключиться от сети?",
                "Текущие соединения закроются. Адрес и права участников сохранятся на телефоне.",
                "Отключиться",() -> { session.close(); finish(); })));
    }

    private void reply(JSONObject offer, boolean accept) {
        send(session.command(accept ? "bridge-answer" : "bridge-decline", "Peer", offer.optString("Peer"),
                "Ticket", offer.optString("Ticket"), "Session", offer.optString("Run")), null);
    }

    void openChat(String id) {
        if (!id.equals(chatPeer)) draft = null;
        chatPeer = id;
        navigate("chat");
    }

    private void revoke(JSONObject member) {
        var s = state();
        String id = member.optString("ID"), ticket = member.optString("Ticket");
        if (!admin(s) || member.optBoolean("Founder") || !member.optBoolean("CanRevoke")) return;
        ask("Исключить из сети?", member.optString("Name") + "   ·   ID " + tag(id) +
                "\n\nТелефон разорвёт соединение сразу. Остальные применят решение, когда получат обновление состава сети.", "Исключить", () -> {
            var now = state();
            if (!admin(now) || !now.optString("Room").equals(s.optString("Room")) ||
                    !now.optString("Self").equals(s.optString("Self"))) return;
            for (String section : new String[]{"Members", "Forgotten"}) {
                var list = NetworkSession.array(now, section);
                for (int i = 0; i < list.length(); i++) {
                    var m = list.optJSONObject(i);
                    if (m == null || !id.equals(m.optString("ID")) || !ticket.equals(m.optString("Ticket")) ||
                            !m.optBoolean("CanRevoke") || m.optBoolean("Founder")) continue;
                    send(session.command("revoke-member", "Peer", id, "Ticket", ticket), () -> session.forget(id));
                    return;
                }
            }
            notice("Состав сети изменился. Откройте список заново.");
        });
    }

    private void memberMenu(JSONObject member) {
        String id = member.optString("ID"), ticket = member.optString("Ticket");
        boolean allowed = member.optBoolean("Allowed");
        var card = card();
        person(card, member.optString("Name"), "ID " + tag(id) + (member.optBoolean("Founder") ? "  ·  Администратор" : ""),
                member.optBoolean("Linked"));
        if (member.optBoolean("Approved")) {
            card.addView(hint(allowed ? "VPN разрешён. Изменение доступа может остановить VPN на телефоне." :
                    "Orbit Network без VPN. Настройки действуют на этом телефоне."));
            if (allowed)
                card.addView(button("Использовать Orbit Network", true, () -> {
                    dismiss();
                    send(session.command("vpn-off", "Peer", id, "Ticket", ticket), null);
                }));
            else card.addView(button("Разрешить полноценный VPN", false, () -> ask("Разрешить VPN?",
                    "Когда вы оба включите VPN, участник «" + member.optString("Name") +
                            "» получит доступ к сетевым службам телефона. Изменение доступа может остановить VPN.",
                    "Разрешить", () -> send(session.command("vpn-on", "Peer", id, "Ticket", ticket), null))));
            if (member.optBoolean("Active"))
                card.addView(button("Копировать IP",false,() -> { copy(member.optString("Address")); dismiss(); }));
            card.addView(button("Восстановить по коду", false, () -> recoveryMenu(member)));
            coordinationUi.memberActions(card, member);
        }
        if (!member.optBoolean("Approved") && !member.optBoolean("Linked"))
            card.addView(button("Подключиться по коду",false,() -> prepareOffer(id)));
        if (member.optBoolean("Linked")) card.addView(button("Отключить",false,() -> {
            dismiss();
            send(session.command("disconnect","Peer",id,"Ticket",ticket), null);
        }));
        card.addView(danger("Забыть участника",() -> ask("Забыть на этом телефоне?",
                "Участие в сети сохранится. Для нового подключения понадобится повторная сверка.", "Забыть", () ->
                send(session.command("forget","Peer",id,"Ticket",ticket),() -> session.forget(id)))));
        if (admin(state()) && member.optBoolean("CanRevoke") && !member.optBoolean("Founder"))
            card.addView(danger("Исключить из сети", () -> revoke(member)));
        present(card);
    }

    private void profiles() {
        var card = card();
        card.addView(title("Мои сети"));
        card.addView(hint("Одновременно работает одна виртуальная сеть."));
        for (var item : session.saved().entrySet()) {
            boolean active = item.getKey().equals(session.profileId());
            card.addView(button((active ? "✓  " : "") + item.getValue(),active,() -> switchProfile(item.getKey())));
        }
        if (connected()) card.addView(button("Добавить сеть", false, () -> switchProfile(NetworkSession.fresh())));
        present(card);
    }

    void switchProfile(String next) {
        dismiss();
        if (session.profileId().equals(next)) return;
        if (session.sending || session.discovery.busy() || state().optJSONObject("Pending") != null) {
            notice("Сначала завершите обмен приглашениями.");
            return;
        }
        Runnable change = () -> {
            page = "home";
            incoming = "";
            session.open(next);
        };
        if (connected()) ask("Переключить сеть?", "Соединения и VPN текущей сети отключатся. Участники и адреса сохранятся на телефоне.", "Переключить", change);
        else change.run();
    }

    private JSONObject approvedMember(String id) {
        if (!MobileCoordination.managed(state()) || id.isEmpty()) return null;
        var members = NetworkSession.array(state(), "Members");
        for (int i = 0; i < members.length(); i++) {
            var m = members.optJSONObject(i);
            if (m != null && id.equals(m.optString("ID")) && m.optBoolean("Approved")) return m;
        }
        return null;
    }

    private void recoveryMenu(JSONObject device) {
        String id = device.optString("ID");
        var card = card();
        card.addView(title("Восстановить по коду"));
        person(card, device.optString("Name"), state().optString("Name") + "   ·   ID " + tag(id),
                device.optBoolean("Linked"));
        card.addView(hint("Один из вас создаёт код и отправляет его второму. Профиль, адрес и права доступа сохранятся. Код содержит сетевые адреса, передайте его лично."));
        card.addView(button("Создать код восстановления", true, () -> recover(device, "")));
        var code = field(card, "Уже есть код друга?", "Вставьте код OG3.…", "", 30000);
        card.addView(button("Подготовить ответ", false, () -> {
            String value = clean(code.getText().toString());
            if (value.isEmpty()) { code.requestFocus(); notice("Вставьте код друга."); return; }
            recover(device, value);
        }));
        card.addView(button("Отмена", false, this::dismiss));
        present(card);
    }

    // The parsed card only selects a known device. The transport must still
    // authenticate the card and both peers must confirm their comparison code.
    private void recover(JSONObject device, String code) {
        String id = device.optString("ID"), room = state().optString("Room"), self = state().optString("Self");
        boolean linked = device.optBoolean("Linked");
        String ticket = device.optString("Ticket");
        if (!code.isEmpty()) {
            var invitation = parse(code, true);
            var sender = invitation == null ? null : invitation.optJSONObject("Sender");
            if (sender == null || !id.equals(sender.optString("ID")) ||
                    !self.equals(invitation.optString("Target")) || !room.equals(invitation.optString("Room"))) {
                notice("Попросите друга открыть ваш профиль в этой сети и создать новый код восстановления OG3.");
                return;
            }
            if (invitation.optBoolean("Extended") != !state().optString("Stun").isEmpty()) {
                notice("Выберите одинаковый режим «Через интернет» в настройках сети на обоих устройствах.");
                return;
            }
        }
        Runnable start = () -> {
            if (!valid()) return;
            var latest = approvedMember(id);
            if (latest == null || !room.equals(state().optString("Room")) || !self.equals(state().optString("Self")) ||
                    linked != latest.optBoolean("Linked") || !ticket.equals(latest.optString("Ticket")) ||
                    linked && ticket.isEmpty() || device.optBoolean("Allowed") != latest.optBoolean("Allowed")) {
                dismiss();
                notice("Состояние участника изменилось. Откройте его карточку заново.");
                return;
            }
            var pending = state().optJSONObject("Pending");
            if (session.discovery.busy() || pending != null || session.sending) {
                notice(coordinationUi.automaticTicket(pending) ? "Приостановите автосвязь на экране сети и повторите." :
                        "Сначала завершите обмен приглашениями.");
                return;
            }
            dismiss();
            send(session.command("recover", "Peer", id, "Ticket", linked ? ticket : "", "Code", code), () -> page = "home");
        };
        if (!linked) { start.run(); return; }
        String vpn = NetworkVpnService.inUse() && device.optBoolean("Allowed") ?
                "\n\nПосле смены соединения может потребоваться снова включить VPN на телефоне." : "";
        ask("Переподключить участника?", device.optString("Name") + "   ·   ID " + tag(id) +
                "\n\nСвязь уже работает. Orbit заменит её после сверки на обоих устройствах. Адрес и права доступа останутся прежними." + vpn,
                "Переподключить", start);
    }

    private void prepareOffer(String id) {
        if (session.discovery.busy() || state().optJSONObject("Pending") != null) {
            notice("Сначала завершите текущее подключение.");
            return;
        }
        boolean known = id.isEmpty() && !admin(state());
        var request = session.command(known ? "offer-member" : "offer", "Peer", id);
        ask(known ? "Код для участника?" : "Пригласить в сеть?",
                (known ? "Код подойдёт уже принятому участнику. " : "") +
                        "Код содержит сетевые адреса. Передайте его одному знакомому в личной переписке.",
                "Получить код", () -> send(request, null));
    }
    private void form(String type) {
        var card = card();
        boolean create = type.equals("create"), edit = type.equals("settings"), join = type.equals("join");
        card.addView(title(create ? "Создать сеть" : edit ? "Настройки сети" : "Войти по коду"));
        var name = create ? field(card,"Название сети","Например, Свои","",30) : null;
        var alias = !connected() || edit ? field(card,"Ваше имя","Как вас увидят друзья",state().optString("Alias"),30) : null;
        var code = join ? field(card,"Приглашение","Вставьте код OG3.…",incoming,30000) : null;
        incoming = "";
        var wan = option(card,"Через интернет",!state().optString("Stun").isEmpty());
        var settings = vertical();
        String route = state().optString("Stun");
        var stun = field(settings,"Служба STUN","stun:имя:порт",route.isEmpty() ? DEFAULT_STUN : route,270);
        settings.addView(hint("Для разных роутеров. Друг и служба STUN узнают ваш IP и порт."));
        card.addView(settings);
        var local = hint("Для одной Wi-Fi сети, локальной сети или уже подключённого VPN.");
        card.addView(local);
        Runnable adapt = () -> {
            settings.setVisibility(wan.isChecked() ? View.VISIBLE : View.GONE);
            local.setVisibility(wan.isChecked() ? View.GONE : View.VISIBLE);
        };
        adapt.run();
        wan.setOnCheckedChangeListener((v,on) -> adapt.run());
        var publish = create ? option(card,"Показать название сети друзьям онлайн", true) : null;
        if (create) card.addView(hint("Контакты и подключённый друг смогут запросить вход."));
        if (edit && admin(state())) {
            var visible = option(card, "Показать друзьям", session.discovery.isPublishing());
            visible.setOnCheckedChangeListener((v, checked) -> session.discovery.setVisible(checked));
            card.addView(hint("Контакты онлайн увидят название сети и смогут запросить вход. Выбор сохраняется сразу."));
        }
        if (edit && !state().optBoolean("NeedsApproval")) coordinationUi.startup(card);
        var share = alias == null ? null : option(card,"Показывать имя и IP сети знакомым участников",state().optBoolean("Share"));
        card.addView(button(create ? "Создать сеть" : edit ? "Сохранить" : "Подготовить ответ",true, () -> {
            String nickname = alias == null ? state().optString("Alias") : alias.getText().toString().trim();
            String title = name == null ? "" : name.getText().toString().trim();
            String input = code == null ? "" : clean(code.getText().toString());
            String server = wan.isChecked() ? stun.getText().toString().trim() : "";
            if (nickname.isEmpty() || (create && title.isEmpty())) { notice("Заполните имя и название сети."); return; }
            if (wan.isChecked() && server.isEmpty()) { notice("Введите адрес STUN."); return; }
            if (join) {
                var invitation = parse(input, true);
                if (invitation == null) { notice("Вставьте полное приглашение OG3. из раздела «Сети»."); return; }
                var sender = invitation.optJSONObject("Sender");
                var known = sender == null ? null : approvedMember(sender.optString("ID"));
                if (known != null && state().optString("Room").equals(invitation.optString("Room")) &&
                        (!invitation.optString("Target").isEmpty() || known.optBoolean("Linked"))) {
                    recover(known, input);
                    return;
                }
                if (invitation.optBoolean("Extended") != wan.isChecked()) {
                    notice(invitation.optBoolean("Extended") ? "Включите «Через интернет» как у друга." : "Отключите «Через интернет» как у друга.");
                    return;
                }
                String room = invitation.optString("Room");
                String saved = session.profileFor(room);
                if ((saved != null && !saved.equals(session.profileId())) || (connected() && !room.equals(state().optString("Room")))) {
                    notice("Это другая сеть. Перейдите в неё через «Мои сети» или добавьте новый профиль.");
                    return;
                }
                if (connected() && !route.equals(server)) { notice("Сначала поменяйте режим в настройках этой сети."); return; }
            }
            var request = session.command(create ? "create" : edit ? "settings" : "answer",
                    "Alias",nickname,"Name",title,"Share",share != null && share.isChecked(),"Code",input,"Stun",server);
            send(request,() -> {
                page = "home";
                if (create) session.discovery.setVisible(publish.isChecked());
            });
        }));
        card.addView(button("Назад",false,() -> navigate("home")));
        body.addView(card);
        if (edit) body.addView(danger("Выйти из сети",this::leave));
    }

    private static String clean(String value) {
        String v = value.replaceAll("[\\s\\u200B\\uFEFF]", "");
        while (v.length() >= 2 && "*\"`".indexOf(v.charAt(0)) >= 0 && v.charAt(0) == v.charAt(v.length()-1))
            v = v.substring(1,v.length()-1);
        return v.replace("\\_", "_").replace("*","__");
    }
    private static JSONObject parse(String code, boolean offer) {
        if (code.length() <= 4 || code.length() > 28000 || !code.startsWith(offer ? "OG3." : "GA3.")) return null;
        try {
            return new JSONObject(new String(Base64.decode(code.substring(4), Base64.URL_SAFE | Base64.NO_WRAP | Base64.NO_PADDING), StandardCharsets.UTF_8));
        } catch (IllegalArgumentException | JSONException invalid) { return null; }
    }

    void copy(String text) {
        try {
            var clip = ClipData.newPlainText("Orbit",text);
            if (Build.VERSION.SDK_INT >= 33) {
                var metadata = new PersistableBundle();
                metadata.putBoolean(android.content.ClipDescription.EXTRA_IS_SENSITIVE, true);
                clip.getDescription().setExtras(metadata);
            }
            getSystemService(ClipboardManager.class).setPrimaryClip(clip);
            if (Build.VERSION.SDK_INT < 33) notice("Скопировано");
        } catch (RuntimeException failed) { notice("Не удалось скопировать."); }
    }

    private void pending(JSONObject p) {
        var card = card();
        String ticket = p.optString("Ticket"), stage = p.optString("Stage");
        String name = p.optString("Name");
        if (!name.isEmpty()) card.addView(label(name,15,MINT,true));
        boolean local = p.optBoolean("Local"), remote = p.optBoolean("Remote"), recovery = p.optBoolean("Recovery");
        if (recovery) card.addView(label("Восстановление связи   ·   " + state().optString("Name"), 14, MINT, true));
        if (stage.equals("offer") || stage.equals("answer")) {
            boolean offer = stage.equals("offer");
            if (p.optBoolean("Bridged")) {
                card.addView(title("Обмениваемся кодами"));
                card.addView(hint("Через " + p.optString("ViaName") + ". Сверьте результат с другом лично."));
                card.addView(button("Обменяться вручную", false, () ->
                        send(session.command("bridge-manual", "Ticket", ticket), null)));
            } else if (session.discovery.automatic(ticket)) {
                card.addView(title("Обмениваемся кодами"));
                card.addView(hint("Orbit передаст коды по текущему соединению. Затем сверьте код с другом."));
            } else {
                card.addView(title(offer ? (recovery ? "Код восстановления" : "Передайте приглашение") : "Передайте ответ"));
                card.addView(hint(recovery && offer ?
                        "Отправьте код выбранному участнику. Друг открывает эту же сеть, нажимает «Ввести код» и возвращает вам ответ GA3." :
                        offer ? "Отправьте код одному другу и попросите его ввести приглашение во вкладке «Сети»." :
                        "Верните ответ тому, кто пригласил вас. Дождитесь, пока друг введёт код."));
                card.addView(button("Копировать код",true,() -> copy(p.optString("Code"))));
                card.addView(hint("Код содержит сетевые адреса. Не публикуйте его."));
                if (offer) {
                    String previous = answer != null && answerTicket.equals(ticket) ? answer.getText().toString() : "";
                    var reply = field(card,"Ответ друга","Вставьте код GA3.…",incoming.startsWith("GA3.") ? incoming : previous,30000);
                    answer = reply;
                    answerTicket = ticket;
                    incoming = "";
                    card.addView(button("Соединиться",false,() -> {
                        String value = clean(reply.getText().toString());
                        if (parse(value,false) == null) { notice("Вставьте полный ответ GA3. из раздела «Сети»."); return; }
                        act(p,"finish",value);
                    }));
                }
            }
            time = label("",14,MINT,false);
            card.addView(time);
        } else if (stage.equals("verify")) {
            card.addView(title("Сверьте код голосом"));
            card.addView(hint("Сравните все три группы символов по независимому каналу. При несовпадении отмените подключение."));
            var code = label(p.optString("Verify"),25,MINT,true);
            code.setTypeface(Typeface.MONOSPACE);
            code.setGravity(Gravity.CENTER);
            code.setBackground(glass(BG,0xff0f2028,EDGE,15));
            code.setPadding(dp(6),dp(15),dp(6),dp(15));
            card.addView(code);
            card.addView(hint(remote ? "Друг подтвердил совпадение." : "Ждём подтверждения друга."));
            if (local) card.addView(label("Вы подтвердили совпадение",15,MINT,true));
            else if (p.optBoolean("Capable") && !p.optString("Verify").isEmpty() && !p.optString("Peer").isEmpty() && !p.optString("Session").isEmpty())
                card.addView(button("Код совпадает",true,() -> act(p,"confirm","")));
        } else if (stage.equals("allow") && recovery) {
            card.addView(title("Сохранить прежний доступ"));
            card.addView(hint(p.optBoolean("Allowed") ?
                    "Разрешение VPN сохранится. Для доступа его потребуется включить на обоих устройствах." :
                    "Orbit Network. Разрешение на доступ по VPN останется выключенным."));
            if (!local) card.addView(button("Восстановить связь", true, () -> act(p, "allow", "")));
            else card.addView(label("Ждём подтверждения друга", 15, MINT, true));
        } else if (stage.equals("allow")) {
            card.addView(title("Что разрешить участнику?"));
            card.addView(hint("Orbit Network оставляет общение внутри приложения. В режиме VPN друг сможет подключаться к сетевым службам телефона, когда вы оба включите VPN."));
            card.addView(hint(remote ? "Друг уже выбрал режим." : "Ждём решения друга."));
            if (!local) {
                card.addView(button("Orbit Network",true,() -> act(p,"allow-chat","")));
                card.addView(button("Полноценный VPN",false,() -> act(p,"allow-vpn","")));
            } else card.addView(label("Вы подтвердили подключение",15,MINT,true));
        } else {
            card.addView(orbit());
            card.addView(title(stage.equals("checking") ? "Проверяем соединение…" : "Подключаемся…"));
        }
        if (!p.optString("PathHint").isEmpty()) card.addView(hint(p.optString("PathHint")));
        card.addView(danger("Отменить",() -> act(p,"cancel","")));
        if (NetworkVpnService.inUse()) card.addView(button("Выключить VPN",false,() -> NetworkVpnService.end(this)));
        body.addView(card);
    }

    private void act(JSONObject p, String action, String code) {
        send(session.command(action,"Ticket",p.optString("Ticket"),"Session",p.optString("Session"),
                "Peer",p.optString("Peer"),"Code",code),null);
    }

    private void requestVpn() {
        var grant = NetworkVpnService.Grant.read(state());
        if (grant == null || !valid()) return;
        var list = new ArrayList<String>();
        var members = NetworkSession.array(state(), "Members");
        for (int i=0; i<members.length(); i++) {
            var member = members.optJSONObject(i);
            if (member != null && grant.routes.contains(member.optString("Address")))
                list.add(member.optString("Name") + "   " + member.optString("Address"));
        }
        ask("Включить VPN Orbit?", "Доступ к сетевым службам этого телефона получат участники, которые тоже включат VPN.\n\n" +
                String.join("\n",list) + "\n\nAndroid может отключить другой активный VPN. Через Orbit пойдёт только трафик к выбранным адресам.", "Продолжить", () -> {
            if (waiting != null || !grant.matches(state()) || !valid()) { notice("Обновите список участников."); return; }
            try {
                var approval = VpnService.prepare(this);
                if (approval == null) NetworkVpnService.start(this,grant);
                else { waiting = grant; startActivityForResult(approval,VPN); }
            } catch (RuntimeException e) { waiting = null; notice("Не удалось запросить разрешение Android."); }
        });
    }

    @Override protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode,resultCode,data);
        if (requestCode != VPN) return;
        var grant = waiting;
        waiting = null;
        if (resultCode != RESULT_OK || grant == null) { notice("VPN выключен."); return; }
        body.post(() -> {
            if (valid()) NetworkVpnService.start(this,grant);
        });
    }

    private void chat(String text) {
        var members = NetworkSession.array(state(),"Members");
        JSONObject selected = null;
        for (int i=0; i<members.length(); i++) {
            var m = members.optJSONObject(i);
            if (m != null && chatPeer.equals(m.optString("ID"))) selected = m;
        }
        if (selected == null) { page = "home"; home(); return; }
        String id = chatPeer;
        String ticket = selected.optString("Ticket");
        boolean online = selected.optBoolean("Linked");
        String profile = session.profileId();
        var summary = card();
        person(summary, selected.optString("Name"),
                online ? state().optString("Name") + "  ·  История до выхода из сети" : "Нет соединения",
                online, online ? selected.optBoolean("Active") ? "VPN активен" : "Orbit Network" : null);
        var back = button("К сети", false, () -> navigate("home"));
        if (online && selected.optBoolean("MediaReady")) {
            String action = selected.optBoolean("IncomingCall") ? "Входящий звонок" :
                    selected.optBoolean("IncomingFile") ? "Входящий файл" : "Звонки и файлы";
            summary.addView(row(back, button(action, false,
                    () -> GroupConversationActivity.open(this, profile, id, ticket))));
        } else summary.addView(back);
        body.addView(summary);
        transcript = vertical();
        drawnMessages = -1;
        body.addView(transcript);
        composer.setVisibility(View.VISIBLE);
        draft = field(composer, null, "Сообщение…", text, 1000);
        var input = draft;
        input.setContentDescription("Сообщение");
        input.setSelection(input.length());
        input.setLayoutParams(new LinearLayout.LayoutParams(0, -2, 1));
        input.setImeOptions(EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING | EditorInfo.IME_FLAG_NO_EXTRACT_UI | EditorInfo.IME_ACTION_SEND);
        var send = button("↑",true,() -> {
            String message = input.getText().toString().trim();
            if (message.isEmpty()) return;
            if (!session.hasPeer(profile, id, ticket, false)) {
                notice("Собеседник отключился. Сообщение осталось в поле ввода.");
                return;
            }
            try {
                String payload = new JSONObject().put("ID",UUID.randomUUID().toString().replace("-","")).put("Text",message).toString();
                send(session.command("text","Ticket",ticket,"Peer",id,"Code",payload), () -> {
                    session.append(id,message,true);
                    if (draft != null && id.equals(chatPeer) && profile.equals(session.profileId())
                            && draft.getText().toString().trim().equals(message)) draft.setText("");
                });
            } catch (JSONException e) { notice("Не удалось отправить сообщение."); }
        });
        send.setTextSize(22);
        send.setPadding(0,0,0,0);
        send.setContentDescription("Отправить");
        send.setEnabled(online);
        if (!online) send.setAlpha(.45f);
        var bounds = new LinearLayout.LayoutParams(dp(50),dp(50));
        bounds.setMarginStart(dp(8));
        composer.addView(send,bounds);
        input.setOnEditorActionListener((view, action, event) -> {
            if (action != EditorInfo.IME_ACTION_SEND) return false;
            if (send.isEnabled()) send.performClick();
            else notice("Нет соединения. Черновик остался в поле ввода.");
            return true;
        });
    }

    private void fillTranscript() {
        if (drawnMessages == session.messageVersion) return;
        boolean bottom = drawnMessages < 0 || !scroll.canScrollVertically(1);
        drawnMessages = session.messageVersion;
        session.unread.remove(chatPeer);
        var lines = session.messages.get(chatPeer);
        if (lines == null || lines.isEmpty()) {
            if (transcript.getChildCount() == 1 && transcript.getChildAt(0).getTag() == null) return;
            transcript.removeAllViews();
            transcript.addView(hint("Начните разговор"));
            return;
        }
        // The session keeps a rolling window. Reuse unchanged views, including
        // repeated text, by matching the actual Line instance instead of text.
        int removed = 0;
        while (transcript.getChildCount() > 0 && transcript.getChildAt(0).getTag() != lines.get(0)) {
            var first = transcript.getChildAt(0);
            removed += first.getHeight() + ((LinearLayout.LayoutParams) first.getLayoutParams()).topMargin;
            transcript.removeViewAt(0);
        }
        if (transcript.getChildCount() == lines.size()) return;
        for (int i = transcript.getChildCount(); i < lines.size(); ++i) {
            var line = lines.get(i);
            var bubble = label(line.text,16,PAPER,false);
            bubble.setTag(line);
            bubble.setOnLongClickListener(view -> { copy(line.text); return true; });
            bubble.setBackground(MobileConnections.glass(this, look, 17, line.self));
            bubble.setPadding(dp(14),dp(9),dp(14),dp(9));
            var params = new LinearLayout.LayoutParams(-2,-2);
            params.gravity = line.self ? Gravity.END : Gravity.START;
            params.topMargin = dp(7);
            if (line.self) params.setMarginStart(dp(32)); else params.setMarginEnd(dp(32));
            transcript.addView(bubble,params);
        }
        if (!bottom && removed > 0) scroll.scrollBy(0, -removed);
        if (bottom) {
            var current = transcript;
            scroll.post(() -> { if (transcript == current) scroll.scrollTo(0,body.getHeight()); });
        }
    }
}
