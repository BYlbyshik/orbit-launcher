package dev.orbit.launcher.mobile;

import android.app.Dialog;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.LayerDrawable;
import android.text.TextUtils;
import android.view.Gravity;
import android.view.KeyEvent;
import android.view.View;
import android.view.Window;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

final class MobileCallSheet {
    private static final int MATCH = LinearLayout.LayoutParams.MATCH_PARENT;
    private static final int WRAP = LinearLayout.LayoutParams.WRAP_CONTENT;
    private final MainActivity activity;
    private final Dialog dialog;
    private final LinearLayout body, controls, footer;
    private final ScrollView scroll;
    final TextView title, caption, status;
    private final TextView elapsed;
    final FrameLayout video;
    private final FrameLayout stage;
    private final LinearLayout header;
    private final TextView expand, source;
    private boolean enlarged, sourceSelectable;
    private String sourceName;
    private long shownSeconds = -1;
    private Runnable onSourceChange;
    private CallCameraPicker cameraPicker;

    void previewCamera(java.util.function.Consumer<Boolean> publish) {
        if (cameraPicker != null || !dialog.isShowing()) return;
        var picker = new CallCameraPicker(activity, publish);
        cameraPicker = picker;
        picker.setOnDismissListener(ignored -> { if (cameraPicker == picker) cameraPicker = null; });
        picker.show();
    }

    void closeCameraPreview() {
        if (cameraPicker != null) cameraPicker.dismiss();
        cameraPicker = null;
    }

    private static Drawable symbol(MainActivity owner, String name, int size, int tint) {
        int id = owner.getResources().getIdentifier("orbit_" + name, "drawable", owner.getPackageName());
        var icon = owner.getDrawable(id).mutate();
        icon.setBounds(0, 0, owner.dp(size), owner.dp(size));
        icon.setTint(tint);
        return icon;
    }

    static void chip(MainActivity owner, TextView button, boolean active) {
        var old = button.getBackground();
        if (old instanceof LayerDrawable && !(old instanceof android.graphics.drawable.RippleDrawable)
                && button.isActivated() == active) return;
        button.setActivated(active);
        int color = owner.themeColor(active ? MainActivity.MINT : MainActivity.PAPER);
        var icon = symbol(owner, "call", 22, color);
        var background = owner.touch(active ? 0xFF25554F : 0xFF172B34, 15, active ? 0 : MainActivity.STROKE);
        var layer = new LayerDrawable(new Drawable[] { background, icon });
        layer.setLayerSize(1, owner.dp(22), owner.dp(22));
        layer.setLayerGravity(1, Gravity.CENTER);
        button.setBackground(layer);
    }

    static void decorate(MainActivity owner, TextView button, String name) {
        button.setCompoundDrawablesRelative(symbol(owner, name, 19, owner.themeColor(MainActivity.MINT)), null, null, null);
        button.setCompoundDrawablePadding(owner.dp(9));
        var look = owner.connectionTheme();
        button.setBackground(new android.graphics.drawable.RippleDrawable(
                android.content.res.ColorStateList.valueOf(MobileAppearance.alpha(look.accent, 21)),
                MobileConnections.glass(owner, look, 16, false), null));
        button.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
        button.setPadding(owner.dp(12), owner.dp(7), owner.dp(10), owner.dp(7));
        button.setTextSize(owner.sp(13));
    }

    MobileCallSheet(MainActivity activity, Runnable dismissed) {
        this.activity = activity;
        dialog = new Dialog(activity);
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE);
        dialog.setOnDismissListener(ignored -> { closeCameraPreview(); dismissed.run(); });

        var root = activity.column();
        root.setPadding(dp(16), dp(12), dp(16), dp(12));
        var look = activity.connectionTheme();
        // Keep text legible over live video even for a translucent home screen.
        var panel = MobileConnections.glass(activity, look, 24, false);
        panel.setColors(new int[] { MobileAppearance.blend(look.surface, look.accent, .12),
                look.surface, MobileAppearance.blend(look.surface, look.accent, .035) });
        root.setBackground(panel);
        dialog.setContentView(root);

