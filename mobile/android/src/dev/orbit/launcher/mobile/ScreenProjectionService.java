package dev.orbit.launcher.mobile;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.PixelFormat;
import android.graphics.Rect;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.Image;
import android.media.ImageReader;
import android.media.projection.MediaProjection;
import android.media.projection.MediaProjectionManager;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.IBinder;
import android.os.Looper;
import android.os.SystemClock;
import android.util.DisplayMetrics;
import android.view.Display;
import android.view.WindowManager;

import java.io.ByteArrayOutputStream;
import java.nio.ByteBuffer;
import java.util.UUID;
import java.util.concurrent.atomic.AtomicReference;

public final class ScreenProjectionService extends Service {
    private static final String CHANNEL = "orbit-screen";
    private static final String STOP = "dev.orbit.launcher.mobile.STOP_SCREEN";
    private static final int NOTICE = 4027;
    private static final int MAX_SIDE = 1280;
    private static final int MAX_FRAME = 700 * 1024;
    private static final AtomicReference<Share> live = new AtomicReference<>();

    static final class Frame {
        final long number;
        final byte[] jpeg;

        Frame(long number, byte[] jpeg) { this.number = number; this.jpeg = jpeg; }
    }

    static final class Share {
        final String id = UUID.randomUUID().toString();
        final Context app;
        final Runnable stopped;
        final boolean withAudio;
        volatile ProjectionAudio audio;
        volatile Runnable requestFrame;
        private volatile boolean closed;
        private Frame frame;
        private long sequence;
        private volatile long lastFetch;

        Share(Context context, boolean withAudio, Runnable stopped) {
            app = context.getApplicationContext();
            this.withAudio = withAudio;
            this.stopped = stopped;
        }

        boolean open() { return !closed; }

        Frame next(long previous) {
            long until = SystemClock.elapsedRealtime() + 260;
            lastFetch = SystemClock.elapsedRealtime();
            synchronized (this) {
                // Rotation invalidates the image, but an existing viewer keeps
                // its last sequence number. Wake the reader in either case.
                if (!closed && frame == null && requestFrame != null) requestFrame.run();
                while (!closed && (frame == null || frame.number <= previous)) {
                    long remaining = until - SystemClock.elapsedRealtime();
                    if (remaining <= 0) return null;
                    try { wait(remaining); }
                    catch (InterruptedException error) { Thread.currentThread().interrupt(); return null; }
                }
                return closed ? null : frame;
            }
        }

        boolean wantsFrames() { return !closed && SystemClock.elapsedRealtime() - lastFetch < 1800; }

        // A new subscriber starts with after=0. Never satisfy that request
        // with a JPEG superseded by a rotation or a newer unencoded image.
        synchronized void invalidateFrame() { frame = null; }
        synchronized boolean needsFrame() { return frame == null; }

        synchronized void publish(byte[] jpeg) {
            if (closed) return;
            frame = new Frame(++sequence, jpeg);
            notifyAll();
        }

        void stop() { finish(true); }

        void finish(boolean stopService) {
            synchronized (this) {
                if (closed) return;
                closed = true;
                frame = null;
                requestFrame = null;
                if (audio != null) audio.close();
                notifyAll();
            }
            if (live.compareAndSet(this, null) && stopService)
                app.stopService(new Intent(app, ScreenProjectionService.class));
            new Handler(Looper.getMainLooper()).post(stopped);
        }
    }

    static Share start(Context context, int resultCode, Intent consent, boolean withAudio, Runnable stopped) {
        var share = new Share(context, withAudio, stopped);
        if (!live.compareAndSet(null, share)) return null;
        Intent intent = new Intent(share.app, ScreenProjectionService.class)
                .putExtra("id", share.id).putExtra("code", resultCode).putExtra("consent", consent);
        try {
            share.app.startForegroundService(intent);
            return share;
        } catch (RuntimeException error) {
            share.finish(false);
            return null;
        }
    }

    private Share share;
    private HandlerThread captureThread;
    private Handler capture;
    private MediaProjection projection;
    private VirtualDisplay display;
    private ImageReader reader;
    private Image waitingFrame;
    private Bitmap padded, scaled;
    private ByteBuffer padding;
    private final ByteArrayOutputStream jpeg = new ByteArrayOutputStream(96 * 1024);
    private int width, height, density;
    private long nextFrame, retrySurfaceAt;

    private final MediaProjection.Callback projectionEvents = new MediaProjection.Callback() {
        @Override public void onStop() { requestStop(); }

        @Override public void onCapturedContentResize(int width, int height) {
            try { resize(width, height); }
            catch (RuntimeException error) { requestStop(); }
        }
    };

