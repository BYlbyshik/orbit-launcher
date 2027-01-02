package dev.orbit.launcher.mobile;

import android.Manifest;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.View;
import android.widget.TextView;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.Collections;
import java.util.List;
import java.util.Objects;
import java.util.UUID;
import java.util.concurrent.ExecutorCompletionService;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.TimeUnit;
import java.util.function.Consumer;
import dev.orbit.launcher.mobile.LanGroupJoinRetry.Receipt;

final class LanCalls implements AutoCloseable {
    private enum State { DIALING, RINGING, ACTIVE }
    private enum Phase { WAIT_OFFER, OFFERING, WAIT_ANSWER, ANSWERING, CONNECTING, CONNECTED, REPAIRING }
    private static final long INITIAL_WAIT = LanGroupJoinRetry.WINDOW;
    private static final int RECENT_LIMIT = 48;
    private final MainActivity activity;
    private final LanMessenger network;
    private final CallParticipantVolumes levels;
    private final ExecutorService signaling = Executors.newFixedThreadPool(LanGroup.CAPACITY);
    private final ExecutorService coordinating = Executors.newSingleThreadExecutor();
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final LinkedHashSet<String> ended = new LinkedHashSet<>();
    private final Runnable tick = this::checkCall;
    private boolean foreground, closed;
    private long endingUntil;
    private Session current;
    private IncomingCallService.Lease availability;
    private TextView chip, title, caption, status, primary, end, camera, watch, screen, volume, minimize;
    private MobileCallRoster roster;
    private MobileCallSheet sheet;
    private VideoSourcePicker picker;
    private TextView choose, redial;
    private String feedback = "";

    private static final class Session {
        final String caller, originalId;
        final String ticket = UUID.randomUUID().toString();
        final LanGroup room;
        final String member;
        final LinkedHashMap<String, Link> links = new LinkedHashMap<>();
        final LinkedHashSet<String> retired = new LinkedHashSet<>(), declined = new LinkedHashSet<>();
        Future<?> coordinating;
        String id;
        State state;
        LanCallMedia media;
        int nextLink, cameraRequest;
        boolean permissionPending, micUnavailable, everConnected, muted, camera, cameraPending, screenPrompt;
        String watching;
        boolean videoHidden;
        ScreenProjectionService.Share projection;
        CallAudioService.Lease voiceService;
        boolean triedVoiceService;
        long deadline, nextDirectRetry, connectedAt;
        LanGroupJoinRetry joins;
        String resumingFrom;

        Session(String caller, LanGroup room, String id, State state) {
            this.caller = caller;
            this.room = room;
            member = room == null ? null : UUID.randomUUID().toString();
            this.id = originalId = id;
            this.state = state;
            deadline = now() + INITIAL_WAIT;
        }

        String group() { return room == null ? null : room.id; }

        List<String> peers(String self) {
            if (room == null) return Collections.singletonList(caller);
            var peers = new ArrayList<>(room.members);
            peers.remove(self);
            return peers;
        }

        boolean matches(LanCallSignal signal) {
            return id.equals(signal.session) && Objects.equals(group(), signal.group) &&
                    (room != null ? room.members.contains(signal.peer) : caller.equals(signal.peer));
        }

        Link addLink(String peer, String member, Phase phase) {
            var link = new Link(peer, member, ++nextLink, phase);
            links.put(peer, link);
            return link;
        }
    }

    private static final class Link {
        final String peer, member;
        final int id;
        Phase phase;
        int revision;
        boolean established, waitingAnswer, remoteMuted, readyInFlight, screenAudio, speaking;
        String cameraKey, screenKey;
        long retryReadyAt;
        long deadline = now() + INITIAL_WAIT, ignoreStaleRoutesUntil;
        LanCallRecovery recovery;

        Link(String peer, String member, int id, Phase phase) {
            this.peer = peer;
            this.member = member;
            this.id = id;
            this.phase = phase;
        }
    }


    LanCalls(MainActivity activity, LanMessenger network) {
        this.activity = activity;
        this.network = network;
        levels = new CallParticipantVolumes(activity, "direct-call-participant-volumes");
        network.receiveCalls(signal -> ui.post(() -> receive(signal)));
    }

    void foreground(boolean visible) {
        foreground = visible;
        if (visible) {
            if (availability != null) availability.clearRing();
            if (current != null && current.state == State.RINGING) show();
            else if (sheet != null) paint();
            return;
        }
        stopMonitoring();
        if (current != null) stopCamera(current);
        if (sheet != null) sheet.closeCameraPreview();
        if (current == null || current.screenPrompt) return;
        if (current.state == State.RINGING && availableInBackground()) updateIncomingNotice();
        else if (!holdsNetwork()) finish("Звонок завершён.", true);
        if (sheet != null) sheet.dismiss();
    }

    boolean availableInBackground() { return availability != null && availability.open(); }

    boolean setAvailability(boolean enabled) {
        if (enabled && !availableInBackground() && foreground) {
            availability = IncomingCallService.start(activity, "Orbit · Локальные звонки", ticket -> {
                if (matchesIncoming(ticket)) finish("Вызов отклонён.", true);
            }, requested -> {
                availability = null;
                if (!foreground && current != null && current.state == State.RINGING) finish("Вызов завершён.", true);
                activity.localAvailabilityStopped(requested);
            });
        } else if (!enabled && availability != null) {
            availability.close();
            availability = null;
        }
        updateIncomingNotice();
        return availableInBackground();
    }

    private boolean matchesIncoming(String ticket) {
        return current != null && current.state == State.RINGING && current.ticket.equals(ticket);
    }

    void openIncoming(String ticket, boolean answer) {
        if (!foreground || !matchesIncoming(ticket)) return;
        show();
        if (answer) accept(current);
    }

    private void updateIncomingNotice() {
        if (!availableInBackground()) return;
        var call = current;
        if (!foreground && call != null && call.state == State.RINGING && network.listening()) {
            String label = call.room == null ? name(call.caller) : call.room.name + " · " + name(call.caller);
            availability.ring(call.ticket, label, call.room != null, call.deadline - now());
        } else availability.clearRing();
    }

    boolean holdsNetwork() {
        return now() < endingUntil || current != null && (current.screenPrompt || current.projection != null && current.projection.open() ||
                current.voiceService != null && current.voiceService.open());
    }

