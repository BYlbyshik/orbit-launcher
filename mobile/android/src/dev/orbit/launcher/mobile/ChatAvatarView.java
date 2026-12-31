package dev.orbit.launcher.mobile;

import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.RectF;
import android.graphics.Typeface;
import android.view.Gravity;
import android.widget.TextView;

import java.util.Collections;
import java.util.Set;
import java.util.WeakHashMap;

/** Recycled chat rows must never paint the previous contact's photo. */
final class ChatAvatarView extends TextView {
    private static final Set<ChatAvatarView> attached = Collections.newSetFromMap(new WeakHashMap<>());
    private final Paint brush = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG);
    private final RectF bounds = new RectF();
    private final Path mask = new Path();
    private String key = "";
    private int generation;
    private Bitmap photo;

    ChatAvatarView(MainActivity host, int size) {
        super(host);
        setTextSize(size);
        setTextColor(host.themeColor(MainActivity.PAPER));
        setTypeface(Typeface.DEFAULT_BOLD);
        setGravity(Gravity.CENTER);
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        setBackground(MobileConnections.glass(host, host.connectionTheme(), 64, true));
    }

    void bind(String name, String identity) {
        String text = name.trim();
        String letter = text.isEmpty() ? "•" : new String(Character.toChars(Character.toUpperCase(text.codePointAt(0))));
        if (!letter.contentEquals(getText())) setText(letter);
        if (!key.equals(identity)) {
            key = identity;
            reload();
        }
    }

    static void changed(String identity) {
        for (var view : attached) if (identity.equals(view.key)) view.reload();
    }

    private void reload() {
        int revision = ++generation;
        String id = key;
        photo = ChatAvatars.memory(id);
        invalidate();
        if (id.isEmpty() || photo != null || !isAttachedToWindow()) return;
        var app = getContext().getApplicationContext();
        ChatAvatars.io.execute(() -> {
            Bitmap loaded = ChatAvatars.load(app, id);
            if (loaded == null) return;
            post(() -> {
                if (revision == generation && isAttachedToWindow()) {
                    photo = loaded;
                    invalidate();
                }
            });
        });
    }

    @Override protected void onAttachedToWindow() {
        super.onAttachedToWindow();
        attached.add(this);
        reload();
    }

    @Override protected void onDetachedFromWindow() {
        attached.remove(this);
        ++generation;
        photo = null;
        super.onDetachedFromWindow();
    }

    @Override protected void onSizeChanged(int w, int h, int oldW, int oldH) {
        super.onSizeChanged(w, h, oldW, oldH);
        float radius = Math.min(w, h) / 2f, x = w / 2f, y = h / 2f;
        bounds.set(x - radius, y - radius, x + radius, y + radius);
        mask.rewind();
        mask.addCircle(x, y, radius, Path.Direction.CW);
    }

    @Override protected void onDraw(Canvas canvas) {
        if (photo == null) { super.onDraw(canvas); return; }
        int save = canvas.save();
        canvas.clipPath(mask);
        canvas.drawBitmap(photo, null, bounds, brush);
        canvas.restoreToCount(save);
    }
}
