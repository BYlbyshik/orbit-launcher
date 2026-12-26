package dev.orbit.launcher.mobile;

import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.View;
import android.widget.TextView;

import org.json.JSONObject;

import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

final class AssistantCalls {
    private final MainActivity activity;
    private final AssistantVoice voice;
    private final CallParticipantVolumes volumes;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService io = Executors.newSingleThreadExecutor();
    private final Runnable poll = this::refresh;
    private OrbitLink link;
    private CallAudioService.Lease audioService;
    private JSONObject call;
    private TextView chip, heading, body, notice, primary, end, audio, camera, video, screen, participants, minimize;
    private MobileCallSheet sheet;
    private VideoSourcePicker picker;
    private String selectedPeer, selectedName;
    private String feedback = "";
    private boolean controlLost;
    private String displayedActions;
    private String speaker;
    private MobileCallRoster roster;
    private int speakerEpoch;
    private final Runnable expireSpeaker = () -> { clearSpeaker(); paintCaption(); };
    private int generation;
    private boolean foreground, reading, acting, denied, closed, voiceAllowed, videoAllowed, screenAllowed, screenAudio, screenDemand;

    AssistantCalls(MainActivity activity) {
        this.activity = activity;
        volumes = new CallParticipantVolumes(activity);
        voice = new AssistantVoice(activity, this::mediaChanged, text -> { feedback = text; mediaChanged(); }, volumes);
    }

    void configure(OrbitLink value, boolean visible, boolean allowVoice, boolean allowVideo, boolean allowScreen, boolean allowScreenAudio, boolean allowScreenDemand) {
        if (closed) return;
        boolean changed = value != link;
        boolean resumed = !foreground && visible;
        boolean minimized = foreground && !visible;
        foreground = visible;
        voiceAllowed = allowVoice;
        if (changed || !foreground || !allowVoice) {
            clearSpeaker();
            paintCaption();
        }
        videoAllowed = allowVideo;
        screenAllowed = allowScreen;
        screenAudio = allowScreen && allowScreenAudio;
        screenDemand = allowScreen && allowScreenDemand;
        if (sheet != null && (changed || !visible || !allowVideo)) sheet.closeCameraPreview();
        if (changed || !voiceAllowed || !foreground && !backgroundAudio() && !voice.screenFlow()) voice.stop();
        else {
            if (minimized || !allowVideo) voice.suspendVideo();
            if (!allowScreen) voice.stopScreen();
        }
        if (changed) {
            link = value;
            generation++;
            reading = acting = denied = controlLost = false;
            call = null;
            feedback = "";
            if (sheet != null) sheet.dismiss();
        }
        if ((!foreground && !backgroundAudio()) || link == null) ui.removeCallbacks(poll);
        else if (changed || resumed) schedule(0);
    }

    private void mediaChanged() {
        if (!voice.active() && audioService != null) {
            audioService.close();
            audioService = null;
        }
        if (!foreground && !backgroundAudio() && voice.active() && !voice.screenFlow()) voice.stop();
        paint();
    }

    private boolean backgroundAudio() { return audioService != null && audioService.open(); }

    void permissionRefreshed() {
        if (!denied) return;
        denied = false;
        feedback = "";
        schedule(0);
    }

    void close() {
        closed = true;
        clearSpeaker();
        link = null;
        chip = null;
        if (sheet != null) sheet.dismiss();
        ui.removeCallbacksAndMessages(null);
        io.shutdownNow();
        voice.close();
    }

    TextView button(String peer, String name) {
        chip = activity.button("", false, view -> show(peer, name));
        paintChip();
        return chip;
    }

    void openIncoming(JSONObject ring, boolean answer) {
        if (!foreground || link == null || ring == null) return;
        clearSpeaker();
        denied = false;
        call = ring;
        controlLost = false;
        show(null, null);
        if (answer) command("call-answer", false);
        else paint();
    }

    void openActive() {
        if (foreground && voice.active()) show(null, null);
    }