    void openActive() {
        if (current != null) show();
    }

    void resize() {
        if (sheet != null) sheet.resize();
    }

    private void startVoiceService(Session session) {
        if (!foreground || session.triedVoiceService || session.micUnavailable) return;
        session.triedVoiceService = true;
        String label = session.room == null ? name(session.caller) : session.room.name;
        session.voiceService = CallAudioService.start(activity, CallAudioService.Mode.LOCAL, label, requested -> {
            if (current != session) return;
            session.voiceService = null;
            if (requested || (!foreground && !holdsNetwork())) finish("Звонок завершён.", true);
            else paint();
        });
    }

    void leave() {
        foreground = false;
        setAvailability(false);
        finish("Звонок завершён.", true);
        if (sheet != null) sheet.dismiss();
    }

    TextView button(String peer, String name) {
        var result = activity.button("", false, view -> openOrDial(peer));
        chip = result;
        result.setContentDescription(peer != null ? "Позвонить · " + name : "Локальные звонки");
        paintChip();
        return result;
    }

    boolean hasSession() { return current != null; }

    void openOrDial(String peer) {
        if (current == null && peer != null) dial(peer);
        else show();
    }

    private void dial(String conversation) {
        if (closed || !foreground || current != null) return;
        MobileDiagnostics.note(MobileJournal.Event.DIAL_LOCAL, MobileJournal.Status.START);
        LanGroup room;
        try { room = network.group(conversation); }
        catch (Exception failure) { room = null; }
        String problem = conversation.startsWith(LanGroup.PREFIX) ? groupProblem(room) :
                network.callContact(conversation) == null ? "Проверьте, что участник есть в контактах и не заблокирован." : "";
        if (!network.listening() || !problem.isEmpty()) {
            MobileDiagnostics.note(MobileJournal.Event.DIAL_LOCAL, network.listening() ?
                    MobileJournal.Status.DENIED : MobileJournal.Status.OFFLINE);
            feedback = !problem.isEmpty() ? problem : "Нет локального подключения. Проверьте Wi-Fi или VPN на телефоне.";
            show();
            return;
        }
        var session = new Session(room == null ? conversation : null, room, UUID.randomUUID().toString(), State.DIALING);
        current = session;
        feedback = "";
        show();
        schedule();
        requestMic(session, false, () -> {
            if (session.state == State.RINGING) acceptReady(session);
            else if (session.room != null) coordinate(session);
            else send(session, session.caller, null, LanCallSignal.INVITE, null, 0, true);
        });
    }

    private String groupProblem(LanGroup room) {
        if (room == null) return "Не удалось открыть группу. Вернитесь к списку чатов и откройте её снова.";
        if (room.state == LanGroup.INVITED) return "Сначала примите приглашение в группу в этом чате.";
        if (room.state != LanGroup.JOINED || !room.members.contains(network.id()))
            return "Вы не состоите в группе. Попросите новое приглашение.";
        if (!network.enabled()) return "На телефоне отключён локальный чат. Включите его в настройках чатов.";
        if (!network.canWrite(room))
            return "Нет доступных контактов группы. Добавьте друг друга в локальном чате и проверьте блокировки.";
        return "";
    }

    private void coordinate(Session session) {
        network.proposeGroupCall(session.group(), session.id);
        session.coordinating = coordinating.submit(() -> {
            String live = null;
            boolean reserved = false;
            try {
                live = probe(session, session.originalId);
                if (live == null) {
                    reserved = network.reserveGroupCall(session.originalId);
                    if (!reserved) {
                        Thread.sleep(250);
                        live = probe(session, null);
                    }
                }
            } catch (InterruptedException stopped) {
                Thread.currentThread().interrupt();
                return;
            }
            String selected = live;
            boolean canInvite = reserved;
            ui.post(() -> {
                if (current != session || session.state != State.DIALING) return;
                network.clearGroupCall(session.group(), session.originalId);
                if (selected == null && !canInvite) {
                    finish("Участник уже открывает звонок. Попробуйте войти снова.", false);
                    return;
                }
                if (selected != null) session.id = selected;
                joinGroup(session, selected == null);
            });
        });
    }

    private String probe(Session session, String proposal) throws InterruptedException {
        var queue = new ExecutorCompletionService<String>(signaling);
        var pending = new ArrayList<Future<String>>();
        for (String peer : session.peers(network.id())) {
            if (network.callContact(peer) != null)
                pending.add(queue.submit(() -> network.probeGroupCall(peer, session.group(), proposal)));
        }
        long until = now() + 2350;
        try {
            for (int i = 0; i < pending.size(); i++) {
                long time = until - now();
                if (time <= 0) break;
                var ready = queue.poll(time, TimeUnit.MILLISECONDS);
                if (ready == null) break;
                try {
                    String live = ready.get();
                    if (live != null) return live;
                } catch (java.util.concurrent.ExecutionException ignored) { }
            }
            return null;
        } finally {
            for (var task : pending) if (!task.isDone()) task.cancel(true);
        }
    }

    private void joinGroup(Session session, boolean invite) {
        long time = now();
        session.state = State.ACTIVE;
        session.deadline = time + INITIAL_WAIT;
        session.joins = new LanGroupJoinRetry(invite, time);
        network.advertiseGroupCall(session.group(), session.id);
        if (invite) {
            for (String peer : session.peers(network.id()))
                groupRequest(session, peer, LanCallSignal.INVITE);
        } else joinMissing(session, time);
        paint();
    }

    private void joinMissing(Session session, long time) {
        if (!network.listening()) return;
        var joins = session.joins;
        for (String peer : session.room.members) {
            if (peer.equals(network.id()) || network.callContact(peer) == null ||
                    !joins.begin(peer, time, session.links.containsKey(peer), session.declined.contains(peer))) continue;
            groupRequest(session, peer, LanCallSignal.JOIN);
        }
    }

    private void groupRequest(Session session, String peer, int action) {
        dispatch(peer, session.id, session.group(), session.member, null, action, null, 0, result -> {
            if (session != current) return;
            if (action == LanCallSignal.JOIN) session.joins.finished(peer);
            session.joins.report(peer, result);
        });
    }

    private void accept(Session session) {
        if (!foreground || session != current || session.state != State.RINGING || session.permissionPending) return;
        requestMic(session, false, () -> acceptReady(session));
    }

