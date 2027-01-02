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

import org.json.JSONObject;

import java.io.IOException;
import java.util.LinkedHashSet;
import java.util.Set;

import lab.orbit.net.Lab;

/** User-approved IP routes to individual verified Orbit contacts. No default
 * route, DNS server, endpoint or interface address comes from an intent. */
public final class NetworkVpnService extends VpnService {
    private static final String CHANNEL = "orbit-group";
    private static final String STOP = "orbit.mesh.stop";
    private static final int NOTICE = 13672;
    private static final Handler ui = new Handler(Looper.getMainLooper());
    private static volatile Grant approved;
    private static NetworkVpnService running;
    private static int generation;
    private Grant attached;
    private boolean started;

    static final class Grant {
        final String session, address, room;
        final Set<String> routes;
        private Grant(String session, String local, String room, Set<String> routes) {
            this.session = session;
            this.address = local;
            this.room = room;
            this.routes = routes;
        }

        private static boolean valid(String ip) {
            if (!ip.matches("10\\.215\\.[1-9][0-9]{0,2}\\.[1-9][0-9]{0,2}")) return false;
            String[] parts = ip.split("\\.");
            return Integer.parseInt(parts[2]) <= 254 && Integer.parseInt(parts[3]) <= 250;
        }

        static Grant read(JSONObject state) {
            String token = state.optString("Session"), address = state.optString("Address"), room = state.optString("Room");
            if (token.isEmpty() || room.isEmpty() || !state.optBoolean("Ready") || state.optBoolean("Joining") ||
                    !valid(address) || state.optInt("MTU") != 1280) return null;
            String prefix = address.substring(0, address.lastIndexOf('.') + 1);
            var expected = new LinkedHashSet<String>();
            var members = NetworkSession.array(state, "Members");
            for (int i = 0; i < members.length(); i++) {
                var member = members.optJSONObject(i);
                if (member != null && member.optBoolean("Allowed") && member.optBoolean("Linked"))
                    expected.add(member.optString("Address"));
            }
            var routes = new LinkedHashSet<String>();
            var list = NetworkSession.array(state, "Routes");
            if (list.length() == 0 || list.length() >= 250) return null;
            for (int i = 0; i < list.length(); i++) {
                String route = list.optString(i);
                if (!valid(route) || !route.startsWith(prefix) || route.equals(address) ||
                        !expected.contains(route) || !routes.add(route)) return null;
            }
            return new Grant(token, address, room, routes);
        }

        boolean matches(JSONObject state) {
            Grant fresh = read(state);
            return fresh != null && session.equals(fresh.session) && room.equals(fresh.room) &&
                    address.equals(fresh.address) && routes.equals(fresh.routes);
        }
    }

    static boolean inUse() { return approved != null || running != null; }

    static void start(NetworkActivity owner, Grant grant) {
        var session = NetworkSession.get(owner);
        if (owner.isFinishing() || owner.isDestroyed() || session.activity() != owner || grant == null ||
                !grant.matches(session.state()) || session.sending || inUse()) {
            owner.notice("Состав участников изменился. Проверьте доступ и повторите.");
            return;
        }
        if (TransportVpnService.inUse()) {
            owner.notice("Сначала отключите VPN в чате с другом.");
            return;
        }
        approved = grant;
        try {
            owner.startForegroundService(new Intent(owner, NetworkVpnService.class).putExtra("ticket", ++generation));
            session.refresh();
        } catch (RuntimeException e) {
            approved = null;
            owner.notice("Android не разрешил запуск VPN.");
        }
    }

    static void observe(JSONObject state) {
        if (approved == null) return;
        if (!approved.matches(state) || (running != null && running.started &&
                !state.optBoolean("Active") && !state.optBoolean("Starting"))) {
            if (running != null) {
                var service = running;
                Toast.makeText(service, "VPN остановлен. Проверьте список подключённых участников.", Toast.LENGTH_SHORT).show();
                end(service);
            } else {
                approved = null;
                generation++;
            }
        }
    }