    void resize() {
        if (sheet != null) sheet.resize();
    }

    private void paintChip() {
        if (chip == null) return;
        boolean active = call != null;
        MobileCallSheet.chip(activity, chip, active);
        chip.setContentDescription(voice.sharingScreen() ? "Orbit показывает экран" :
                active ? phase() + " · " + call.optString("title") : "Управление звонками");
    }

    private void show(String peer, String name) {
        if (sheet != null || link == null) return;
        selectedPeer = peer;
        selectedName = name;
        if (!denied) feedback = "";
        var dialog = new MobileCallSheet(activity, () -> {
            clearSpeaker();
            closePicker();
            sheet = null;
            roster = null;
            heading = body = notice = primary = end = audio = camera = video = screen = participants = minimize = null;
            volumes.dismiss();
            voice.bindVideo(null);
            if (voice.camera() || voice.viewing() || voice.changingVideo()) voice.setVideo(false, false);
            schedule(2000);
        });
        heading = dialog.title;
        body = dialog.caption;
        notice = dialog.status;
        roster = new MobileCallRoster(activity, id -> {
            if (!reconnecting() && voice.connected()) volumes.showPeer(id, this::applyLevels);
        });
        dialog.addDetail(roster);
        primary = activity.button("", true, view -> primaryAction());
        end = activity.button("", false, view -> command("ringing".equals(type()) ? "call-decline" : "call-end", false));
        audio = activity.button("", false, view -> moveAudio());
        participants = activity.button("Громкость", false, view -> volumes.show(this::applyLevels));
        participants.setContentDescription("Громкость участников");
        camera = activity.button("", false, view -> toggleCamera());
        video = activity.button("", false, view -> {
            if (voice.viewing()) voice.setVideo(voice.camera(), false);
            else if (voice.sources() != null) chooseSource();
            else voice.setVideo(voice.camera(), true);
        });
        screen = activity.button("", false, view -> toggleScreen());
        minimize = activity.button("Свернуть Orbit", false, view -> activity.moveCallToBackground(this::backgroundAudio));
        MobileCallSheet.decorate(activity, audio, "audio");
        MobileCallSheet.decorate(activity, participants, "levels");
        MobileCallSheet.decorate(activity, camera, "camera");
        MobileCallSheet.decorate(activity, video, "watch");
        MobileCallSheet.decorate(activity, screen, "screen");
        MobileCallSheet.decorate(activity, minimize, "minimize");
        dialog.addControls(audio, participants, camera, video, screen, minimize);
        dialog.actions(primary, end);
        sheet = dialog;
        paint();
        dialog.show();
        schedule(0);
    }

    // Keep an active media bridge accessible even if the status request timed out.
    private boolean reconnecting() { return controlLost || voice.interrupted(); }

    private void lostContact() {
        if (controlLost) return;
        controlLost = true;
        voice.suspendVideo();
        voice.stopScreen();
    }

    private void refreshActions(boolean offline) {
        String next = (call == null ? "" : call.optString("id") + "/" + "ringing".equals(type()) + "/" +
                call.optBoolean("muted") + "/" + call.optBoolean("canMute") + "/" +
                call.optBoolean("phoneAudio") + "/" + call.optString("audioRevision")) +
                "/" + offline + "/" + voice.active() + "/" + voice.connected();
        if (next.equals(displayedActions)) return;
        displayedActions = next;
        // A queued tap must never act on the replacement call or a different microphone.
        for (var button : new TextView[] { primary, end, audio }) {
            button.cancelPendingInputEvents();
            button.setPressed(false);
        }
    }

    private boolean canShowSpeaker() {
        return !closed && !denied && !acting && foreground && sheet != null && voiceAllowed && !reconnecting()
                && "connected".equals(type()) && (!voice.active() || voice.connected())
                && call.optBoolean("phoneAudio") == voice.connected();
    }

    private void clearSpeaker() {
        speakerEpoch++;
        speaker = null;
        ui.removeCallbacks(expireSpeaker);
    }