    private void acceptReady(Session session) {
        MobileDiagnostics.note(MobileJournal.Event.CALL_ANSWER);
        if (session.room != null) {
            joinGroup(session, false);
            return;
        }
        session.state = State.ACTIVE;
        var link = session.addLink(session.caller, null, Phase.WAIT_OFFER);
        send(session, session.caller, link, LanCallSignal.ACCEPT, null, 0, true);
        paint();
    }


    private void requestMic(Session session, boolean retry, Runnable proceed) {
        if (!foreground || session.permissionPending) return;
        session.permissionPending = true;
        paint();
        activity.requestCallMedia(Manifest.permission.RECORD_AUDIO, allowed -> {
            if (current != session || closed) return;
            session.permissionPending = false;
            if (!foreground) return;
            if (retry) {
                if (allowed && session.micUnavailable && session.media != null) {
                    // A renewed permission must not make the user audible without unmuting.
                    session.permissionPending = true;
                    session.media.connectMicrophone(true);
                }
            } else {
                session.micUnavailable = session.muted = !allowed;
                proceed.run();
            }
            paint();
        });
    }

    private void receive(LanCallSignal signal) {
        if (closed || (!foreground && !holdsNetwork() && !availableInBackground()) || network.callContact(signal.peer) == null) return;
        var session = current;
        if (signal.action == LanCallSignal.INVITE) {
            invite(session, signal);
            return;
        }
        if (signal.action == LanCallSignal.DIRECT_REJOIN) {
            receiveDirectRejoin(session, signal);
            return;
        }
        if (session == null || !session.matches(signal) ||
                (signal.target != null && !signal.target.equals(session.member))) return;
        var link = session.links.get(signal.peer);
        if (signal.action == LanCallSignal.END) {
            if (session.room == null || session.state == State.RINGING && signal.peer.equals(session.caller))
                finish(session.everConnected ? "Звонок завершён." : "Собеседник завершил вызов.", false);
            else if (session.state == State.ACTIVE) {
                if (signal.member != null) remember(session.retired, signal.peer + "/" + signal.member);
                if (link != null && !Objects.equals(link.member, signal.member)) return;
                session.declined.add(signal.peer);
                session.joins.report(signal.peer, Receipt.ENDED);
                if (link != null) drop(session, link);
                if (session.links.isEmpty() && session.peers(network.id()).stream()
                        .noneMatch(peer -> !session.declined.contains(peer) && network.callContact(peer) != null))
                    finish(session.everConnected ? "Звонок завершён." : session.joins.detail(true, this::name), false);
            }
            paint();
            return;
        }
        if (session.state == State.RINGING) return;
        switch (signal.action) {
            case LanCallSignal.ACCEPT:
                if (session.room == null && session.state == State.DIALING) {
                    session.state = State.ACTIVE;
                    link = session.addLink(signal.peer, null, Phase.OFFERING);
                    offer(session, link, signal.screenAudio);
                }
                break;
            case LanCallSignal.JOIN:
            case LanCallSignal.READY:
                if (session.room != null && session.state == State.ACTIVE) register(session, signal, link);
                break;
            default:
                if (link != null && Objects.equals(link.member, signal.member)) describe(session, signal, link);
                break;
        }
        paint();
    }

    private void invite(Session session, LanCallSignal signal) {
        MobileDiagnostics.note(MobileJournal.Event.INCOMING_CALL);
        if ((!foreground && session == null && !availableInBackground()) || ended.contains(inviteKey(signal.peer, signal.group, signal.session))) return;
        if (session == null) {
            LanGroup room;
            try { room = signal.group == null ? null : network.group(LanGroup.PREFIX + signal.group.replace("-", "")); }
            catch (Exception error) { return; }
            if (signal.group != null && (room == null || room.state != LanGroup.JOINED)) return;
            current = new Session(signal.peer, room, signal.session, State.RINGING);
            feedback = "";
            if (foreground) show();
            else paint();
            schedule();
        } else if (session.matches(signal)) {
            return;
        } else if (session.state == State.DIALING && session.resumingFrom == null && session.room == null && signal.group == null &&
                signal.peer.equals(session.caller)) {
            if (signal.session.compareTo(session.id) < 0) {
                remember(ended, inviteKey(session.caller, null, session.id));
                session.id = signal.session;
                session.state = State.RINGING;
                if (!session.permissionPending) accept(session);
            }
        } else if (!Objects.equals(session.group(), signal.group) || session.room == null) {
            transmit(signal.peer, signal.session, signal.group, signal.group == null ? null : UUID.randomUUID().toString(),
                    signal.member, LanCallSignal.END, null, 0, null);
        }
    }

    private void register(Session session, LanCallSignal signal, Link link) {
        if (signal.member != null && session.retired.contains(signal.peer + "/" + signal.member)) return;
        if (link != null && !Objects.equals(link.member, signal.member)) {
            if (signal.action != LanCallSignal.JOIN || signal.member == null) return;
            if (link.member != null) remember(session.retired, link.peer + "/" + link.member);
            drop(session, link);
            link = null;
        }
        session.declined.remove(signal.peer);
        session.joins.report(signal.peer, Receipt.ANSWERED);
        if (link == null) link = session.addLink(signal.peer, signal.member,
                offersRepair(signal.peer) ? Phase.OFFERING : Phase.WAIT_OFFER);
        link.screenAudio = signal.screenAudio;
        if (signal.action == LanCallSignal.JOIN) ready(session, link);
        else if (link.phase == Phase.OFFERING) offer(session, link, link.screenAudio);
    }

    private void ready(Session session, Link link) {
        if (link.readyInFlight) return;
        link.readyInFlight = true;
        link.retryReadyAt = 0;
        transmit(link.peer, session.id, session.group(), session.member, link.member,
                LanCallSignal.READY, null, 0, accepted -> {
                    if (current != session || session.links.get(link.peer) != link) return;
                    link.readyInFlight = false;
                    if (accepted && link.phase == Phase.OFFERING) offer(session, link, link.screenAudio);
                    else if (!accepted && (link.phase == Phase.OFFERING || link.phase == Phase.WAIT_OFFER))
                        link.retryReadyAt = now() + 1800;
                    paint();
                });
    }

