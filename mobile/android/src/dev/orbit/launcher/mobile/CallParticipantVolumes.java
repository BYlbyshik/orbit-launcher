package dev.orbit.launcher.mobile;

import android.app.AlertDialog;
import android.content.Context;
import android.content.SharedPreferences;
import android.os.Handler;
import android.os.Looper;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.SeekBar;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.LinkedHashMap;
import java.util.Map;
import java.util.Locale;

final class CallParticipantVolumes {
    private static final String KEY = "levels";
    private static final int DEFAULT_LEVEL = 100;
    private static final int MAX_SAVED = 32;
    private final MainActivity activity;
    private final SharedPreferences preferences;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final Map<String, Integer> saved = new LinkedHashMap<>();
    private final Runnable save = () -> persist();
    private Map<String, String> participants = new LinkedHashMap<>();
    private AlertDialog dialog;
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
            participants = next;
            revision++;
        }
    }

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

    void show(Runnable changed) {
        if (dialog != null || participants.isEmpty()) return;
        var scroll = new ScrollView(activity);
        var page = activity.column();
        page.setPadding(activity.dp(21), activity.dp(8), activity.dp(21), activity.dp(8));
        scroll.addView(page);
        activity.add(page, activity.label("Уровни действуют на этом телефоне и сохраняются для следующих звонков.",
                13, MainActivity.MUTED, false), 0);
        for (var entry : participants.entrySet()) {
            String id = entry.getKey();
            String name = entry.getValue();
            int level = levelFor(id);
            var description = activity.label(name + "   " + level + "%", 14, MainActivity.PAPER, true);
            activity.add(page, description, 10);
            var slider = new SeekBar(activity);
            slider.setMax(40);
            slider.setProgress(Math.round(level / 5f));
            slider.setContentDescription("Громкость · " + name);
            page.addView(slider, new LinearLayout.LayoutParams(-1, activity.dp(44)));
            slider.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
                @Override public void onProgressChanged(SeekBar bar, int progress, boolean fromUser) {
                    if (!fromUser) return;
                    int level = progress * 5;
                    description.setText(name + "   " + level + "%");
                    remember(id, level);
                    changed.run();
                }

                @Override public void onStartTrackingTouch(SeekBar bar) { }
                @Override public void onStopTrackingTouch(SeekBar bar) { }
            });
        }
        dialog = new AlertDialog.Builder(activity).setTitle("Громкость участников").setView(scroll)
                .setPositiveButton("Готово", null).create();
        dialog.setOnDismissListener(ignored -> {
            dialog = null;
            persist();
        });
        dialog.show();
    }

    void dismiss() { if (dialog != null) dialog.dismiss(); }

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