    private void applyLevels() {
        voice.refreshVolumes();
        paintCaption();
    }

    private void paintCaption() {
        if (body == null) return;
        boolean live = voiceAllowed && "connected".equals(type()) && !reconnecting();
        boolean speaking = speaker != null && canShowSpeaker();
        roster.begin();
        var members = volumes.members();
        if (live && voice.connected() && members.size() > 1) {
            // The desktop reports a label. Identical names must never light up the wrong card.
            boolean unique = speaking && java.util.Collections.frequency(members.values(), speaker) == 1;
            for (var member : members.entrySet()) {
                var state = unique && speaker.equals(member.getValue()) ?
                        MobileCallRoster.State.SPEAKING : MobileCallRoster.State.QUIET;
                roster.member(member.getKey(), member.getValue(), state, volumes.levelFor(member.getKey()));
            }
        }
        roster.end();
        int color = activity.themeColor(speaking ? MainActivity.MINT : MainActivity.MUTED);
        if (body.getCurrentTextColor() != color) body.setTextColor(color);
        // Keep the audio route on its own line so the buttons stay still when the speaker changes.
        String label = speaking ? "Говорит · " + speaker : phase();
        if (speaking && body.getWidth() > 0) label = android.text.TextUtils.ellipsize(
                label, body.getPaint(), body.getWidth(), android.text.TextUtils.TruncateAt.END).toString();
        MobileCallSheet.setLabel(body, reconnecting() ? "Восстанавливаем связь с ПК…" : call == null
                ? selectedPeer == null ? "Открой чат на телефоне, чтобы позвонить." : "Звук идёт через микрофон и динамики ПК."
                : call.optBoolean("searching") ? "Ищем собеседника…" :
                label + (live ? "\n" : "  ·  ") + (voice.connected() ? "Звук на телефоне" :
                    call.optBoolean("phoneAudio") ? "Звук на другом телефоне" : "Микрофон и динамики компьютера"));
    }