    private void describe(Session session, LanCallSignal signal, Link link) {
        if (signal.action == LanCallSignal.OFFER && link.phase == Phase.WAIT_OFFER) {
            link.screenAudio = signal.screenAudio;
            link.phase = Phase.ANSWERING;
            negotiate(session, link, "answer", signal, 0, signal.screenAudio);
        } else if (signal.action == LanCallSignal.ANSWER && link.phase == Phase.WAIT_ANSWER) {
            link.phase = Phase.CONNECTING;
            negotiate(session, link, "connect", signal, 0, signal.screenAudio);
        } else if (signal.action >= LanCallSignal.REPAIR_REQUEST) repair(session, link, signal);
    }

    private void offer(Session session, Link link, boolean screenAudio) {
        link.screenAudio = screenAudio;
        link.phase = Phase.WAIT_ANSWER;
        negotiate(session, link, "offer", null, 0, screenAudio);
    }

    private void negotiate(Session session, Link link, String kind, LanCallSignal signal, int revision, boolean screenAudio) {
        try {
            if (session.media == null) {
                session.media = new LanCallMedia(activity, (type, data) -> mediaEvent(session, type, data));
                if (!session.micUnavailable) {
                    session.permissionPending = true;
                    session.media.connectMicrophone(session.muted);
                }
            }
            if (signal == null) {
                session.media.negotiate(link.id, kind, null, Collections.emptyList(), revision, screenAudio, levels.levelFor(link.peer));
                return;
            }
            signaling.execute(() -> {
                var addresses = network.verifyCallAddresses(link.peer, signal.address, revision > 0);
                ui.post(() -> {
                    if (current == session && session.links.get(link.peer) == link && link.revision == revision)
                        session.media.negotiate(link.id, kind, signal.description, addresses, revision, screenAudio,
                                levels.levelFor(link.peer));
                });
            });
        } catch (Exception failure) {
            finish("Не удалось открыть модуль звонка Android.", true);
        }
    }

    private void mediaEvent(Session session, String kind, JSONObject data) {
        if (session != current) return;
        if ("speaking".equals(kind)) {
            if (!foreground || sheet == null) return;
            int id = data.optInt("link", -1);
            for (var link : session.links.values()) {
                if (link.id != id) continue;
                boolean active = link.phase == Phase.CONNECTED && !link.remoteMuted && data.optBoolean("active");
                if (link.speaking != active) {
                    link.speaking = active;
                    paintSpeakers(session);
                }
                break;
            }
            return;
        }
        switch (kind) {
            case "camera-error":
                session.camera = false;
                feedback = "Камера недоступна.";
                break;
            case "screen-error":
                stopScreen(session);
                feedback = "Не удалось передать экран.";
                break;
            case "mic-lost":
                session.permissionPending = false;
                session.micUnavailable = session.muted = true;
                break;
            case "mic-ready":
                session.permissionPending = false;
                session.micUnavailable = false;
                if (session.everConnected) startVoiceService(session);
                break;
            case "setup-error":
                finish("Не удалось подключить звук звонка.", true);
                return;
            default:
                int id = data.optInt("link", -1);
                for (var link : session.links.values()) {
                    if (link.id == id) { linkEvent(session, link, kind, data); break; }
                }
                break;
        }
        paint();
    }

    private void linkEvent(Session session, Link link, String kind, JSONObject data) {
        int reported = data.optInt("revision");
        switch (kind) {
            case "offer":
                if (link.phase == Phase.WAIT_ANSWER)
                    send(session, link.peer, link, LanCallSignal.OFFER, data.optString("sdp"), 0, true);
                break;
            case "answer":
                if (link.phase != Phase.ANSWERING) return;
                link.phase = Phase.CONNECTING;
                send(session, link.peer, link, LanCallSignal.ANSWER, data.optString("sdp"), 0, true);
                break;
            case "connected":
                if (reported != link.revision || link.phase == Phase.REPAIRING && link.waitingAnswer) return;
                MobileDiagnostics.note(MobileJournal.Event.CALL_CONNECTED);
                if (!session.everConnected) session.connectedAt = now();
                if (session.joins != null) session.joins.connected(now());
                link.established = session.everConnected = true;
                link.waitingAnswer = false;
                link.phase = Phase.CONNECTED;
                link.recovery = null;
                // Listener refresh is asynchronous. A fresh WebRTC event is more current.
                link.ignoreStaleRoutesUntil = now() + 3200;
                session.resumingFrom = null;
                if (session.room == null) network.advertiseDirectCall(link.peer, session.id);
                startVoiceService(session);
                feedback = "";
                break;
            case "lost":
                if (link.established && reported == link.revision) beginRepair(link);
                break;
            case "repair-offer":
            case "repair-answer":
                if (reported == link.revision)
                    send(session, link.peer, link, "repair-offer".equals(kind) ? LanCallSignal.REPAIR_OFFER :
                            LanCallSignal.REPAIR_ANSWER, data.optString("sdp"), reported, false);
                break;
            case "remote":
                // A restarted share is a new choice, even on the same connection.
                link.cameraKey = feedKey(link.cameraKey, data.optBoolean("camera"));
                link.screenKey = feedKey(link.screenKey, data.optBoolean("screen"));
                link.remoteMuted = data.optBoolean("muted");
                if (link.remoteMuted) link.speaking = false;
                break;
            case "playback-error":
                feedback = "Не удалось воспроизвести звук собеседника.";
                break;
            case "link-error":
                failed(session, link);
                break;
            default: break;
        }
    }


    private void send(Session session, String peer, Link link, int action, String sdp, int revision, boolean required) {
        String id = session.id;
        String target = link == null ? null : link.member;
        var recovery = link == null ? null : link.recovery;
        transmit(peer, id, session.group(), session.member, target, action, sdp, revision, accepted -> {
            if (accepted || current != session || !session.id.equals(id)) return;
            if (recovery != null && recovery == link.recovery && link.revision == revision &&
                    session.links.get(peer) == link && (action == LanCallSignal.REPAIR_REQUEST ||
                    action == LanCallSignal.REPAIR_OFFER && link.waitingAnswer))
                recovery.retrySoon(now());
            if (!required) return;
            if (link == null) {
                if (session.state != State.ACTIVE) finish("Не удалось связаться с собеседником.", true);
            } else if (session.links.get(peer) == link && link.phase != Phase.CONNECTED && link.phase != Phase.REPAIRING)
                failed(session, link);
            paint();
        });
    }