        header = new LinearLayout(activity);
        header.setBaselineAligned(false);
        header.setGravity(Gravity.CENTER_VERTICAL);
        var identity = activity.column();
        title = activity.label("", 22, MainActivity.PAPER, true);
        title.setMaxLines(2);
        title.setEllipsize(TextUtils.TruncateAt.END);
        identity.addView(title);
        caption = activity.label("", 13, MainActivity.MUTED, false);
        caption.setMaxLines(3);
        caption.setEllipsize(TextUtils.TruncateAt.END);
        activity.add(identity, caption, 4);
        header.addView(identity, new LinearLayout.LayoutParams(0, WRAP, 1));
        elapsed = activity.label("", 13, MainActivity.MINT, true);
        elapsed.setSingleLine();
        elapsed.setFontFeatureSettings("tnum");
        elapsed.setVisibility(View.GONE);
        elapsed.setPadding(dp(10), dp(6), dp(10), dp(6));
        elapsed.setBackground(activity.shape(0xFF1B363C, 14, 0));
        var timeBounds = new LinearLayout.LayoutParams(WRAP, WRAP);
        timeBounds.setMarginStart(dp(6));
        timeBounds.gravity = Gravity.CENTER_VERTICAL;
        header.addView(elapsed, timeBounds);
        var close = activity.button("×", false, view -> dismiss());
        close.setTextSize(21);
        close.setContentDescription("Закрыть окно звонка");
        int closeSize = Math.max(dp(48), activity.rawDp(48));
        var closeBounds = new LinearLayout.LayoutParams(closeSize, closeSize);
        closeBounds.setMarginStart(dp(8));
        header.addView(close, closeBounds);
        root.addView(header, new LinearLayout.LayoutParams(MATCH, WRAP));

        body = activity.column();
        var bodyBounds = new LinearLayout.LayoutParams(MATCH, 0, 1);
        bodyBounds.topMargin = dp(8);
        root.addView(body, bodyBounds);
        video = new FrameLayout(activity);
        video.setContentDescription("Видео звонка");
        video.setBackground(activity.shape(0xFF0F2129, 15, MainActivity.STROKE));
        video.setClipToOutline(true);
        stage = new FrameLayout(activity);
        stage.setVisibility(View.GONE);
        body.addView(stage);
        stage.addView(video, new FrameLayout.LayoutParams(MATCH, MATCH));

        var strip = new LinearLayout(activity);
        strip.setGravity(Gravity.CENTER_VERTICAL);
        strip.setPadding(dp(6), dp(6), dp(6), 0);
        stage.addView(strip, new FrameLayout.LayoutParams(MATCH, WRAP));
        source = videoButton("", button -> {
            if (onSourceChange != null) onSourceChange.run();
        });
        source.setVisibility(View.GONE);
        strip.addView(source, new LinearLayout.LayoutParams(WRAP, WRAP));
        strip.addView(new View(activity), new LinearLayout.LayoutParams(0, 0, 1));
        expand = videoButton("Развернуть", button -> setEnlarged(!enlarged));
        strip.addView(expand, new LinearLayout.LayoutParams(WRAP, WRAP));
        dialog.setOnKeyListener((ignored, code, event) -> {
            if (code != KeyEvent.KEYCODE_BACK || !enlarged) return false;
            if (event.getAction() == KeyEvent.ACTION_UP) setEnlarged(false);
            return true;
        });

        scroll = new ScrollView(activity);
        scroll.setOverScrollMode(View.OVER_SCROLL_IF_CONTENT_SCROLLS);
        controls = activity.column();
        status = activity.label("", 13, MainActivity.MINT, false);
        activity.add(controls, status, 5);
        status.setVisibility(View.GONE);
        scroll.addView(controls, new ScrollView.LayoutParams(MATCH, WRAP));
        body.addView(scroll);

