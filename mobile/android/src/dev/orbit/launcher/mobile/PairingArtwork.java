package dev.orbit.launcher.mobile;

import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.LinearGradient;
import android.graphics.Paint;
import android.graphics.RadialGradient;
import android.graphics.Shader;
import android.view.View;

/** Illustration for the remote. Creates shaders once, works offline, has no idle animator. */
final class PairingArtwork extends View {
    private final Paint p = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final int mint, bright, ink;
    private final Shader halo, screen, body, planet;
    private final boolean motion;

    PairingArtwork(MainActivity host, MobileAppearance look, boolean motion) {
        super(host);
        this.motion = motion;
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        mint = look.accentOn(look.surface);
        bright = MobileAppearance.blend(mint, Color.WHITE, .7);
        ink = MobileAppearance.blend(look.surface, 0xff08141e, .82);
        halo = new RadialGradient(150, 68, 128, MobileAppearance.alpha(mint, 26),
                MobileAppearance.alpha(mint, 0), Shader.TileMode.CLAMP);
        body = new LinearGradient(70, 8, 151, 110, MobileAppearance.blend(ink, mint, .36),
                MobileAppearance.blend(ink, mint, .04), Shader.TileMode.CLAMP);
        screen = new LinearGradient(120, 25, 167, 107, ink,
                MobileAppearance.blend(ink, mint, .20), Shader.TileMode.CLAMP);
        planet = new RadialGradient(129, 48, 33, new int[] {bright, mint,
                MobileAppearance.blend(mint, ink, .78), ink}, new float[] {0, .32f, .84f, 1},
                Shader.TileMode.CLAMP);
        p.setStrokeCap(Paint.Cap.ROUND);
    }

    @Override protected void onAttachedToWindow() {
        super.onAttachedToWindow();
        if (!motion) return;
        setTranslationY(getHeight() * .05f + 8);
        setAlpha(.2f);
        animate().translationY(0).alpha(1).setDuration(320)
                .setInterpolator(new android.view.animation.DecelerateInterpolator()).start();
    }

    private Paint fill(int color) {
        p.setStyle(Paint.Style.FILL);
        p.setShader(null);
        p.setColor(color);
        return p;
    }

    private Paint line(int color, float thickness) {
        fill(color);
        p.setStyle(Paint.Style.STROKE);
        p.setStrokeWidth(thickness);
        return p;
    }

    private Paint gradient(Shader shader) {
        fill(Color.WHITE);
        p.setShader(shader);
        return p;
    }

    private void star(Canvas c, float x, float y, float size) {
        c.drawLine(x - size, y, x + size, y, line(mint, .85f));
        c.drawLine(x, y - size, x, y + size, p);
        c.drawCircle(x, y, size * .42f, fill(bright));
    }

    @Override protected void onDraw(Canvas c) {
        float zoom = Math.min(getWidth() / 300f, getHeight() / 142f);
        c.translate((getWidth() - 300 * zoom) / 2f, (getHeight() - 142 * zoom) / 2f);
        c.scale(zoom, zoom);
        c.save();
        c.scale(1, .52f, 150, 68);
        c.drawCircle(150, 68, 128, gradient(halo));
        c.restore();
        c.save();
        c.rotate(-14, 150, 75);
        c.drawOval(17, 26, 283, 124, line(MobileAppearance.alpha(mint, 23), .8f));
        c.drawOval(30, 15, 270, 135, line(MobileAppearance.alpha(mint, 13), .7f));
        c.drawCircle(34, 41, 2, fill(mint));
        c.drawCircle(267, 100, 1.7f, fill(mint));
        c.restore();
        star(c, 53, 41, 3.2f);
        star(c, 244, 22, 3.6f);
        star(c, 258, 85, 2);
        c.drawOval(54, 106, 250, 133, fill(MobileAppearance.alpha(ink, 29)));

        // Monitor with the Orbit mark.
        c.drawRoundRect(121, 92, 151, 114, 3, 3, gradient(body));
        c.drawRoundRect(103, 113, 169, 117, 2, 2, fill(MobileAppearance.blend(mint, ink, .45)));
        c.drawRoundRect(64, 15, 208, 101, 9, 9, gradient(body));
        c.drawRoundRect(64, 15, 208, 101, 9, 9, line(MobileAppearance.alpha(bright, 68), 1.2f));
        c.drawRoundRect(69, 20, 203, 95, 5, 5, gradient(screen));
        c.drawCircle(136, 98, 1, fill(mint));
        c.save();
        c.rotate(-22, 136, 57);
        c.drawOval(93, 42, 179, 72, line(MobileAppearance.alpha(mint, 39), .8f));
        c.drawCircle(136, 57, 21, gradient(planet));
        c.drawArc(93, 42, 179, 72, 0, 180, false, line(bright, 1.2f));
        c.drawCircle(170, 66, 3.4f, fill(mint));
        c.restore();

        // Phone and four miniature controls.
        c.drawRoundRect(184, 42, 235, 129, 9, 9, fill(ink));
        c.drawRoundRect(184, 42, 235, 129, 9, 9, line(MobileAppearance.alpha(bright, 92), 1.5f));
        c.drawRoundRect(203, 47, 216, 49, 1, 1, fill(MobileAppearance.alpha(bright, 53)));
        c.drawRoundRect(191, 55, 228, 70, 4, 4, fill(MobileAppearance.alpha(mint, 20)));
        c.drawCircle(199, 62.5f, 4, fill(mint));
        c.drawLine(207, 61, 223, 61, line(bright, 1.4f));
        c.drawLine(207, 65, 217, 65, line(MobileAppearance.alpha(bright, 64), 1.2f));
        c.drawRoundRect(191, 74, 208, 91, 4, 4, fill(mint));
        c.drawRoundRect(211, 74, 228, 91, 4, 4, fill(0xff9aa9ff));
        c.drawRoundRect(191, 94, 208, 111, 4, 4, fill(0xffffb892));
        c.drawRoundRect(211, 94, 228, 111, 4, 4, fill(MobileAppearance.alpha(mint, 28)));
        c.drawCircle(199.5f, 82.5f, 3.6f, line(ink, 1.3f));
        c.drawLine(219.5f, 79, 219.5f, 86, line(ink, 1.5f));
        c.drawLine(216, 82.5f, 223, 82.5f, p);
        c.drawLine(196, 101, 203, 101, line(ink, 1.4f));
        c.drawLine(196, 105, 201, 105, p);
        c.drawArc(216, 99, 223, 106, 25, 265, false, line(mint, 1.6f));
        c.drawRoundRect(202, 122, 217, 124, 1, 1, fill(bright));
    }
}
