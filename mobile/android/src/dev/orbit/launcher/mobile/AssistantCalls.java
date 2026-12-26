package dev.orbit.launcher.mobile;

import android.os.Handler;
import android.os.Looper;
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
        videoAllowed = allowVideo;
        screenAllowed = allowScreen;
        screenAudio = allowScreen && allowScreenAudio;
        screenDemand = allowScreen && allowScreenDemand;
        if (sheet != null && (changed || !visible || !allowVideo)) sheet.closeCameraPreview();
        if (changed || !voiceAllowed || !foreground && !backgroundAudio() && !voice.screenFlow()) voice.stop();
        else {
            if (minimized) voice.suspendVideo();
            if (!allowScreen) voice.stopScreen();
        }
        if (changed) {
            link = value;
            generation++;
            reading = acting = denied = false;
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
        denied = false;
        call = ring;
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
            closePicker();
            sheet = null;
            heading = body = notice = primary = end = audio = camera = video = screen = participants = minimize = null;
            volumes.dismiss();
            voice.bindVideo(null);
            if (voice.camera() || voice.viewing() || voice.changingVideo()) voice.setVideo(false, false);
            schedule(2000);
        });
        heading = dialog.title;
        body = dialog.caption;
        notice = dialog.status;
        primary = activity.button("", true, view -> primaryAction());
        end = activity.button("", false, view -> command("call-end", false));
        audio = activity.button("", false, view -> moveAudio());
        participants = activity.button("Громкость", false, view -> volumes.show(voice::refreshVolumes));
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

    private void paint() {
        paintChip();
        boolean showVolumes = voice.connected() && volumes.hasParticipants();
        if (!showVolumes) volumes.dismiss();
        if (sheet == null) return;
        heading.setText(call == null ? selectedName == null ? "Звонки на ПК" : selectedName : call.optString("title"));
        body.setText(call == null
                ? selectedPeer == null ? "Открой чат на телефоне, чтобы позвонить." : "Звук идёт через микрофон и динамики ПК."
                : phase() + "  ·  " + (voice.connected() ? "Звук на телефоне" :
                    call.optBoolean("phoneAudio") ? "Звук на другом телефоне" : "Микрофон и динамики компьютера"));
        String note = acting ? "Передаём команду…" : voice.connecting() ? "Подключаем звук телефона…" : feedback;
        notice.setText(note);
        notice.setVisibility(note.isEmpty() ? View.GONE : View.VISIBLE);

        boolean ringing = "ringing".equals(type());
        boolean mute = call != null && call.optBoolean("canMute");
        boolean idle = call == null && selectedPeer != null;
        primary.setVisibility(ringing || mute || idle ? View.VISIBLE : View.GONE);
        primary.setEnabled(!acting && !denied);
        String micDevice = voice.connected() ? " телефона" : call != null && call.optBoolean("phoneAudio") ? "" : " ПК";
        String primaryLabel = ringing ? "Ответить" : idle ? "Позвонить с ПК" :
                call != null && call.optBoolean("muted") ? "Включить микрофон" : "Выключить микрофон";
        primary.setText(primaryLabel);
        primary.setContentDescription(ringing || idle ? primaryLabel : primaryLabel + micDevice);
        end.setVisibility(call != null && call.has("id") ? View.VISIBLE : View.GONE);
        end.setEnabled(!acting && !denied);
        end.setText(ringing ? "Отклонить" : "Завершить");
        end.setContentDescription(ringing ? "Отклонить" : "Завершить звонок");
        boolean canMove = voiceAllowed && call != null && call.optBoolean("canMoveAudio") && !call.optBoolean("phoneAudio");
        audio.setVisibility(canMove || voice.active() ? View.VISIBLE : View.GONE);
        audio.setEnabled(!acting && !denied);
        audio.setText(voice.active() ? voice.connected() ? "Звук на ПК" : "Отменить перенос" : "Звук на телефоне");
        audio.setContentDescription(voice.connected() ? "Вернуть звук на ПК" : audio.getText());
        participants.setVisibility(showVolumes ? View.VISIBLE : View.GONE);
        if (!voice.canUseVideo()) sheet.closeCameraPreview();
        camera.setVisibility(voice.canUseVideo() ? View.VISIBLE : View.GONE);
        camera.setText(voice.camera() ? "Выключить камеру" : "Включить камеру");
        camera.setContentDescription(voice.camera() ? "Выключить камеру телефона" : "Включить камеру телефона");
        camera.setEnabled(!voice.changingVideo());
        video.setVisibility(voice.canUseVideo() ? View.VISIBLE : View.GONE);
        var options = voice.sources();
        if (!foreground || options == null) closePicker();
        if (picker != null) picker.update(options);
        video.setText(voice.viewing() ? "Скрыть видео" : options == null || options.isEmpty()
                ? "Видео участников" : "Видео · " + options.size());
        video.setContentDescription(!voice.viewing() && options != null && !options.isEmpty()
                ? "Видео участников · " + options.size() : video.getText());
        sheet.source(voice.watching(), options != null && options.size() > 1 ? this::chooseSource : null);
        video.setEnabled(!voice.changingVideo());
        boolean preview = voice.camera() || voice.viewing();
        sheet.showVideo(preview);
        voice.bindVideo(preview ? sheet.video : null);
        screen.setVisibility(voice.canShareScreen() || voice.screenFlow() ? View.VISIBLE : View.GONE);
        screen.setText(voice.sharingScreen() ? "Остановить показ" : "Показать экран");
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
        if (sheet == null || !foreground || options == null || picker != null || voice.changingVideo()) return;
        var dialog = new VideoSourcePicker(activity, id -> {
            if (sheet != null && foreground) voice.selectSource(id);
        });
        picker = dialog;
        dialog.setOnDismissListener(ignored -> { if (picker == dialog) picker = null; });
        dialog.update(options);
        dialog.show();
    }

    private void toggleScreen() {
        if (voice.screenFlow()) { voice.stopScreen(); return; }
        if (foreground && voice.canShareScreen()) voice.requestScreen();
    }

    private void toggleCamera() {
        if (!voice.canUseVideo()) return;
        if (voice.camera()) { voice.setVideo(false, voice.viewing()); return; }
        String currentCall = voice.callId();
        activity.requestCallMedia(android.Manifest.permission.CAMERA, allowed -> {
            if (closed || !foreground || sheet == null || !currentCall.equals(voice.callId()) || !voice.canUseVideo()) return;
            if (allowed) sheet.previewCamera(rear -> {
                if (closed || !foreground || sheet == null || !currentCall.equals(voice.callId()) || !voice.canUseVideo()) return;
                feedback = "";
                voice.startCamera(rear);
            });
            else { feedback = "Разреши Orbit доступ к камере телефона."; paint(); }
        });
    }

    private void moveAudio() {
        if (voice.active()) { voice.stop(); return; }
        if (!foreground || link == null || call == null || !voiceAllowed || !call.optBoolean("canMoveAudio")) return;
        final String id = call.optString("id", "");
        if (id.isEmpty()) return;
        final OrbitLink target = link;
        activity.requestCallMedia(android.Manifest.permission.RECORD_AUDIO, allowed -> {
            if (closed || !foreground || target != link || !voiceAllowed || call == null ||
                    !call.optBoolean("canMoveAudio") || !id.equals(call.optString("id"))) return;
            if (allowed) {
                audioService = CallAudioService.start(activity, CallAudioService.Mode.ASSISTANT, call.optString("title", "Звонок на ПК"), requested -> {
                    audioService = null;
                    if (requested || !foreground && !voice.screenFlow()) voice.stop();
                    if (!requested) feedback = "Фоновый звук недоступен.";
                    mediaChanged();
                });
                feedback = backgroundAudio() ? "" : "Фоновый звук недоступен.";
                voice.start(link, id, videoAllowed, screenAllowed, screenAudio, screenDemand);
            } else {
                feedback = "Разреши Orbit доступ к микрофону телефона.";
                paint();
            }
        });
    }

    private void updateVoice() {
        volumes.setParticipants(call == null ? null : call.optJSONArray("participants"));
        if (call == null) voice.stop();
        else voice.setCall(call.optString("id"), call.optBoolean("muted"));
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
        if (call == null) command("call-start", false);
        else if ("ringing".equals(type())) command("call-answer", false);
        else if (call.optBoolean("canMute")) command("call-mute", !call.optBoolean("muted"));
    }

    private void command(String kind, boolean muted) {
        if (!foreground || link == null || acting || denied) return;
        String id = call == null ? null : call.optString("id", null);
        if ("call-start".equals(kind) ? selectedPeer == null : id == null) return;
        final OrbitLink target = link;
        final int revision = generation;
        final String peer = "call-start".equals(kind) ? selectedPeer : null;
        acting = true;
        feedback = "";
        paint();
        io.execute(() -> {
            try {
                JSONObject result = target.callControl(kind, id, peer, muted);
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
        reading = true;
        io.execute(() -> {
            JSONObject result;
            try { result = target.callStatus(); }
            catch (Exception failure) { result = null; }
            final JSONObject response = result;
            ui.post(() -> {
                if (closed || revision != generation) return;
                reading = false;
                if (!acting) {
                    if (response == null) {
                        call = null;
                        feedback = "Нет связи с компьютером.";
                    } else if ("denied".equals(response.optString("state"))) {
                        deny();
                    } else if ("call".equals(response.optString("state"))) {
                        call = response.optJSONObject("call");
                        updateVoice();
                        if ("Нет связи с компьютером.".equals(feedback)) feedback = "";
                    }
                    paint();
                }
                schedule(response == null ? 5000 : foreground && sheet != null ? 1250 : 3500);
            });
        });
    }

    private void deny() {
        voice.stop();
        call = null;
        denied = true;
        feedback = "Разреши управление звонками в настройках телефона на ПК.";
    }

}
