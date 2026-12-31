package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.app.Dialog;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.res.ColorStateList;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.ColorDrawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.os.Build;
import android.text.TextUtils;
import android.view.Gravity;
import android.view.View;
import android.view.Window;
import android.view.WindowManager;
import android.view.animation.DecelerateInterpolator;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.Switch;
import android.widget.TextView;
import android.widget.Toast;

import static dev.orbit.launcher.mobile.MobileAppearance.alpha;
import static dev.orbit.launcher.mobile.MobileAppearance.blend;

/** One scroll surface for actions, forms and confirmations, including in landscape with an IME. */
final class OrbitSheet extends Dialog {
    private final Activity host;
    private final MobileAppearance look;
    private final ScrollView scroll;
    private final LinearLayout body;
    private final TextView heading, message;
    private final Button[] buttons = new Button[3];
    private final int tint;
    private final boolean phone;

    private OrbitSheet(Activity host) {
        super(host, android.R.style.Theme_Material_Dialog_NoActionBar);
        this.host = host;
        look = MobileConnections.theme(host);
        tint = look.accentOn(look.surface);
        phone = host.getResources().getConfiguration().screenWidthDp < 600;
        requestWindowFeature(Window.FEATURE_NO_TITLE);
        setCanceledOnTouchOutside(true);
        var window = getWindow();
        window.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
        window.setDimAmount(.51f);
        window.setWindowAnimations(0);
        window.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE);
        if ((host.getWindow().getAttributes().flags & WindowManager.LayoutParams.FLAG_SECURE) != 0)
            window.addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        window.setGravity(phone ? Gravity.BOTTOM : Gravity.CENTER);

