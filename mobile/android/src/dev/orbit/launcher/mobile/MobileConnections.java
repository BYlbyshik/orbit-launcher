package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.content.Intent;
import android.content.res.ColorStateList;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;

import org.json.JSONObject;

/** Chats is the inbox. Networks owns pairing, profiles and optional IP access. */
final class MobileConnections {
    private MobileConnections() {}

    static MobileAppearance theme(Activity activity) {
        if (activity instanceof MainActivity) return ((MainActivity) activity).connectionTheme();
        return PhoneAppearance.savedStyle(activity);
    }

    static void systemBars(Activity host, MobileAppearance look) {
        var window = host.getWindow();
        window.setStatusBarColor(look.background);
        window.setNavigationBarColor(look.background);
        int flags = View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR | View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR;
        var decor = window.getDecorView();
        int ui = decor.getSystemUiVisibility() & ~flags;
        if (look.headerText() != MainActivity.PAPER && look.headerText() != Color.WHITE) ui |= flags;
        decor.setSystemUiVisibility(ui);
    }

    private static int dp(Activity host, int n) {
        return Math.round(n * host.getResources().getDisplayMetrics().density);
    }

    static GradientDrawable glass(Activity host, MobileAppearance look, int radius, boolean selected) {
        int dark = MobileAppearance.blend(look.surface, look.accent, selected ? .18 : .01);
        int middle = MobileAppearance.blend(look.surface, look.accent, selected ? .23 : .035);
        int light = MobileAppearance.blend(look.surface, look.accent, selected ? .34 : .13);
        var fill = new GradientDrawable(GradientDrawable.Orientation.TL_BR,
                new int[]{MobileAppearance.alpha(light, look.opacity), MobileAppearance.alpha(middle, look.opacity),
                        MobileAppearance.alpha(dark, look.opacity)});
        fill.setCornerRadius(dp(host, radius));
        fill.setStroke(Math.max(1, dp(host, 1)), MobileAppearance.alpha(selected ? look.accent : look.edge(), selected ? 49 : 78));
        return fill;
    }

    static void open(Activity host, boolean network, String code) {
        if (host.isFinishing() || host.isDestroyed()) return;
        try {
            var next = new Intent(host, network ? NetworkActivity.class : TransportActivity.class);
            if (network && code != null) next.putExtra("code", code);
            host.startActivity(next.addFlags(Intent.FLAG_ACTIVITY_REORDER_TO_FRONT));
        } catch (RuntimeException unavailable) {
            Toast.makeText(host, network ? "Не удалось открыть сети Orbit." : "Не удалось открыть подключение.",
                    Toast.LENGTH_SHORT).show();
        }
    }

    // Only an explicit tap in our own task can request this route. MainActivity
    // is exported to Android's launcher and must not trust an intent extra.
    private static boolean returningToChats;
    static boolean takeChatsRequest() {
        boolean open = returningToChats;
        returningToChats = false;
        return open;
    }

    private static OrbitChatPeers requestedConversation;

    static OrbitChatPeers takeConversation() {
        var peer = requestedConversation;
        requestedConversation = null;
        return peer;
    }

    static void chats(Activity host) { conversation(host, null); }

    static void conversation(Activity host, OrbitChatPeers peer) {
        if (host.isFinishing() || host.isDestroyed()) return;
        try {
            requestedConversation = peer;
            returningToChats = true;
            host.startActivity(new Intent(host, MainActivity.class)
                    .addFlags(Intent.FLAG_ACTIVITY_REORDER_TO_FRONT | Intent.FLAG_ACTIVITY_SINGLE_TOP));
        } catch (RuntimeException e) {
            returningToChats = false;
            requestedConversation = null;
            Toast.makeText(host, "Не удалось открыть список чатов.", Toast.LENGTH_SHORT).show();
        }
    }