    private void paint() {
        paintChip();
        boolean showVolumes = !reconnecting() && voice.connected() && volumes.hasParticipants();
        if (!showVolumes) volumes.dismiss();
        if (sheet == null) return;
        boolean offline = reconnecting();
        refreshActions(offline);
        MobileCallSheet.setLabel(heading, call == null ? selectedName == null ? "Звонки на ПК" : selectedName : call.optString("title"));
        if (!canShowSpeaker()) clearSpeaker();
        paintCaption();

        String note = offline ? voice.connected() ?
                (voice.microphoneOpen() ? "Микрофон телефона включён" : "Микрофон телефона выключен")
                : "Orbit повторит попытку автоматически."
                : acting ? "Передаём команду…" : voice.connecting() ? "Подключаем звук телефона…" : feedback;
        if (note.isEmpty() && call != null && call.optBoolean("direct") && "ringing".equals(type()))
            note = "Для ответа подтвердите звонок в окне Orbit на компьютере.";
        if (note.isEmpty() && call != null && call.optBoolean("direct") && voice.canShareScreen())
            note = voice.sharingScreen() ? "Собеседник видит экран и слышит только микрофон."
                    : "При показе экран заменит камеру. Звук идёт с микрофона.";
        MobileCallSheet.setLabel(notice, note);
        notice.setVisibility(note.isEmpty() ? View.GONE : View.VISIBLE);

        boolean ringing = "ringing".equals(type());
        boolean mute = canControlMicrophone();
        boolean idle = call == null && selectedPeer != null;
        primary.setVisibility(controlLost || !offline && (ringing || mute || idle) ? View.VISIBLE : View.GONE);
        boolean moving = voice.active() && (!voice.connected() || call == null || !call.optBoolean("phoneAudio"));
        primary.setEnabled(!acting && !denied && (offline ? !reading : !moving));
        primary.setAlpha(primary.isEnabled() ? 1f : .45f);
        String micDevice = voice.connected() ? " телефона" : call != null && call.optBoolean("phoneAudio") ? "" : " ПК";
        String primaryLabel = offline ? "Повторить" : ringing ?
                (call.optBoolean("direct") ? "Открыть на ПК" : "Ответить") : idle ? "Позвонить с ПК" :
                call != null && call.optBoolean("muted") ? "Включить микрофон" : "Выключить микрофон";
        MobileCallSheet.setLabel(primary, primaryLabel);
        primary.setContentDescription(offline || ringing || idle ? primaryLabel : primaryLabel + micDevice);
        end.setVisibility(call != null && call.has("id") ? View.VISIBLE : View.GONE);
        end.setEnabled(!offline && !acting && !denied);
        end.setAlpha(end.isEnabled() ? 1f : .4f);
        boolean searching = call != null && call.optBoolean("searching");
        MobileCallSheet.setLabel(end, ringing ? "Отклонить" : searching ? "Отменить вызов" : "Завершить");
        end.setContentDescription(ringing ? "Отклонить" : searching ? "Отменить вызов" : "Завершить звонок");
        boolean canMove = voiceAllowed && call != null && call.optBoolean("canMoveAudio") && !call.optBoolean("phoneAudio");
        audio.setVisibility(!offline && canMove || voice.active() ? View.VISIBLE : View.GONE);
        audio.setEnabled(voice.active() || !offline && !acting && !denied);
        MobileCallSheet.setLabel(audio, offline ? "Отключить звук телефона" :
                voice.active() ? voice.connected() ? "Звук на ПК" : "Отменить перенос" : "Звук на телефоне");
        audio.setContentDescription(!offline && voice.connected() ? "Вернуть звук на ПК" : audio.getText());
        participants.setVisibility(showVolumes ? View.VISIBLE : View.GONE);
        if (offline || !voice.canUseVideo()) sheet.closeCameraPreview();
        camera.setVisibility(!offline && voice.canUseVideo() ? View.VISIBLE : View.GONE);
        MobileCallSheet.setLabel(camera, voice.camera() ? "Выключить камеру" : "Включить камеру");
        camera.setContentDescription(voice.camera() ? "Выключить камеру телефона" : "Включить камеру телефона");
        camera.setEnabled(!voice.changingVideo());
        video.setVisibility(!offline && voice.canUseVideo() ? View.VISIBLE : View.GONE);
        var options = voice.sources();
        if (offline || !foreground || options == null) closePicker();
        if (picker != null) picker.update(options);
        MobileCallSheet.setLabel(video, voice.viewing() ? "Скрыть видео" : options == null || options.isEmpty()
                ? "Видео участников" : "Видео · " + options.size());
        video.setContentDescription(!voice.viewing() && options != null && !options.isEmpty()
                ? "Видео участников · " + options.size() : video.getText());
        sheet.source(voice.watching(), options != null && options.size() > 1 ? this::chooseSource : null);
        video.setEnabled(!voice.changingVideo());
        boolean preview = voice.camera() || voice.viewing();
        sheet.showVideo(preview);
        voice.bindVideo(preview ? sheet.video : null);
        screen.setVisibility(!offline && voice.canShareScreen() || voice.screenFlow() ? View.VISIBLE : View.GONE);
        MobileCallSheet.setLabel(screen, voice.sharingScreen() ? "Остановить показ" : "Показать экран");
        screen.setContentDescription(voice.sharingScreen() ? "Остановить показ экрана" : "Показать экран телефона");
        screen.setEnabled(!voice.requestingScreen() && (!voice.changingVideo() || voice.sharingScreen()));
        minimize.setVisibility(backgroundAudio() && voice.connected() ? View.VISIBLE : View.GONE);
    }

    private void closePicker() {
        if (picker != null) picker.dismiss();
        picker = null;
    }

    private void chooseSource() {
        var options = voice.sources();
        if (sheet == null || reconnecting() || !foreground || options == null || picker != null || voice.changingVideo()) return;
        var dialog = new VideoSourcePicker(activity, id -> {
            if (sheet != null && foreground && !reconnecting()) voice.selectSource(id);
        });
        picker = dialog;
        dialog.setOnDismissListener(ignored -> { if (picker == dialog) picker = null; });
        dialog.update(options);
        dialog.show();
    }

