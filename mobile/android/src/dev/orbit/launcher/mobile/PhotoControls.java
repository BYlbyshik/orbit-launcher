package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.content.res.ColorStateList;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.view.Gravity;
import android.view.View;
import android.widget.LinearLayout;
import android.widget.TextView;

/** Shared camera layout. Keep the existing appearance in the local messenger. */
final class PhotoControls {
    private final Activity host;
    private final MainActivity main;

    PhotoControls(Activity host) {
        this.host = host;
        main = host instanceof MainActivity ? (MainActivity)host : null;
    }

    int dp(int value) { return main != null ? main.dp(value) : rawDp(value); }
    int rawDp(int value) { return Math.round(value * host.getResources().getDisplayMetrics().density); }

    LinearLayout column() {
        var view = new LinearLayout(host);
        view.setOrientation(LinearLayout.VERTICAL);
        return view;
    }

    void add(LinearLayout parent, View child, int margin) {
        var place = new LinearLayout.LayoutParams(-1, -2);
        place.topMargin = dp(margin);
        parent.addView(child, place);
    }

    GradientDrawable shape(int color, int radius, int stroke) {
        if (main != null) return main.shape(color, radius, stroke);
        var shape = new GradientDrawable();
        shape.setColor(color);
        shape.setCornerRadius(dp(radius));
        if (stroke != 0) shape.setStroke(dp(1), 0x33ffffff);
        return shape;
    }

    TextView label(String value, int size, int color, boolean bold) {
        if (main != null) return main.label(value, size, color, bold);
        var text = new TextView(host);
        text.setText(value);
        text.setTextSize(size);
        text.setTextColor(color);
        text.setTypeface(Typeface.DEFAULT, bold ? Typeface.BOLD : Typeface.NORMAL);
        return text;
    }

    TextView button(String title, boolean primary, View.OnClickListener action) {
        if (main != null) return main.button(title, primary, action);
        var view = label(title, 15, primary ? 0xff2e0a19 : 0xfffff1f5, true);
        view.setGravity(Gravity.CENTER);
        view.setMinHeight(dp(46));
        view.setPadding(dp(7), dp(6), dp(7), dp(6));
        view.setBackground(new RippleDrawable(ColorStateList.valueOf(0x33ffffff),
                shape(primary ? 0xffff88a8 : 0xff39303b, 14, 0), null));
        view.setFocusable(true);
        view.setOnClickListener(action);
        return view;
    }
}
