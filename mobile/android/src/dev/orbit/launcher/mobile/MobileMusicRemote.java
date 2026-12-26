package dev.orbit.launcher.mobile;

import android.app.Dialog;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.text.TextUtils;
import android.util.Base64;
import android.view.Gravity;
import android.view.View;
import android.view.Window;
import android.widget.FrameLayout;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.PopupMenu;
import android.widget.ScrollView;
import android.widget.SeekBar;
import android.widget.TextView;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.Consumer;

final class MobileMusicRemote {
    private final MainActivity activity;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService io = Executors.newSingleThreadExecutor();
    private Panel panel;

    MobileMusicRemote(MainActivity activity) { this.activity = activity; }

    void open(OrbitLink computer) {
        dismiss();
        panel = new Panel(computer);
        panel.show();
    }

    void dismiss() {
        if (panel != null) panel.dialog.dismiss();
    }

    void resize() {
        if (panel != null) panel.resize();
    }

    void close() {
        dismiss();
        io.shutdownNow();
    }

    private final class Panel {
        final OrbitLink computer;
        final Dialog dialog;
        final TextView source, title, artist, feedback, elapsed, total, previous, play, next, favorite;
        final ImageView cover;
        final SeekBar position;
        final Runnable refresh = this::refresh;
        final Runnable clock = this::clock;
        JSONArray sources = new JSONArray();
        JSONObject track, scrubTrack;
        String requestedSource, artwork;
        long sampledAt;
        int sourceRevision;
        boolean reading, commanding, scrubbing, reachable, denied;