    private void transmit(String peer, String id, String group, String member, String target,
                          int action, String sdp, int revision, Consumer<Boolean> complete) {
        dispatch(peer, id, group, member, target, action, sdp, revision,
                complete == null ? null : result -> complete.accept(result == Receipt.DELIVERED));
    }

    private void dispatch(String peer, String id, String group, String member, String target,
                          int action, String sdp, int revision, Consumer<Receipt> complete) {
        if (closed) return;
        signaling.execute(() -> {
            Receipt sent;
            try { sent = network.sendCall(peer, id, action, sdp, revision, group, member, target); }
            catch (Exception failure) { sent = Receipt.UNREACHABLE; }
            Receipt result = sent;
            if (complete != null) ui.post(() -> { if (!closed) complete.accept(result); });
        });
    }

    private boolean offersRepair(String peer) { return network.id().compareTo(peer) < 0; }

    private void beginRepair(Link link) {
        MobileDiagnostics.note(MobileJournal.Event.CALL_REPAIR, MobileJournal.Status.START);
        if (link.phase == Phase.REPAIRING) return;
        link.phase = Phase.REPAIRING;
        link.speaking = false;
        link.recovery = new LanCallRecovery(now(), offersRepair(link.peer));
        link.deadline = link.recovery.deadline;
    }

    private void repair(Session session, Link link, LanCallSignal signal) {
        if (!link.established) return;
        boolean offerer = offersRepair(link.peer);
        if (signal.action == LanCallSignal.REPAIR_REQUEST && offerer &&
                LanCallRecovery.acceptsRequest(link.revision, signal.revision, link.phase == Phase.REPAIRING)) {
            beginRepair(link);
            if (link.waitingAnswer) link.recovery.retrySoon(now());
        } else if (signal.action == LanCallSignal.REPAIR_OFFER && !offerer && signal.revision > link.revision) {
            beginRepair(link);
            link.revision = signal.revision;
            link.recovery.negotiating(now());
            negotiate(session, link, "repair-answer", signal, link.revision, signal.screenAudio);
        } else if (signal.action == LanCallSignal.REPAIR_ANSWER && offerer && link.phase == Phase.REPAIRING &&
                link.waitingAnswer && signal.revision == link.revision) {
            link.waitingAnswer = false;
            link.recovery.negotiating(now());
            negotiate(session, link, "repair-connect", signal, link.revision, signal.screenAudio);
        }
    }

    private void restartDirect(Session session, Link link) {
        network.clearDirectCall(session.id);
        session.resumingFrom = session.id;
        session.id = UUID.randomUUID().toString();
        session.state = State.DIALING;
        drop(session, link);
        session.deadline = now() + 24000;
        session.nextDirectRetry = now();
    }

    private void receiveDirectRejoin(Session session, LanCallSignal signal) {
        if (session == null || session.room != null || !session.everConnected || !session.caller.equals(signal.peer)) return;
        var link = session.links.get(signal.peer);
        if (signal.session.equals(session.resumingFrom) && signal.member.equals(session.id)) {
            if (link != null && link.phase == Phase.WAIT_OFFER)
                send(session, signal.peer, link, LanCallSignal.ACCEPT, null, 0, false);
            return;
        }
        boolean replacingConnected = signal.session.equals(session.id) && link != null && link.established;
        boolean crossed = session.state == State.DIALING && signal.session.equals(session.resumingFrom) &&
                signal.member.compareTo(session.id) < 0;
        if (!replacingConnected && !crossed) return;
        network.clearDirectCall(session.id);
        session.resumingFrom = signal.session;
        session.id = signal.member;
        session.state = State.ACTIVE;
        if (link != null) drop(session, link);
        var replacement = session.addLink(signal.peer, null, Phase.WAIT_OFFER);
        // A lost ACK does not mean the peer missed ACCEPT. A repeat rejoin can retry it.
        replacement.deadline = now() + 24000;
        send(session, signal.peer, replacement, LanCallSignal.ACCEPT, null, 0, false);
        paint();
    }

    private void schedule() {
        ui.removeCallbacks(tick);
        if (current != null) ui.postDelayed(tick, 1000);
    }

    private void checkCall() {
        var session = current;
        if (session == null) return;
        String problem = network.enabled() ? "" : "На телефоне отключён локальный чат. Включите его в настройках чатов.";
        try {
            if (problem.isEmpty() && session.room != null)
                problem = groupProblem(network.group(session.room.conversation()));
        } catch (Exception failure) { problem = "Не удалось проверить состав группы. Откройте чат заново."; }
        if (!problem.isEmpty() || session.room == null && network.callContact(session.caller) == null) {
            finish(problem.isEmpty() ? "Контакт больше недоступен. Проверьте список контактов." : problem, true);
            return;
        }
        long time = now();
        if (session.links.isEmpty() && time >= session.deadline) {
            String reason = session.joins == null ? "Время ожидания звонка истекло." :
                    !network.listening() ? "Пропало локальное подключение. Проверьте Wi-Fi или VPN на телефоне." :
                    session.joins.detail(true, this::name);
            finish(reason.isEmpty() ? "Никто не подключился. Откройте чат и повторите вызов." : reason, true);
            return;
        }
        if (session.room == null && session.state == State.DIALING && session.resumingFrom != null &&
                time >= session.nextDirectRetry && network.listening()) {
            session.nextDirectRetry = time + 4500;
            transmit(session.caller, session.resumingFrom, null, session.id, null,
                    LanCallSignal.DIRECT_REJOIN, null, 0, null);
        }
        for (var link : new ArrayList<>(session.links.values())) {
            if (session != current) return;
            if (network.callContact(link.peer) == null || (link.phase != Phase.CONNECTED && time >= link.deadline)) {
                failed(session, link);
                continue;
            }
            if (link.retryReadyAt > 0 && link.retryReadyAt <= time && network.listening()) {
                link.retryReadyAt = 0;
                if (link.phase == Phase.OFFERING || link.phase == Phase.WAIT_OFFER) ready(session, link);
            }
            boolean listening = network.listening();
            if (link.phase == Phase.CONNECTED && !listening && time >= link.ignoreStaleRoutesUntil) beginRepair(link);
            if (link.phase != Phase.REPAIRING) continue;
            var step = link.recovery.tick(time, listening, session.room == null && session.resumingFrom == null);
            if (step == LanCallRecovery.Step.REJOIN) {
                restartDirect(session, link);
                break;
            }
            if (step == LanCallRecovery.Step.NEGOTIATE) {
                if (offersRepair(link.peer)) {
                    link.waitingAnswer = true;
                    negotiate(session, link, "repair-offer", null, ++link.revision, true);
                } else send(session, link.peer, link, LanCallSignal.REPAIR_REQUEST, null, link.revision, false);
            }
        }
        if (session == current && session.state == State.ACTIVE && session.joins != null)
            joinMissing(session, time);
        paint();
        schedule();
    }

