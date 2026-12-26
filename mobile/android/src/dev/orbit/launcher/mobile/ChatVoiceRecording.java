package dev.orbit.launcher.mobile;

import android.media.AudioFormat;
import android.media.AudioRecord;
import android.media.MediaRecorder;

import java.io.ByteArrayOutputStream;
import java.io.IOException;

final class ChatVoiceRecording {
    private static final int BUFFER_FRAMES = ChatVoiceClip.RATE / 40;
    private volatile boolean stopping, discarded;
    private volatile int level;
    private volatile long started;

    int level() { return level; }
    long started() { return started; }
    boolean stopping() { return stopping; }
    void finish() { stopping = true; }

    void discard() {
        discarded = true;
        stopping = true;
    }

    byte[] capture() throws IOException {
        int minimum = AudioRecord.getMinBufferSize(ChatVoiceClip.RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT);
        if (minimum <= 0) throw new IOException("Микрофон недоступен.");
        var format = new AudioFormat.Builder().setSampleRate(ChatVoiceClip.RATE)
                .setChannelMask(AudioFormat.CHANNEL_IN_MONO).setEncoding(AudioFormat.ENCODING_PCM_16BIT).build();
        var recorder = new AudioRecord.Builder().setAudioSource(MediaRecorder.AudioSource.MIC)
                .setAudioFormat(format).setBufferSizeInBytes(Math.max(minimum, BUFFER_FRAMES * 4)).build();
        try {
            if (stopping) return null;
            if (recorder.getState() != AudioRecord.STATE_INITIALIZED) throw new IOException("Микрофон недоступен.");
            recorder.startRecording();
            if (recorder.getRecordingState() != AudioRecord.RECORDSTATE_RECORDING) throw new IOException("Микрофон занят.");
            started = android.os.SystemClock.elapsedRealtime();
            var bytes = new ByteArrayOutputStream(65536);
            bytes.write(new byte[ChatVoiceClip.HEADER]);
            var samples = new short[BUFFER_FRAMES];
            var pcm = new byte[samples.length * 2];
            while (!stopping && bytes.size() < ChatVoiceClip.MAX_BYTES) {
                int limit = Math.min(samples.length, (ChatVoiceClip.MAX_BYTES - bytes.size()) / 2);
                int read = recorder.read(samples, 0, limit, AudioRecord.READ_BLOCKING);
                if (read <= 0) {
                    if (stopping) break;
                    throw new IOException("Запись с микрофона прервалась.");
                }
                int peak = 0;
                for (int i = 0; i < read; i++) {
                    int sample = samples[i];
                    pcm[i * 2] = (byte)sample;
                    pcm[i * 2 + 1] = (byte)(sample >>> 8);
                    peak = Math.max(peak, Math.abs(sample));
                }
                level = Math.min(100, peak * 100 / 11500);
                bytes.write(pcm, 0, read * 2);
            }
            if (discarded || !ChatVoiceClip.validSize(bytes.size())) return null;
            var wav = bytes.toByteArray();
            System.arraycopy(ChatVoiceClip.header(wav.length), 0, wav, 0, ChatVoiceClip.HEADER);
            return wav;
        } finally {
            try {
                if (recorder.getRecordingState() == AudioRecord.RECORDSTATE_RECORDING) recorder.stop();
            } finally { recorder.release(); }
        }
    }
}
