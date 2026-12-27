package dev.orbit.launcher.mobile;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.net.VpnService;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.ParcelFileDescriptor;
import android.system.OsConstants;
import android.widget.Toast;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.IOException;
import java.util.regex.Pattern;

import lab.orbit.net.Lab;

/** An explicit, temporary route to one verified partner. Never an always-on VPN. */
public final class TransportVpnService extends VpnService {
    private static final String CHANNEL = "orbit-game-link";
    private static final int NOTICE = 13671;
    private static final String STOP = "orbit.direct.stop";
    private static final Pattern ADDRESS = Pattern.compile("10\\.214\\.(?:[1-9][0-9]?|1[0-9]{2}|2[0-4][0-9]|25[0-4])\\.[12]");

    // Nothing from the page, the activity intent or Android's service restart
    // can supply an address or a route. Only the core's current grant can.
    static final class Peer {
        private final String session, local;
        final String remote;

        private Peer(String session, String local, String remote) {
            this.session = session;
            this.local = local;
            this.remote = remote;
        }

        private static Peer read(String session, boolean active) {
            try {
                var info = new JSONObject(Lab.networkInfo());
                if (session == null || session.isEmpty() || !session.equals(info.optString("Session")) ||
                        !info.optBoolean("Ready") || info.optBoolean("Active") != active) return null;
                String local = info.optString("LocalIP"), remote = info.optString("PeerIP");
                if (!ADDRESS.matcher(local).matches() || !ADDRESS.matcher(remote).matches() || local.equals(remote) ||
                        !local.substring(0, local.length() - 1).equals(remote.substring(0, remote.length() - 1))) return null;
                return new Peer(session, local, remote);
            } catch (JSONException | RuntimeException | LinkageError unavailable) { return null; }
        }

        static Peer ready(String session) { return read(session, false); }
        boolean matches() { return matches(false); }
        private boolean matches(boolean active) {
            var now = read(session, active);
            return now != null && local.equals(now.local) && remote.equals(now.remote);
        }
    }

    // Service callbacks and activity grants share the main thread. A stopped
    // service cannot reconnect from an old notification or a redelivered intent.
    private static Peer approved;
    private static TransportVpnService running;
    private static int generation;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private boolean ownsTunnel;
    private String attachedSession;
    private int ticket;

    static boolean inUse() { return approved != null || running != null; }

    static void start(TransportActivity owner, Peer peer) {
        if (NetworkVpnService.inUse()) {
            owner.notice("Сначала отключите VPN во вкладке «Сети».");
            return;
        }
        if (approved != null || running != null || !owner.visible() || !peer.matches()) return;
        approved = peer;
        try {
            owner.startForegroundService(new Intent(owner, TransportVpnService.class).putExtra("ticket", ++generation));
        } catch (RuntimeException unavailable) {
            approved = null;
            owner.notice("Android не разрешил запустить игровую сеть.");
        }
    }

    static void end(Context context) {
        approved = null;
        generation++;
        if (running != null) running.shutdown();
        else context.stopService(new Intent(context, TransportVpnService.class));
    }

    private Notification notice() {
        var notices = getSystemService(NotificationManager.class);
        notices.createNotificationChannel(new NotificationChannel(CHANNEL, "Игровая сеть Orbit", NotificationManager.IMPORTANCE_LOW));
        var leave = new Intent(this, TransportVpnService.class).setAction(STOP).putExtra("ticket", ticket);
        var stop = PendingIntent.getService(this, ticket, leave, PendingIntent.FLAG_IMMUTABLE);
        var show = new Intent(this, TransportActivity.class)
                .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        return new Notification.Builder(this, CHANNEL)
                .setSmallIcon(getResources().getIdentifier("orbit_glyph", "drawable", getPackageName()))
                .setContentTitle("Игровая сеть Orbit").setContentText("Прямая связь с одним собеседником")
                .setContentIntent(PendingIntent.getActivity(this, 0, show, PendingIntent.FLAG_IMMUTABLE))
                .setOngoing(true).setOnlyAlertOnce(true).setVisibility(Notification.VISIBILITY_PRIVATE)
                .addAction(new Notification.Action.Builder(null, "Отключить", stop).build()).build();
    }

    @Override public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent == null || approved == null || intent.getIntExtra("ticket", -1) != generation) {
            if (running == null) stopSelf(startId);
            return START_NOT_STICKY;
        }
        if (STOP.equals(intent.getAction())) { end(this); return START_NOT_STICKY; }
        if (running != null) return START_NOT_STICKY;
        running = this;
        ticket = generation;
        var peer = approved;
        try {
            if (Build.VERSION.SDK_INT >= 34) startForeground(NOTICE, notice(), ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE);
            else startForeground(NOTICE, notice());
            if (!peer.matches() || VpnService.prepare(this) != null) throw new IOException();
            var builder = new Builder().setSession("Orbit").setMtu(1280)
                    .addAddress(peer.local, 32).addRoute(peer.remote, 32)
                    .allowFamily(OsConstants.AF_INET6).setBlocking(false);
            try (var device = builder.establish()) {
                if (device == null || !peer.matches()) throw new IOException();
                int descriptor = device.detachFd();
                try { ownsTunnel = Lab.vpnStart(descriptor, peer.session); }
                catch (UnsatisfiedLinkError missingEntry) {
                    // No native code ran to take ownership of this descriptor.
                    ParcelFileDescriptor.adoptFd(descriptor).close();
                    throw missingEntry;
                }
                if (!ownsTunnel) throw new IOException();
                attachedSession = peer.session;
            }
            ui.postDelayed(this::monitor, 1000);
        } catch (IOException | RuntimeException | LinkageError unavailable) {
            Toast.makeText(this, "Не удалось подключить игровую сеть. Проверьте согласие обоих участников.", Toast.LENGTH_SHORT).show();
            end(this);
        }
        return START_NOT_STICKY;
    }

    private void monitor() {
        if (running != this) return;
        if (ticket != generation || approved == null || !approved.matches(true)) end(this);
        else ui.postDelayed(this::monitor, 1000);
    }

    private void release() {
        ui.removeCallbacksAndMessages(null);
        if (ownsTunnel) {
            ownsTunnel = false;
            // A new pairing may have replaced the old native session before
            // the next timer tick. Never withdraw the new partner's consent.
            try {
                if (attachedSession.equals(new JSONObject(Lab.networkInfo()).optString("Session"))) Lab.vpnStop();
            } catch (JSONException | RuntimeException | LinkageError unavailable) {
                try { Lab.vpnStop(); } catch (RuntimeException | LinkageError ignored) { }
            }
            attachedSession = null;
        }
        if (running == this) {
            running = null;
            approved = null;
        }
        stopForeground(STOP_FOREGROUND_REMOVE);
    }

    private void shutdown() {
        release();
        stopSelf();
    }

    @Override public void onRevoke() { ui.post(this::shutdown); }
    @Override public void onDestroy() { release(); super.onDestroy(); }
}