    private void failed(Session session, Link link) {
        MobileDiagnostics.note(MobileJournal.Event.CALL_MEDIA, MobileJournal.Status.FAILED);
        if (session.room == null)
            finish(link.established ? "Не удалось восстановить звонок." : "Не удалось связаться с собеседником.", true);
        else {
            if (link.established) session.joins.lost(link.peer, now());
            session.joins.report(link.peer, Receipt.MEDIA);
            drop(session, link);
        }
    }

    private void drop(Session session, Link link) {
        session.links.remove(link.peer);
        if (session.media != null) session.media.drop(link.id);
        if (session.links.isEmpty()) session.deadline = now() + INITIAL_WAIT;
    }


    private void stopCamera(Session session) {
        // A permission result or Camera2 release can arrive after this sheet
        // was closed and another one was opened on the same live call.
        session.cameraRequest++;
        session.cameraPending = false;
        if (!session.camera) return;
        session.camera = false;
        if (session.media != null) session.media.camera(false);
    }

    private void toggleCamera(Session session) {
        MobileDiagnostics.note(MobileJournal.Event.CAMERA_TOGGLE);
        if (session.camera) {
            stopCamera(session);
            paint();
            return;
        }
        if (session.cameraPending || !foreground || sheet == null) return;
        var owner = sheet;
        int request = ++session.cameraRequest;
        session.cameraPending = true;
        paint();
        activity.requestCallMedia(Manifest.permission.CAMERA, allowed -> {
            if (session != current || request != session.cameraRequest || !foreground || sheet != owner) return;
            session.cameraPending = false;
            if (!allowed) feedback = "Разрешите доступ к камере в настройках Android.";
            else owner.previewCamera(rear -> {
                if (session != current || request != session.cameraRequest || !foreground || sheet != owner || session.media == null) return;
                session.camera = true;
                session.media.camera(true, rear);
                feedback = "";
                paint();
            });
            paint();
        });
    }

    private void toggleScreen(Session session) {
        MobileDiagnostics.note(MobileJournal.Event.SHARE_TOGGLE);
        if (session.projection != null) { stopScreen(session); return; }
        if (session.screenPrompt || !foreground || session.links.values().stream().noneMatch(link -> link.phase == Phase.CONNECTED)) return;
        session.screenPrompt = true;
        paint();
        boolean soundAvailable = session.links.values().stream().anyMatch(link -> link.phase == Phase.CONNECTED && link.screenAudio);
        activity.requestCallScreen(soundAvailable, (consent, withAudio) -> {
            if (session != current || !session.screenPrompt) return;
            session.screenPrompt = false;
            if (consent != null) {
                session.projection = ScreenProjectionService.start(activity, android.app.Activity.RESULT_OK, consent, withAudio,
                        () -> { if (session == current && session.projection != null && !session.projection.open()) stopScreen(session); });
                if (session.projection == null) feedback = "Захват экрана недоступен.";
                else session.media.share(session.projection);
            }
            if (!foreground && !holdsNetwork()) finish("Звонок завершён.", true);
            paint();
            activity.refreshLocalNetwork();
        });
    }

    private void stopScreen(Session session) {
        var projection = session.projection;
        session.projection = null;
        if (session.media != null) session.media.share(null);
        if (projection != null) projection.stop();
        if (!foreground && !holdsNetwork()) finish("Звонок завершён.", true);
        paint();
        activity.refreshLocalNetwork();
    }

    private static String feedKey(String key, boolean live) {
        return !live ? null : key != null ? key : UUID.randomUUID().toString();
    }

    private LinkedHashMap<String, VideoSourcePicker.Feed> feeds(Session session) {
        var result = new LinkedHashMap<String, VideoSourcePicker.Feed>();
        if (session != null) for (var link : session.links.values()) {
            if (link.phase != Phase.CONNECTED || link.screenKey == null && link.cameraKey == null) continue;
            String name = name(link.peer);
            if (link.screenKey != null) result.put(link.screenKey, new VideoSourcePicker.Feed(link.id, true, name));
            if (link.cameraKey != null) result.put(link.cameraKey, new VideoSourcePicker.Feed(link.id, false, name));
        }
        return result;
    }

    private void closePicker() {
        if (picker != null) picker.dismiss();
        picker = null;
    }

    private void select(Session session, String key) {
        if (current != session || !foreground || sheet == null) return;
        var available = feeds(session);
        if (key == null ? available.values().stream().noneMatch(feed -> !feed.screen) : !available.containsKey(key)) return;
        session.watching = key;
        session.videoHidden = false;
        paint();
    }

    private void chooseSource() {
        var session = current;
        if (session == null || !foreground || picker != null || sheet == null) return;
        var available = feeds(session);
        if (available.isEmpty()) return;
        if (available.size() == 1) {
            select(session, available.keySet().iterator().next());
            return;
        }
        var dialog = new VideoSourcePicker(activity, key -> select(session, key), () -> select(session, null));
        picker = dialog;
        dialog.setOnDismissListener(ignored -> { if (picker == dialog) picker = null; });
        dialog.update(available);
        dialog.show();
    }

    private void watch(Session session) {
        if (session.watching != null || !session.videoHidden && feeds(session).values().stream().anyMatch(feed -> !feed.screen)) {
            session.videoHidden = true;
            session.watching = null;
            paint();
        } else chooseSource();
    }

    private void updateLevels(Session session) {
        var participants = new JSONArray();
        try {
            if (session != null) for (var link : session.links.values()) {
                if (link.established) participants.put(new JSONObject().put("id", link.peer).put("name", name(link.peer)));
            }
        } catch (org.json.JSONException ignored) { }
        levels.setParticipants(participants);
    }