        footer = new LinearLayout(activity);
        footer.setBaselineAligned(false);
        root.addView(footer, new LinearLayout.LayoutParams(MATCH, WRAP));
        resize();
    }

    private TextView videoButton(String label, View.OnClickListener action) {
        var control = activity.button(label, false, action);
        control.setTextSize(activity.sp(12));
        control.setTextColor(Color.WHITE);
        control.setBackground(activity.touch(0xCE070912, 16, 0x30FFFFFF));
        control.setSingleLine();
        control.setMinHeight(activity.rawDp(48));
        control.setPadding(dp(12), dp(4), dp(12), dp(4));
        control.setEllipsize(TextUtils.TruncateAt.END);
        return control;
    }

    // Call state is polled even while the sheet is idle. Avoid a new text
    // layout and accessibility event on every unchanged network heartbeat.
    static void setLabel(TextView view, String text) {
        if (!TextUtils.equals(view.getText(), text)) view.setText(text);
    }

    void source(String label, Runnable change) {
        onSourceChange = change;
        if (TextUtils.equals(sourceName, label) && sourceSelectable == (change != null)) return;
        sourceName = label;
        sourceSelectable = change != null;
        source.setVisibility(label == null ? View.GONE : View.VISIBLE);
        setLabel(source, label == null ? "" : label + (change == null ? "" : "  ▾"));
        source.setContentDescription(change == null ? label : "Сменить источник видео");
        source.setClickable(change != null);
        source.setFocusable(change != null);
    }

    private void setEnlarged(boolean value) {
        enlarged = value;
        expand.setText(enlarged ? "Свернуть" : "Развернуть");
        resize();
    }

    void addDetail(View detail) { activity.add(controls, detail, 5); }

    void addControls(TextView... buttons) {
        for (int i = 0; i < buttons.length; i += 2) {
            var row = new LinearLayout(activity);
            row.setBaselineAligned(false);
            controls.addView(row, new LinearLayout.LayoutParams(MATCH, WRAP));
            addButton(row, buttons[i]);
            if (i + 1 < buttons.length) addButton(row, buttons[i + 1]);
        }
    }

    void actions(TextView primary, TextView end) {
        primary.setTextSize(activity.sp(13));
        end.setTextSize(activity.sp(13));
        end.setTextColor(Color.WHITE);
        end.setBackground(activity.touch(0xFFAB3249, 14, 0));
        end.setCompoundDrawablesRelative(symbol(activity, "handset", 19, Color.WHITE), null, null, null);
        end.setCompoundDrawablePadding(dp(6));
        addButton(footer, primary);
        addButton(footer, end);
    }

    void speaking(boolean active) {
        if (elapsed.isActivated() == active) return;
        elapsed.setActivated(active);
        elapsed.setTextColor(active ? activity.connectionTheme().accentText() : activity.themeColor(MainActivity.MINT));
        elapsed.setBackground(activity.shape(active ? MainActivity.MINT : 0xFF1B363C, 14, 0));
    }

    void elapsed(long seconds) {
        if (shownSeconds == seconds) return;
        shownSeconds = seconds;
        elapsed.setVisibility(seconds < 0 ? View.GONE : View.VISIBLE);
        if (seconds >= 0) setLabel(elapsed, android.text.format.DateUtils.formatElapsedTime(seconds));
    }

    private void addButton(LinearLayout row, TextView button) {
        if (row.getChildCount() == 1) {
            // LinearLayout omits middle dividers when only one action is visible.
            var gap = new GradientDrawable();
            gap.setColor(Color.TRANSPARENT);
            gap.setSize(dp(6), 1);
            row.setDividerDrawable(gap);
            row.setShowDividers(LinearLayout.SHOW_DIVIDER_MIDDLE);
        }
        button.setMinHeight(Math.max(dp(48), activity.rawDp(48)));
        var bounds = new LinearLayout.LayoutParams(0, WRAP, 1);
        bounds.topMargin = dp(6);
        row.addView(button, bounds);
    }

    void show() {
        dialog.show();
        resize();
    }

    void dismiss() { dialog.dismiss(); }

    void showVideo(boolean visible) {
        int visibility = visible ? View.VISIBLE : View.GONE;
        if (stage.getVisibility() == visibility) return;
        stage.setVisibility(visibility);
        if (!visible && enlarged) { setEnlarged(false); return; }
        resize();
    }

    void resize() {
        if (cameraPicker != null) cameraPicker.resize();
        Window window = dialog.getWindow();
        if (window == null) return;
        var configuration = activity.getResources().getConfiguration();
        int width = configuration.screenWidthDp;
        // Reserve room for the timer and close button in split screen.
        boolean compact = width < 380 || configuration.fontScale > 1.15f;
        title.setTextSize(activity.sp(compact ? 18 : 22));
        title.setMaxLines(configuration.screenHeightDp < 420 ? 1 : 2);
        caption.setMaxLines(configuration.screenHeightDp < 420 ? 1 : 3);
        int height = configuration.screenHeightDp;
        boolean hasVideo = stage.getVisibility() == View.VISIBLE;
        header.setVisibility(enlarged ? View.GONE : View.VISIBLE);
        scroll.setVisibility(enlarged ? View.GONE : View.VISIBLE);
        boolean wide = width >= 600 && width > height;
        boolean split = (wide || width >= 480 && height < 400) && hasVideo && !enlarged;
        body.setOrientation(split ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
        var mediaBounds = split ? new LinearLayout.LayoutParams(0, MATCH, 1.55f)
                : new LinearLayout.LayoutParams(MATCH, activity.rawDp(Math.max(112, Math.min(height / 3, 252))));
        var controlBounds = split ? new LinearLayout.LayoutParams(0, MATCH, 1)
                : new LinearLayout.LayoutParams(MATCH, 0, 1);
        if (split) controlBounds.setMarginStart(dp(12));
        if (enlarged) mediaBounds = new LinearLayout.LayoutParams(MATCH, MATCH);
        stage.setLayoutParams(mediaBounds);
        int dialogWidth = Math.max(1, Math.min(width - 20, enlarged ? width : split ? 940 : wide ? 600 : 500));
        source.setMaxWidth(Math.max(1, activity.rawDp((int)(dialogWidth * (split ? .6 : 1))) - dp(174)));
        scroll.setLayoutParams(controlBounds);
        window.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
        window.setLayout(activity.rawDp(dialogWidth),
                hasVideo && (enlarged || split) ? activity.rawDp(Math.max(1, Math.min(height - 16, enlarged ? height : 690))) : WRAP);
    }

    private int dp(int value) { return activity.dp(value); }
}
