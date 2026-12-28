package dev.orbit.launcher.mobile;

import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.RectF;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.text.TextUtils;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.widget.LinearLayout;
import android.widget.TextView;
import org.json.JSONObject;

import java.text.NumberFormat;

/** A single reading. The gauge uses the same samples as the label and has no timer of its own. */
final class MobileWidgetCard extends LinearLayout {
    private final TextView value;
    private final Gauge gauge;
    private final String unit;
    private final NumberFormat format = NumberFormat.getNumberInstance();

    MobileWidgetCard(MainActivity owner, MobileAppearance look, JSONObject tile, int width, int height) {
        super(owner);
        String title = tile.optString("title");
        unit = tile.optString("unit");
        boolean numeric = !unit.isEmpty(), percent = "%".equals(unit);
        boolean wide = width >= height * 1.5f && width >= owner.dp(158);
        boolean large = height >= owner.dp(176);
        boolean compact = height < owner.dp(76) || width < owner.dp(75);
        boolean ring = percent && !compact && (wide || large);
        boolean roomy = width >= owner.dp(170);
        int ink = MobileAppearance.textOn(look.material(0xFF1E4243));
        int accent = look.accentOn(look.material(0xFF1E4243));
        int edge = owner.dp(compact ? 4 : roomy ? 14 : 9);
        int vertical = owner.dp(compact ? 4 : 7);
        setPadding(edge, vertical, edge, vertical);
        setOrientation(wide ? HORIZONTAL : VERTICAL);
        setGravity(Gravity.CENTER_VERTICAL);
        var surface = owner.shape(0xFF1E4243, 18, MainActivity.STROKE);
        int base = look.material(0xFF1E4243);
        surface.setColors(new int[] { base,
                MobileAppearance.alpha(MobileAppearance.blend(base, look.accent, .085), look.opacity) });
        surface.setOrientation(GradientDrawable.Orientation.BL_TR);
        setBackground(surface);

        var text = owner.column();
        text.setGravity(Gravity.CENTER_VERTICAL);
        String name = compact && percent ? badge(title) : shortName(title);
        var label = owner.label(name, compact ? 10 : roomy ? 13 : 11, MainActivity.PAPER, true);
        label.setTextColor(ink);
        label.setIncludeFontPadding(false);
        label.setMaxLines(compact || roomy || height < owner.dp(100) ? 1 : 2);
        label.setEllipsize(TextUtils.TruncateAt.END);
        label.setContentDescription(title);
        if (ring && wide)
            label.setAutoSizeTextTypeUniformWithConfiguration(owner.dp(8), owner.dp(roomy ? 13 : 11), 1, TypedValue.COMPLEX_UNIT_PX);
        text.addView(label, new LayoutParams(-1, -2));
        int font = !numeric ? (roomy ? 17 : 14) : percent ? (roomy ? 32 : 24) : (roomy ? 24 : 17);
        value = owner.label("—", font, MainActivity.MINT, true);
        value.setTextColor(accent);
        value.setIncludeFontPadding(false);
        value.setEllipsize(TextUtils.TruncateAt.END);
        value.setMaxLines(numeric ? 1 : large ? 4 : 2);
        if (compact) {
            // In a dense grid reserve real space for both lines, even when
            // the phone's text scale is larger than the touch target.
            int nameHeight = owner.dp(13);
            label.getLayoutParams().height = nameHeight;
            label.setGravity(Gravity.CENTER);
            label.setAutoSizeTextTypeUniformWithConfiguration(owner.dp(8), Math.max(owner.dp(8) + 1, owner.dp(10)), 1, TypedValue.COMPLEX_UNIT_PX);
            value.setMaxLines(1);
            value.setGravity(Gravity.CENTER);
            value.setAutoSizeTextTypeUniformWithConfiguration(owner.dp(8), owner.dp(numeric ? 18 : 13), 1, TypedValue.COMPLEX_UNIT_PX);
            text.addView(value, new LayoutParams(-1, Math.min(owner.dp(23), height - 2 * vertical - nameHeight)));
        } else if (numeric) {
            value.setAutoSizeTextTypeUniformWithConfiguration(owner.dp(10), owner.dp(font), 1, TypedValue.COMPLEX_UNIT_PX);
            var position = new LayoutParams(-1, owner.dp(font + 6));
            value.setGravity(Gravity.CENTER_VERTICAL);
            position.topMargin = owner.dp(3);
            text.addView(value, position);
        } else owner.add(text, value, 5);
        if (large && !wide) {
            label.setGravity(Gravity.CENTER);
            value.setGravity(Gravity.CENTER);
        }
        gauge = percent && !compact ? new Gauge(owner, accent, ring, badge(title)) : null;
        if (ring) {
            int side = Math.min(owner.dp(wide ? 70 : roomy ? 92 : 64),
                    Math.min(width - 2 * edge, height - owner.dp(wide ? 28 : 88)));
            var placement = new LayoutParams(side, side);
            placement.gravity = Gravity.CENTER;
            if (wide) {
                addView(text, new LayoutParams(0, -2, 1));
                placement.leftMargin = owner.dp(6);
                addView(gauge, placement);
            } else {
                placement.bottomMargin = owner.dp(10);
                addView(gauge, placement);
                addView(text, new LayoutParams(-1, -2));
            }
        } else {
            addView(text, new LayoutParams(-1, -2));
            if (gauge != null) {
                var placement = new LayoutParams(-1, owner.dp(5));
                placement.topMargin = owner.dp(7);
                addView(gauge, placement);
            }
        }
    }

