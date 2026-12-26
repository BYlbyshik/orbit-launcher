package dev.orbit.launcher.mobile;

import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.io.IOException;
import java.net.Socket;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

final class AssistantIncoming implements AutoCloseable {
    private final MainActivity activity;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService io = Executors.newSingleThreadExecutor();
    private final Runnable poll = this::watch;
    private OrbitLink link;
    private Socket reading;
    private IncomingCallService.Lease service;
    private boolean foreground, closed, denied, declining;
    private String revision, suppressed, ticket;
    private JSONObject call;
    private int retry = 2000, generation;

    AssistantIncoming(MainActivity activity) { this.activity = activity; }

    boolean configure(OrbitLink target, boolean visible) {
        if (closed) return false;
        if (target != link) {
            stop();
            link = target;
            denied = false;
            suppressed = null;
        }
        boolean backgrounded = foreground && !visible;
        foreground = visible;
        if (target == null || denied) return false;
        if (visible) {
            cancelRead();
            if (service != null) service.clearRing();
            else service = IncomingCallService.start(activity, "Orbit · Звонки на ПК", this::decline, requested -> {
                service = null;
                stop();
                activity.assistantAvailabilityStopped(requested);
            });
        } else if (backgrounded) {
            revision = null;
            retry = 2000;
            schedule(0);
        }
        return service != null && service.open();
    }

    void permissionRefreshed() { denied = false; }

    private void schedule(long delay) {
        ui.removeCallbacks(poll);
        if (!foreground && link != null && service != null && service.open() && !declining && !denied)
            ui.postDelayed(poll, delay);
    }

    private void watch() {
        if (reading != null || closed || foreground || service == null || link == null) return;
        var target = link;
        var cursor = revision;
        var socket = new Socket();
        reading = socket;
        io.execute(() -> {
            JSONObject result = null;
            try (Socket connection = socket) {
                result = target.watchCall(cursor, connection);
            } catch (Exception ignored) {
                // A paused or disconnected watch is reopened only while background reception is active.
            }
            var response = result;
            ui.post(() -> {
                if (closed || reading != socket) return;
                reading = null;
                receive(response);
            });
        });
    }

    private void receive(JSONObject response) {
        String state = response == null ? "" : response.optString("state");
        if ("denied".equals(state) || "unavailable".equals(state)) {
            denied = true;
            stop();
            return;
        }
        if (!"call-watch".equals(state)) {
            setCall(null);
            revision = null;
            schedule(retry);
            retry = Math.min(15000, retry * 2);
            return;
        }
        revision = response.optString("callRevision", null);
        retry = 2000;
        var ring = response.optJSONObject("call");
        setCall(ring != null && "ringing".equals(ring.optString("phase")) ? ring : null);
        schedule(revision == null ? retry : 0);
    }

    private void setCall(JSONObject ring) {
        String id = ring == null ? "" : ring.optString("id");
        if (id.isEmpty() || id.equals(suppressed)) {
            if (id.isEmpty()) suppressed = null;
            call = null;
            ticket = null;
            if (service != null) service.clearRing();
            return;
        }
        if (call == null || !id.equals(call.optString("id"))) ticket = UUID.randomUUID().toString();
        call = ring;
        if (!foreground && service != null) service.ring(ticket, ring.optString("title", "Звонок на ПК"), false,
                45000, ring.optBoolean("direct"));
    }

    JSONObject opened(String actionTicket) {
        return ticket != null && ticket.equals(actionTicket) ? call : null;
    }

    private void decline(String actionTicket) {
        var ring = opened(actionTicket);
        if (ring == null || link == null || declining) return;
        var target = link;
        int scope = generation;
        String id = ring.optString("id");
        declining = true;
        cancelRead();
        suppressed = id;
        setCall(ring);
        io.execute(() -> {
            String state;
            try { state = target.callControl("call-decline", id, null, false).optString("state"); }
            catch (Exception ignored) { state = ""; }
            String result = state;
            ui.post(() -> {
                if (closed || scope != generation || link != target) return;
                declining = false;
                if ("denied".equals(result)) {
                    denied = true;
                    stop();
                    return;
                }
                if (!"accepted".equals(result) && !"changed".equals(result)) suppressed = null;
                revision = null;
                schedule(0);
            });
        });
    }

    private void cancelRead() {
        ui.removeCallbacks(poll);
        var socket = reading;
        reading = null;
        if (socket != null) {
            try { socket.close(); }
            catch (IOException ignored) { }
        }
    }

    private void stop() {
        generation++;
        cancelRead();
        setCall(null);
        revision = null;
        declining = false;
        if (service != null) service.close();
        service = null;
    }

    @Override public void close() {
        closed = true;
        stop();
        io.shutdownNow();
    }
}
