package dev.orbit.launcher.mobile;

import android.app.Dialog;
import android.content.Context;
import android.content.SharedPreferences;
import android.content.res.ColorStateList;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.text.TextUtils;
import android.view.Gravity;
import android.view.Window;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.SeekBar;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;

final class CallParticipantVolumes {
    private static final String KEY = "levels";
    private static final int DEFAULT_LEVEL = 100;
    private static final int STEP = 5;
    private static final int MAX_SAVED = 32;
    private final MainActivity activity;
    private final SharedPreferences preferences;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final Map<String, Integer> saved = new LinkedHashMap<>();
    private final Runnable save = () -> persist();
    private Map<String, String> participants = Collections.emptyMap();
    private Mixer dialog;
    private int revision;

    CallParticipantVolumes(MainActivity activity) { this(activity, "call-participant-volumes"); }

    CallParticipantVolumes(MainActivity activity, String preferencesName) {
        this.activity = activity;
        preferences = activity.getSharedPreferences(preferencesName, Context.MODE_PRIVATE);
        try {
            var stored = new JSONObject(preferences.getString(KEY, "{}"));
            var keys = stored.keys();
            while (keys.hasNext() && saved.size() < MAX_SAVED) {
                String id = keys.next();
                int value = stored.optInt(id, -1);
                if (valid(id) && value >= 0 && value <= 200 && value != DEFAULT_LEVEL) saved.put(key(id), value);
            }
        } catch (org.json.JSONException ignored) { }
    }

    private static boolean valid(String id) { return LanContact.validId(id); }

    private static String key(String id) { return id.toUpperCase(Locale.ROOT); }

    void setParticipants(JSONArray members) {
        var next = new LinkedHashMap<String, String>();
        for (int i = 0; members != null && i < Math.min(7, members.length()); i++) {
            var member = members.optJSONObject(i);
            if (member == null) continue;
            String id = member.optString("id");
            if (valid(id)) next.put(id, member.optString("name", "Участник"));
        }
        if (!participants.equals(next)) {
            var previous = participants;
            participants = Collections.unmodifiableMap(next);
            revision++;
            if (dialog != null) {
                String peer = dialog.peer;
                if (participants.isEmpty() || peer != null && !participants.containsKey(peer)) dismiss();
                else if (peer == null || !participants.get(peer).equals(previous.get(peer))) dialog.refresh();
            }
        }
    }

    Map<String, String> members() { return participants; }

    int revision() { return revision; }

    int levelFor(String peer) { return saved.getOrDefault(key(peer), DEFAULT_LEVEL); }

    JSONObject snapshot() {
        var active = new LinkedHashMap<String, Integer>();
        for (String id : participants.keySet()) {
            Integer level = saved.get(key(id));
            if (level != null) active.put(id, level);
        }
        return new JSONObject(active);
    }

    boolean hasParticipants() { return !participants.isEmpty(); }

    void show(Runnable changed) { open(null, changed); }

    void showPeer(String id, Runnable changed) {
        if (id != null && participants.containsKey(id)) open(id, changed);
    }

    private void open(String peer, Runnable changed) {
        if (participants.isEmpty() || dialog != null && dialog.isShowing()) return;
        dialog = new Mixer(peer, changed);
        dialog.show();
    }

    void dismiss() { if (dialog != null) dialog.dismiss(); }

    private final class Mixer extends Dialog {
        final String peer;
        final Runnable changed;
        final LinearLayout rows = activity.column();
        final int touch = Math.max(activity.rawDp(48), activity.dp(46));

