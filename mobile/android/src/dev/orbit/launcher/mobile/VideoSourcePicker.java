package dev.orbit.launcher.mobile;

import android.app.Dialog;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.text.TextUtils;
import android.view.Window;
import android.widget.LinearLayout;
import android.widget.ScrollView;

import java.util.Map;
import java.util.function.Consumer;

// Rebuilt only when a participant starts or stops a stream, never on a frame tick.
final class VideoSourcePicker extends Dialog {
    private final MainActivity owner;
    private final LinearLayout list;
    private final Consumer<String> select;
    private Map<String, Feed> sources;
    private final Runnable grid;

    static final class Feed {
        final int link;
        final boolean screen;
        final String label;

        Feed(int link, boolean screen, String name) {
            this.link = link;
            this.screen = screen;
            label = (screen ? "Экран" : "Камера") + " · " + name;
        }

        @Override public boolean equals(Object other) {
            if (!(other instanceof Feed)) return false;
            Feed feed = (Feed)other;
            return link == feed.link && screen == feed.screen && label.equals(feed.label);
        }

        @Override public int hashCode() { return java.util.Objects.hash(link, screen, label); }
    }

    VideoSourcePicker(MainActivity activity, Consumer<String> select) {
        this(activity, select, null);
    }

    VideoSourcePicker(MainActivity activity, Consumer<String> select, Runnable grid) {
        super(activity);
        this.grid = grid;
        owner = activity;
        this.select = select;
        requestWindowFeature(Window.FEATURE_NO_TITLE);
        var page = owner.column();
        int pad = owner.dp(18);
        page.setPadding(pad, pad, pad, pad);
        page.setBackground(owner.shape(0xFF142C34, 24, MainActivity.STROKE));
        page.addView(owner.label("Видео участников", 21, MainActivity.PAPER, true));
        owner.add(page, owner.label("Выбор действует только на этом телефоне.", 13, MainActivity.MUTED, false), 5);
        var scroll = new ScrollView(owner);
        list = owner.column();
        scroll.addView(list);
        var box = new LinearLayout.LayoutParams(-1, -2, 1);
        box.topMargin = owner.dp(8);
        page.addView(scroll, box);
        owner.add(page, owner.button("Назад", false, view -> dismiss()), 14);
        setContentView(page);
        Window window = getWindow();
        if (window != null) {
            window.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
            window.setLayout(owner.rawDp(Math.min(440, owner.getResources().getConfiguration().screenWidthDp - 24)), -2);
        }
    }

    void update(Map<String, Feed> options) {
        if (options.equals(sources)) return;
        sources = options;
        list.removeAllViews();
        if (sources.isEmpty()) {
            owner.add(list, owner.label("Камеры и показы появятся здесь, когда участники их включат.",
                    15, MainActivity.PAPER, false), 12);
            return;
        }
        if (grid != null && options.values().stream().filter(feed -> !feed.screen).count() > 1)
            owner.add(list, owner.button("Сетка камер", false, view -> {
                grid.run();
                dismiss();
            }), 7);
        for (boolean screens : new boolean[] { true, false }) {
            for (var entry : options.entrySet()) {
                if (entry.getValue().screen != screens) continue;
                String id = entry.getKey();
                var button = owner.button(entry.getValue().label, false, tapped -> {
                    if (sources.containsKey(id)) select.accept(id);
                    dismiss();
                });
                MobileCallSheet.decorate(owner, button, screens ? "screen" : "camera");
                button.setMinHeight(Math.max(owner.rawDp(48), owner.dp(50)));
                button.setMaxLines(2);
                button.setEllipsize(TextUtils.TruncateAt.END);
                button.setPadding(owner.dp(16), owner.dp(8), owner.dp(12), owner.dp(8));
                owner.add(list, button, 7);
            }
        }
    }
}
