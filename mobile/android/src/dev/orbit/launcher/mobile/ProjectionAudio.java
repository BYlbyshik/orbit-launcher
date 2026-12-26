package dev.orbit.launcher.mobile;

import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioPlaybackCaptureConfiguration;
import android.media.AudioRecord;
import android.media.projection.MediaProjection;
import android.os.Process;
import android.os.SystemClock;

import java.util.ArrayDeque;

final class ProjectionAudio {
    static final int RATE = 48000;
    private static final int CHANNELS = 2;
    private static final int SAMPLES = RATE * CHANNELS / 25;
    private static final int IDLE_MS = 850;

    static final class Packet {
        final long number;
        final byte[] pcm;

        Packet(long number, byte[] pcm) {
            this.number = number;
            this.pcm = pcm;
        }
    }

    private final MediaProjection projection;
    private final ArrayDeque<Packet> packets = new ArrayDeque<>();
    private boolean closed, failed, running;
    private long sequence, lastFetch;

    ProjectionAudio(MediaProjection projection) { this.projection = projection; }

    synchronized Packet next(long previous) {
        if (closed || failed) return null;
        lastFetch = SystemClock.elapsedRealtime();
        if (!running) {
            running = true;
            Thread worker = new Thread(this::capture, "Orbit Screen Audio");
            worker.setDaemon(true);
            worker.start();
        }
        long until = lastFetch + 180;
        while (!closed && !failed) {
            if (previous == 0 && !packets.isEmpty()) return packets.peekLast();
            for (var packet : packets) if (packet.number > previous) return packet;
            long wait = until - SystemClock.elapsedRealtime();
            if (wait <= 0) break;
            try { wait(wait); }
            catch (InterruptedException stopped) { Thread.currentThread().interrupt(); break; }
        }
        return null;
    }

    synchronized boolean available() { return !closed && !failed; }

    synchronized void close() {
        closed = true;
        packets.clear();
        notifyAll();
    }

    private synchronized boolean wanted() {
        return !closed && SystemClock.elapsedRealtime() - lastFetch < IDLE_MS;
    }

    private void capture() {
        AudioRecord record = null;
        try {
            var configuration = new AudioPlaybackCaptureConfiguration.Builder(projection)
                    .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                    .addMatchingUsage(AudioAttributes.USAGE_GAME)
                    .excludeUid(Process.myUid())
                    .build();
            var format = new AudioFormat.Builder().setSampleRate(RATE)
                    .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT).build();
            int minimum = AudioRecord.getMinBufferSize(RATE, AudioFormat.CHANNEL_IN_STEREO,
                    AudioFormat.ENCODING_PCM_16BIT);
            record = new AudioRecord.Builder().setAudioPlaybackCaptureConfig(configuration).setAudioFormat(format)
                    .setBufferSizeInBytes(Math.max(minimum, SAMPLES * 4)).build();
            if (!wanted()) return;
            record.startRecording();
            if (record.getRecordingState() != AudioRecord.RECORDSTATE_RECORDING) throw new IllegalStateException();
            var samples = new short[SAMPLES];
            int collected = 0;
            while (wanted()) {
                int count = record.read(samples, collected, samples.length - collected, AudioRecord.READ_NON_BLOCKING);
                if (count < 0) throw new IllegalStateException();
                if (count == 0) {
                    SystemClock.sleep(10);
                    continue;
                }
                collected += count;
                if (collected == SAMPLES) {
                    publish(samples);
                    collected = 0;
                }
            }
        } catch (RuntimeException error) {
            synchronized (this) { failed = true; }
        } finally {
            if (record != null) record.release();
            synchronized (this) {
                packets.clear();
                running = false;
                notifyAll();
            }
        }
    }

    private synchronized void publish(short[] samples) {
        if (closed) return;
        byte[] pcm = new byte[samples.length * 2];
        for (int i = 0; i < samples.length; i++) {
            pcm[i * 2] = (byte)samples[i];
            pcm[i * 2 + 1] = (byte)(samples[i] >>> 8);
        }
        if (packets.size() == 4) packets.removeFirst();
        packets.addLast(new Packet(++sequence, pcm));
        notifyAll();
    }
}