    static LinearLayout header(Activity host, Runnable back) {
        var row = new LinearLayout(host);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setPadding(dp(host, 10), dp(host, 4), dp(host, 10), dp(host, 4));
        var look = theme(host);
        var home = navButton(host, look, "‹", back);
        home.setContentDescription("Назад");
        home.setAutoSizeTextTypeWithDefaults(TextView.AUTO_SIZE_TEXT_TYPE_NONE);
        home.setTextSize(TypedValue.COMPLEX_UNIT_SP, 22);
        row.addView(home, new LinearLayout.LayoutParams(dp(host, 46), dp(host, 46)));
        var title = new TextView(host);
        title.setText(host instanceof NetworkActivity ?
                ((NetworkActivity) host).coordinationVisible() ? "Координация" : "Сети" : "Подключение");
        title.setSingleLine(true);
        title.setEllipsize(android.text.TextUtils.TruncateAt.END);
        title.setTypeface(Typeface.DEFAULT_BOLD);
        title.setTextSize(TypedValue.COMPLEX_UNIT_SP, 20);
        title.setTextColor(look.headerText());
        title.setPadding(dp(host, 12), 0, dp(host, 8), 0);
        row.addView(title, new LinearLayout.LayoutParams(0, -2, 1));
        if (host instanceof GroupConversationActivity) {
            title.setText(host.getIntent().getStringExtra("peerName"));
            return row;
        }
        var chats = navButton(host, look, "Чаты", () -> {
            if (host instanceof TransportActivity) ((TransportActivity) host).showChats();
            else chats(host);
        });
        row.addView(chats, new LinearLayout.LayoutParams(dp(host, 74), dp(host, 46)));
        if (host instanceof TransportActivity) {
            var networks = navButton(host, look, "Сети", ((TransportActivity) host)::showNetworks);
            var bounds = new LinearLayout.LayoutParams(dp(host, 68), dp(host, 46));
            bounds.leftMargin = dp(host, 6);
            row.addView(networks, bounds);
        }
        return row;
    }

    private static RippleDrawable press(MobileAppearance look, GradientDrawable shape) {
        return new RippleDrawable(ColorStateList.valueOf(MobileAppearance.alpha(look.accent, 24)), shape, null);
    }

    private static TextView navButton(Activity host, MobileAppearance look, String text, Runnable click) {
        var tab = new TextView(host);
        tab.setText(text);
        tab.setContentDescription(text);
        tab.setSingleLine(true);
        tab.setGravity(Gravity.CENTER);
        tab.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        tab.setAutoSizeTextTypeUniformWithConfiguration(10, 15, 1, TypedValue.COMPLEX_UNIT_SP);
        tab.setTextColor(look.panelText());
        tab.setBackground(press(look, glass(host, look, 16, false)));
        tab.setFocusable(true);
        tab.setOnClickListener(v -> click.run());
        return tab;
    }

    private static LinearLayout homeActions(MainActivity activity, boolean enabled, Runnable chats) {
        var look = theme(activity);
        var row = new LinearLayout(activity);
        row.setBaselineAligned(false);
        row.setGravity(Gravity.CENTER_VERTICAL);
        String[] titles = {"Чаты", "Сети"};
        Runnable[] actions = {chats, activity::openNetworks};
        for (int i = 0; i < titles.length; i++) {
            var cell = new LinearLayout(activity);
            cell.setBaselineAligned(false);
            cell.setGravity(Gravity.CENTER);
            cell.setContentDescription(titles[i]);
            cell.setBackground(press(look, glass(activity, look, 15, false)));
            cell.setFocusable(true);
            cell.setEnabled(enabled);
            cell.setAlpha(enabled ? 1f : .55f);
            int page = i;
            cell.setOnClickListener(v -> actions[page].run());
            cell.addView(new Symbol(activity, i, look.accentOn(look.surface)), dp(activity, 22), dp(activity, 22));
            var title = activity.label(titles[i],15,MainActivity.PAPER,true);
            title.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
            var label = new LinearLayout.LayoutParams(-2,-2);
            label.leftMargin = dp(activity, 8);
            cell.addView(title, label);
            var part = new LinearLayout.LayoutParams(0, dp(activity, 53), 1);
            if (i != 0) part.leftMargin = dp(activity, 9);
            row.addView(cell, part);
        }
        return row;
    }