    private String name(String peer) {
        var contact = network.callContact(peer);
        return contact == null ? "Собеседник" : contact.displayName();
    }

    private Runnable alternateAudio(Session call) {
        if (call == null || call.room != null || !call.everConnected || call.permissionPending ||
                call.screenPrompt || call.cameraPending || !foreground) return null;
        var link = call.links.get(call.caller);
        if (link != null && link.phase == Phase.CONNECTED) return null;
        if (call.resumingFrom == null && (link == null || link.phase != Phase.REPAIRING)) return null;
        return activity.networkRedial(call.caller);
    }

    private void show() {
        if (sheet != null) { paint(); return; }
        var dialog = new MobileCallSheet(activity, () -> {
            stopMonitoring();
            levels.dismiss();
            closePicker();
            if (current != null) stopCamera(current);
            if (current != null && current.media != null) {
                current.watching = null;
                current.media.bind(null, null, null, false);
            }
            sheet = null;
            roster = null;
        });
        title = dialog.title;
        caption = dialog.caption;
        status = dialog.status;
        roster = new MobileCallRoster(activity, id -> levels.showPeer(id, this::applyLevels));
        dialog.addDetail(roster);
        redial = activity.button("Перезвонить через Orbit Network", false, view -> {
            if (sheet != dialog || view != redial) return;
            var another = alternateAudio(current);
            if (another == null) { paint(); return; }
            finish("Локальный звонок завершён.", true);
            dialog.dismiss();
            another.run();
        });
        dialog.addDetail(redial);
        primary = activity.button("", true, view -> {
            var call = current;
            if (call == null) return;
            if (call.state == State.RINGING) accept(call);
            else if (call.micUnavailable) requestMic(call, true, null);
            else if (call.media != null) {
                call.muted = !call.muted;
                call.media.mute(call.muted);
                paint();
            }
        });
        camera = activity.button("", false, view -> { if (current != null) toggleCamera(current); });
        watch = activity.button("", false, view -> { if (current != null) watch(current); });
        screen = activity.button("", false, view -> { if (current != null) toggleScreen(current); });
        volume = activity.button("Громкость участников", false, view -> levels.show(this::applyLevels));
        end = activity.button("", false, view -> finish("Звонок завершён.", true));
        minimize = activity.button("Свернуть Orbit", false, view -> {
            var call = current;
            if (call != null && call.voiceService != null && call.voiceService.open())
                activity.moveCallToBackground(() -> current == call && holdsNetwork());
        });
        MobileCallSheet.decorate(activity, camera, "camera");
        MobileCallSheet.decorate(activity, watch, "watch");
        MobileCallSheet.decorate(activity, screen, "screen");
        MobileCallSheet.decorate(activity, volume, "levels");
        MobileCallSheet.decorate(activity, minimize, "minimize");
        choose = activity.button("", false, view -> chooseSource());
        MobileCallSheet.decorate(activity, choose, "watch");
        dialog.addControls(camera, watch, screen, volume, choose, minimize);
        dialog.actions(primary, end);
        sheet = dialog;
        paint();
        dialog.show();
    }

    private void stopMonitoring() {
        if (current == null || current.media == null) return;
        current.media.monitor(false);
        for (var link : current.links.values()) link.speaking = false;
    }

    private void applyLevels() {
        var session = current;
        if (session == null || session.media == null) return;
        for (var link : session.links.values()) session.media.level(link.id, levels.levelFor(link.peer));
        if (sheet != null) paintSpeakers(session);
    }

    private void paintSpeakers(Session call) {
        boolean speaking = false;
        roster.begin();
        if (call != null) for (var link : call.links.values()) {
            int volume = levels.levelFor(link.peer);
            speaking |= link.speaking && volume > 0;
            if (call.room != null) {
                var state = link.phase == Phase.REPAIRING ? MobileCallRoster.State.RECONNECTING :
                        link.phase != Phase.CONNECTED ? MobileCallRoster.State.CONNECTING :
                        link.remoteMuted ? MobileCallRoster.State.MUTED :
                        link.speaking ? MobileCallRoster.State.SPEAKING : MobileCallRoster.State.QUIET;
                roster.member(link.peer, name(link.peer), state, volume);
            }
        }
        roster.end();
        sheet.speaking(speaking);
    }

    private void paintChip() {
        if (chip != null) {
            MobileCallSheet.chip(activity, chip, current != null);
        }
    }