        Panel(OrbitLink computer) {
            this.computer = computer;
            dialog = new Dialog(activity);
            dialog.requestWindowFeature(Window.FEATURE_NO_TITLE);
            var body = activity.column();
            body.setPadding(dp(16), dp(12), dp(16), dp(11));
            body.setBackground(activity.shape(0xFF142930, 22, MainActivity.STROKE));

            var header = new LinearLayout(activity);
            header.setGravity(Gravity.CENTER_VERTICAL);
            var heading = activity.label("Музыка на ПК", 19, MainActivity.PAPER, true);
            header.addView(heading, new LinearLayout.LayoutParams(0, -2, 1));
            var close = activity.button("×", false, view -> dialog.dismiss());
            close.setContentDescription("Закрыть пульт музыки");
            header.addView(close, new LinearLayout.LayoutParams(dp(42), dp(42)));
            body.addView(header);

            var media = new LinearLayout(activity);
            media.setGravity(Gravity.CENTER_VERTICAL);
            activity.add(body, media, 11);
            var artworkFrame = new FrameLayout(activity);
            artworkFrame.setBackground(activity.shape(0xFF26504F, 13, MainActivity.STROKE));
            artworkFrame.setClipToOutline(true);
            var placeholder = activity.label("♪", 32, MainActivity.MINT, true);
            placeholder.setGravity(Gravity.CENTER);
            placeholder.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
            artworkFrame.addView(placeholder, new FrameLayout.LayoutParams(-1, -1));
            cover = new ImageView(activity);
            cover.setContentDescription("Обложка трека");
            cover.setScaleType(ImageView.ScaleType.CENTER_CROP);
            cover.setVisibility(View.GONE);
            artworkFrame.addView(cover, new FrameLayout.LayoutParams(-1, -1));
            media.addView(artworkFrame, new LinearLayout.LayoutParams(dp(74), dp(74)));

            var metadata = activity.column();
            var metadataLayout = new LinearLayout.LayoutParams(0, -2, 1);
            metadataLayout.leftMargin = dp(12);
            media.addView(metadata, metadataLayout);
            source = activity.button("Активный плеер", false, this::choose);
            source.setSingleLine(true);
            source.setEllipsize(TextUtils.TruncateAt.END);
            source.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
            source.setMinHeight(dp(34));
            source.setContentDescription("Выбрать плеер на ПК");
            metadata.addView(source, new LinearLayout.LayoutParams(-1, -2));
            title = activity.label("Подключаемся…", 16, MainActivity.PAPER, true);
            title.setMaxLines(2);
            title.setEllipsize(TextUtils.TruncateAt.END);
            activity.add(metadata, title, 4);
            artist = activity.label("", 12, MainActivity.MUTED, false);
            artist.setMaxLines(2);
            artist.setEllipsize(TextUtils.TruncateAt.END);
            activity.add(metadata, artist, 3);

            position = new SeekBar(activity);
            position.setMax(1);
            position.setContentDescription("Позиция в треке");
            activity.add(body, position, 8);
            var times = new LinearLayout(activity);
            elapsed = activity.label("0:00", 11, MainActivity.MUTED, false);
            times.addView(elapsed, new LinearLayout.LayoutParams(0, -2, 1));
            total = activity.label("—", 11, MainActivity.MUTED, false);
            times.addView(total);
            activity.add(body, times, 0);

            var actions = new LinearLayout(activity);
            actions.setGravity(Gravity.CENTER);
            previous = action(actions, "⏮", "Предыдущий трек", false, view -> send(track, "previous", 0));
            play = action(actions, "▶", "Продолжить воспроизведение", true,
                    view -> send(track, track != null && track.optBoolean("playing") ? "pause" : "play", 0));
            next = action(actions, "⏭", "Следующий трек", false, view -> send(track, "next", 0));
            favorite = action(actions, "♡", "В избранное", false, view -> send(track, "favorite", 0));
            activity.add(body, actions, 8);
            feedback = activity.label("", 12, MainActivity.MUTED, false);
            activity.add(body, feedback, 5);

            position.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
                @Override public void onProgressChanged(SeekBar bar, int value, boolean fromUser) {
                    if (!fromUser) return;
                    if (scrubbing) elapsed.setText(time(value * 1000L));
                    else send(track, "seek", value * 1000L);
                }

                @Override public void onStartTrackingTouch(SeekBar bar) {
                    scrubbing = true;
                    scrubTrack = track;
                }

                @Override public void onStopTrackingTouch(SeekBar bar) {
                    scrubbing = false;
                    send(scrubTrack, "seek", bar.getProgress() * 1000L);
                    scrubTrack = null;
                }
            });
            var scroll = new ScrollView(activity);
            scroll.addView(body);
            dialog.setContentView(scroll);
            dialog.setOnDismissListener(window -> {
                ui.removeCallbacks(refresh);
                ui.removeCallbacks(clock);
                if (panel == this) panel = null;
            });
            paint();
        }

        TextView action(LinearLayout row, String symbol, String label, boolean primary, View.OnClickListener tap) {
            var button = activity.button(symbol, primary, tap);
            button.setContentDescription(label);
            var layout = new LinearLayout.LayoutParams(0, dp(primary ? 49 : 45), 1f);
            layout.setMargins(dp(3), 0, dp(3), 0);
            row.addView(button, layout);
            return button;
        }

        void show() {
            dialog.show();
            resize();
            refresh();
        }

        void resize() {
            var window = dialog.getWindow();
            if (window != null) {
                window.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
                window.setLayout(Math.min(dp(490), activity.getResources().getDisplayMetrics().widthPixels - dp(22)), -2);
            }
        }

        void choose(View anchor) {
            if (denied || commanding || sources.length() == 0) return;
            var choices = new PopupMenu(activity, anchor);
            choices.getMenu().add(0, 0, 0, "Активный плеер");
            for (int i = 0; i < sources.length(); i++) {
                var player = sources.optJSONObject(i);
                if (player != null) choices.getMenu().add(0, i + 1, i + 1, player.optString("name", "Плеер Windows"));
            }
            choices.setOnMenuItemClickListener(item -> {
                int index = item.getItemId() - 1;
                JSONObject selected = index < 0 ? null : sources.optJSONObject(index);
                requestedSource = selected == null ? null : selected.optString("id");
                sourceRevision++;
                track = null;
                showArtwork(null);
                reachable = false;
                feedback.setText("Загружаем плеер…");
                paint();
                refresh();
                return true;
            });
            choices.show();
        }

        void refresh() {
            ui.removeCallbacks(refresh);
            if (denied || !dialog.isShowing() || reading || commanding) return;
            reading = true;
            int revision = sourceRevision;
            String selected = requestedSource;
            String knownArt = cover.getDrawable() == null ? null : artwork;
            String previous = track == null ? null : track.optString("source", null);
            call(() -> computer.music(selected, null, null, 0, knownArt, previous), result -> {
                reading = false;
                if (revision != sourceRevision) {
                    refresh();
                    return;
                }
                if (!checkPermission(result)) return;
                if ("music".equals(result.optString("state"))) {
                    var current = result.optJSONObject("music");
                    sources = current == null || current.optJSONArray("sources") == null ? new JSONArray() : current.optJSONArray("sources");
                    track = current == null ? null : current.optJSONObject("track");
                    sampledAt = SystemClock.elapsedRealtime();
                    reachable = true;
                    feedback.setText(track == null ? "Открой плеер на компьютере." : "");
                    showArtwork(track);
                } else {
                    reachable = false;
                    feedback.setText("Обновляем состояние плеера…");
                }
                paint();
                schedule(3200);
            }, failure -> {
                reading = false;
                reachable = false;
                feedback.setText("Не удалось получить состояние плеера.");
                paint();
                schedule(4300);
            });
        }

        void send(JSONObject target, String action, long value) {
            if (target == null || commanding || !reachable || denied) {
                paint();
                return;
            }
            commanding = true;
            ui.removeCallbacks(refresh);
            paint();
            call(() -> computer.music(target.getString("source"), target.getString("track"), action, value, null, null), result -> {
                commanding = false;
                if (!checkPermission(result)) return;
                String status = result.optString("state");
                feedback.setText("updated".equals(status) ? "" :
                        "changed".equals(status) ? "На ПК уже играет другой трек." : "Плеер не принял команду.");
                reachable = false;
                paint();
                schedule(280);
            }, failure -> {
                commanding = false;
                reachable = false;
                feedback.setText("Ответ ПК не получен.");
                paint();
                schedule(1900);
            });
        }

        boolean checkPermission(JSONObject response) {
            if (!"denied".equals(response.optString("state"))) return true;
            denied = true;
            reachable = false;
            track = null;
            sources = new JSONArray();
            showArtwork(null);
            feedback.setText("Разреши управление музыкой в настройках телефона на ПК.");
            paint();
            return false;
        }

        void schedule(long delay) {
            ui.removeCallbacks(refresh);
            if (dialog.isShowing() && !denied) ui.postDelayed(refresh, delay);
        }

        void paint() {
            boolean available = track != null && !commanding && reachable;
            boolean playing = track != null && track.optBoolean("playing");
            source.setText(playerName());
            source.setEnabled(!commanding && !denied && sources.length() > 0);
            title.setText(track != null ? track.optString("title", "Без названия") : reachable ? "Плеер не найден" : "Плеер на ПК");
            String byline = track == null ? "" : track.optString("artist", "");
            artist.setText(byline);
            artist.setVisibility(byline.isEmpty() ? View.GONE : View.VISIBLE);
            previous.setEnabled(available && track.optBoolean("canPrevious"));
            next.setEnabled(available && track.optBoolean("canNext"));
            play.setEnabled(available && track.optBoolean(playing ? "canPause" : "canPlay"));
            play.setText(playing ? "Ⅱ" : "▶");
            play.setContentDescription(playing ? "Пауза" : "Продолжить воспроизведение");
            boolean canFavorite = track != null && !track.isNull("favorite");
            boolean liked = canFavorite && track.optBoolean("favorite");
            favorite.setVisibility(canFavorite ? View.VISIBLE : View.GONE);
            favorite.setEnabled(available && canFavorite);
            favorite.setText(liked ? "♥" : "♡");
            favorite.setContentDescription(liked ? "Убрать из избранного" : "В избранное");
            position.setEnabled(available && track.optBoolean("canSeek"));
            for (View button : new View[] { previous, play, next, favorite }) button.setAlpha(button.isEnabled() ? 1f : .45f);
            clock();
        }

        void clock() {
            ui.removeCallbacks(clock);
            if (!scrubbing) {
                long duration = track == null ? 0 : track.optLong("duration");
                long current = track == null ? 0 : track.optLong("position");
                boolean playing = track != null && track.optBoolean("playing") && reachable;
                if (playing && duration > 0)
                    current += (long)((SystemClock.elapsedRealtime() - sampledAt) * track.optDouble("rate", 1));
                position.setMax((int)Math.max(1, duration / 1000));
                if (duration > 0) current = Math.min(duration, current);
                position.setProgress((int)(current / 1000));
                elapsed.setText(time(current));
                total.setText(duration > 0 ? time(duration) : "—");
                if (playing && duration > 0 && dialog.isShowing()) ui.postDelayed(clock, 450);
            }
        }

        String playerName() {
            if (track == null) return "Активный плеер";
            String id = track.optString("source");
            for (int i = 0; i < sources.length(); i++) {
                var player = sources.optJSONObject(i);
                if (player != null && id.equals(player.optString("id"))) return player.optString("name", "Плеер Windows");
            }
            return "Плеер Windows";
        }

        void showArtwork(JSONObject selected) {
            String version = selected == null ? null : selected.optString("track");
            if (!java.util.Objects.equals(artwork, version)) {
                cover.setImageDrawable(null);
                cover.setVisibility(View.GONE);
                artwork = version;
            }
            String encoded = selected == null ? "" : selected.optString("artwork", "");
            if (encoded.isEmpty() || encoded.length() > 32000) return;
            try {
                byte[] bytes = Base64.decode(encoded, Base64.NO_WRAP);
                var bounds = new BitmapFactory.Options();
                bounds.inJustDecodeBounds = true;
                BitmapFactory.decodeByteArray(bytes, 0, bytes.length, bounds);
                if (bounds.outWidth < 1 || bounds.outHeight < 1 || Math.max(bounds.outWidth, bounds.outHeight) > 512) return;
                Bitmap icon = BitmapFactory.decodeByteArray(bytes, 0, bytes.length);
                if (icon != null) {
                    cover.setImageBitmap(icon);
                    cover.setVisibility(View.VISIBLE);
                }
            } catch (IllegalArgumentException ignored) { }
        }

        void call(java.util.concurrent.Callable<JSONObject> request, Consumer<JSONObject> success, Consumer<Exception> failed) {
            io.execute(() -> {
                try {
                    var reply = request.call();
                    ui.post(() -> { if (panel == this && dialog.isShowing()) success.accept(reply); });
                } catch (Exception error) {
                    ui.post(() -> { if (panel == this && dialog.isShowing()) failed.accept(error); });
                }
            });
        }
    }

    private int dp(int size) { return activity.dp(size); }

    private static String time(long millis) {
        long seconds = Math.max(0, millis / 1000);
        return String.format(java.util.Locale.ROOT, "%d:%02d", seconds / 60, seconds % 60);
    }
}
