package dev.orbit.launcher.mobile;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.net.Uri;
import android.os.Build;
import android.os.IBinder;

import java.util.UUID;
import java.util.function.Consumer;

public final class CallAudioService extends Service {
    enum Mode {
        LOCAL("dev.orbit.launcher.mobile.OPEN_LAN_CALL", "Завершить"),
        ASSISTANT("dev.orbit.launcher.mobile.OPEN_ASSISTANT_CALL", "Вернуть звук на ПК");

        final String openAction;
        final String stopLabel;

        Mode(String openAction, String stopLabel) {
            this.openAction = openAction;
            this.stopLabel = stopLabel;
        }
    }

    private static final String STOP = "dev.orbit.launcher.mobile.STOP_CALL_AUDIO";
    private static final String CHANNEL = "orbit-lan-call";
    private static final int NOTICE = 4028;
    private static Lease live;
    private Lease serving;

    static final class Lease {
        final Context context;
        final String token = UUID.randomUUID().toString();
        final String name;
        final Mode mode;
        final Consumer<Boolean> stopped;

        Lease(Context context, Mode mode, String name, Consumer<Boolean> stopped) {
            this.context = context.getApplicationContext();
            this.mode = mode;
            this.name = name;
            this.stopped = stopped;
        }

        boolean open() { return live == this; }

        void close() {
            if (!open()) return;
            live = null;
            context.stopService(new Intent(context, CallAudioService.class));
        }

        void lost(boolean requested) {
            if (!open()) return;
            live = null;
            stopped.accept(requested);
        }
    }

    static Lease start(Context context, Mode mode, String name, Consumer<Boolean> stopped) {
        if (live != null) return null;
        var lease = new Lease(context, mode, name, stopped);
        live = lease;
        try {
            lease.context.startForegroundService(new Intent(lease.context, CallAudioService.class).putExtra("lease", lease.token));
            return lease;
        } catch (RuntimeException unavailable) {
            live = null;
            return null;
        }
    }

    @Override public int onStartCommand(Intent intent, int flags, int startId) {
        var lease = live;
        if (lease == null || intent == null) {
            stopSelf(startId);
            return START_NOT_STICKY;
        }
        if (!lease.token.equals(intent.getStringExtra("lease"))) return START_NOT_STICKY;
        if (STOP.equals(intent.getAction())) {
            lease.lost(true);
            stopSelf(startId);
            return START_NOT_STICKY;
        }
        serving = lease;
        try {
            var notice = notification(lease);
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R)
                startForeground(NOTICE, notice, ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE);
            else startForeground(NOTICE, notice);
        } catch (RuntimeException unavailable) {
            lease.lost(false);
            stopSelf(startId);
        }
        return START_NOT_STICKY;
    }

    private Notification notification(Lease lease) {
        var manager = getSystemService(NotificationManager.class);
        manager.createNotificationChannel(new NotificationChannel(CHANNEL, "Активные звонки Orbit", NotificationManager.IMPORTANCE_LOW));
        var open = new Intent(this, MainActivity.class).setAction(lease.mode.openAction)
                .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        var end = new Intent(this, CallAudioService.class).setAction(STOP)
                .setData(Uri.fromParts("orbit-call", lease.token, null)).putExtra("lease", lease.token);
        var returnToCall = PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE);
        var endCall = PendingIntent.getService(this, 0, end, PendingIntent.FLAG_IMMUTABLE);
        return new Notification.Builder(this, CHANNEL).setSmallIcon(android.R.drawable.sym_action_call)
                .setContentTitle("Звонок Orbit").setContentText(lease.name).setContentIntent(returnToCall)
                .setOngoing(true).setOnlyAlertOnce(true).setVisibility(Notification.VISIBILITY_PRIVATE)
                .setCategory(Notification.CATEGORY_CALL)
                .addAction(new Notification.Action.Builder(null, lease.mode.stopLabel, endCall).build()).build();
    }

    @Override public void onDestroy() {
        if (serving != null) serving.lost(false);
        stopForeground(STOP_FOREGROUND_REMOVE);
        super.onDestroy();
    }

    @Override public IBinder onBind(Intent intent) { return null; }
}
