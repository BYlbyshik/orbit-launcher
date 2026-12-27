package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.content.Context;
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
        var prefs = activity.getSharedPreferences(MainActivity.class.getSimpleName(), Context.MODE_PRIVATE);
        try {
            return MobileAppearance.read(new JSONObject(prefs.getString("mobile-look", "{}")), 100);
        } catch (org.json.JSONException | ClassCastException ignored) {
            return MobileAppearance.DEFAULT;
        }
    }

    private static int dp(Activity host, int n) {
        return Math.round(n * host.getResources().getDisplayMetrics().density);
    }

    static GradientDrawable glass(Activity host, MobileAppearance look, int radius, boolean selected) {
        int dark = MobileAppearance.blend(look.surface, look.accent, selected ? .18 : .01);
        int light = MobileAppearance.blend(look.surface, look.accent, selected ? .31 : .09);
        var fill = new GradientDrawable(GradientDrawable.Orientation.TL_BR,
                new int[]{MobileAppearance.alpha(light, look.opacity), MobileAppearance.alpha(dark, look.opacity)});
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

    static void chats(Activity host) {
        if (host.isFinishing() || host.isDestroyed()) return;
        try {
            returningToChats = true;
            host.startActivity(new Intent(host, MainActivity.class)
                    .addFlags(Intent.FLAG_ACTIVITY_REORDER_TO_FRONT | Intent.FLAG_ACTIVITY_SINGLE_TOP));
        } catch (RuntimeException e) {
            returningToChats = false;
            Toast.makeText(host, "Не удалось открыть список чатов.", Toast.LENGTH_SHORT).show();
        }
    }

    static LinearLayout header(Activity host, Runnable back) {
        var row = new LinearLayout(host);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setPadding(dp(host, 10), dp(host, 4), dp(host, 10), dp(host, 4));
        var look = theme(host);
        var home = tab(host, look, "‹  Orbit", false, back);
        home.setContentDescription("Назад");
        home.setBackground(press(look, glass(host, look, 16, false)));
        row.addView(home, new LinearLayout.LayoutParams(dp(host, 70), dp(host, 48)));
        var box = strip(host, look);
        var chats = tab(host, look, "Чаты", false, () -> {
            if (host instanceof TransportActivity) ((TransportActivity) host).showChats();
            else chats(host);
        });
        var networks = tab(host, look, "Сети", host instanceof NetworkActivity, () -> {
            if (host instanceof TransportActivity) ((TransportActivity) host).showNetworks();
        });
        box.addView(chats, new LinearLayout.LayoutParams(0, -1, 1));
        box.addView(networks, new LinearLayout.LayoutParams(0, -1, 1));
        var fill = new LinearLayout.LayoutParams(0, dp(host, 48), 1);
        fill.leftMargin = dp(host, 7);
        row.addView(box, fill);
        return row;
    }

    private static LinearLayout strip(Activity host, MobileAppearance look) {
        var row = new LinearLayout(host);
        row.setBaselineAligned(false);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setBackground(glass(host, look, 18, false));
        int gap = dp(host, 3);
        row.setPadding(gap, gap, gap, gap);
        return row;
    }

    private static RippleDrawable press(MobileAppearance look, GradientDrawable shape) {
        return new RippleDrawable(ColorStateList.valueOf(MobileAppearance.alpha(look.accent, 24)), shape, null);
    }

    private static TextView tab(Activity host, MobileAppearance look, String text, boolean selected, Runnable click) {
        var tab = new TextView(host);
        tab.setText(text);
        tab.setContentDescription(text);
        tab.setSingleLine(true);
        tab.setGravity(Gravity.CENTER);
        tab.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        tab.setAutoSizeTextTypeUniformWithConfiguration(10, 15, 1, TypedValue.COMPLEX_UNIT_SP);
        tab.setSelected(selected);
        tab.setTextColor(selected ? look.accentOn(look.surface) : look.panelText());
        if (selected) tab.setBackground(glass(host, look, 15, true));
        else {
            var shape = new GradientDrawable();
            shape.setCornerRadius(dp(host, 15));
            shape.setColor(Color.TRANSPARENT);
            tab.setBackground(press(look, shape));
            tab.setFocusable(true);
            tab.setOnClickListener(v -> click.run());
        }
        return tab;
    }

    static LinearLayout lanes(MainActivity activity, boolean local, boolean enabled, Runnable chats) {
        var look = theme(activity);
        var row = strip(activity, look);
        String[] titles = {"Чаты", "Сети"};
        Runnable[] actions = {chats, activity::openNetworks};
        boolean simple = local || activity.getResources().getConfiguration().screenHeightDp < 420;
        for (int i = 0; i < titles.length; i++) {
            var button = tab(activity, look, titles[i], local && i == 0, actions[i]);
            button.setEnabled(enabled);
            if (!enabled) button.setAlpha(.55f);
            int height = Math.max(46, simple ? 46 : 77);
            View item = button;
            if (!simple) {
                var cell = new LinearLayout(activity);
                cell.setOrientation(LinearLayout.VERTICAL);
                cell.setGravity(Gravity.CENTER);
                cell.setContentDescription(titles[i]);
                cell.setBackground(press(look, glass(activity, look, 15, false)));
                cell.setFocusable(true);
                cell.setEnabled(enabled);
                int page = i;
                cell.setOnClickListener(v -> actions[page].run());
                var icon = new Symbol(activity, i, look.accentOn(look.surface));
                icon.setAlpha(enabled ? 1f : .55f);
                cell.addView(icon, dp(activity, 27), dp(activity, 27));
                button.setClickable(false);
                button.setFocusable(false);
                button.setBackground(null);
                button.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
                cell.addView(button, -1, dp(activity, 25));
                item = cell;
            }
            var part = new LinearLayout.LayoutParams(0, dp(activity, height), 1);
            if (i != 0 && !simple) part.leftMargin = dp(activity, 4);
            row.addView(item, part);
        }
        return row;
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