        Mixer(String peer, Runnable changed) {
            super(CallParticipantVolumes.this.activity);
            this.peer = peer;
            this.changed = changed;
            requestWindowFeature(Window.FEATURE_NO_TITLE);
            var page = activity.column();
            int pad = activity.dp(16);
            page.setPadding(pad, pad, pad, pad);
            page.setBackground(activity.shape(0xFF142C34, 24, MainActivity.STROKE));
            page.addView(activity.label(peer == null ? "Громкость участников" : "Громкость", 21, MainActivity.PAPER, true));
            var scroll = new ScrollView(activity);
            var content = activity.column();
            scroll.addView(content);
            activity.add(content, activity.label("Сохраняется на этом телефоне для следующих звонков.",
                    13, MainActivity.MUTED, false), 4);
            activity.add(content, rows, 0);
            page.addView(scroll, new LinearLayout.LayoutParams(-1, -2, 1));
            var done = activity.button("Готово", true, view -> dismiss());
            done.setMinHeight(touch);
            activity.add(page, done, 12);
            refresh();
            setContentView(page);
            Window window = getWindow();
            if (window != null) {
                window.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
                window.setLayout(activity.rawDp(Math.min(440, activity.getResources().getConfiguration().screenWidthDp - 24)), -2);
            }
            setOnDismissListener(ignored -> {
                if (dialog == this) dialog = null;
                persist();
            });
        }

        void refresh() {
            rows.removeAllViews();
            if (peer == null) participants.forEach(this::addLevel);
            else addLevel(peer, participants.get(peer));
        }

        private void addLevel(String id, String name) {
            var card = activity.column();
            int pad = activity.dp(12);
            card.setPadding(pad, pad, pad, pad);
            card.setBackground(activity.shape(0xFF1B363C, 16, 0));
            var header = new LinearLayout(activity);
            header.setGravity(Gravity.CENTER_VERTICAL);
            var title = activity.label(name, 16, MainActivity.PAPER, true);
            title.setMaxLines(2);
            title.setEllipsize(TextUtils.TruncateAt.END);
            header.addView(title, new LinearLayout.LayoutParams(0, -2, 1));
            int level = levelFor(id);
            var value = activity.label(level + "%", 17, MainActivity.MINT, true);
            value.setPadding(activity.dp(8), 0, 0, 0);
            header.addView(value);
            activity.add(card, header, 0);

            var slider = new SeekBar(activity);
            slider.setMax(200 / STEP);
            slider.setKeyProgressIncrement(1);
            slider.setProgress(Math.round((float) level / STEP));
            var tint = ColorStateList.valueOf(activity.themeColor(MainActivity.MINT));
            slider.setProgressTintList(tint);
            slider.setThumbTintList(tint);
            slider.setContentDescription("Громкость · " + name);
            if (Build.VERSION.SDK_INT >= 30) slider.setStateDescription(value.getText());
            card.addView(slider, new LinearLayout.LayoutParams(-1, touch));
            slider.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
                @Override public void onProgressChanged(SeekBar bar, int progress, boolean fromUser) {
                    if (dialog != Mixer.this || !isShowing() || !bar.isAttachedToWindow() || !participants.containsKey(id)) return;
                    int level = progress * STEP;
                    if (level == levelFor(id)) return;
                    value.setText(level + "%");
                    if (Build.VERSION.SDK_INT >= 30) bar.setStateDescription(value.getText());
                    remember(id, level);
                    changed.run();
                }

                @Override public void onStartTrackingTouch(SeekBar bar) { }
                @Override public void onStopTrackingTouch(SeekBar bar) { }
            });
            var actions = new LinearLayout(activity);
            actions.setBaselineAligned(false);
            var mute = activity.button("Без звука", false, view -> slider.setProgress(0));
            var reset = activity.button("Сбросить", false, view -> slider.setProgress(DEFAULT_LEVEL / STEP));
            mute.setMinHeight(touch);
            reset.setMinHeight(touch);
            actions.addView(mute, new LinearLayout.LayoutParams(0, -2, 1));
            var second = new LinearLayout.LayoutParams(0, -2, 1);
            second.setMarginStart(activity.dp(8));
            actions.addView(reset, second);
            activity.add(card, actions, 0);
            activity.add(rows, card, 10);
        }
    }

    private void remember(String id, int level) {
        String storedId = key(id);
        saved.remove(storedId);
        if (level != DEFAULT_LEVEL) saved.put(storedId, level);
        while (saved.size() > MAX_SAVED) saved.remove(saved.keySet().iterator().next());
        revision++;
        ui.removeCallbacks(save);
        ui.postDelayed(save, 250);
    }

    private void persist() {
        ui.removeCallbacks(save);
        preferences.edit().putString(KEY, new JSONObject(saved).toString()).apply();
    }
}