        // Cap the content, not the window. The available width can change in split screen.
        var frame = new FrameLayout(host);
        frame.setPadding(dp(12), dp(12), dp(12), dp(12));
        frame.setOnClickListener(v -> cancel());
        frame.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        scroll = new ScrollView(host) {
            @Override protected void onMeasure(int w, int h) {
                int width = Math.min(MeasureSpec.getSize(w), dp(476));
                super.onMeasure(MeasureSpec.makeMeasureSpec(width, MeasureSpec.EXACTLY), h);
            }
        };
        scroll.setOverScrollMode(View.OVER_SCROLL_IF_CONTENT_SCROLLS);
        scroll.setVerticalScrollBarEnabled(false);
        var panel = new GradientDrawable(GradientDrawable.Orientation.TL_BR,
                new int[]{blend(look.surface, look.accent, .085), look.surface, blend(look.surface, look.background, .15)});
        panel.setCornerRadius(dp(26));
        panel.setStroke(Math.max(1, dp(1)), alpha(look.edge(), 90));
        scroll.setBackground(panel);
        scroll.setClipToOutline(true);
        // Keep taps on the sheet from propagating to the outside-cancel area.
        scroll.setClickable(true);
        frame.addView(scroll, new FrameLayout.LayoutParams(-1, -2, Gravity.CENTER));
        body = new LinearLayout(host);
        body.setOrientation(LinearLayout.VERTICAL);
        body.setPadding(dp(16), dp(10), dp(16), dp(16));
        scroll.addView(body, -1, -2);
        var header = new LinearLayout(host);
        header.setGravity(Gravity.CENTER_VERTICAL);
        heading = label("Orbit", 21, look.panelText(), true);
        heading.setPadding(dp(4), dp(6), dp(8), dp(6));
        heading.setMaxLines(3);
        heading.setEllipsize(TextUtils.TruncateAt.END);
        if (Build.VERSION.SDK_INT >= 28) heading.setAccessibilityHeading(true);
        header.addView(heading, new LinearLayout.LayoutParams(0, -2, 1));
        var close = new OrbitSymbol(host, OrbitSymbol.CLOSE, look.panelMuted());
        close.setPadding(dp(14), dp(14), dp(14), dp(14));
        close.setBackground(ripple(rounded(alpha(look.panelText(), 6), 24)));
        close.setContentDescription("Закрыть");
        close.setOnClickListener(v -> cancel());
        header.addView(close, dp(48), dp(48));
        body.addView(header, -1, -2);
        message = label("", 15, look.panelText(), false);
        message.setVisibility(View.GONE);
        message.setPadding(dp(4), dp(8), dp(4), dp(6));
        message.setLineSpacing(0, 1.08f);
        body.addView(message, -1, -2);
        setContentView(frame);
        window.setLayout(-1, -2);
    }

    private int dp(int n) { return Math.round(n * host.getResources().getDisplayMetrics().density); }

    private TextView label(CharSequence text, int size, int color, boolean bold) {
        var line = new TextView(host);
        line.setText(text);
        line.setTextSize(size * look.scale / 100f);
        line.setTextColor(color);
        if (bold) line.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        return line;
    }

    private GradientDrawable rounded(int fill, int radius) {
        var bg = new GradientDrawable();
        bg.setColor(fill);
        bg.setCornerRadius(dp(radius));
        return bg;
    }

    private RippleDrawable ripple(GradientDrawable bg) {
        return new RippleDrawable(ColorStateList.valueOf(alpha(look.panelText(), 13)), bg, null);
    }

    private void append(View child, int gap) {
        var lp = new LinearLayout.LayoutParams(-1, -2);
        lp.topMargin = dp(gap);
        body.addView(child, lp);
    }

    @Override protected void onStart() {
        super.onStart();
        boolean motion = host instanceof MainActivity ? ((MainActivity)host).motionEnabled()
                : android.animation.ValueAnimator.areAnimatorsEnabled();
        if (motion) {
            scroll.setAlpha(.5f);
            scroll.setTranslationY(dp(phone ? 24 : 10));
            scroll.animate().alpha(1).translationY(0).setDuration(185).setInterpolator(new DecelerateInterpolator()).start();
        }
    }

    void setMessage(CharSequence text) {
        message.setText(text);
        message.setVisibility(TextUtils.isEmpty(text) ? View.GONE : View.VISIBLE);
    }

    Button getButton(int which) { return buttons[-which - 1]; }
    ScrollView viewport() { return scroll; }

    private void button(int which, String name, OnClickListener listener, boolean danger) {
        boolean primary = which == BUTTON_POSITIVE;
        int normal = primary ? look.accentText() : look.panelText();
        int bg = primary ? look.accent : alpha(look.panelText(), 7);
        if (danger) { normal = dangerColor(); bg = alpha(normal, 13); }
        var button = new Button(host) {
            @Override public void setEnabled(boolean enabled) {
                super.setEnabled(enabled);
                setAlpha(enabled ? 1f : .45f);
            }
        };
        button.setText(name);
        button.setAllCaps(false);
        button.setTextSize(15 * look.scale / 100f);
        button.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        button.setMinWidth(0);
        button.setMinimumWidth(0);
        button.setMinHeight(dp(48));
        button.setMinimumHeight(dp(48));
        button.setPadding(dp(10), dp(10), dp(10), dp(10));
        button.setStateListAnimator(null);
        button.setBackground(ripple(rounded(bg, 16)));
        button.setTextColor(normal);
        button.setOnClickListener(v -> {
            if (listener != null) listener.onClick(this, which);
            dismiss();
        });
        buttons[-which - 1] = button;
    }

    private int dangerColor() {
        return Color.red(look.panelText()) < 128 ? 0xFFA12039 : 0xFFFF9DA3;
    }

    private static ColorStateList states(int state, int on, int off) {
        return new ColorStateList(new int[][]{new int[]{state}, new int[]{}}, new int[]{on, off});
    }

    private void footer() {
        var positive = getButton(BUTTON_POSITIVE);
        var negative = getButton(BUTTON_NEGATIVE);
        var neutral = getButton(BUTTON_NEUTRAL);
        if (neutral != null) append(neutral, 12);
        if (positive == null && negative == null) return;
        if (positive == null || negative == null) {
            append(positive != null ? positive : negative, neutral != null ? 6 : 12);
            return;
        }
        // Keep translated labels and large system fonts readable without clipping.
        var actions = new LinearLayout(host) {
            @Override protected void onMeasure(int w, int h) {
                float widest = Math.max(positive.getPaint().measureText(positive.getText().toString()),
                        negative.getPaint().measureText(negative.getText().toString()));
                boolean stack = 2 * (widest + dp(24)) + dp(8) > MeasureSpec.getSize(w);
                int direction = stack ? VERTICAL : HORIZONTAL;
                if (getOrientation() != direction || negative.getLayoutParams().width == -2) {
                    setOrientation(direction);
                    negative.setLayoutParams(new LayoutParams(stack ? -1 : 0, -2, stack ? 0 : 1));
                    var params = new LayoutParams(stack ? -1 : 0, -2, stack ? 0 : 1);
                    if (stack) params.topMargin = dp(8); else params.setMarginStart(dp(8));
                    positive.setLayoutParams(params);
                }
                super.onMeasure(w, h);
            }
        };
        actions.setBaselineAligned(false);
        actions.addView(negative, -2, -2);
        actions.addView(positive, -2, -2);
        append(actions, neutral != null ? 6 : 12);
    }

    static void copy(Activity host, String label, String value) {
        var clipboard = host.getSystemService(ClipboardManager.class);
        if (clipboard == null) return;
        clipboard.setPrimaryClip(ClipData.newPlainText(label, value));
        if (Build.VERSION.SDK_INT < 33) Toast.makeText(host, "Скопировано", Toast.LENGTH_SHORT).show();
    }

    static void styleInput(Activity host, EditText field) {
        var look = MobileConnections.theme(host);
        field.setTextSize(15 * look.scale / 100f);
        field.setTextColor(look.panelText());
        field.setHintTextColor(look.panelMuted());
        field.setHighlightColor(alpha(look.accent, 38));
        field.setBackground(MobileConnections.glass(host, look, 14, false));
        int unit = Math.round(12 * host.getResources().getDisplayMetrics().density);
        field.setMinHeight(unit * 4);
        field.setPadding(unit, unit, unit, unit);
    }

    /** Each action captures its immutable value, even if a background refresh changes the list. */
    static final class Builder {
        private final OrbitSheet sheet;

        Builder(Activity host) { sheet = new OrbitSheet(host); }
        Builder setTitle(CharSequence title) {
            sheet.setTitle(title);
            sheet.heading.setText(title);
            return this;
        }
        Builder setMessage(CharSequence message) { sheet.setMessage(message); return this; }
        Builder setView(View view) { sheet.append(view, 8); return this; }
        Builder setPositiveButton(String label, OnClickListener action) {
            sheet.button(BUTTON_POSITIVE, label, action, false);
            return this;
        }
        Builder setNegativeButton(String label, OnClickListener action) {
            sheet.button(BUTTON_NEGATIVE, label, action, false);
            return this;
        }
        Builder destructive(int which, String label, OnClickListener action) {
            sheet.button(which, label, action, true);
            return this;
        }
        Builder setOnCancelListener(OnCancelListener action) { sheet.setOnCancelListener(action); return this; }
        Builder setOnDismissListener(OnDismissListener action) { sheet.setOnDismissListener(action); return this; }
        void dismiss() { sheet.dismiss(); }
        OrbitSheet create() { sheet.footer(); return sheet; }
        OrbitSheet show() { create().show(); return sheet; }

        Builder setItems(String[] labels, OnClickListener click) {
            for (int i = 0; i < labels.length; i++) {
                int index = i;
                if (click == null) sheet.row(labels[i], OrbitSymbol.PERSON, null, false);
                else add(labels[i], OrbitSymbol.CHAT, () -> click.onClick(sheet, index));
            }
            return this;
        }

        Item add(String label, int symbol, Runnable action) {
            var item = row(label, symbol, null);
            item.setOnClickListener(v -> {
                sheet.dismiss();
                action.run();
            });
            return item;
        }

        void choice(String label, boolean selected, Runnable action) {
            var view = add(label, selected ? OrbitSymbol.CHECK : OrbitSymbol.AUDIO, action);
            view.setSelected(selected);
            if (selected) view.setBackground(sheet.ripple(MobileConnections.glass(sheet.host, sheet.look, 16, true)));
        }

        void divider() {
            var line = new View(sheet.host);
            line.setBackgroundColor(alpha(sheet.look.edge(), 70));
            var params = new LinearLayout.LayoutParams(-1, Math.max(1, sheet.dp(1)));
            params.setMargins(sheet.dp(6), sheet.dp(6), sheet.dp(6), sheet.dp(4));
            sheet.body.addView(line, params);
        }

        Item row(String label, int symbol, String hint) {
            return sheet.row(label, symbol, hint, true);
        }

        Switch toggle(String label, boolean on) { return sheet.toggle(label, on); }
    }

    static final class Item extends LinearLayout {
        final TextView title;
        Item(Activity host, TextView title) {
            super(host);
            this.title = title;
        }
        @Override public void setEnabled(boolean enabled) {
            super.setEnabled(enabled);
            setAlpha(enabled ? 1f : .45f);
        }
    }

    private Item row(String name, int symbol, String hint, boolean clickable) {
        boolean destructive = symbol == OrbitSymbol.DELETE;
        int color = destructive ? dangerColor() : tint;
        var title = label(name, 15, destructive ? color : look.panelText(), true);
        var row = new Item(host, title);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setMinimumHeight(dp(52));
        row.setPadding(dp(6), dp(6), dp(8), dp(6));
        var glyph = new OrbitSymbol(host, symbol, color);
        glyph.setBackground(rounded(alpha(color, 11), 12));
        glyph.setPadding(dp(7), dp(7), dp(7), dp(7));
        row.addView(glyph, dp(36), dp(36));
        title.setPadding(dp(12), 0, dp(6), 0);
        title.setMaxLines(3);
        title.setEllipsize(TextUtils.TruncateAt.END);
        if (hint == null) row.addView(title, new LinearLayout.LayoutParams(0, -2, 1));
        else {
            var column = new LinearLayout(host);
            column.setOrientation(LinearLayout.VERTICAL);
            column.addView(title);
            var sub = label(hint, 13, look.panelMuted(), false);
            sub.setPadding(dp(12), dp(1), dp(6), 0);
            column.addView(sub);
            row.addView(column, new LinearLayout.LayoutParams(0, -2, 1));
        }
        if (clickable) {
            row.setBackground(ripple(hint == null ? rounded(Color.TRANSPARENT, 15)
                    : MobileConnections.glass(host, look, 16, false)));
            if (!destructive && symbol != OrbitSymbol.CHECK && symbol != OrbitSymbol.AUDIO)
                row.addView(new OrbitSymbol(host, OrbitSymbol.NEXT, look.panelMuted()), dp(18), dp(18));
        }
        append(row, 2);
        return row;
    }

    static Switch switchControl(Activity host, MobileAppearance look, String name, boolean on) {
        var toggle = new Switch(host);
        float unit = host.getResources().getDisplayMetrics().density;
        int tint = look.accentOn(look.surface);
        toggle.setChecked(on);
        toggle.setText(name);
        toggle.setTextColor(look.panelText());
        toggle.setTextSize(15 * look.scale / 100f);
        toggle.setPadding(Math.round(8*unit), Math.round(8*unit), Math.round(10*unit), Math.round(8*unit));
        toggle.setMinHeight(Math.round(50*unit));
        toggle.setGravity(Gravity.CENTER_VERTICAL);
        toggle.setSwitchPadding(Math.round(14*unit));
        toggle.setSwitchMinWidth(Math.round(46*unit));
        toggle.setTrackTintList(states(android.R.attr.state_checked, alpha(tint, 44), alpha(look.panelMuted(), 35)));
        toggle.setThumbTintList(states(android.R.attr.state_checked, tint, look.panelMuted()));
        return toggle;
    }

    private Switch toggle(String name, boolean on) {
        var toggle = switchControl(host, look, name, on);
        toggle.setBackground(ripple(rounded(alpha(look.panelText(), 4), 15)));
        append(toggle, 5);
        return toggle;
    }
}