    static LinearLayout home(MainActivity host, boolean enabled, Runnable chats) {
        var look = theme(host);
        var box = host.column();
        box.setBackground(glass(host, look, 23, false));
        box.setPadding(host.dp(13),host.dp(11),host.dp(13),host.dp(13));
        var info = new LinearLayout(host);
        info.setGravity(Gravity.CENTER_VERTICAL);
        info.setPadding(host.dp(3),host.dp(1),0,host.dp(9));
        var text = host.column();
        var title = host.label("", 20, MainActivity.PAPER, true);
        title.setMaxLines(2);
        title.setEllipsize(android.text.TextUtils.TruncateAt.END);
        var subtitle = host.label("", 13, MainActivity.MUTED, false);
        subtitle.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        host.add(text,title,0);
        host.add(text,subtitle,4);
        info.addView(text,new LinearLayout.LayoutParams(0,-2,1));
        var mark = new OrbitMark(host, look);
        info.addView(mark,host.dp(102),host.dp(70));
        info.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob) -> {
            int show = r-l >= host.dp(300) ? View.VISIBLE : View.GONE;
            if (show != mark.getVisibility()) mark.setVisibility(show);
        });
        Runnable sync = () -> {
            var group = NetworkSession.current();
            var s = group == null ? null : group.state();
            String name = "Общение без ПК", detail = "Переписка, звонки и файлы";
            if (s != null && !s.optString("Room").isEmpty() && !s.optBoolean("Joining")) {
                name = s.optString("Name", "Сеть Orbit");
                var members = s.optJSONArray("Members");
                int count = 0;
                for (int i=0; members!=null && i<members.length(); i++) {
                    var member = members.optJSONObject(i);
                    if (member!=null && member.optBoolean("Linked")) count++;
                }
                detail = s.optBoolean("Revoked") ? "Участие завершено" :
                        s.optBoolean("NeedsApproval") ? "Ожидает подтверждения" :
                        "На связи · " + count + (s.optBoolean("Active") ? "   /   VPN включён" : "   /   VPN выключен");
            } else if (OrbitChatPeers.paired()) detail = "Друг на связи";
            if (!name.contentEquals(title.getText())) title.setText(name);
            if (!detail.contentEquals(subtitle.getText())) subtitle.setText(detail);
        };
        box.addOnAttachStateChangeListener(new View.OnAttachStateChangeListener() {
            @Override public void onViewAttachedToWindow(View v) { OrbitChatPeers.preview(sync,true); sync.run(); }
            @Override public void onViewDetachedFromWindow(View v) { OrbitChatPeers.preview(sync,false); }
        });
        sync.run();
        box.addView(info,-1,-2);
        box.addView(homeActions(host,enabled,chats),-1,-2);
        return box;
    }

    static View pairingIntro(MainActivity host, boolean side) {
        var card = host.column();
        card.setGravity(Gravity.CENTER_HORIZONTAL);
        var config = host.getResources().getConfiguration();
        boolean compact = !side && host.rawDp(config.screenHeightDp) < host.dp(650);
        int artHeight = side ? Math.max(105, Math.min(163, config.screenHeightDp / 3)) :
                compact ? 78 : Math.min(170, config.screenHeightDp / 5);
        card.addView(new PairingArtwork(host, theme(host), host.motionEnabled()), -1, host.dp(artHeight));
        var title = host.label("Пульт для ПК", compact ? 21 : 25, MainActivity.PAPER, true);
        title.setGravity(Gravity.CENTER);
        host.paintHeader(title, MainActivity.PAPER);
        host.add(card, title, 0);
        if (compact) return card;
        var copy = host.label("Запускайте приложения, управляйте музыкой и следите за показателями ПК.", 14, MainActivity.MUTED, false);
        copy.setMaxWidth(host.dp(315));
        copy.setGravity(Gravity.CENTER);
        host.paintHeader(copy, MainActivity.MUTED);
        var info = new LinearLayout.LayoutParams(-2, -2);
        info.topMargin = host.dp(5);
        card.addView(copy, info);
        return card;
    }

    static View welcome(MainActivity host, Runnable openLan) {
        var scroll = new android.widget.ScrollView(host);
        scroll.setFillViewport(true);
        var area = host.column();
        boolean split = host.rawDp(host.getResources().getConfiguration().screenWidthDp) >= host.dp(595);
        if (split) area.setOrientation(LinearLayout.HORIZONTAL);
        area.setGravity(Gravity.CENTER);
        int side = host.dp(15);
        area.setPadding(side,host.dp(6),side,host.dp(12));
        var graphic = new OrbitMark(host,theme(host),true);
        int height = host.rawDp(host.getResources().getConfiguration().screenHeightDp) < host.dp(650) ? 96 : 148;
        area.addView(graphic, split ? new LinearLayout.LayoutParams(0, host.dp(140), .7f) :
                new LinearLayout.LayoutParams(-1, host.dp(height)));
        var content = host.column();
        content.setGravity(Gravity.CENTER);
        area.addView(content, split ? new LinearLayout.LayoutParams(0, -2, 1) :
                new LinearLayout.LayoutParams(-1,-2));
        var title = host.label("Начните общение",22,MainActivity.PAPER,true);
        title.setGravity(Gravity.CENTER);
        host.paintHeader(title,MainActivity.PAPER);
        host.add(content,title,8);
        var copy = host.label(host.directAvailable ?
                "Пригласите друга через интернет или обменяйтесь кодами в общей сети Wi-Fi." :
                "Подключитесь к одной сети Wi-Fi и обменяйтесь кодами контактов.",14,MainActivity.MUTED,false);
        copy.setMaxWidth(host.dp(310));
        copy.setGravity(Gravity.CENTER);
        host.paintHeader(copy,MainActivity.MUTED);
        var info = new LinearLayout.LayoutParams(-2,-2);
        info.topMargin = host.dp(8);
        content.addView(copy,info);
        if (host.directAvailable) {
            var connect = host.button("Подключить друга",true,v -> host.openNetworks());
            host.add(content,connect,20);
        }
        host.add(content,host.button("Локальная сеть",false,v -> openLan.run()),host.directAvailable ? 9 : 20);
        scroll.addView(area);
        return scroll;
    }

    static View mcpMark(MainActivity host, MobileAppearance look) {
        return new OrbitMark(host, look, false, true);
    }

    /** A single entrance animation, with no background frame callbacks. */
    private static final class OrbitMark extends View {
        private final Paint p = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final int tint;
        private final android.graphics.Shader glow, planet;

        private final boolean speech, code;
        OrbitMark(Activity host, MobileAppearance look) { this(host, look, false); }

        OrbitMark(Activity host, MobileAppearance look, boolean speech) {
            this(host, look, speech, false);
        }
        OrbitMark(Activity host, MobileAppearance look, boolean speech, boolean code) {
            super(host);
            this.code = code;
            this.speech = speech;
            setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
            tint = look.accentOn(look.surface);
            glow = new android.graphics.RadialGradient(0,0,41,
                    MobileAppearance.alpha(tint,38), MobileAppearance.alpha(tint,0),android.graphics.Shader.TileMode.CLAMP);
            planet = new android.graphics.RadialGradient(-9,-12,41,new int[]{
                    MobileAppearance.blend(tint,Color.WHITE,.91),tint,
                    MobileAppearance.blend(tint, look.surface,.66),look.surface},
                    new float[]{0,.39f,.8f,1},android.graphics.Shader.TileMode.CLAMP);
        }
        @Override protected void onAttachedToWindow() {
            super.onAttachedToWindow();
            if (getContext() instanceof MainActivity && ((MainActivity) getContext()).motionEnabled()) {
                setRotation(13); setAlpha(.15f);
                animate().rotation(0).alpha(1).setDuration(460).start();
            }
        }
        @Override protected void onDraw(Canvas c) {
            float scale = Math.min(getWidth()/128f, getHeight()/84f);
            c.translate(getWidth()/2f,getHeight()/2f);
            c.scale(scale,scale);
            c.rotate(-21);
            p.setStyle(Paint.Style.FILL);
            p.setShader(glow);
            c.drawCircle(0,0,46,p);
            p.setShader(null);
            p.setStyle(Paint.Style.STROKE);
            p.setStrokeWidth(.85f);
            for(int i=0;i<3;i++) {
                p.setColor(MobileAppearance.alpha(tint,64-i*18));
                c.drawOval(-43-i*9,-13-i*4,43+i*9,13+i*4,p);
            }
            p.setStyle(Paint.Style.FILL);
            p.setColor(Color.WHITE);
            p.setShader(planet);
            c.drawCircle(0,0,24,p);
            p.setShader(null);
            p.setStyle(Paint.Style.STROKE);
            p.setColor(MobileAppearance.alpha(tint,85));
            c.drawArc(-43,-13,43,13,0,180,false,p);
            p.setStyle(Paint.Style.FILL);
            p.setColor(tint);
            c.drawCircle(42,-3,4,p);
            c.drawCircle(-51,3,2.7f,p);
            c.drawCircle(28,19,1.8f,p);
            if (code) {
                c.rotate(21);
                p.setColor(0xfaffffff);
                p.setStrokeWidth(2.5f);
                p.setStrokeCap(Paint.Cap.ROUND);
                for (int side = -1; side <= 1; side += 2) {
                    c.drawLine(side*9, -5, side*14, 0, p);
                    c.drawLine(side*14, 0, side*9, 5, p);
                }
                c.drawLine(2.5f, -8, -2.5f, 8, p);
            } else if (speech) {
                c.rotate(21);
                p.setColor(0xeaffffff);
                for(int i=-1;i<=1;i++) c.drawCircle(i*8,0,2.4f,p);
                p.setColor(MobileAppearance.alpha(tint,75));
                c.drawCircle(-52,-13,1.1f,p);
                c.drawCircle(-32,-28,.65f,p);
                c.drawCircle(41,20,1.1f,p);
                c.drawCircle(57,-7,.65f,p);
            }
        }
    }

    /** Vector line icons sized in a 24-unit view box, no font symbol dependencies. */
    private static final class Symbol extends View {
        final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        final int index;

        Symbol(Activity host, int index, int color) {
            super(host);
            this.index = index;
            paint.setStrokeWidth(1.65f);
            paint.setColor(color);
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeCap(Paint.Cap.ROUND);
            paint.setStrokeJoin(Paint.Join.ROUND);
        }

        @Override protected void onDraw(Canvas canvas) {
            canvas.scale(getWidth() / 24f, getHeight() / 24f);
            if (index == 0) {
                canvas.drawRoundRect(2, 3, 22, 18, 6, 6, paint);
                canvas.drawLine(9, 18, 6, 21, paint);
                for (int x = 7; x <= 17; x += 5) canvas.drawPoint(x, 10.5f, paint);
            } else {
                canvas.drawLine(10.5f, 8, 6.5f, 15, paint);
                canvas.drawLine(13.5f, 8, 17.5f, 15, paint);
                canvas.drawLine(8, 18, 16, 18, paint);
                canvas.drawCircle(12, 5, 3.1f, paint);
                canvas.drawCircle(5, 18, 3.1f, paint);
                canvas.drawCircle(19, 18, 3.1f, paint);
            }
        }
    }
}
