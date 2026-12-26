package dev.orbit.launcher.mobile;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.media.AudioAttributes;
import android.media.RingtoneManager;
import android.net.Uri;
import android.os.Build;
import android.os.IBinder;

import java.util.UUID;
import java.util.function.Consumer;

public final class IncomingCallService extends Service {
    static final String OPEN = "dev.orbit.launcher.mobile.OPEN_INCOMING_RING";
    static final String ANSWER = "dev.orbit.launcher.mobile.ANSWER_INCOMING_RING";
    static final String TICKET = "ring-ticket";
    private static final String DECLINE = "dev.orbit.launcher.mobile.DECLINE_INCOMING_RING";
    private static final String DISABLE = "dev.orbit.launcher.mobile.DISABLE_INCOMING_RING";
    private static final String STATUS_CHANNEL = "orbit-lan-availability";
    private static final String RING_CHANNEL = "orbit-lan-incoming";
    private static final int STATUS_NOTICE = 4030, RING_NOTICE = 4031;
    private static Lease live;
    private Lease serving;

    static final class Lease {
        private final Context context;
        private final NotificationManager notices;
        private final String token = UUID.randomUUID().toString();
        private final String label;
        private final Consumer<String> declined;
        private final Consumer<Boolean> stopped;
        private String ringing;

        Lease(Context context, String label, Consumer<String> declined, Consumer<Boolean> stopped) {
            this.context = context.getApplicationContext();
            notices = this.context.getSystemService(NotificationManager.class);
            this.label = label;
            this.declined = declined;
            this.stopped = stopped;
        }

        boolean open() { return live == this; }

        void ring(String ticket, String name, boolean group, long remainingMs) {
            ring(ticket, name, group, remainingMs, false);
        }

        void ring(String ticket, String name, boolean group, long remainingMs, boolean direct) {
            if (!open() || ticket.equals(ringing) || remainingMs <= 0) return;
            var open = activityAction(context, OPEN, ticket, 1);
            var answer = activityAction(context, ANSWER, ticket, 2);
            var decline = serviceAction(DECLINE, ticket);
            var notice = new Notification.Builder(context, RING_CHANNEL)
                    .setSmallIcon(android.R.drawable.sym_action_call).setCategory(Notification.CATEGORY_CALL)
                    .setContentTitle(group ? "Входящий групповой звонок Orbit" : "Входящий звонок Orbit")
                    .setContentText(name).setVisibility(Notification.VISIBILITY_PRIVATE)
                    .setContentIntent(open).setTimeoutAfter(remainingMs).setOnlyAlertOnce(true)
                    .addAction(new Notification.Action.Builder(null, direct ? "Открыть на ПК" : "Ответить", answer).build())
                    .addAction(new Notification.Action.Builder(null, "Отклонить", decline).build())
                    .build();
            notices.notify(RING_NOTICE, notice);
            ringing = ticket;
        }

        void clearRing() {
            if (ringing == null) return;
            notices.cancel(RING_NOTICE);
            ringing = null;
        }

        PendingIntent serviceAction(String action, String ticket) {
            var intent = new Intent(context, IncomingCallService.class).setAction(action)
                    .setData(Uri.fromParts("orbit-lan-ring", ticket == null ? token : ticket, null))
                    .putExtra("lease", token).putExtra(TICKET, ticket);
            return PendingIntent.getService(context, 0, intent, PendingIntent.FLAG_IMMUTABLE);
        }

        void close() {
            if (!open()) return;
            clearRing();
            live = null;
            context.stopService(new Intent(context, IncomingCallService.class));
        }

        void lost(boolean requested) {
            if (!open()) return;
            clearRing();
            live = null;
            stopped.accept(requested);
        }
    }

    private static PendingIntent activityAction(Context context, String action, String ticket, int request) {
        var intent = new Intent(context, MainActivity.class).setAction(action)
                .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        if (ticket != null) intent.setData(Uri.fromParts("orbit-lan-ring", ticket, null)).putExtra(TICKET, ticket);
        return PendingIntent.getActivity(context, request, intent, PendingIntent.FLAG_IMMUTABLE);
    }

    static boolean canNotify(Context context) {
        var manager = context.getSystemService(NotificationManager.class);
        if (manager == null || !manager.areNotificationsEnabled()) return false;
        var channel = manager.getNotificationChannel(RING_CHANNEL);
        return channel == null || channel.getImportance() != NotificationManager.IMPORTANCE_NONE;
    }

    static Lease start(Context context, String label, Consumer<String> declined, Consumer<Boolean> stopped) {
        if (live != null) return null;
        var lease = new Lease(context, label, declined, stopped);
        try {
            var status = new NotificationChannel(STATUS_CHANNEL, "Звонки Orbit в фоне", NotificationManager.IMPORTANCE_LOW);
            var rings = new NotificationChannel(RING_CHANNEL, "Входящие звонки Orbit", NotificationManager.IMPORTANCE_HIGH);
            rings.setSound(RingtoneManager.getDefaultUri(RingtoneManager.TYPE_RINGTONE),
                    new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_NOTIFICATION_RINGTONE).build());
            rings.enableVibration(true);
            lease.notices.createNotificationChannel(status);
            lease.notices.createNotificationChannel(rings);
            live = lease;
            lease.context.startForegroundService(new Intent(lease.context, IncomingCallService.class).putExtra("lease", lease.token));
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
        if (DISABLE.equals(intent.getAction())) {
            lease.lost(true);
            stopSelf(startId);
        } else if (DECLINE.equals(intent.getAction())) {
            var ticket = intent.getStringExtra(TICKET);
            if (ticket != null && ticket.equals(lease.ringing)) lease.declined.accept(ticket);
        } else {
            serving = lease;
            try {
                var notice = new Notification.Builder(this, STATUS_CHANNEL)
                        .setSmallIcon(android.R.drawable.sym_action_call)
                        .setContentTitle(lease.label)
                        .setContentText("Ожидаем входящие звонки")
                        .setContentIntent(activityAction(this, Intent.ACTION_MAIN, null, 0))
                        .setOngoing(true).setOnlyAlertOnce(true).setVisibility(Notification.VISIBILITY_PRIVATE)
                        .addAction(new Notification.Action.Builder(null, "Отключить", lease.serviceAction(DISABLE, null)).build())
                        .build();
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
                    startForeground(STATUS_NOTICE, notice, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE);
                else startForeground(STATUS_NOTICE, notice);
            } catch (RuntimeException unavailable) {
                lease.lost(false);
                stopSelf(startId);
            }
        }
        return START_NOT_STICKY;
    }

    @Override public void onDestroy() {
        if (serving != null) serving.lost(false);
        stopForeground(STOP_FOREGROUND_REMOVE);
        super.onDestroy();
    }

    @Override public IBinder onBind(Intent intent) { return null; }
}