    private void toggleScreen() {
        if (voice.screenFlow()) { voice.stopScreen(); return; }
        if (foreground && !reconnecting() && voice.canShareScreen()) voice.requestScreen();
    }

    private void toggleCamera() {
        if (!voice.canUseVideo() || reconnecting()) return;
        if (voice.camera()) { voice.setVideo(false, voice.viewing()); return; }
        var currentSheet = sheet;
        String bridge = voice.bridgeId();
        activity.requestCallMedia(android.Manifest.permission.CAMERA, allowed -> {
            if (closed || !foreground || sheet == null || sheet != currentSheet || reconnecting() ||
                    !videoAllowed || !bridge.equals(voice.bridgeId()) || !voice.canUseVideo()) return;
            if (allowed) sheet.previewCamera(rear -> {
                if (closed || !foreground || sheet != currentSheet || reconnecting() ||
                        !videoAllowed || !bridge.equals(voice.bridgeId()) || !voice.canUseVideo()) return;
                feedback = "";
                voice.startCamera(rear);
            });
            else { feedback = "Разреши Orbit доступ к камере телефона."; paint(); }
        });
    }

    private void moveAudio() {
        if (voice.active()) { voice.stop(); return; }
        if (reconnecting() || !foreground || link == null || call == null || !voiceAllowed || !call.optBoolean("canMoveAudio")) return;
        final String id = call.optString("id", "");
        final String revision = call.optString("audioRevision");
        if (id.isEmpty()) return;
        final OrbitLink target = link;
        activity.requestCallMedia(android.Manifest.permission.RECORD_AUDIO, allowed -> {
            if (closed || !foreground || target != link || !voiceAllowed || call == null || reconnecting() ||
                    voice.active() || call.optBoolean("phoneAudio") || !revision.equals(call.optString("audioRevision")) ||
                    !call.optBoolean("canMoveAudio") || !id.equals(call.optString("id"))) return;
            if (allowed) {
                audioService = CallAudioService.start(activity, CallAudioService.Mode.ASSISTANT, call.optString("title", "Звонок на ПК"), requested -> {
                    audioService = null;
                    if (requested || !foreground && !voice.screenFlow()) voice.stop();
                    if (!requested) feedback = "Фоновый звук недоступен.";
                    mediaChanged();
                });
                feedback = backgroundAudio() ? "" : "Фоновый звук недоступен.";
                // Direct C1 carries one voice stream. Never offer Android playback capture on this path.
                voice.start(link, id, videoAllowed, screenAllowed, screenAudio && !call.optBoolean("direct"), screenDemand);
            } else {
                feedback = "Разреши Orbit доступ к микрофону телефона.";
                paint();
            }
        });
    }

    private boolean canControlMicrophone() {
        // Older PCs advertised canMute to every phone linked to this call.
        return call != null && call.optBoolean("canMute") &&
                (call.optBoolean("phoneAudio") ? voice.connected() && voiceAllowed : !voice.active());
    }

    private void updateVoice() {
        volumes.setParticipants(call == null ? null : call.optJSONArray("participants"));
        if (call == null) voice.stop();
        else voice.setCall(call.optString("id"), !call.optBoolean("phoneAudio") ||
                !canControlMicrophone() || call.optBoolean("muted", true));
    }

    private String type() { return call == null ? "" : call.optString("phase"); }

    private String phase() {
        switch (type()) {
            case "ringing": return "Входящий звонок";
            case "connected": return "В разговоре";
            case "reconnecting": return "Восстанавливаем связь";
            default: return "Подключаем звонок";
        }
    }

    private void primaryAction() {
        if (reconnecting()) { schedule(0); return; }
        if (call == null) command("call-start", false);
        else if ("ringing".equals(type())) command("call-answer", false);
        else if (canControlMicrophone()) command("call-mute", !call.optBoolean("muted"));
    }

