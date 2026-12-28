package dev.orbit.launcher.mobile;

import android.animation.ValueAnimator;
import android.text.TextUtils;
import android.view.Gravity;
import android.widget.HorizontalScrollView;
import android.widget.LinearLayout;
import android.widget.TextView;

import java.util.Locale;
import java.util.function.Consumer;

/** A single row stays in place as speakers change. Larger calls can scroll sideways. */
final class MobileCallRoster extends HorizontalScrollView {
    enum State { CONNECTING, RECONNECTING, QUIET, SPEAKING, MUTED }
    private final MainActivity owner;
    private final LinearLayout row;
    private final Consumer<String> adjust;
    private int used;

    MobileCallRoster(MainActivity owner, Consumer<String> adjust) {
        super(owner);
        this.owner = owner;
        this.adjust = adjust;
        row = new LinearLayout(owner);
        row.setBaselineAligned(false);
        addView(row, new LayoutParams(LayoutParams.WRAP_CONTENT, LayoutParams.WRAP_CONTENT));
        setHorizontalScrollBarEnabled(false);
        setOverScrollMode(OVER_SCROLL_IF_CONTENT_SCROLLS);
        setVisibility(GONE);
    }

    void begin() { used = 0; }

    void member(String id, String label, State state, int level) {
        Card card = (Card) row.getChildAt(used);
        if (card == null) {
            card = new Card();
            var size = new LinearLayout.LayoutParams(owner.dp(156), LayoutParams.WRAP_CONTENT);
            if (used > 0) size.setMarginStart(owner.dp(6));
            row.addView(card, size);
        }
        card.bind(id, label, state, level);
        used++;
    }

    void end() {
        if (row.getChildCount() > used) row.removeViews(used, row.getChildCount() - used);
        setVisibility(used == 0 ? GONE : VISIBLE);
    }

    @Override protected void onMeasure(int widthSpec, int heightSpec) {
        int available = MeasureSpec.getSize(widthSpec);
        int count = row.getChildCount();
        if (available > 0 && count > 0) {
            int gap = owner.dp(6);
            int minWidth = owner.dp(142);
            int slots = Math.min(count, Math.max(1, (available + gap) / (minWidth + gap)));
            int hint = slots < count ? Math.min(owner.dp(29), available / 9) : 0;
            int width = Math.max(1, (available - hint - (slots - 1) * gap) / slots);
            for (int i = 0; i < count; ++i) {
                var cell = row.getChildAt(i);
                if (cell.getLayoutParams().width != width) {
                    cell.getLayoutParams().width = width;
                    cell.forceLayout();
                    row.forceLayout();
                }
            }
        }
        super.onMeasure(widthSpec, heightSpec);
    }

    private final class Card extends LinearLayout {
        final TextView avatar, name, status;
        final int accentText;
        String id, label;
        State state;
        int volume = -1;

        Card() {
            super(MobileCallRoster.this.owner);
            setOrientation(HORIZONTAL);
            setGravity(Gravity.CENTER_VERTICAL);
            setBaselineAligned(false);
            setPadding(owner.dp(9), owner.dp(7), owner.dp(9), owner.dp(7));
            setMinimumHeight(Math.max(owner.rawDp(48), owner.dp(56)));
            setFocusable(true);
            avatar = owner.button("", true, null);
            accentText = avatar.getCurrentTextColor();
            avatar.setClickable(false);
            avatar.setFocusable(false);
            avatar.setMinHeight(0);
            avatar.setPadding(0, 0, 0, 0);
            avatar.setTextSize(owner.sp(14));
            avatar.setSingleLine();
            addView(avatar, new LinearLayout.LayoutParams(owner.dp(34), owner.dp(34)));
            var info = owner.column();
            name = owner.label("", 14, MainActivity.PAPER, true);
            status = owner.label("", 12, MainActivity.MUTED, false);
            for (var field : new TextView[] { name, status }) {
                field.setSingleLine();
                field.setEllipsize(TextUtils.TruncateAt.END);
                info.addView(field);
            }
            info.setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO_HIDE_DESCENDANTS);
            avatar.setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
            var bounds = new LinearLayout.LayoutParams(0, LayoutParams.WRAP_CONTENT, 1);
            bounds.setMarginStart(owner.dp(10));
            addView(info, bounds);
            setOnClickListener(v -> { if (isEnabled() && id != null) adjust.accept(id); });
        }

        void bind(String peer, String title, State next, int level) {
            boolean same = peer.equals(id);
            if (same && title.equals(label) && state == next && level == volume) return;
            if (!same) {
                cancelPendingInputEvents();
                avatar.animate().cancel();
                avatar.setScaleX(1f);
                avatar.setScaleY(1f);
                setPressed(false);
            }
            boolean talking = next == State.SPEAKING && level != 0;
            boolean live = next != State.CONNECTING && next != State.RECONNECTING;
            if (!same || state != next || (volume == 0) != (level == 0)) {
                int accent = owner.themeColor(MainActivity.MINT);
                var look = owner.connectionTheme();
                var card = MobileConnections.glass(owner, look, 18, talking);
                if (talking) card.setStroke(Math.max(1, owner.dp(1)), accent);
                setBackground(new android.graphics.drawable.RippleDrawable(
                        android.content.res.ColorStateList.valueOf(MobileAppearance.alpha(look.accent, 21)), card, null));
                avatar.setBackground(owner.shape(talking ? MainActivity.MINT : 0xFF142C34, 17, 0));
                avatar.setTextColor(talking ? accentText : accent);
                status.setTextColor(talking ? accent : owner.themeColor(MainActivity.MUTED));
                if (same && talking && isShown() && ValueAnimator.areAnimatorsEnabled()) {
                    avatar.setScaleX(.9f);
                    avatar.setScaleY(.9f);
                    avatar.animate().scaleX(1).scaleY(1).setDuration(175).start();
                }
            }
            id = peer;
            state = next;
            volume = level;
            setEnabled(live);
            if (!title.equals(label)) {
                label = title;
                name.setText(title);
                avatar.setText(title.isEmpty() ? "·" : title.substring(0, title.offsetByCodePoints(0, 1)).toUpperCase(Locale.ROOT));
            }
            String detail = next == State.CONNECTING ? "Подключение" :
                    next == State.RECONNECTING ? "Возвращается" : level == 0 ? "Без звука" :
                    next == State.MUTED ? "Микрофон выкл." : talking ? "Говорит" : "На связи";
            if (live && level > 0 && level != 100) detail += " · " + level + "%";
            MobileCallSheet.setLabel(status, detail);
            setContentDescription(title + " · " + detail + (live ? " · Изменить громкость" : ""));
        }
    }
}