    static void end(Context context) {
        if (!inUse()) return;
        approved = null;
        generation++;
        if (running != null) running.shutdown();
        else context.stopService(new Intent(context, NetworkVpnService.class));
    }

    private Notification notification() {
        var manager = getSystemService(NotificationManager.class);
        manager.createNotificationChannel(new NotificationChannel(CHANNEL, "Сеть Orbit", NotificationManager.IMPORTANCE_LOW));
        var leave = new Intent(this, NetworkVpnService.class).setAction(STOP).putExtra("ticket", generation);
        var stop = PendingIntent.getService(this, generation, leave, PendingIntent.FLAG_IMMUTABLE);
        var show = new Intent(this, NetworkActivity.class).addFlags(Intent.FLAG_ACTIVITY_REORDER_TO_FRONT | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        return new Notification.Builder(this, CHANNEL)
                .setSmallIcon(getResources().getIdentifier("orbit_glyph", "drawable", getPackageName()))
                .setContentTitle("VPN Orbit").setContentText("Доступ только для выбранных участников")
                .setContentIntent(PendingIntent.getActivity(this, 0, show, PendingIntent.FLAG_IMMUTABLE))
                .setOnlyAlertOnce(true).setOngoing(true).setVisibility(Notification.VISIBILITY_PRIVATE)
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
        attached = approved;
        var grant = attached;
        try {
            if (Build.VERSION.SDK_INT >= 34) startForeground(NOTICE, notification(), ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE);
            else startForeground(NOTICE, notification());
            if (!grant.matches(NetworkSession.get(this).state()) || VpnService.prepare(this) != null ||
                    TransportVpnService.inUse()) throw new IllegalStateException();
            NetworkSession.worker.execute(() -> establish(grant));
        } catch (RuntimeException e) { failure(); }
        return START_NOT_STICKY;
    }

    private void establish(Grant grant) {
        MobileDiagnostics.note(MobileJournal.Event.VPN_START, MobileJournal.Status.START);
        boolean ok = false;
        try {
            if (approved != grant || VpnService.prepare(this) != null) return;
            var builder = new Builder().setSession("Orbit").setMtu(1280).addAddress(grant.address, 32)
                    .allowFamily(OsConstants.AF_INET6).setBlocking(false)
                    .addDisallowedApplication(getPackageName());
            for (String route : grant.routes) builder.addRoute(route, 32);
            try (var device = builder.establish()) {
                if (device != null && approved == grant) {
                    int fd = device.detachFd();
                    try { ok = Lab.groupVpnStart(fd, grant.session); }
                    catch (LinkageError noMethod) { ParcelFileDescriptor.adoptFd(fd).close(); }
                }
            }
        } catch (IOException | RuntimeException | android.content.pm.PackageManager.NameNotFoundException ignored) {
        } finally {
            boolean result = ok;
            ui.post(() -> {
                if (approved != grant || running != this) return;
                if (!result) { failure(); return; }
                started = true;
                MobileDiagnostics.note(MobileJournal.Event.VPN_START);
                NetworkSession.get(this).poll();
            });
        }
    }

    private void failure() {
        MobileDiagnostics.note(MobileJournal.Event.VPN_START, MobileJournal.Status.FAILED);
        Toast.makeText(this, "Не удалось открыть VPN. Проверьте права участников и разрешение Android.", Toast.LENGTH_SHORT).show();
        end(this);
    }

    private void release() {
        if (running != this) return;
        MobileDiagnostics.note(MobileJournal.Event.VPN_STOP);
        running = null;
        approved = null;
        var grant = attached;
        attached = null;
        started = false;
        if (grant != null) NetworkSession.worker.execute(() -> {
            try { Lab.groupVpnStop(grant.session); }
            catch (RuntimeException | LinkageError ignored) { }
        });
        stopForeground(STOP_FOREGROUND_REMOVE);
        NetworkSession.get(this).poll();
    }

    private void shutdown() { release(); stopSelf(); }
    @Override public void onRevoke() { ui.post(this::shutdown); }
    @Override public void onTaskRemoved(Intent rootIntent) { shutdown(); }
    @Override public void onDestroy() { release(); super.onDestroy(); }
}