    private static String shortName(String title) {
        switch (title) {
            case "Загрузка процессора": return "Процессор";
            case "Загрузка GPU": return "Видеокарта";
            case "Загрузка ОЗУ": return "Память";
            case "Занято на диске": return "Диск занят";
            default: return title;
        }
    }

    private static String badge(String title) {
        switch (title) {
            case "Загрузка процессора": return "CPU";
            case "Загрузка GPU": return "GPU";
            case "Загрузка ОЗУ": return "RAM";
            default: return "Диск";
        }
    }

    void clear() { update(Double.NaN, "—"); }

    void update(double number, String text) {
        boolean valid = Double.isFinite(number);
        format.setMaximumFractionDigits("%".equals(unit) || number >= 100 ? 0 : 1);
        String next = valid ? format.format(number) + ("%".equals(unit) ? "%" : " " + unit) : text;
        if (!TextUtils.equals(next, value.getText())) value.setText(next);
        if (gauge != null) gauge.setLevel(valid ? (float)number : 0);
    }

    private static final class Gauge extends View {
        private final Paint stroke = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Paint caption = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final RectF arc = new RectF();
        private final boolean ring;
        private final String badge;
        private float fraction;

        Gauge(MainActivity owner, int color, boolean ring, String badge) {
            super(owner);
            this.ring = ring;
            this.badge = badge;
            stroke.setColor(color);
            stroke.setStyle(Paint.Style.STROKE);
            stroke.setStrokeCap(Paint.Cap.ROUND);
            caption.setTypeface(Typeface.DEFAULT_BOLD);
            caption.setTextAlign(Paint.Align.CENTER);
            caption.setColor(color);
            setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        }

        void setLevel(float percent) {
            float next = Math.max(0, Math.min(1, percent / 100));
            if (fraction == next) return;
            fraction = next;
            invalidate();
        }

        @Override protected void onDraw(Canvas canvas) {
            float w = getWidth(), h = getHeight(), size = ring ? w * .09f : h;
            stroke.setStrokeWidth(size);
            arc.set(size / 2, size / 2, w - size / 2, h - size / 2);
            stroke.setAlpha(44);
            drawProgress(canvas, 1);
            stroke.setAlpha(255);
            if (fraction > 0) drawProgress(canvas, fraction);
            if (ring) {
                caption.setTextSize(w * .19f);
                canvas.drawText(badge, w / 2, (h - caption.ascent() - caption.descent()) / 2, caption);
            }
        }

        private void drawProgress(Canvas canvas, float portion) {
            if (ring) canvas.drawArc(arc, -90, portion * 360, false, stroke);
            else canvas.drawLine(arc.left, arc.top, arc.left + arc.width() * portion, arc.top, stroke);
        }
    }
}