    private void paint() {
        updateIncomingNotice();
        paintChip();
        if (sheet == null) return;
        var call = current;
        State state = call == null ? null : call.state;
        boolean ringing = state == State.RINGING;
        int online = 0;
        boolean recovering = false, remoteMuted = false;
        if (call != null) for (var link : call.links.values()) {
            if (link.phase == Phase.CONNECTED) {
                online++;
                remoteMuted |= link.remoteMuted;
            }
            recovering |= link.phase == Phase.REPAIRING;
        }
        boolean group = call != null && call.room != null;
        boolean media = call != null && call.everConnected;
        var sources = feeds(call);
        if (!foreground || !media) { closePicker(); sheet.closeCameraPreview(); }
        if (picker != null) picker.update(sources);
        var selected = call == null ? null : sources.get(call.watching);
        if (call != null && call.watching != null && selected == null) {
            // Lost the selected stream. Do not silently open another camera.
            call.watching = null;
            call.videoHidden = true;
        }
        var cameras = new ArrayList<VideoSourcePicker.Feed>();
        for (var source : sources.values()) if (!source.screen) cameras.add(source);
        boolean grid = media && !call.videoHidden && selected == null && !cameras.isEmpty();
        boolean viewing = selected != null || grid;
        boolean preview = media && (call.camera || viewing);
        String label = selected != null ? selected.label : !grid ? null : cameras.size() == 1
                ? cameras.get(0).label : "Сетка камер · " + cameras.size();
        MobileCallSheet.setLabel(title, call == null ? "Локальные звонки" : group ? call.room.name : name(call.caller));
        String text = state == null ? "Откройте чат, чтобы позвонить." : ringing ? group ? "Приглашает " + name(call.caller) : "Входящий звонок" :
                online > 0 ? group ? "На связи · " + (online + 1) : remoteMuted ? "На связи · микрофон собеседника выключен" : "На связи" :
                recovering || call.resumingFrom != null ? "Восстанавливаем соединение…" :
                group && call.joins != null && !media && call.joins.joining() ?
                        !network.listening() ? "Ждём сеть для входа в звонок…" :
                        call.joins.retrying() ? "Повторяем подключение…" : "Входим в звонок…" :
                state == State.DIALING || call.links.isEmpty() ? "Ожидаем ответа…" : "Подключаем звонок…";
        MobileCallSheet.setLabel(caption, text);
        redial.setVisibility(alternateAudio(call) == null ? View.GONE : View.VISIBLE);
        sheet.elapsed(media ? (now() - call.connectedAt) / 1000 : -1);
        if (call != null && call.media != null) call.media.monitor(foreground && online > 0);
        paintSpeakers(call);
        String note = feedback;
        if (note.isEmpty() && group && !media && call.joins != null)
            note = call.joins.detail(false, this::name);
        if (media && call.micUnavailable) {
            String mic = call.permissionPending ? "Подключаем микрофон…" :
                    "Вы только слушаете. Проверьте микрофон и доступ к нему в Android.";
            note = note.isEmpty() ? mic : mic + "\n" + note;
        }
        MobileCallSheet.setLabel(status, note);
        status.setVisibility(note.isEmpty() ? View.GONE : View.VISIBLE);
        primary.setVisibility(ringing || media ? View.VISIBLE : View.GONE);
        primary.setEnabled(call != null && !call.permissionPending);
        MobileCallSheet.setLabel(primary, ringing ? group ? "Присоединиться" : "Ответить" :
                media && call.micUnavailable ? "Подключить микрофон" :
                media && call.muted ? "Включить микрофон" : "Выключить микрофон");
        camera.setVisibility(media ? View.VISIBLE : View.GONE);
        camera.setEnabled(media && !call.cameraPending);
        MobileCallSheet.setLabel(camera, media && call.camera ? "Выключить камеру" : "Включить камеру");
        watch.setVisibility(media && !sources.isEmpty() ? View.VISIBLE : View.GONE);
        boolean singleScreen = sources.size() == 1 && cameras.isEmpty();
        MobileCallSheet.setLabel(watch, viewing ? selected != null && selected.screen ? "Скрыть показ" : "Скрыть видео"
                : singleScreen ? "Смотреть показ" : sources.size() == 1 ? "Смотреть камеру" : "Видео · " + sources.size());
        choose.setVisibility(viewing && sources.size() > 1 ? View.VISIBLE : View.GONE);
        MobileCallSheet.setLabel(choose, "Видео · " + sources.size());
        choose.setContentDescription("Видео участников · " + sources.size());
        screen.setVisibility(media ? View.VISIBLE : View.GONE);
        screen.setEnabled(media && !call.screenPrompt && (online > 0 || call.projection != null));
        MobileCallSheet.setLabel(screen, media && call.projection != null ? "Остановить показ" : "Показать экран");
        screen.setContentDescription(media && call.projection != null ? "Остановить показ экрана" : "Показать экран");
        updateLevels(call);
        volume.setVisibility(levels.hasParticipants() ? View.VISIBLE : View.GONE);
        MobileCallSheet.setLabel(volume, "Громкость");
        volume.setContentDescription(group ? "Громкость участников" : "Громкость собеседника");
        end.setVisibility(call != null ? View.VISIBLE : View.GONE);
        boolean dialing = state == State.DIALING && !media;
        MobileCallSheet.setLabel(end, ringing ? "Отклонить" : dialing ? "Отменить вызов" : group ? "Выйти" : "Завершить");
        end.setContentDescription(ringing ? "Отклонить" : dialing ? "Отменить вызов" : group ? "Выйти из звонка" : "Завершить звонок");
        minimize.setVisibility(media && call.voiceService != null && call.voiceService.open() ? View.VISIBLE : View.GONE);
        sheet.source(label, sources.size() > 1 ? this::chooseSource : null);
        sheet.showVideo(preview);
        if (call != null && call.media != null) call.media.bind(preview ? sheet.video : null,
                selected != null && selected.screen ? selected.link : null,
                selected != null && !selected.screen ? selected.link : null, grid);
    }

    private void finish(String message, boolean notify) {
        var session = current;
        if (session == null) return;
        MobileDiagnostics.note(MobileJournal.Event.CALL_ENDED, session.everConnected ?
                MobileJournal.Status.CLOSED : MobileJournal.Status.CANCELLED);
        current = null;
        remember(ended, inviteKey(session.caller, session.group(), session.id));
        ui.removeCallbacks(tick);
        levels.dismiss();
        levels.setParticipants(null);
        if (session.coordinating != null) session.coordinating.cancel(true);
        if (session.room != null) {
            network.clearGroupCall(session.group(), session.id);
            network.clearGroupCall(session.group(), session.originalId);
        } else network.clearDirectCall(session.id);
        if (session.media != null) session.media.close();
        if (session.projection != null) session.projection.stop();
        if (session.voiceService != null) session.voiceService.close();
        if (notify) {
            if (!foreground && network.listening()) {
                endingUntil = now() + 2300;
                ui.postDelayed(activity::refreshLocalNetwork, 2300);
            }
            List<String> peers = session.state == State.RINGING
                    ? Collections.singletonList(session.caller) : session.peers(network.id());
            for (String peer : peers) {
                var link = session.links.get(peer);
                transmit(peer, session.id, session.group(), session.member, link == null ? null : link.member,
                        LanCallSignal.END, null, 0, null);
            }
        }
        feedback = message;
        paint();
        activity.refreshLocalNetwork();
    }

    private static String inviteKey(String peer, String group, String session) {
        return (group == null ? peer : group) + "/" + session;
    }

    private static void remember(LinkedHashSet<String> order, String key) {
        order.add(key);
        if (order.size() > RECENT_LIMIT) order.remove(order.iterator().next());
    }

    private static long now() { return SystemClock.elapsedRealtime(); }

    @Override public void close() {
        leave();
        closed = true;
        network.receiveCalls(null);
        ui.removeCallbacksAndMessages(null);
        coordinating.shutdownNow();
        signaling.shutdownNow();
    }
}