    private void command(String kind, boolean muted) {
        if (!foreground || link == null || acting || denied || reconnecting()) return;
        String id = call == null ? null : call.optString("id", null);
        if ("call-start".equals(kind) ? selectedPeer == null : id == null) return;
        final OrbitLink target = link;
        final int revision = generation;
        final String peer = "call-start".equals(kind) ? selectedPeer : null;
        final String audioRevision = call == null ? null : call.optString("audioRevision", null);
        acting = true;
        feedback = "";
        paint();
        io.execute(() -> {
            try {
                JSONObject result = target.callControl(kind, id, peer, muted, audioRevision);
                ui.post(() -> {
                    if (closed || revision != generation) return;
                    acting = false;
                    String state = result.optString("state");
                    switch (state) {
                        case "accepted":
                            call = result.optJSONObject("call");
                            break;
                        case "changed":
                            call = result.optJSONObject("call");
                            feedback = "Звонок уже изменился.";
                            break;
                        case "denied":
                            deny();
                            break;
                        case "offline":
                            feedback = "Включи сеть в чатах на ПК.";
                            break;
                        case "busy":
                            if (result.has("call")) call = result.optJSONObject("call");
                            feedback = "На ПК уже обрабатывается звонок.";
                            break;
                        case "duplicate":
                            break;
                        default:
                            feedback = "Действие сейчас недоступно.";
                    }
                    updateVoice();
                    paint();
                    schedule(250);
                });
            } catch (Exception failure) {
                ui.post(() -> {
                    if (closed || revision != generation) return;
                    acting = false;
                    feedback = MainActivity.networkMessage(failure);
                    lostContact();
                    paint();
                    schedule(1000);
                });
            }
        });
    }

    private void schedule(long delay) {
        ui.removeCallbacks(poll);
        if (!closed && (foreground || backgroundAudio()) && link != null && !denied) ui.postDelayed(poll, delay);
    }

    private void refresh() {
        if (closed || link == null || reading || acting || (!foreground && !backgroundAudio())) return;
        final OrbitLink target = link;
        final int revision = generation;
        // Only a visible sheet opts in. A late reply cannot repopulate a closed or replaced sheet.
        final int epoch = speakerEpoch;
        final String id = canShowSpeaker() ? call.optString("id", null) : null;
        final String audioRevision = id == null ? null : call.optString("audioRevision", null);
        final long sent = SystemClock.elapsedRealtime();
        reading = true;
        io.execute(() -> {
            JSONObject result;
            try { result = target.callStatus(id, audioRevision); }
            catch (Exception failure) { result = null; }
            final JSONObject response = result;
            ui.post(() -> {
                if (closed || revision != generation) return;
                reading = false;
                if (!acting) {
                    if (response != null && "denied".equals(response.optString("state"))) {
                        deny();
                    } else if (response != null && "call".equals(response.optString("state"))) {
                        if (controlLost) feedback = "";
                        controlLost = false;
                        call = response.optJSONObject("call");
                        Object name = call == null ? null : call.remove("speaker");
                        boolean fresh = epoch == speakerEpoch && audioRevision != null && canShowSpeaker()
                                && id.equals(call.optString("id")) && audioRevision.equals(call.optString("audioRevision"));
                        clearSpeaker();
                        long remaining = 2250 - (SystemClock.elapsedRealtime() - sent);
                        if (fresh && remaining > 0 && name instanceof String && !((String) name).trim().isEmpty()) {
                            speaker = (String) name;
                            ui.postDelayed(expireSpeaker, remaining);
                        }
                        updateVoice();
                    } else lostContact();
                    paint();
                }
                schedule(controlLost ? voice.active() ? 1200 : 5000 : foreground && sheet != null ? 1250 : 3500);
            });
        });
    }

    private void deny() {
        controlLost = false;
        voice.stop();
        call = null;
        denied = true;
        feedback = "Разреши управление звонками в настройках телефона на ПК.";
    }

}
