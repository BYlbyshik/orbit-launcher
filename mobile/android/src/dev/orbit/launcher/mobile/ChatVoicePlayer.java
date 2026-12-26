package dev.orbit.launcher.mobile;

import android.content.Context;
import android.media.AudioAttributes;
import android.media.AudioFocusRequest;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioTrack;
import android.media.MediaPlayer;
import android.os.Handler;
import android.os.Looper;

import java.io.IOException;

final class ChatVoicePlayer {
    private final AudioManager audio;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final Runnable timeout = this::stop;
    private AudioFocusRequest focus;
    private AudioTrack track;
    private MediaPlayer media;
    private Runnable ended;

    ChatVoicePlayer(Context context) { audio = context.getSystemService(AudioManager.class); }

    void play(byte[] wav, Runnable finished) throws IOException {
        stop();
        if (!ChatVoiceClip.valid(wav) || audio == null) throw new IOException("Запись недоступна.");
        var attributes = takeFocus(AudioAttributes.CONTENT_TYPE_SPEECH);
        try {
            int length = wav.length - ChatVoiceClip.HEADER;
            var format = new AudioFormat.Builder().setSampleRate(ChatVoiceClip.RATE)
                    .setChannelMask(AudioFormat.CHANNEL_OUT_MONO).setEncoding(AudioFormat.ENCODING_PCM_16BIT).build();
            track = new AudioTrack.Builder().setAudioAttributes(attributes).setAudioFormat(format)
                    .setBufferSizeInBytes(length).setTransferMode(AudioTrack.MODE_STATIC).build();
            if (track.write(wav, ChatVoiceClip.HEADER, length) != length) throw new IOException("Не удалось воспроизвести запись.");
            track.setVolume(.55f);
            track.setPlaybackPositionUpdateListener(new AudioTrack.OnPlaybackPositionUpdateListener() {
                @Override public void onMarkerReached(AudioTrack source) { if (track == source) stop(); }
                @Override public void onPeriodicNotification(AudioTrack source) { }
            }, ui);
            track.setNotificationMarkerPosition(length / 2);
            track.play();
            ended = finished;
            ui.postDelayed(timeout, ChatVoiceClip.milliseconds(wav.length) + 1600);
        } catch (IOException | RuntimeException error) {
            stop();
            throw error;
        }
    }

    void playAudio(byte[] bytes, Runnable finished, Runnable failed) throws IOException {
        stop();
        if (bytes == null || audio == null) throw new IOException("Аудиофайл недоступен.");
        var attributes = takeFocus(AudioAttributes.CONTENT_TYPE_MUSIC);
        try {
            var player = new MediaPlayer();
            media = player;
            player.setAudioAttributes(attributes);
            player.setVolume(.55f, .55f);
            player.setDataSource(ChatAudioDraft.source(bytes));
            player.setOnPreparedListener(current -> {
                if (media != current) return;
                ui.removeCallbacks(timeout);
                try {
                    current.start();
                } catch (IllegalStateException error) {
                    stop();
                    failed.run();
                }
            });
            player.setOnCompletionListener(current -> { if (media == current) stop(); });
            player.setOnErrorListener((current, what, extra) -> {
                if (media == current) {
                    stop();
                    failed.run();
                }
                return true;
            });
            player.prepareAsync();
            ended = finished;
            ui.postDelayed(timeout, 8000);
        } catch (RuntimeException error) {
            stop();
            throw error;
        }
    }

    private AudioAttributes takeFocus(int contentType) throws IOException {
        var attributes = new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA)
                .setContentType(contentType).build();
        var request = new AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN_TRANSIENT_MAY_DUCK)
                .setAudioAttributes(attributes).setWillPauseWhenDucked(true)
                .setOnAudioFocusChangeListener(change -> { if (change < 0) stop(); }, ui).build();
        if (audio.requestAudioFocus(request) != AudioManager.AUDIOFOCUS_REQUEST_GRANTED) throw new IOException("Звук занят.");
        focus = request;
        return attributes;
    }

    void stop() {
        ui.removeCallbacks(timeout);
        if (track != null) {
            var current = track;
            track = null;
            current.release();
        }
        if (media != null) {
            var current = media;
            media = null;
            current.release();
        }
        if (focus != null) {
            audio.abandonAudioFocusRequest(focus);
            focus = null;
        }
        var finished = ended;
        ended = null;
        if (finished != null) finished.run();
    }
}
