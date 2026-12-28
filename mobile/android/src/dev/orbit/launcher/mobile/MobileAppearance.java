package dev.orbit.launcher.mobile;

import android.graphics.Color;

import org.json.JSONObject;

import java.util.Locale;

final class MobileAppearance {
    // Text contrast is queried for every label and tile. Convert each possible
    // 8-bit channel once instead of performing six powers per comparison.
    private static final double[] LINEAR = channels();
    static final MobileAppearance DEFAULT = new MobileAppearance(0xFF102127, 0xFF172B34, 0xFF99EBCB, 100, 48, 100, null);
    final int background, surface, accent, opacity, shade, scale;
    final String wallpaper;

    MobileAppearance(int background, int surface, int accent, int opacity, int shade, int scale, String wallpaper) {
        this.background = background;
        this.surface = surface;
        this.accent = accent;
        this.opacity = clamp(opacity, 45, 100);
        this.shade = clamp(shade, 0, 85);
        this.scale = clamp(scale, 85, 125);
        this.wallpaper = validWallpaper(wallpaper) ? wallpaper.toUpperCase(Locale.ROOT) : null;
    }

    static MobileAppearance read(JSONObject look, int scale) {
        if (look == null) return new MobileAppearance(DEFAULT.background, DEFAULT.surface, DEFAULT.accent,
                DEFAULT.opacity, DEFAULT.shade, scale, null);
        return new MobileAppearance(
                readColor(look.optString("background"), DEFAULT.background),
                readColor(look.optString("surface"), DEFAULT.surface),
                readColor(look.optString("accent"), DEFAULT.accent),
                look.optInt("opacity", DEFAULT.opacity), look.optInt("shade", DEFAULT.shade),
                look.optInt("scale", scale), look.optString("wallpaper", null));
    }

    JSONObject json() throws org.json.JSONException {
        return new JSONObject().put("background", hex(background)).put("surface", hex(surface)).put("accent", hex(accent))
                .put("opacity", opacity).put("shade", shade).put("scale", scale).put("wallpaper", wallpaper);
    }

    boolean same(MobileAppearance look) {
        return look != null && background == look.background && surface == look.surface && accent == look.accent &&
                opacity == look.opacity && shade == look.shade && scale == look.scale && java.util.Objects.equals(wallpaper, look.wallpaper);
    }

    boolean originalSurface() { return surface == DEFAULT.surface; }
    int headerText() { return textOn(background); }
    int headerMuted() { return blend(headerText(), background, .28); }
    int panelText() { return textOn(surface); }
    int panelMuted() { return originalSurface() ? 0xFF96B2B9 : blend(panelText(), surface, .32); }
    int edge() { return originalSurface() ? 0xFF2F4C50 : blend(surface, panelText(), .22); }
    int accentText() { return textOn(accent); }

    int accentOn(int ground) {
        double fg = luminance(accent), bg = luminance(ground);
        return (Math.max(fg, bg) + .05) / (Math.min(fg, bg) + .05) >= 3.2 ? accent : textOn(ground);
    }

    int material(int original) {
        if (original == MainActivity.MINT) return accent;
        int solid;
        switch (original) {
            case 0xFF172B34:
            case 0xFF122931:
            case 0xFF17303A:
            case 0xFF142930:
            case 0xFF142C34:
                solid = originalSurface() ? original : surface;
                break;
            case 0xFF1E4243:
            case 0xFF1B363C:
            case 0xFF1B363E:
            case 0xFF19343B:
                solid = originalSurface() ? original : blend(surface, accent, .11);
                break;
            case 0xFF25554F:
            case 0xFF2C5154:
            case 0xFF295553:
            case 0xFF26504F:
                solid = originalSurface() && accent == DEFAULT.accent ? original : blend(surface, accent, .22);
                break;
            default:
                return original;
        }
        return alpha(solid, opacity);
    }

    // Keep the default ink on deep or pale backgrounds. Mid-tones need full contrast.
    static int textOn(int ground) {
        double value = luminance(ground);
        if (value >= .23) return 0xFF0E1E24;
        if (value <= .15) return 0xFFE5F4F4;
        return value >= .179 ? Color.BLACK : Color.WHITE;
    }

    int label(int original) {
        if (original == MainActivity.PAPER) return panelText();
        if (original == MainActivity.MUTED) return panelMuted();
        if (original == MainActivity.MINT) return accentOn(surface);
        return original;
    }

    static int alpha(int solid, int percent) { return (solid & 0x00FFFFFF) | ((percent * 255 + 50) / 100) << 24; }

    static int blend(int base, int target, double amount) {
        return Color.rgb((int)Math.round(Color.red(base) + (Color.red(target) - Color.red(base)) * amount),
                (int)Math.round(Color.green(base) + (Color.green(target) - Color.green(base)) * amount),
                (int)Math.round(Color.blue(base) + (Color.blue(target) - Color.blue(base)) * amount));
    }

    private static double luminance(int color) {
        return .2126 * LINEAR[Color.red(color)] + .7152 * LINEAR[Color.green(color)] +
                .0722 * LINEAR[Color.blue(color)];
    }

    private static double[] channels() {
        var table = new double[256];
        for (int i = 0; i < table.length; i++) {
            double value = i / 255.0;
            table[i] = value <= .04045 ? value / 12.92 : Math.pow((value + .055) / 1.055, 2.4);
        }
        return table;
    }

    static int readColor(String input, int fallback) {
        return input != null && input.matches("#[0-9a-fA-F]{6}") ? Color.parseColor(input) : fallback;
    }

    static String hex(int color) { return String.format(Locale.ROOT, "#%06X", color & 0xFFFFFF); }

    static boolean validWallpaper(String id) { return id != null && id.matches("[0-9a-fA-F]{64}"); }

    private static int clamp(int value, int lo, int hi) { return Math.max(lo, Math.min(hi, value)); }
}