    private final DisplayManager.DisplayListener rotation = new DisplayManager.DisplayListener() {
        @Override public void onDisplayAdded(int id) { }
        @Override public void onDisplayRemoved(int id) { }

        @Override public void onDisplayChanged(int id) {
            if (id != Display.DEFAULT_DISPLAY || Build.VERSION.SDK_INT >= 34) return;
            var metrics = metrics();
            try { resize(metrics.widthPixels, metrics.heightPixels); }
            catch (RuntimeException error) { requestStop(); }
        }
    };

    @Override public IBinder onBind(Intent intent) { return null; }

    @SuppressWarnings("deprecation")
    @Override public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent != null && STOP.equals(intent.getAction())) {
            if (share != null && share.id.equals(intent.getStringExtra("id"))) requestStop();
            return START_NOT_STICKY;
        }
        Share requested = live.get();
        if (share != null) return START_NOT_STICKY;
        if (requested == null || intent == null || !requested.id.equals(intent.getStringExtra("id"))) {
            stopSelf(startId);
            return START_NOT_STICKY;
        }
        share = requested;
        Intent consent = intent.getParcelableExtra("consent");
        if (consent == null) { requestStop(); return START_NOT_STICKY; }
        try {
            Notification notification = notification(requested);
            if (Build.VERSION.SDK_INT >= 29) startForeground(NOTICE, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION);
            else startForeground(NOTICE, notification);
            captureThread = new HandlerThread("Orbit Screen Projection");
            captureThread.start();
            capture = new Handler(captureThread.getLooper());
            int code = intent.getIntExtra("code", 0);
            capture.post(() -> {
                if (!requested.open()) return;
                try {
                    MediaProjectionManager manager = getSystemService(MediaProjectionManager.class);
                    projection = manager.getMediaProjection(code, consent);
                    if (projection == null) { requestStop(); return; }
                    projection.registerCallback(projectionEvents, capture);
                    requested.requestFrame = () -> capture.post(this::requestFirstFrame);
                    synchronized (requested) {
                        if (requested.open() && requested.withAudio && Build.VERSION.SDK_INT >= 29)
                            requested.audio = new ProjectionAudio(projection, () -> audioUnavailable(requested));
                    }
                    DisplayMetrics metrics = metrics();
                    density = metrics.densityDpi;
                    resize(metrics.widthPixels, metrics.heightPixels);
                    if (Build.VERSION.SDK_INT < 34) getSystemService(DisplayManager.class).registerDisplayListener(rotation, capture);
                } catch (RuntimeException error) { requestStop(); }
            });
        } catch (RuntimeException error) { requestStop(); }
        return START_NOT_STICKY;
    }

    @SuppressWarnings("deprecation")
    private DisplayMetrics metrics() {
        var metrics = new DisplayMetrics();
        getSystemService(WindowManager.class).getDefaultDisplay().getRealMetrics(metrics);
        return metrics;
    }

    private void audioUnavailable(Share current) {
        new Handler(Looper.getMainLooper()).post(() -> {
            if (live.get() != current || !current.open()) return;
            try { getSystemService(NotificationManager.class).notify(NOTICE, notification(current)); }
            catch (RuntimeException ignored) { }
            android.widget.Toast.makeText(this, "Звук приложений недоступен. Показ продолжается без звука.",
                    android.widget.Toast.LENGTH_LONG).show();
        });
    }

    private Notification notification(Share current) {
        var manager = getSystemService(NotificationManager.class);
        manager.createNotificationChannel(new NotificationChannel(CHANNEL, "Показ экрана Orbit", NotificationManager.IMPORTANCE_LOW));
        Intent stop = new Intent(this, ScreenProjectionService.class).setAction(STOP).putExtra("id", current.id);
        PendingIntent stopAction = PendingIntent.getService(this, 1, stop,
                PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
        return new Notification.Builder(this, CHANNEL).setSmallIcon(android.R.drawable.ic_menu_view)
                .setContentTitle("Orbit показывает экран")
                .setContentText(!current.withAudio ? "Участники звонка могут открыть показ экрана" :
                        current.audio != null && !current.audio.available() ? "Показ без звука · захват звука недоступен" :
                                "Экран и разрешённый звук доступны зрителям")
                .setOngoing(true).setOnlyAlertOnce(true)
                .addAction(new Notification.Action.Builder(null, "Остановить", stopAction).build())
                .build();
    }

    private void resize(int actualWidth, int actualHeight) {
        if (projection == null || share == null || !share.open() || actualWidth < 1 || actualHeight < 1) return;
        double scale = Math.min(1.0, (double) MAX_SIDE / Math.max(actualWidth, actualHeight));
        int nextWidth = Math.max(2, (int) (actualWidth * scale) & ~1);
        int nextHeight = Math.max(2, (int) (actualHeight * scale) & ~1);
        if (nextWidth == width && nextHeight == height) return;
        attachReader(nextWidth, nextHeight, true);
    }

    private void requestFirstFrame() {
        if (reader == null || !share.wantsFrames()) return;
        // A virtual display may not signal the first image after a resize.
        // Rebind once per surface and reuse the existing MediaProjection grant.
        if (waitingFrame != null) publishWaitingFrame();
        else if (retrySurfaceAt != 0 && SystemClock.elapsedRealtime() >= retrySurfaceAt) {
            try { attachReader(width, height, false); }
            catch (RuntimeException error) { requestStop(); }
        }
    }

    private void attachReader(int nextWidth, int nextHeight, boolean resized) {
        ImageReader replacement = ImageReader.newInstance(nextWidth, nextHeight, PixelFormat.RGBA_8888, 3);
        try {
            // Register before handing the surface to its producer. All callbacks
            // run on this same capture handler, after the reader swap below.
            replacement.setOnImageAvailableListener(this::receive, capture);
            if (display == null)
                display = projection.createVirtualDisplay("Orbit Screen", nextWidth, nextHeight, density,
                        DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, replacement.getSurface(), null, capture);
            else {
                if (resized) display.resize(nextWidth, nextHeight, density);
                display.setSurface(replacement.getSurface());
            }
            if (display == null) throw new IllegalStateException("Display capture unavailable");
        } catch (RuntimeException error) {
            replacement.close();
            throw error;
        }
        share.invalidateFrame();
        rememberFrame(null);
        if (reader != null) reader.close();
        reader = replacement;
        width = nextWidth;
        height = nextHeight;
        nextFrame = 0;
        retrySurfaceAt = resized ? SystemClock.elapsedRealtime() + 1800 : 0;
    }

    private void receive(ImageReader source) {
        if (source != reader) return;
        try {
            Image image = source.acquireLatestImage();
            if (image == null) return;
            rememberFrame(image);
            if (!share.wantsFrames()) {
                share.invalidateFrame();
                return;
            }
            long now = SystemClock.elapsedRealtimeNanos();
            if (now >= nextFrame) publishWaitingFrame();
            else {
                capture.removeCallbacks(publishFrame);
                capture.postDelayed(publishFrame, Math.max(1, (nextFrame - now) / 1_000_000L));
            }
        } catch (RuntimeException error) { requestStop(); }
    }

    private final Runnable publishFrame = this::publishWaitingFrame;

    private void rememberFrame(Image image) {
        if (waitingFrame != null) waitingFrame.close();
        waitingFrame = image;
    }

    private void publishWaitingFrame() {
        if (waitingFrame == null || !share.wantsFrames()) return;
        capture.removeCallbacks(publishFrame);
        Image pending = waitingFrame;
        waitingFrame = null;
        try (Image image = pending) {
            nextFrame = SystemClock.elapsedRealtimeNanos() + 1_000_000_000L / 30;
            Image.Plane plane = image.getPlanes()[0];
            int row = plane.getRowStride();
            int paddedWidth = row / 4;
            if (plane.getPixelStride() != 4 || paddedWidth < width) return;
            if (padded == null || padded.getWidth() != paddedWidth || padded.getHeight() != height) {
                if (padded != null) padded.recycle();
                padded = Bitmap.createBitmap(paddedWidth, height, Bitmap.Config.ARGB_8888);
            }
            ByteBuffer data = plane.getBuffer();
            if (data.remaining() < row * height) {
                int size = row * height;
                if (padding == null || padding.capacity() < size) padding = ByteBuffer.allocateDirect(size);
                padding.clear();
                padding.limit(size);
                padding.put(data);
                while (padding.hasRemaining()) padding.put((byte) 0);
                padding.flip();
                data = padding;
            }
            padded.copyPixelsFromBuffer(data);
            Bitmap output = padded;
            if (paddedWidth != width) {
                if (scaled == null || scaled.getWidth() != width || scaled.getHeight() != height) {
                    if (scaled != null) scaled.recycle();
                    scaled = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888);
                }
                Rect crop = new Rect(0, 0, width, height);
                new Canvas(scaled).drawBitmap(padded, crop, crop, null);
                output = scaled;
            }
            jpeg.reset();
            if (output.compress(Bitmap.CompressFormat.JPEG, 70, jpeg) && jpeg.size() <= MAX_FRAME) {
                retrySurfaceAt = 0;
                share.publish(jpeg.toByteArray());
            }
        } catch (RuntimeException error) { requestStop(); }
    }

    private void requestStop() {
        if (share != null) share.finish(false);
        stopSelf();
    }

    @Override public void onDestroy() {
        if (share != null) share.finish(false);
        if (capture != null) capture.post(() -> {
            getSystemService(DisplayManager.class).unregisterDisplayListener(rotation);
            capture.removeCallbacks(publishFrame);
            rememberFrame(null);
            if (display != null) display.release();
            if (reader != null) reader.close();
            if (projection != null) {
                projection.unregisterCallback(projectionEvents);
                projection.stop();
            }
            if (padded != null) padded.recycle();
            if (scaled != null) scaled.recycle();
            captureThread.quitSafely();
        });
        stopForeground(STOP_FOREGROUND_REMOVE);
        super.onDestroy();
    }
}
