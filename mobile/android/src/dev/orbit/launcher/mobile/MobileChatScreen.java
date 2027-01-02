package dev.orbit.launcher.mobile;

import android.content.ClipboardManager;
import android.graphics.Bitmap;
import android.net.Uri;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.LruCache;
import android.text.Editable;
import android.text.InputFilter;
import android.text.InputType;
import android.text.TextUtils;
import android.text.TextWatcher;
import android.view.Gravity;
import android.view.KeyEvent;
import android.view.View;
import android.view.ViewGroup;
import android.widget.AbsListView;
import android.widget.BaseAdapter;
import android.widget.EditText;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ListView;
import android.widget.ProgressBar;
import android.widget.TextView;

import org.json.JSONArray;
import org.json.JSONObject;

import dev.orbit.launcher.mobile.LanAttachment.Kind;

import java.io.IOException;
import java.util.ArrayList;
import java.util.Date;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;

import java.util.concurrent.Callable;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.function.Consumer;

final class MobileChatScreen {
    private static final int PAGE_SIZE = 16;
    private final MainActivity activity;
    private final Runnable leave;
    private final Runnable denied;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService reads = Executors.newSingleThreadExecutor();
    private final ExecutorService textWrites = Executors.newSingleThreadExecutor();
    private final ExecutorService mediaWrites = Executors.newSingleThreadExecutor();
    private ChatSendQueue<ChatSubmission> outbox = new ChatSendQueue<>();
    private final AssistantOutbox journal;
    private boolean restoring, chatVerified;
    private final ExecutorService writes = Executors.newSingleThreadExecutor();
    private final ExecutorService mediaReads = Executors.newSingleThreadExecutor();
    private final LruCache<String, Bitmap> inlinePhotos = new LruCache<String, Bitmap>(8 * 1024 * 1024) {
        @Override protected int sizeOf(String key, Bitmap bitmap) { return bitmap.getByteCount(); }
    };
    private final HashMap<String, Object> photoRequests = new HashMap<>();
    private final LruCache<String, Integer> photoFailures = new LruCache<>(96);
    private final ArrayList<JSONObject> conversations = new ArrayList<>();
    private final ArrayList<JSONObject> history = new ArrayList<>();
    private final HashMap<String, Draft> drafts = new HashMap<>();
    private final HashSet<String> acknowledged = new HashSet<>();
    private ChatBackend link;
    private final LanMessenger standalone;
    private final LanChatOptions localOptions;
    private McpScreen mcp;
    private final ChatVoicePlayer voicePlayer;
    private ChatVoiceRecording recording;
    private CallCameraPicker photoCamera;
    private boolean microphonePending;
    private int voicePlaybackGeneration;
    private String voicePlaybackKey;
    private TextView networkState, chatTitle;
    private LinearLayout contactActions;
    private java.text.DateFormat timeFormat;
    private LinearLayout groupInvite;
    private final MobileGroupRoster roster = new MobileGroupRoster();
    private ThreadPoolExecutor rosterReads;
    private LinearLayout callBanner;
    private TextView callCount, callNames;
    private JSONObject conversation;
    private boolean active, closed, polling, marking, preparingAttachment, photoAction, moreChats, moreHistory;
    private int viewGeneration, linkGeneration, historyMutation;
    private long historyRevision = -1;
    private boolean deleting;
    private int chatPages = 1;
    private String latestPage = "", chatPage = "", notice = "", attachmentNotice = "";
    private TextView status, send, attach, removePhoto, pendingBar;
    private TextView recordVoice, voiceLabel, voicePlay, voiceRemove;
    private LinearLayout voiceTray;
    private ProgressBar voiceMeter;
    private LinearLayout photoTray;
    private ImageView photoThumbnail;
    private EditText input;
    private ListView list;
    private Rows adapter;

    private static final class Draft {
        String text = "";
        void discard() { if (file != null) file.discard(); }
        ChatPhotoDraft photo;
        ChatAudioDraft audio;
        ChatFileDraft file;
        byte[] voice;
        boolean hasAttachment() { return photo != null || voice != null || audio != null || file != null; }
    }

    private boolean exportingFile;

    private boolean refreshAfterRead;
    private final Runnable messageChange = () -> {
        if (!active || closed) return;
        if (polling) refreshAfterRead = true;
        else schedule(0);
    };
    private final Runnable poll = () -> refresh();
    private final Runnable acknowledge = () -> markVisible();
    private final Runnable voiceClock = () -> refreshRecording();

    MobileChatScreen(MainActivity owner, ChatBackend link, Runnable leave, Runnable denied) {
        activity = owner;
        this.link = link;
        this.leave = leave;
        this.denied = denied;
        standalone = link instanceof LanMessenger ? (LanMessenger) link : null;
        localOptions = standalone == null ? null : new LanChatOptions(owner, standalone, this::localChanged);
        voicePlayer = new ChatVoicePlayer(owner);
        journal = link instanceof OrbitLink ? new AssistantOutbox(owner, (OrbitLink) link) : null;
        if (standalone != null) standalone.observeMessages(() -> ui.post(messageChange));
        if (journal != null) {
            restoring = true;
            journal.restore(recovery -> {
                if (closed) return;
                restoring = false;
                outbox = recovery.queue;
                updateComposer();
                paintPending();
                if (recovery.incomplete) android.widget.Toast.makeText(activity,
                        "Часть исходящих сообщений не удалось восстановить.", android.widget.Toast.LENGTH_LONG).show();
                else if (recovery.revoked) android.widget.Toast.makeText(activity,
                        "Доступ к чатам выдавался заново. Прежние отправки отменены.", android.widget.Toast.LENGTH_LONG).show();
                if (chatVerified) { dispatch(false); dispatch(true); }
            });
        }
    }

    void changeLink(OrbitLink value) {
        // A recovery address belongs to the same pinned PC. Never move a pending draft to a new pairing.
        if (!(link instanceof OrbitLink)) return;
        var previous = (OrbitLink) link;
        if (!previous.pin.equalsIgnoreCase(value.pin) || !previous.device.equals(value.device) ||
                !previous.key.equals(value.key) || !previous.chatGrant.equals(value.chatGrant)) {
            denied.run();
            return;
        }
        link = value;
        linkGeneration++;
        previous.interruptFile();
        closePhotoCamera();
        inlinePhotos.evictAll();
        cancelPreviews();
        polling = marking = preparingAttachment = photoAction = deleting = exportingFile = false;
        setAttachmentNotice("");
        // Keep the loaded page and its revision together so deletions on the PC invalidate older pages.
        latestPage = chatPage = "";
        schedule(0);
    }

    private final OrbitInbox inbox = new OrbitInbox();
    private ChatAvatarView headerAvatar;
    private String requestedLanPhoto = "";

    private String avatarKey(JSONObject row, OrbitChatPeers peer) {
        if (standalone == null || row != null && row.optBoolean("group")) return "";
        String local = row != null && !row.optBoolean("networkOnly") ? row.optString("id") :
                peer == null ? "" : peer.lanId;
        if (!local.isEmpty()) {
            var contact = standalone.savedContact(local);
            if (contact == null || contact.blocked) return "";
            if (peer == null || peer.profile.isEmpty() || !peer.online() || standalone.recentlyReached(local))
                return "lan:" + local;
        }
        if (peer == null || peer.awaitingProof || ChatPeerLinks.blocked(standalone, peer.profile, peer.peer)) return "";
        return NetworkAvatars.cacheKey(peer.profile, peer.room, peer.peer, local);
    }

    private void updateAvatar() {
        if (standalone == null) return;
        var peer = inbox.peer(conversation);
        String key = conversation == null ? "" : avatarKey(conversation, peer);
        if (conversation != null && headerAvatar != null)
            headerAvatar.bind(conversation.optString("name"), key);
        boolean open = active && !closed && conversation != null && conversation.optBoolean("canSend");
        boolean network = open && !key.isEmpty() && eligibleForMedia(peer) && viaOrbit(peer);
        String lan = open && !network && key.startsWith("lan:") ? key.substring(4) : "";
        if (!lan.equals(requestedLanPhoto)) {
            requestedLanPhoto = lan;
            standalone.requestChatAvatar(lan);
        }
        var session = NetworkSession.current();
        if (session != null) session.avatars.select(network ? ChatAvatars.networkKey(peer.room, peer.peer) : "");
    }
    private List<OrbitChatPeers> connectedPeers = new ArrayList<>();
    private final Runnable connectionUpdate = this::refreshPeers;
    private TextView routeLabel, mediaButton;
    private boolean networkPaging;
    private final HashSet<String> networkSends = new HashSet<>();

    void showRequestedChat() {
        closeMcp();
        var requested = MobileConnections.takeConversation();
        if (conversation != null && requested != null && (requested.key().equals(conversation.optString("id"))
                || memberMedia != null && memberMedia.matches(requested))) {
            refreshPeers();
            return;
        }
        if (conversation != null) {
            back();
            if (conversation != null) return;
        }
        refreshPeers();
        if (requested != null) openPeer(requested);
    }

    private void openPeer(OrbitChatPeers requested) {
        if (requested.profile.isEmpty()) { requested.open(activity); return; }
        inbox.update(standalone);
        var row = inbox.resolve(standalone, requested);
        if (row == null) { setNotice("Подключение изменилось. Выберите собеседника ещё раз."); return; }
        select(row);
    }

    private void refreshPeers() {
        if (mcp != null) {
            mcp.refresh();
            if (mcp.closed()) mcp = null;
        }
        if (!active || closed || standalone == null || !activity.directAvailable || !inbox.update(standalone)) return;
        connectedPeers = inbox.extras(conversations);
        if (adapter == null) return;
        if (conversation == null) {
            if (!adapter.detail) adapter.notifyDataSetChanged();
            if (!connectedPeers.isEmpty()) setNotice("");
        } else if (adapter.detail && !conversation.optBoolean("group")) {
            if (!refreshLocalChat()) return;
            timelineChanged(false);
        }
    }

    private void timelineChanged(boolean paging) {
        int first = Math.max(0, list.getFirstVisiblePosition());
        boolean bottom = list.getLastVisiblePosition() >= adapter.getCount() - 2;
        String anchor = adapter.keyAt(first);
        int top = list.getChildCount() == 0 ? 0 : list.getChildAt(0).getTop();
        adapter.notifyDataSetChanged();
        int at = adapter.index(anchor);
        if (bottom && !paging) list.setSelection(Math.max(0, adapter.getCount() - 1));
        else if (at >= 0) list.setSelectionFromTop(at + adapter.historyOffset(), top);
        if (!adapter.displayed.isEmpty() && ("Сообщений пока нет.".equals(notice) || "Загружаем переписку…".equals(notice)))
            setNotice("");
        scheduleRead();
    }

    private boolean networkOnly() { return conversation != null && conversation.optBoolean("networkOnly"); }

    private boolean viaOrbit(OrbitChatPeers peer) {
        return peer != null && peer.online() && peer.current() && verifiedRoute(peer)
                && (networkOnly() || !standalone.recentlyReached(conversation.optString("id")));
    }

    private boolean verifiedRoute(OrbitChatPeers peer) {
        if (networkOnly() && peer.lanId.isEmpty()) return true;
        String contact = conversation.optString("id");
        return contact.equals(peer.lanId) && ChatPeerLinks.canRoute(peer.profile, peer.peer, contact);
    }

    // The verified member owns exactly one media surface in the current
    // conversation. An untrusted notification can display an offer, never
    // start a recorder, picker, call or download. No WebView for idle chats.
    private LinearLayout memberSlot;
    private EmbeddedMemberMedia memberMedia;
    private String failedOffer = "";
    private OrbitSymbol videoAction, screenAction;

    void releaseMemberMedia() {
        var old = memberMedia;
        memberMedia = null;
        if (old != null) old.close();
    }

    private boolean eligibleForMedia(OrbitChatPeers peer) {
        return standalone != null && conversation != null && !conversation.optBoolean("group")
                && conversation.optBoolean("canSend") && peer != null && peer.online()
                && peer.current() && verifiedRoute(peer)
                && !ChatPeerLinks.blocked(standalone, peer.profile, peer.peer);
    }

    private MobileCallRoute checkingCall;
    private static final String CHECKING_CALL = "Проверяем связь…";

    private void cancelCallCheck() {
        checkingCall = null;
        if (CHECKING_CALL.equals(notice)) setNotice("");
    }

    private boolean alternateCall(OrbitChatPeers peer) {
        return !networkOnly() && eligibleForMedia(peer) && !peer.media && peer.mediaReady
                && standalone.callContact(peer.lanId) != null
                && ChatPeerLinks.sameCaller(peer.profile, peer.peer, peer.lanId);
    }

    private boolean occupiedForCall() {
        return activity.openLanCallIfActive() || memberMedia != null && memberMedia.needsAttention()
                || microphonePending || recording != null || preparingAttachment;
    }

    // LAN and embedded network calls have separate consent and session IDs.
    // Provide a user-initiated audio redial only in the same verified chat.
    Runnable networkRedial(String id) {
        if (!active || closed || conversation == null || memberSlot == null || standalone == null ||
                !id.equals(conversation.optString("id")) || checkingCall != null || microphonePending ||
                recording != null || preparingAttachment || memberMedia != null && memberMedia.needsAttention()) return null;
        var peer = inbox.peer(conversation);
        if (!alternateCall(peer)) return null;
        var selected = conversation;
        return () -> {
            if (!active || closed || conversation != selected || occupiedForCall()) return;
            var fresh = inbox.peer(selected);
            if (alternateCall(fresh) && peer.key().equals(fresh.key()) && peer.session.equals(fresh.session))
                showMedia(EmbeddedMemberMedia.Focus.AUDIO);
            else setNotice("Соединение изменилось. Нажмите «Позвонить» ещё раз.");
        };
    }

    private void dialContact(boolean orbitButton) {
        if (closed || !active || checkingCall != null || conversation == null || occupiedForCall()) return;
        var peer = inbox.peer(conversation);
        if (peer != null && peer.media) return;
        String id = conversation.optString("id");
        if (orbitButton) {
            showMedia(EmbeddedMemberMedia.Focus.AUDIO);
            return;
        }
        if (!alternateCall(peer)) {
            activity.dialLanContact(id);
            return;
        }
        // The small probe never sends an invitation. Only its first result
        // may start a call, and only on the edge visible when the user tapped.
        var attempt = new MobileCallRoute(peer.session);
        checkingCall = attempt;
        var selected = conversation;
        setNotice(CHECKING_CALL);
        Consumer<MobileCallRoute.Probe> finish = result -> {
            if (checkingCall != attempt) return;
            cancelCallCheck();
            if (closed || !active || selected != conversation || occupiedForCall()) return;
            var fresh = inbox.peer(conversation);
            boolean authorized = alternateCall(fresh) && peer.key().equals(fresh.key());
            var path = attempt.finish(result, fresh == null ? "" : fresh.session, authorized, standalone.listening());
            if (path == MobileCallRoute.Path.LAN) activity.dialLanContact(id);
            else if (path == MobileCallRoute.Path.ORBIT) {
                android.widget.Toast.makeText(activity, "Звоним через Orbit Network", android.widget.Toast.LENGTH_SHORT).show();
                showMedia(EmbeddedMemberMedia.Focus.AUDIO);
            } else if (fresh == null || !fresh.media) setNotice("Соединение изменилось. Нажмите «Позвонить» ещё раз.");
        };
        standalone.probeCall(id, SystemClock.elapsedRealtime() + 650, result -> ui.post(() -> finish.accept(result)));
        ui.postDelayed(() -> finish.accept(MobileCallRoute.Probe.UNREACHABLE), 750);
    }

    private void updateMemberMedia(OrbitChatPeers peer) {
        // During an explicit transport pause MediaReady is false. Leave the
        // established WebRTC session alive within its existing deadline.
        // New attachments and device grants still require a live ticket.
        if (memberMedia != null && conversation != null &&
                memberMedia.waitingForSameCall(standalone, conversation.optString("id"))) return;
        if (peer == null || !peer.media) failedOffer = "";
        if (memberMedia != null && memberMedia.isClosed() && peer != null && peer.media)
            failedOffer = peer.session;
        if (memberMedia != null && (peer == null || memberMedia.isClosed() || !memberMedia.matches(peer)
                || !eligibleForMedia(peer))) releaseMemberMedia();
        if (memberMedia == null && active && !closed && memberSlot != null && peer != null
                && peer.media && !failedOffer.equals(peer.session) && peer.mediaReady && eligibleForMedia(peer)) {
            showMedia(EmbeddedMemberMedia.Focus.INBOX);
        }
    }

    private void showMedia(EmbeddedMemberMedia.Focus focus) {
        if (closed || !active || conversation == null || memberSlot == null) return;
        if (focus == EmbeddedMemberMedia.Focus.AUDIO || focus == EmbeddedMemberMedia.Focus.VIDEO ||
                focus == EmbeddedMemberMedia.Focus.SCREEN)
            MobileDiagnostics.note(MobileJournal.Event.DIAL_ORBIT, MobileJournal.Status.START);
        cancelCallCheck();
        var peer = inbox.peer(conversation);
        if (!eligibleForMedia(peer) || !peer.mediaReady) {
            MobileDiagnostics.note(MobileJournal.Event.CALL_MEDIA, MobileJournal.Status.OFFLINE);
            setNotice("Канал звонков и вложений пока недоступен.");
            return;
        }
        if (recording != null || microphonePending || preparingAttachment) {
            if (focus != EmbeddedMemberMedia.Focus.INBOX) setNotice("Сначала завершите запись или подготовку вложения.");
            return;
        }
        if (focus != EmbeddedMemberMedia.Focus.INBOX) stopVoicePlayback();
        if (memberMedia != null && (memberMedia.isClosed() || !memberMedia.matches(peer))) releaseMemberMedia();
        if (memberMedia == null) {
            failedOffer = "";
            memberMedia = new EmbeddedMemberMedia(activity, memberSlot, peer);
            if (peer.media) focus = EmbeddedMemberMedia.Focus.INBOX;
        }
        memberMedia.open(focus);
    }

    private OrbitSymbol mediaShortcut(LinearLayout row, int symbol, String label, EmbeddedMemberMedia.Focus focus) {
        var icon = new OrbitSymbol(activity, symbol, activity.themeColor(MainActivity.PAPER));
        icon.setPadding(dp(11), dp(10), dp(11), dp(10));
        icon.setBackground(activity.touch(0xFF172B34, 15, MainActivity.STROKE));
        icon.setContentDescription(label);
        icon.setFocusable(true);
        icon.setOnClickListener(v -> showMedia(focus));
        var bounds = new LinearLayout.LayoutParams(dp(44), dp(44));
        bounds.leftMargin = dp(5);
        row.addView(icon, bounds);
        return icon;
    }

    private void attachMemberMedia(LinearLayout root) {
        if (memberSlot == null) {
            memberSlot = activity.column();
            // The chat list can shrink for a call without pushing a user who
            // was reading older messages down to the latest message.
            memberSlot.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob) -> {
                if (b-t == ob-ot || list == null || adapter == null || conversation == null) return;
                var current = list;
                if (current.getLastVisiblePosition() >= adapter.getCount()-2)
                    current.post(() -> {
                        if (current == list && adapter != null && adapter.getCount() > 0)
                            current.setSelection(adapter.getCount()-1);
                    });
            });
        }
        var parent = memberSlot.getParent();
        if (parent instanceof ViewGroup) ((ViewGroup)parent).removeView(memberSlot);
        root.addView(memberSlot, new LinearLayout.LayoutParams(-1, -2));
        paintRoute();
    }

    private void paintRoute() {
        updateAvatar();
        var peer = inbox.peer(conversation);
        boolean network = viaOrbit(peer);
        boolean allowed = conversation.optBoolean("canSend") && (peer == null ||
                !ChatPeerLinks.blocked(standalone, peer.profile, peer.peer));
        updateMemberMedia(peer);
        boolean handlingCall = memberMedia != null && memberMedia.activeCall();
        boolean localReserve = network && !peer.mediaReady && !networkOnly() && standalone.listening()
                && standalone.callContact(peer.lanId) != null && ChatPeerLinks.sameCaller(peer.profile, peer.peer, peer.lanId);
        boolean showMember = peer != null && (network && !localReserve || peer.media || handlingCall);
        if (videoAction != null && screenAction != null) {
            boolean available = showMember && allowed && peer.mediaReady && !handlingCall && !peer.media;
            videoAction.setVisibility(available ? View.VISIBLE : View.GONE);
            screenAction.setVisibility(available ? View.VISIBLE : View.GONE);
        }
        if (localCallButton != null) {
            localCallButton.setVisibility(handlingCall || showMember || networkOnly() ? View.GONE : View.VISIBLE);
            localCallButton.setEnabled(allowed || conversation.optBoolean("group"));
        }
        if (mediaButton != null) {
            mediaButton.setVisibility(showMember && !handlingCall && !peer.media ? View.VISIBLE : View.GONE);
            mediaButton.setContentDescription("Позвонить");
            mediaButton.setEnabled(peer != null && allowed && peer.mediaReady);
            mediaButton.setAlpha(mediaButton.isEnabled() ? 1f : .45f);
        }
        if (routeLabel != null) {
            routeLabel.setVisibility(peer == null ? View.GONE : View.VISIBLE);
            if (peer != null) routeLabel.setText(!allowed && !networkOnly() ? "Контакт заблокирован" :
                    peer.media && failedOffer.equals(peer.session) ? "Повторить подключение  ›" :
                    peer.media ? peer.detail :
                    networkOnly() && peer.online() && standalone.contacts().stream().anyMatch(c ->
                            !c.blocked && c.displayName().equalsIgnoreCase(peer.name)) ? "Orbit Network  ·  Объединить с контактом  ›" :
                    localReserve ? "Звонки  ·  Локальная сеть" : network || networkOnly() ? peer.detail :
                    standalone.recentlyReached(conversation.optString("id")) ? "В сети  ·  Локальная сеть" : "Нет соединения");
        }
    }

    private static String shortId(String id) { return id.substring(0, Math.min(10, id.length())); }

    private void conversationOptions() {
        var selected = conversation;
        if (selected == null) return;
        String id = selected.optString("id");
        if (selected.optBoolean("group")) { localOptions.group(id, this::back); return; }
        var peer = inbox.peer(selected);
        if (peer == null) {
            if (!networkOnly()) localOptions.contact(id);
            return;
        }
        var menu = new OrbitSheet.Builder(activity).setTitle(selected.optString("name")).setMessage(peer.detail);
        if (!networkOnly()) {
            if (alternateCall(peer) && standalone.listening()) {
                boolean local = viaOrbit(peer);
                menu.add(local ? "Позвонить по локальной сети" : "Позвонить через Orbit Network", OrbitSymbol.AUDIO, () -> {
                    if (closed || !active || conversation != selected || checkingCall != null || occupiedForCall()) return;
                    var current = inbox.peer(selected);
                    if (!alternateCall(current) || !peer.key().equals(current.key()) || !peer.session.equals(current.session)) {
                        setNotice("Соединение изменилось. Откройте меню заново.");
                        return;
                    }
                    if (local) activity.dialLanContact(id);
                    else showMedia(EmbeddedMemberMedia.Focus.AUDIO);
                });
            }
            menu.add("Локальный контакт", OrbitSymbol.PERSON, () -> localOptions.contact(id));
            if (ChatPeerLinks.manual(peer.profile, peer.peer, id))
                menu.add("Разделить чаты", OrbitSymbol.CHAT, () -> {
                    if (conversation == selected && peer.current() && ChatPeerLinks.unlink(peer.profile, peer.peer, id)) {
                        inbox.invalidate();
                        schedule(0);
                    }
                });
        } else if (peer.online()) menu.add("Объединить с контактом", OrbitSymbol.PERSON, () -> chooseContact(peer));
        menu.add("Сети", OrbitSymbol.NETWORK, () -> MobileConnections.open(activity, true, ""));
        menu.show();
    }

    private void chooseContact(OrbitChatPeers peer) {
        var choices = new ArrayList<LanContact>();
        for (var c : standalone.contacts()) if (!c.blocked && ChatPeerLinks.networkId(standalone, peer.profile, c.id).isEmpty())
            choices.add(c);
        if (choices.isEmpty()) { setNotice("Нет свободных локальных контактов для объединения."); return; }
        var selected = conversation;
        var names = choices.stream().map(c -> c.displayName() + "  ·  " + shortId(c.id)).toArray(String[]::new);
        new OrbitSheet.Builder(activity).setTitle("Локальный контакт").setItems(names, (dialog, index) -> {
            var c = choices.get(index);
            new OrbitSheet.Builder(activity).setTitle("Это один и тот же человек?")
                    .setMessage(peer.name + "  ·  Orbit Network  ·  " + shortId(peer.peer) + "\n" + names[index] +
                            "\n\nПроверьте оба ID. Переписка будет общей на этом телефоне. Orbit сам выберет соединение. Объединение можно отменить.")
                    .setNegativeButton("Отмена", null)
                    .setPositiveButton("Объединить", (d, b) -> {
                        if (selected != conversation || !peer.current()) return;
                        if (!ChatPeerLinks.link(standalone, peer.profile, peer.peer, peer.session, c.id)) {
                            setNotice("Контакт изменился. Откройте список заново.");
                            return;
                        }
                        if (selected == conversation) {
                            moveDraft(peer.key(), c.id);
                            openPeer(peer);
                        }
                    }).show();
        }).show();
    }

    private void moveDraft(String source, String target) {
        var draft = drafts.get(source);
        if (draft == null || networkSends.contains(source) || draft.text.isEmpty()) return;
        var other = drafts.computeIfAbsent(target, id -> new Draft());
        other.text = other.text.isEmpty() ? draft.text : other.text + "\n" + draft.text;
        draft.text = "";
    }

    void active(boolean value) {
        active = value;
        if (!active) cancelCallCheck();
        updateAvatar();
        if (standalone != null && activity.directAvailable) {
            OrbitChatPeers.watch(connectionUpdate, value);
            if (value) refreshPeers();
        }
        if (value) {
            if (memberSlot != null && conversation != null) paintRoute();
            if (adapter != null && conversation != null) {
                timeFormat = android.text.format.DateFormat.getTimeFormat(activity);
                adapter.notifyDataSetChanged();
            }
            schedule(0);
        } else {
            ui.removeCallbacks(poll);
            ui.removeCallbacks(acknowledge);
            clearRoster();
            closePhotoCamera();
            cancelRecording();
            stopVoicePlayback();
        }
    }

    private void closeMcp() {
        if (mcp != null) { mcp.close(); mcp = null; }
    }

    void close() {
        releaseMemberMedia();
        closeMcp();
        active(false);
        closed = true;
        ui.removeCallbacksAndMessages(null);
        conversations.clear();
        history.clear();
        mediaWrites.shutdownNow();
        if (link instanceof OrbitLink) ((OrbitLink) link).interruptFile();
        for (var row : outbox.pending(null)) {
            outbox.complete(row);
            if (journal == null) row.payload.discard();
        }
        for (var draft : drafts.values()) draft.discard();
        drafts.clear();
        acknowledged.clear();
        reads.shutdownNow();
        if (rosterReads != null) rosterReads.shutdownNow();
        if (standalone != null) standalone.observeMessages(null);
        textWrites.shutdownNow();
        writes.shutdownNow();
        mediaReads.shutdownNow();
        inlinePhotos.evictAll();
        cancelPreviews();
    }

    void back() {
        cancelCallCheck();
        if (conversation == null) { leave.run(); return; }
        if (memberMedia != null && memberMedia.needsAttention()) {
            var current = memberMedia;
            boolean call = current.activeCall();
            new OrbitSheet.Builder(activity).setTitle(call ? "Завершить звонок?" : "Выйти из беседы?")
                    .setMessage(call ? "При выходе звонок завершится." : "Незавершённая передача или запись прервётся.")
                    .setNegativeButton("Остаться", null)
                    .setPositiveButton("Выйти", (d,b) -> {
                        if (memberMedia == current && !closed) { releaseMemberMedia(); back(); }
                    }).show();
            return;
        }
        releaseMemberMedia();
        memberSlot = null;
        failedOffer = "";
        clearRoster();
        cancelRecording();
        stopVoicePlayback();
        viewGeneration++;
        cancelPreviews();
        conversation = null;
        history.clear();
        historyRevision = -1;
        latestPage = chatPage = "";
        moreHistory = false;
        notice = attachmentNotice = "";
        draw();
        schedule(0);
    }

    private TextView localCallButton;

    void draw() {
        if (photoCamera != null) photoCamera.resize();
        var root = activity.column();
        root.setPadding(dp(13), dp(8), dp(13), dp(8));
        activity.showThemedRoot(root);

        if (conversation != null) timeFormat = android.text.format.DateFormat.getTimeFormat(activity);
        mediaButton = routeLabel = null;
        videoAction = screenAction = null;
        var header = new LinearLayout(activity);
        header.setBaselineAligned(false);
        header.setGravity(Gravity.CENTER_VERTICAL);
        root.addView(header, new LinearLayout.LayoutParams(-1, dp(51)));
        boolean messengerHome = conversation == null && !MobileEdition.PANEL;
        if (!messengerHome) {
            var back = activity.button("‹", false, view -> back());
            back.setContentDescription(conversation == null ? "Вернуться к пульту" : "Вернуться к списку чатов");
            header.addView(back, new LinearLayout.LayoutParams(dp(47), dp(44)));
        } else {
            var mark = new android.widget.ImageView(activity);
            mark.setImageResource(activity.getApplicationInfo().icon);
            mark.setContentDescription("Orbit Messenger");
            header.addView(mark, new LinearLayout.LayoutParams(dp(40), dp(40)));
        }
        headerAvatar = null;
        if (standalone != null && conversation != null && !conversation.optBoolean("group")) {
            headerAvatar = new ChatAvatarView(activity, 15);
            var position = new LinearLayout.LayoutParams(dp(35), dp(35));
            position.leftMargin = dp(8);
            header.addView(headerAvatar, position);
        }
        updateAvatar();
        var text = chatTitle = activity.label(messengerHome ? "Orbit Messenger" : conversation == null ?
                standalone == null ? "Чаты на ПК" : "Чаты" : conversation.optString("name"),
                messengerHome ? 18 : 20, MainActivity.PAPER, true);
        activity.paintHeader(text, MainActivity.PAPER);
        text.setSingleLine(true);
        text.setEllipsize(TextUtils.TruncateAt.END);
        var title = new LinearLayout.LayoutParams(0, -2, 1);
        title.leftMargin = dp(11);
        header.addView(text, title);
        boolean callable = conversation != null && conversation.optBoolean("canSend");
        if (standalone == null) activity.addCallButton(header, callable ? conversation.optString("id") : null,
                callable ? conversation.optString("name") : null);
        else {
            localCallButton = activity.addLanCallButton(header, conversation == null ? null : conversation.optString("id"),
                    conversation == null ? null : conversation.optString("name"));
            // A group without a trusted local contact can explain the issue
            // when tapped. The call controller still verifies eligibility.
            if (localCallButton != null) localCallButton.setEnabled(conversation == null || callable || conversation.optBoolean("group"));
            if (conversation != null) {
                if (!conversation.optBoolean("group") && activity.directAvailable) {
                    if (localCallButton != null) localCallButton.setOnClickListener(v -> dialContact(false));
                    mediaButton = activity.button("", false, view -> dialContact(true));
                    MobileCallSheet.chip(activity, mediaButton, false);
                    mediaButton.setContentDescription("Позвонить");
                    header.addView(mediaButton, new LinearLayout.LayoutParams(dp(46), dp(44)));
                    var routeRow = new LinearLayout(activity);
                    routeRow.setGravity(Gravity.CENTER_VERTICAL);
                    routeRow.setBaselineAligned(false);
                    routeLabel = activity.label("", 12, MainActivity.MINT, false);
                    routeLabel.setGravity(Gravity.CENTER_VERTICAL);
                    routeLabel.setSingleLine(true);
                    routeLabel.setEllipsize(TextUtils.TruncateAt.END);
                    routeLabel.setPadding(dp(9), 0, dp(9), 0);
                    routeLabel.setMinHeight(dp(35));
                    routeLabel.setOnClickListener(v -> {
                        var peer = inbox.peer(conversation);
                        if (peer != null && peer.media) {
                            if (failedOffer.equals(peer.session)) showMedia(EmbeddedMemberMedia.Focus.INBOX);
                            return;
                        }
                        if (networkOnly() && peer != null && peer.online()) chooseContact(peer);
                        else conversationOptions();
                    });
                    routeRow.addView(routeLabel, new LinearLayout.LayoutParams(0, -2, 1));
                    videoAction = mediaShortcut(routeRow, OrbitSymbol.CAMERA, "Видеозвонок", EmbeddedMemberMedia.Focus.VIDEO);
                    screenAction = mediaShortcut(routeRow, OrbitSymbol.DISPLAY, "Демонстрация экрана", EmbeddedMemberMedia.Focus.SCREEN);
                    activity.add(root, routeRow, 2);
                }
                var actions = activity.button("⋯", false, view -> conversationOptions());
                actions.setContentDescription("Настройки диалога");
                header.addView(actions, new LinearLayout.LayoutParams(dp(46), dp(44)));
            }
        }
        var reload = activity.button("↻", false, view -> refresh());
        reload.setContentDescription("Обновить");
        var reloadBounds = new LinearLayout.LayoutParams(dp(46), dp(44));
        reloadBounds.leftMargin = dp(6);
        if (standalone != null && conversation == null) {
            if (activity.directAvailable) {
                var networks = activity.button("Сети", false, v -> activity.openNetworks());
                var networkBounds = new LinearLayout.LayoutParams(dp(65), dp(44));
                networkBounds.leftMargin = dp(6);
                header.addView(networks, networkBounds);
                if (messengerHome && activity.rawDp(activity.getResources().getConfiguration().screenWidthDp) < dp(392))
                    text.setText("Чаты");
            }
            var options = activity.button("⋯", false, view -> {
                var menu = new OrbitSheet.Builder(activity).setTitle("Чаты");
                if (contactActions.getVisibility() != View.VISIBLE) {
                    menu.add("Добавить контакт", OrbitSymbol.ADD, localOptions::add);
                    menu.add("Мой код", OrbitSymbol.CODE, localOptions::code);
                }
                menu.add("Создать группу", OrbitSymbol.GROUP, localOptions::createGroup);
                if (activity.directAvailable) menu.add("Координация", OrbitSymbol.NETWORK, () -> localOptions.server(null));
                menu.add("Настройки чатов", OrbitSymbol.SETTINGS, localOptions::settings);
                if (activity.directAvailable) menu.add("Профиль MCP", OrbitSymbol.CODE, () -> {
                    var session = NetworkSession.current();
                    if (session == null || !active || closed) return;
                    closeMcp();
                    mcp = new McpScreen(activity, session.mcp);
                    mcp.open();
                });
                if (messengerHome) {
                    menu.add("Оформление", OrbitSymbol.LOOK, activity::showAppearance);
                    menu.add("Обновления", OrbitSymbol.UPDATE, activity::showUpdates);
                }
                menu.add("Обновить", OrbitSymbol.REFRESH, this::refresh);
                menu.show();
            });
            options.setContentDescription("Группа и настройки чатов");
            header.addView(options, reloadBounds);
            contactActions = new LinearLayout(activity);
            contactActions.setBaselineAligned(false);
            var add = activity.button("＋ Контакт", true, view -> localOptions.add());
            add.setContentDescription("Добавить");
            contactActions.addView(add, new LinearLayout.LayoutParams(0, dp(45), 1.1f));
            var code = activity.button("Мой код", false, view -> localOptions.code());
            var middle = new LinearLayout.LayoutParams(0, dp(45), 1);
            middle.leftMargin = dp(8);
            contactActions.addView(code, middle);
            activity.add(root, contactActions, 8);
            networkState = activity.label(networkText(), 12, MainActivity.MINT, false);
            activity.paintHeader(networkState, MainActivity.MINT);
            networkState.setContentDescription("Настройки локальной сети");
            networkState.setOnClickListener(v -> localOptions.settings());
            networkState.setGravity(Gravity.CENTER_VERTICAL);
            networkState.setSingleLine(true);
            networkState.setEllipsize(TextUtils.TruncateAt.END);
            networkState.setMinHeight(dp(38));
            networkState.setPadding(dp(6),0,dp(6),0);
            activity.add(root, networkState, 3);
            refreshInboxActions();
        } else {
            networkState = null;
            contactActions = null;
            if (standalone == null) header.addView(reload, reloadBounds);
        }
        groupInvite = null;
        callBanner = null;
        callCount = callNames = null;
        if (standalone != null && conversation != null && conversation.optBoolean("group")) {
            String chat = conversation.optString("id");
            groupInvite = activity.column();
            activity.add(groupInvite, activity.label("Приглашение в группу", 13, MainActivity.PAPER, true), 0);
            var choices = new LinearLayout(activity);
            var join = activity.button("Принять", true, view -> localOptions.decide(chat, true, this::localChanged));
            var decline = activity.button("Отклонить", false, view -> localOptions.decide(chat, false, this::back));
            choices.addView(join, new LinearLayout.LayoutParams(0, dp(44), 1));
            var second = new LinearLayout.LayoutParams(0, dp(44), 1);
            second.leftMargin = dp(6);
            choices.addView(decline, second);
            activity.add(groupInvite, choices, 5);
            groupInvite.setVisibility(conversation.optBoolean("invited") ? View.VISIBLE : View.GONE);
            activity.add(root, groupInvite, 9);
            callBanner = new LinearLayout(activity);
            callBanner.setGravity(Gravity.CENTER_VERTICAL);
            callBanner.setMinimumHeight(dp(44));
            callBanner.setPadding(dp(12), dp(6), dp(12), dp(6));
            callBanner.setBackground(activity.shape(0xFF1B363E, 13, MainActivity.STROKE));
            callCount = activity.label("", 13, MainActivity.MINT, true);
            callNames = activity.label("", 13, MainActivity.PAPER, false);
            callNames.setSingleLine(true);
            callNames.setEllipsize(TextUtils.TruncateAt.END);
            callNames.setPadding(dp(10), 0, 0, 0);
            callBanner.addView(callCount);
            callBanner.addView(callNames, new LinearLayout.LayoutParams(0, -2, 1));
            callBanner.setVisibility(View.GONE);
            callBanner.setOnClickListener(v -> new OrbitSheet.Builder(activity)
                    .setTitle(callCount.getText()).setMessage(callNames.getContentDescription())
                    .setPositiveButton("Закрыть", null).show());
            activity.add(root, callBanner, 6);
        }
        status = activity.label("", 12, MainActivity.MUTED, false);
        activity.paintHeader(status, MainActivity.MUTED);
        activity.add(root, status, 5);
        showNotice();

        list = new ListView(activity);
        list.setDivider(null);
        list.setSelector(android.R.color.transparent);
        list.setClipToPadding(false);
        list.setPadding(0, dp(5), 0, dp(5));
        list.setStackFromBottom(conversation != null);
        list.setTranscriptMode(ListView.TRANSCRIPT_MODE_DISABLED);
        if (standalone != null && activity.directAvailable) {
            inbox.update(standalone);
            connectedPeers = inbox.extras(conversations);
        }
        adapter = new Rows(conversation != null);
        list.setAdapter(adapter);
        root.addView(list, new LinearLayout.LayoutParams(-1, 0, 1));
        if (routeLabel != null) attachMemberMedia(root);
        if (standalone != null && conversation == null) {
            var empty = MobileConnections.welcome(activity,localOptions::settings);
            root.addView(empty,new LinearLayout.LayoutParams(-1,0,1));
            list.setEmptyView(empty);
        }
        list.setOnItemClickListener((parent, view, position, id) -> {
            if (conversation == null) {
                // Bind a tap to what was drawn even if a link drops during the gesture.
                if (view.getTag() instanceof OrbitChatPeers) {
                    openPeer((OrbitChatPeers) view.getTag());
                    return;
                }
                if (view.getTag() instanceof JSONObject) {
                    var tapped = (JSONObject)view.getTag();
                    for (var entry : conversations) if (entry.optString("id").equals(tapped.optString("id"))) {
                        var knownRoute = inbox.peer(entry);
                        if (standalone != null && activity.directAvailable && !entry.optBoolean("group")
                                && (knownRoute == null || !knownRoute.online()) &&
                                localOptions.open(entry.optString("id"), () -> {
                                    if (active && !closed && conversation == null) select(entry);
                                })) break;
                        select(entry);
                        break;
                    }
                } else if (moreChats && position == connectedPeers.size() + conversations.size()) readChats(true);
            } else if (position == 0 && adapter.historyOffset() > 0) loadEarlier();
        });
        if (standalone != null && conversation == null) list.setOnItemLongClickListener((parent, view, position, item) -> {
            if (!(view.getTag() instanceof JSONObject)) return false;
            var row = (JSONObject) view.getTag();
            if (row.optBoolean("group") || standalone.savedContact(row.optString("id")) == null) return false;
            localOptions.contact(row.optString("id"), () -> { if (active && !closed && conversation == null) select(row); });
            return true;
        });
        list.setOnScrollListener(new AbsListView.OnScrollListener() {
            @Override public void onScrollStateChanged(AbsListView view, int state) { scheduleRead(); }
            @Override public void onScroll(AbsListView view, int first, int visible, int total) { scheduleRead(); }
        });

        pendingBar = activity.label("", 13, MainActivity.MINT, true);
        pendingBar.setSingleLine(true);
        pendingBar.setEllipsize(TextUtils.TruncateAt.END);
        pendingBar.setGravity(Gravity.CENTER_VERTICAL);
        pendingBar.setPadding(dp(13), 0, dp(13), 0);
        pendingBar.setBackground(activity.shape(0xFF1B363E, 13, MainActivity.STROKE));
        pendingBar.setOnClickListener(v -> inspectPending());
        root.addView(pendingBar, new LinearLayout.LayoutParams(-1, dp(44)));
        paintPending();
        if (conversation == null) { input = null; send = null; return; }
        photoTray = new LinearLayout(activity);
        photoTray.setGravity(Gravity.CENTER_VERTICAL);
        photoTray.setPadding(dp(6), dp(4), dp(6), dp(4));
        photoTray.setBackground(activity.shape(0xFF1B363E, 13, MainActivity.STROKE));
        activity.add(root, photoTray, 5);
        photoThumbnail = new ImageView(activity);
        photoThumbnail.setScaleType(ImageView.ScaleType.CENTER_CROP);
        photoThumbnail.setContentDescription("Предпросмотр фото");
        photoTray.addView(photoThumbnail, new LinearLayout.LayoutParams(dp(54), dp(44)));
        TextView photoLabel = activity.label("Фото в черновике", 12, MainActivity.PAPER, true);
        photoLabel.setPadding(dp(7), 0, dp(7), 0);
        photoTray.addView(photoLabel, new LinearLayout.LayoutParams(0, -2, 1));
        removePhoto = activity.button("×", false, view -> removePhoto());
        removePhoto.setContentDescription("Убрать фото");
        photoTray.addView(removePhoto, new LinearLayout.LayoutParams(dp(43), dp(44)));
        makeVoiceTray(root);

        var composer = new LinearLayout(activity);
        composer.setGravity(Gravity.BOTTOM);
        composer.setBaselineAligned(false);
        root.addView(composer, new LinearLayout.LayoutParams(-1, -2));
        String id = conversation.optString("id");
        Draft draft = drafts.computeIfAbsent(id, key -> new Draft());
        input = new EditText(activity) {
            @Override public boolean onTextContextMenuItem(int id) {
                if (id == android.R.id.paste && pasteAttachment()) return true;
                return super.onTextContextMenuItem(id);
            }

            @Override public boolean onKeyShortcut(int keyCode, KeyEvent event) {
                if (keyCode == KeyEvent.KEYCODE_V && event.hasModifiers(KeyEvent.META_CTRL_ON) && isEnabled())
                    return onTextContextMenuItem(android.R.id.paste);
                return super.onKeyShortcut(keyCode, event);
            }
        };
        input.setHint("Сообщение");
        input.setTextColor(activity.themeColor(MainActivity.PAPER));
        input.setHintTextColor(activity.themeColor(MainActivity.MUTED));
        input.setTextSize(activity.sp(15));
        input.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_MULTI_LINE | InputType.TYPE_TEXT_FLAG_CAP_SENTENCES);
        input.setMaxLines(activity.getResources().getConfiguration().screenHeightDp < 420 ? 2 : 4);
        input.setMinHeight(dp(48));
        input.setPadding(dp(12), dp(8), dp(11), dp(8));
        input.setBackground(MobileConnections.glass(activity, activity.connectionTheme(), 17, false));
        input.setFilters(new InputFilter[] { new InputFilter.LengthFilter(2000) });
        input.setText(draft.text);
        input.setSelection(input.length());
        attach = activity.button("+", false, view -> chooseAttachment());
        attach.setContentDescription("Добавить вложение");
        var attachPlace = new LinearLayout.LayoutParams(dp(43), dp(48));
        attachPlace.rightMargin = dp(6);
        composer.addView(attach, attachPlace);
        composer.addView(input, new LinearLayout.LayoutParams(0, -2, 1));
        recordVoice = activity.button("🎙", false, view -> toggleRecording());
        recordVoice.setContentDescription("Записать голосовое сообщение");
        var voicePlace = new LinearLayout.LayoutParams(dp(43), dp(48));
        voicePlace.leftMargin = dp(6);
        composer.addView(recordVoice, voicePlace);
        send = activity.button("➤", true, view -> sendDraft());
        send.setContentDescription("Отправить сообщение");
        var sendPlace = new LinearLayout.LayoutParams(dp(48), dp(48));
        sendPlace.leftMargin = dp(7);
        composer.addView(send, sendPlace);
        input.addTextChangedListener(new TextWatcher() {
            @Override public void beforeTextChanged(CharSequence value, int start, int count, int after) { }
            @Override public void onTextChanged(CharSequence value, int start, int before, int count) {
                // Typing only changes whether a draft can be sent. Avoid relayout of
                // the attachment preview, voice controls and hint on every keystroke.
                boolean wasBlank = draft.text.trim().isEmpty();
                draft.text = value.toString();
                if (wasBlank != draft.text.trim().isEmpty()) updateSender(draft);
            }
            @Override public void afterTextChanged(Editable value) { }
        });
        root.setFocusableInTouchMode(true);
        root.requestFocus();
        updateComposer();
        if (!adapter.displayed.isEmpty()) list.setSelection(adapter.getCount() - 1);
    }

    private void updateSender(Draft draft) {
        if (conversation == null || send == null) return;
        boolean ready = !restoring && !networkSends.contains(conversation.optString("id")) && conversation.optBoolean("canSend") && !preparingAttachment && recording == null
                && draft != null && (draft.voice == null && draft.audio == null || soundAvailable())
                && (draft.file == null || filesAvailable()) && (draft.hasAttachment() || !draft.text.trim().isEmpty());
        send.setEnabled(ready);
        send.setAlpha(ready ? 1f : .45f);
    }

    private void updateComposer() {
        if (conversation == null || send == null) return;
        boolean writable = !restoring && conversation.optBoolean("canSend");
        boolean busy = preparingAttachment || recording != null;
        input.setEnabled(writable && recording == null);
        // Send holds the outgoing text separately so typing can continue.
        var draft = drafts.get(conversation.optString("id"));
        var photo = draft == null ? null : draft.photo;
        var voice = draft == null ? null : draft.voice;
        var audio = draft == null ? null : draft.audio;
        var file = draft == null ? null : draft.file;
        String hint = photo != null ? "Подпись к фото" : voice != null || audio != null ? "Подпись к аудио" :
                file != null ? "Подпись к файлу" : "Сообщение";
        if (!TextUtils.equals(input.getHint(), hint)) input.setHint(hint);
        updateSender(draft);
        boolean relay = viaOrbit(inbox.peer(conversation)) || networkOnly();
        attach.setVisibility(photoAvailable() || soundAvailable() || filesAvailable() ? View.VISIBLE : View.GONE);
        attach.setEnabled(writable && !busy && (!relay || inbox.peer(conversation) != null && inbox.peer(conversation).mediaReady) && voice == null && audio == null && file == null);
        photoTray.setVisibility(photo == null ? View.GONE : View.VISIBLE);
        if (photoThumbnail.getTag() != photo) {
            photoThumbnail.setTag(photo);
            photoThumbnail.setImageBitmap(photo == null ? null : photo.thumbnail);
        }
        removePhoto.setEnabled(!busy);
        boolean canRecord = !relay || inbox.peer(conversation) != null && inbox.peer(conversation).mediaReady;
        updateVoiceTray(canRecord && writable && !preparingAttachment, photo != null, voice, audio, file);
    }

    private void makeVoiceTray(LinearLayout root) {
        voiceTray = new LinearLayout(activity);
        voiceTray.setGravity(Gravity.CENTER_VERTICAL);
        voiceTray.setPadding(dp(7), dp(5), dp(6), dp(5));
        voiceTray.setBackground(activity.shape(0xFF1B363E, 13, MainActivity.STROKE));
        activity.add(root, voiceTray, 5);
        var details = activity.column();
        voiceLabel = activity.label("", 12, MainActivity.PAPER, true);
        voiceLabel.setSingleLine(true);
        voiceLabel.setEllipsize(TextUtils.TruncateAt.END);
        details.addView(voiceLabel);
        voiceMeter = new ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal);
        voiceMeter.setMax(100);
        voiceMeter.setProgressTintList(android.content.res.ColorStateList.valueOf(activity.themeColor(MainActivity.MINT)));
        details.addView(voiceMeter, new LinearLayout.LayoutParams(-1, dp(7)));
        voiceTray.addView(details, new LinearLayout.LayoutParams(0, -2, 1));
        voicePlay = activity.button("▶", false, view -> {
            var draft = conversation == null ? null : drafts.get(conversation.optString("id"));
            if (draft == null) return;
            if (draft.voice != null) toggleSound("draft", draft.voice, false);
            else if (draft.audio != null) toggleSound("draft", draft.audio.bytes, true);
        });
        voiceTray.addView(voicePlay, new LinearLayout.LayoutParams(dp(44), dp(44)));
        voiceRemove = activity.button("×", false, view -> removeVoice());
        voiceTray.addView(voiceRemove, new LinearLayout.LayoutParams(dp(44), dp(44)));
    }

    private void updateVoiceTray(boolean writable, boolean photo, byte[] voice, ChatAudioDraft audio, ChatFileDraft file) {
        if (recordVoice == null || voiceTray == null) return;
        boolean capturing = recording != null;
        recordVoice.setVisibility(capturing || soundAvailable()
                ? View.VISIBLE : View.GONE);
        recordVoice.setText(capturing ? "■" : "🎙");
        recordVoice.setContentDescription(capturing ? "Закончить запись" : "Записать голосовое сообщение");
        recordVoice.setEnabled(capturing ? !recording.stopping() : writable && !photo && voice == null && audio == null && file == null && !microphonePending);
        voiceTray.setVisibility(capturing || voice != null || audio != null || file != null ? View.VISIBLE : View.GONE);
        voiceMeter.setVisibility(capturing ? View.VISIBLE : View.GONE);
        voicePlay.setVisibility(capturing || file != null ? View.GONE : View.VISIBLE);

        voicePlay.setText("draft".equals(voicePlaybackKey) ? "■" : "▶");
        voicePlay.setContentDescription("draft".equals(voicePlaybackKey) ? "Остановить запись" : "Прослушать черновик");

        voiceRemove.setContentDescription(capturing ? "Отменить запись" : "Убрать вложение");
        if (capturing) updateRecordingMeter();
        else if (voice != null) voiceLabel.setText("Голосовой черновик  ·  " + ChatVoiceClip.duration(ChatVoiceClip.milliseconds(voice.length)));
        else if (audio != null) voiceLabel.setText(audio.name);
        else if (file != null) voiceLabel.setText(file.name + "  ·  " + android.text.format.Formatter.formatShortFileSize(activity, file.length));
    }

    private void toggleRecording() {
        if (recording != null) {
            recording.finish();
            updateComposer();
            return;
        }
        var selected = conversation;
        if (!soundAvailable() || !active || selected == null || microphonePending || !selected.optBoolean("canSend")) return;
        var draft = drafts.get(selected.optString("id"));
        if (draft == null || draft.hasAttachment()) return;
        if (drafts.values().stream().filter(Draft::hasAttachment).count() + outbox.attachments() >= ChatSendQueue.MEDIA_LIMIT) {
            setNotice("Убери или отправь вложение из другого черновика.");
            return;
        }
        if (networkOnly() || viaOrbit(inbox.peer(selected))) { showMedia(EmbeddedMemberMedia.Focus.VOICE); return; }
        stopVoicePlayback();
        microphonePending = true;
        updateComposer();
        activity.requestCallMedia(android.Manifest.permission.RECORD_AUDIO, allowed -> {
            microphonePending = false;
            if (closed || !active || selected != conversation || !soundAvailable()) return;
            if (!allowed) {
                setNotice("Для записи нужен доступ к микрофону.");
                updateComposer();
                return;
            }
            var capture = new ChatVoiceRecording();
            recording = capture;
            setNotice("");
            refreshRecording();
            updateComposer();
            new Thread(() -> {
                try {
                    byte[] wav = capture.capture();
                    ui.post(() -> recordingFinished(capture, selected, draft, wav, false));
                } catch (Exception error) {
                    ui.post(() -> recordingFinished(capture, selected, draft, null, true));
                }
            }, "orbit-chat-microphone").start();
        });
    }

    private void refreshRecording() {
        ui.removeCallbacks(voiceClock);
        if (recording == null || !active || closed) return;
        updateRecordingMeter();
        ui.postDelayed(voiceClock, 100);
    }

    private void updateRecordingMeter() {
        if (recording == null || voiceLabel == null) return;
        long started = recording.started();
        if (started == 0) voiceLabel.setText("Подключаем микрофон…");
        else {
            int elapsed = (int)Math.min(ChatVoiceClip.MAX_SECONDS * 1000L, SystemClock.elapsedRealtime() - started);
            voiceLabel.setText("●  Запись  ·  " + ChatVoiceClip.duration(elapsed));
        }
        voiceMeter.setProgress(recording.level());
    }

    private void recordingFinished(ChatVoiceRecording capture, JSONObject selected, Draft draft, byte[] wav, boolean failed) {
        if (recording != capture) return;
        recording = null;
        ui.removeCallbacks(voiceClock);
        if (closed || !active || selected != conversation || !soundAvailable()) return;
        if (wav != null) {
            draft.voice = wav;
        } else setNotice(failed ? "Не удалось записать голос. Проверь микрофон." : "Запись получилась слишком короткой.");
        updateComposer();
    }

    private void cancelRecording() {
        if (recording == null) return;
        recording.discard();
        recording = null;
        ui.removeCallbacks(voiceClock);
    }

    private void removeVoice() {
        if (recording != null) {
            cancelRecording();
            updateComposer();
            return;
        }
        if (conversation == null) return;
        var draft = drafts.get(conversation.optString("id"));
        if (draft == null) return;
        if ("draft".equals(voicePlaybackKey)) stopVoicePlayback();
        draft.voice = null;
        draft.audio = null;
        if (draft.file != null) draft.file.discard();
        draft.file = null;
        setAttachmentNotice("");
        updateComposer();
    }

    private void stopVoicePlayback() {
        voicePlaybackGeneration++;
        if (voicePlaybackKey == null) return;
        voicePlaybackKey = null;
        voicePlayer.stop();
        updateComposer();
        if (adapter != null) adapter.notifyDataSetChanged();
    }

    private void toggleSound(String key, byte[] bytes, boolean audio) {
        if (key.equals(voicePlaybackKey)) {
            stopVoicePlayback();
            return;
        }
        stopVoicePlayback();
        if (recording != null || !active) return;
        if (bytes == null) {
            setNotice("Аудио пока недоступно.");
            return;
        }
        try {
            Runnable finished = () -> {
                if (!key.equals(voicePlaybackKey)) return;
                voicePlaybackKey = null;
                updateComposer();
                if (adapter != null) adapter.notifyDataSetChanged();
            };
            if (audio) voicePlayer.playAudio(bytes, finished, () -> setNotice("Не удалось воспроизвести аудиофайл."));
            else voicePlayer.play(bytes, finished);
            voicePlaybackKey = key;
            setNotice("");
            updateComposer();
            if (adapter != null) adapter.notifyDataSetChanged();
        } catch (Exception error) { setNotice("Не удалось воспроизвести запись."); }
    }

    private void select(JSONObject row) {
        cancelCallCheck();
        failedOffer = "";
        if (memberMedia != null) {
            var next = inbox.peer(row);
            if (next == null || !memberMedia.matches(next)) releaseMemberMedia();
        }
        clearRoster();
        stopVoicePlayback();
        viewGeneration++;
        cancelPreviews();
        conversation = row;
        history.clear();
        historyRevision = -1;
        moreHistory = false;
        latestPage = "";
        notice = networkOnly() ? "" : "Загружаем переписку…";
        attachmentNotice = "";
        draw();
        schedule(0);
    }

    private void schedule(long delay) {
        ui.removeCallbacks(poll);
        if (active && !closed) {
            if (!polling && refreshAfterRead) { refreshAfterRead = false; delay = 0; }
            ui.postDelayed(poll, delay);
        }
    }

    private void refresh() {
        if (!active || closed) return;
        refreshInboxActions();
        if (standalone != null && conversation != null && !refreshLocalChat()) return;
        if (networkOnly()) { scheduleRead(); schedule(2200); return; }
        if (polling) { schedule(400); return; }
        if (conversation == null) readChats(false);
        else readHistory(false);
    }

    private boolean refreshLocalChat() {
        String id = conversation.optString("id");
        try {
            if (networkOnly()) {
                var route = inbox.peer(conversation);
                if (route != null && !route.lanId.isEmpty() && !networkSends.contains(id)) {
                    moveDraft(id, route.lanId);
                    openPeer(route);
                    return false;
                }
                conversation.put("canSend", route != null && route.online() && route.current());
                if (route == null) setNotice("Подключение изменилось. Откройте сеть заново.");
                else if (notice.isEmpty() && adapter != null && adapter.detail && adapter.displayed.isEmpty())
                    setNotice("Сообщений пока нет.");
            } else if (conversation.optBoolean("group")) {
                var room = standalone.group(id);
                if (room == null || room.state == LanGroup.LEFT) { back(); return false; }
                boolean invited = room.state == LanGroup.INVITED;
                if (groupInvite != null) groupInvite.setVisibility(invited ? View.VISIBLE : View.GONE);
                conversation.put("invited", invited).put("canSend", standalone.canWrite(room));
                refreshRoster(room);
            } else {
                var peer = standalone.savedContact(id);
                if (peer == null) { back(); return false; }
                if (!peer.displayName().contentEquals(chatTitle.getText())) chatTitle.setText(peer.displayName());
                conversation.put("canSend", !peer.blocked);
            }
            paintRoute();
            updateComposer();
            return true;
        } catch (Exception error) {
            clearRoster();
            setNotice("Не удалось прочитать состояние чата.");
            schedule(3000);
            return false;
        }
    }

    private void clearRoster() {
        roster.clear();
        if (rosterReads != null) rosterReads.getQueue().clear();
        if (callBanner != null) callBanner.setVisibility(View.GONE);
    }

    private void refreshRoster(LanGroup room) {
        if (callBanner == null || !active || !standalone.listening() ||
                room.state != LanGroup.JOINED || !room.members.contains(standalone.id())) {
            clearRoster();
            return;
        }
        var peers = new ArrayList<String>();
        for (String id : room.members)
            if (!id.equals(standalone.id()) && standalone.callContact(id) != null) peers.add(id);
        String local = standalone.localGroupSession(room.id);
        var batch = roster.start(room.id, local, peers, SystemClock.elapsedRealtime());
        var names = new ArrayList<String>();
        if (local != null) names.add("Вы");
        for (var peer : roster.members()) {
            var contact = standalone.callContact(peer);
            if (contact != null) names.add(contact.displayName());
        }
        callBanner.setVisibility(names.isEmpty() ? View.GONE : View.VISIBLE);
        if (!names.isEmpty()) {
            String text = String.join(", ", names);
            if (!text.contentEquals(callNames.getText())) {
                callCount.setText("●  В звонке  ·  " + names.size());
                callNames.setText(text);
                callNames.setContentDescription(String.join("\n", names));
            }
        }
        // Piggyback on the existing visible-chat refresh. Never enqueue on
        // the message, call or file workers. A stale round cannot repaint.
        if (batch == null) return;
        if (rosterReads == null) {
            rosterReads = new ThreadPoolExecutor(2, 2, 15, TimeUnit.SECONDS, new LinkedBlockingQueue<>());
            rosterReads.allowCoreThreadTimeOut(true);
        }
        rosterReads.getQueue().clear();
        for (String id : batch.peers) rosterReads.execute(() -> {
            if (!roster.current(batch)) return;
            String session = null;
            try { session = standalone.readGroupCall(id, room.id); } catch (Exception ignored) { }
            String result = session;
            if (roster.current(batch)) ui.post(() -> {
                if (active && !closed && roster.receive(batch, id, result, SystemClock.elapsedRealtime()))
                    refreshLocalChat();
            });
        });
    }

    private void localChanged() {
        notice = attachmentNotice = "";
        showNotice();
        refreshInboxActions();
        schedule(0);
    }

    private void refreshInboxActions() {
        if (networkState == null || contactActions == null || standalone == null) return;
        boolean visible = activity.directAvailable || standalone.enabled() || !conversations.isEmpty() || !connectedPeers.isEmpty();
        contactActions.setVisibility(visible ? View.VISIBLE : View.GONE);
        networkState.setVisibility(visible ? View.VISIBLE : View.GONE);
        String status = networkText();
        if (!status.contentEquals(networkState.getText())) networkState.setText(status);
    }

    private String networkText() {
        if (standalone.coordinator.enabled()) {
            if (OrbitChatPeers.paired()) return "●  Прямая связь  ·  " + standalone.title();
            return standalone.listening() ? "●  Локальная сеть  ·  Координатор настроен" : "Координатор настроен  ·  " + standalone.title();
        }
        return standalone.listening() ? "●  В сети  ·  " + standalone.title() :
                standalone.enabled() ? "○  Ждём Wi-Fi или VPN" : "○  Локальные чаты выключены  ·  Настроить  ›";
    }

    private boolean photoAvailable() { return standalone != null || activity.canUseChatPhotos(); }
    private boolean soundAvailable() { return standalone != null || activity.canUseChatSound(); }
    private boolean filesAvailable() { return standalone != null || activity.canUseChatFiles(); }

    /** Snapshot the JSON once on the read worker, outside scrolling and input. */
    private static final class ChatPage {
        final JSONObject response;
        final JSONArray rows;
        final String snapshot;

        ChatPage(JSONObject response, String kind, boolean compare) {
            this.response = response;
            rows = response.optJSONArray(kind);
            snapshot = compare && rows != null ? rows.toString() : "";
        }
    }

    private void readChats(boolean older) {
        if (!active || polling) return;
        int offset = older ? conversations.size() : 0;
        var current = link;
        int view = viewGeneration;
        polling = true;
        run(reads, () -> new ChatPage(current.chats(offset), "chats", !older), page -> {
            JSONObject result = page.response;
            polling = false;
            if (view == viewGeneration && active && accept(result, "chats")) {
                JSONArray rows = page.rows;
                if (rows != null && (older || !page.snapshot.equals(chatPage) ||
                        chatPages == 1 && moreChats != result.optBoolean("more"))) {
                    var existing = new ArrayList<>(conversations);
                    var unique = new HashSet<String>();
                    conversations.clear();
                    if (older) appendChats(existing, unique);
                    appendChats(items(rows), unique);
                    if (older) chatPages++;
                    else {
                        chatPage = page.snapshot;
                        if (chatPages > 1 && result.optBoolean("more")) appendChats(existing, unique);
                    }
                    int at = list.getFirstVisiblePosition();
                    moreChats = (older || chatPages == 1) ? result.optBoolean("more") : moreChats;
                    adapter.notifyDataSetChanged();
                    if (at > 0) list.setSelection(at);
                }
                setNotice(standalone == null && conversations.isEmpty() && connectedPeers.isEmpty()
                        ? "Добавьте контакт или группу в Orbit на ПК." : "");
            }
            schedule(view == viewGeneration ? 3000 : 0);
        }, error -> readFailed(error, view));
    }

    private void appendChats(List<JSONObject> rows, HashSet<String> unique) {
        for (JSONObject row : rows) if (unique.add(row.optString("id"))) conversations.add(row);
    }

    private void loadEarlier() {
        var peer = inbox.peer(conversation);
        if (!networkPaging && peer != null && inbox.hasOlder(conversation)) {
            var selected = conversation;
            networkPaging = true;
            NetworkSession.current().loadOlder(peer.profile, peer.peer, peer.session, () -> {
                networkPaging = false;
                if (active && !closed && selected == conversation) {
                    inbox.invalidate();
                    timelineChanged(true);
                }
            });
        }
        if (moreHistory && !networkOnly()) readHistory(true);
    }

    private void readHistory(boolean older) {
        var selected = conversation;
        if (!active || polling || selected == null || networkOnly()) return;
        var current = link;
        int view = viewGeneration;
        String id = selected.optString("id");
        String before = older && !history.isEmpty() ? history.get(0).optString("key") : null;
        int mutation = historyMutation;
        polling = true;
        run(reads, () -> new ChatPage(current.messages(id, before), "messages", before == null), page -> {
            JSONObject result = page.response;
            polling = false;
            if (mutation != historyMutation) { schedule(0); return; }
            if (view == viewGeneration && active && accept(result, "history")) {
                long revision = result.optLong("historyRevision", -1);
                boolean changed = revision >= 0 && historyRevision >= 0 && revision != historyRevision;
                historyRevision = revision;
                if (changed) {
                    historyMutation++;
                    inlinePhotos.evictAll();
                    cancelPreviews();
                    history.clear();
                    latestPage = "";
                    moreHistory = false;
                    if (before != null) {
                        adapter.notifyDataSetChanged();
                        schedule(0);
                        return;
                    }
                }
                JSONArray rows = page.rows;
                if (rows != null && (before != null || !page.snapshot.equals(latestPage))) {
                    boolean bottom = list.getLastVisiblePosition() >= adapter.getCount() - 1;
                    int first = Math.max(0, list.getFirstVisiblePosition());
                    int top = list.getChildCount() == 0 ? 0 : list.getChildAt(0).getTop();
                    String anchor = adapter.keyAt(first);
                    var incoming = items(rows);
                    if (before != null) {
                        var known = new HashSet<String>();
                        for (var entry : history) known.add(entry.optString("key"));
                        incoming.removeIf(entry -> !known.add(entry.optString("key")));
                        history.addAll(0, incoming);
                        moreHistory = result.optBoolean("more");
                    } else {
                        latestPage = page.snapshot;
                        int overlap = incoming.isEmpty() ? -1 : indexOf(incoming.get(0).optString("key"));
                        if (overlap < 0) history.clear();
                        else history.subList(overlap, history.size()).clear();
                        if (history.isEmpty()) moreHistory = result.optBoolean("more");
                        history.addAll(incoming);
                    }
                    adapter.notifyDataSetChanged();
                    int anchorAt = adapter.index(anchor);
                    if (bottom && before == null) list.setSelection(Math.max(0, adapter.getCount() - 1));
                    else if (anchorAt >= 0) list.setSelectionFromTop(anchorAt + adapter.historyOffset(), top);
                    else if (before != null) list.setSelection(Math.max(0, incoming.size() + adapter.historyOffset()));
                }
                if (outbox.pending(selected.optString("id")).isEmpty()) {
                    if (conversation.optBoolean("invited")) setNotice("");
                    else if (standalone != null && conversation.optBoolean("group") && !conversation.optBoolean("canSend"))
                        setNotice("Добавь к себе контакты участников, чтобы отправлять им сообщения.");
                    else setNotice(adapter.displayed.isEmpty() ? "Сообщений пока нет." : "");
                }
                scheduleRead();
            }
            schedule(view == viewGeneration ? 2200 : 0);
        }, error -> readFailed(error, view));
    }

    private void readFailed(Exception error, int view) {
        polling = false;
        if (view == viewGeneration && active) setNotice(standalone == null ? MainActivity.networkMessage(error) : "Не удалось прочитать локальную переписку.");
        schedule(view == viewGeneration ? 4400 : 0);
    }

    private boolean accept(JSONObject response, String expected) {
        String state = response.optString("state");
        if (expected.equals(state)) {
            boolean firstRead = !chatVerified;
            chatVerified = true;
            if (journal != null && (outbox.reconnected() || firstRead)) {
                dispatch(false);
                dispatch(true);
            }
            return true;
        }
        if ("denied".equals(state)) { denied.run(); return false; }
        setNotice(standalone == null ? "Переписка недоступна на ПК." : "Локальный чат недоступен.");
        return false;
    }

    private boolean pasteAttachment() {
        if (networkOnly() || viaOrbit(inbox.peer(conversation))) return false;
        var clipboard = activity.getSystemService(ClipboardManager.class);
        var clip = clipboard == null ? null : clipboard.getPrimaryClip();
        if (clip == null || clip.getItemCount() == 0) return false;
        var item = clip.getItemAt(0);
        Uri uri = item.getUri();
        if (item.getText() != null || uri == null || !"content".equals(uri.getScheme())) return false;

        if (clip.getItemCount() > 1) {
            setAttachmentNotice("Можно вставить одно вложение в сообщение.");
            return true;
        }
        if (conversation == null || !conversation.optBoolean("canSend") || preparingAttachment ||
                recording != null) return true;
        String chat = conversation.optString("id");
        var draft = drafts.get(chat);
        if (draft != null && draft.hasAttachment()) {
            setAttachmentNotice("Убери или отправь текущее вложение, чтобы вставить новое.");
            return true;
        }
        prepareAttachment(chat, uri, null, () -> { });
        return true;
    }

    private void chooseAttachment() {
        if (networkOnly() || viaOrbit(inbox.peer(conversation))) { showMedia(EmbeddedMemberMedia.Focus.FILE); return; }
        if (conversation == null || preparingAttachment || recording != null) return;
        String chat = conversation.optString("id");
        var menu = new OrbitSheet.Builder(activity).setTitle("Добавить вложение");
        if (photoAvailable()) {
            menu.add("Камера", OrbitSymbol.CAMERA, () -> pickAttachment(chat, Kind.PHOTO, true));
            menu.add("Галерея", OrbitSymbol.PHOTO, () -> pickAttachment(chat, Kind.PHOTO, false));
        }
        if (soundAvailable()) menu.add("Аудиофайл", OrbitSymbol.AUDIO, () -> pickAttachment(chat, Kind.AUDIO, false));
        if (filesAvailable()) menu.add("Файл", OrbitSymbol.FILE, () -> pickAttachment(chat, Kind.FILE, false));
        menu.add("Вставить из буфера", OrbitSymbol.COPY, () -> {
            if (input != null && input.isEnabled() && conversation != null && chat.equals(conversation.optString("id"))) {
                setAttachmentNotice("");
                input.requestFocus();
                input.onTextContextMenuItem(android.R.id.paste);
            }
        });
        menu.show();
    }

    private void pickAttachment(String chat, Kind kind, boolean camera) {
        if (!active || preparingAttachment || recording != null || conversation == null ||
                !chat.equals(conversation.optString("id"))) return;
        setAttachmentNotice("");
        preparingAttachment = true;
        updateComposer();
        int route = linkGeneration;
        java.util.function.BiConsumer<Uri, Runnable> picked = (uri, cleanup) -> {
            if (closed || route != linkGeneration) {
                cleanup.run();
                return;
            }
            if (uri == null) {
                cleanup.run();
                preparingAttachment = false;
                updateComposer();
                return;
            }
            prepareAttachment(chat, uri, kind, cleanup);
        };
        if (camera) {
            takeChatPhoto(chat, route, picked);
            return;
        }
        boolean opened;
        if (kind == Kind.AUDIO) opened = activity.pickChatAudio(picked);
        else if (kind == Kind.FILE) opened = activity.pickChatFile(picked);
        else opened = activity.pickChatPhoto(false, picked);
        if (!opened) {
            preparingAttachment = false;
            setAttachmentNotice("Не удалось открыть выбор вложения.");
            updateComposer();
        }
    }

    private void closePhotoCamera() {
        if (photoCamera == null) return;
        photoCamera.dismiss();
        photoCamera = null;
        preparingAttachment = false;
    }

    private void takeChatPhoto(String chat, int route, java.util.function.BiConsumer<Uri, Runnable> fallback) {
        int view = viewGeneration;
        activity.requestCallMedia(android.Manifest.permission.CAMERA, allowed -> {
            if (closed || route != linkGeneration) return;
            if (!allowed || !active || view != viewGeneration || !photoAvailable()) {
                preparingAttachment = false;
                if (!allowed) setAttachmentNotice("Разреши доступ к камере или выбери фото из галереи.");
                updateComposer();
                return;
            }
            var dialog = CallCameraPicker.forPhoto(activity, bytes -> {
                photoCamera = null;
                if (closed || route != linkGeneration) return;
                if (active && view == viewGeneration && photoAvailable()) {
                    if (bytes != null) {
                        prepareAttachment(chat, null, Kind.PHOTO, () -> { }, bytes);
                        return;
                    }
                    if (activity.pickChatPhoto(true, fallback)) return;
                    setAttachmentNotice("Камера недоступна. Выбери фото из галереи.");
                }
                preparingAttachment = false;
                updateComposer();
            });
            photoCamera = dialog;
            dialog.setOnDismissListener(window -> {
                if (photoCamera != dialog) return;
                photoCamera = null;
                preparingAttachment = false;
                if (!closed) updateComposer();
            });
            dialog.show();
        });
    }

    private void prepareAttachment(String chat, Uri uri, Kind kind, Runnable cleanup) {
        prepareAttachment(chat, uri, kind, cleanup, null);
    }

    private void prepareAttachment(String chat, Uri uri, Kind kind, Runnable cleanup, byte[] snapshot) {
        preparingAttachment = true;
        updateComposer();
        setAttachmentNotice("Готовим вложение…");
        boolean photos = photoAvailable(), audio = soundAvailable(), files = filesAvailable();
        var resolver = activity.getContentResolver();
        run(writes, () -> {
            try {
                Kind selected = kind;
                if (selected == null) {
                    String mime = resolver.getType(uri);
                    if (photos && mime != null && mime.startsWith("image/")) selected = Kind.PHOTO;
                    else if (audio && mime != null && mime.startsWith("audio/")) selected = Kind.AUDIO;
                    else if (files) selected = Kind.FILE;
                    else throw new IOException("Этот тип вложения недоступен в чате.");
                }
                var attachment = new Draft();
                switch (selected) {
                    case PHOTO:
                        attachment.photo = snapshot == null ? ChatPhotoDraft.read(resolver, uri) : ChatPhotoDraft.captured(snapshot);
                        break;
                    case AUDIO:
                        try { attachment.audio = ChatAudioDraft.read(resolver, uri); }
                        catch (IOException error) {
                            if (kind != null || !files) throw error;
                            attachment.file = ChatFileDraft.read(activity, uri);
                        }
                        break;
                    case FILE:
                        attachment.file = ChatFileDraft.read(activity, uri);
                        break;
                    default:
                        throw new IOException("Этот тип вложения недоступен в чате.");
                }
                return attachment;
            } finally {
                cleanup.run();
            }
        }, attachment -> {
            preparingAttachment = false;
            var draft = drafts.computeIfAbsent(chat, key -> new Draft());
            long others = drafts.values().stream().filter(entry -> entry != draft && entry.hasAttachment()).count();
            if (others + outbox.attachments() >= ChatSendQueue.MEDIA_LIMIT || draft.voice != null || draft.audio != null || draft.file != null) {
                if (attachment.file != null) attachment.file.discard();
                setAttachmentNotice("Убери или отправь вложение из черновика.");
            } else {
                draft.photo = attachment.photo;
                draft.audio = attachment.audio;
                draft.file = attachment.file;
                setAttachmentNotice("");
            }
            updateComposer();
        }, error -> {
            preparingAttachment = false;
            String detail = error.getMessage();
            setAttachmentNotice(error instanceof IOException && detail != null ? detail : "Не удалось открыть вложение.");
            updateComposer();
        }, attachment -> {
            if (attachment.file != null) attachment.file.discard();
        });
    }

    private void removePhoto() {
        if (conversation == null) return;
        var draft = drafts.get(conversation.optString("id"));
        if (draft == null) return;
        draft.photo = null;
        setAttachmentNotice("");
        updateComposer();
    }

    private void sendDraft() {
        if (!active || closed || restoring || conversation == null || !conversation.optBoolean("canSend")) return;
        String id = conversation.optString("id");
        var draft = drafts.get(id);
        if (draft == null || preparingAttachment || recording != null || !draft.hasAttachment() && draft.text.trim().isEmpty() ||
                !soundAvailable() && (draft.voice != null || draft.audio != null) || draft.file != null && !filesAvailable()) return;
        var peer = inbox.peer(conversation);
        if (networkSends.contains(id)) return;
        if (peer != null && ChatPeerLinks.blocked(standalone, peer.profile, peer.peer)) {
            setNotice("Контакт заблокирован."); return;
        }
        if (viaOrbit(peer) || networkOnly()) {
            if (peer == null || !peer.online() || !peer.current() || !verifiedRoute(peer)) {
                setNotice("Нет соединения. Черновик сохранён."); return;
            }
            if (draft.hasAttachment()) {
                setNotice("Для отправки файла через Orbit нажмите «+». Черновик сохранён.");
                return;
            }
            String text = draft.text;
            if (text.trim().length() > 1000) { setNotice("Orbit Network принимает до 1000 символов в сообщении."); return; }
            networkSends.add(id);
            input.setText("");
            updateComposer();
            NetworkSession.current().sendText(peer.profile, peer.peer, peer.session, text.trim(),
                    java.util.UUID.randomUUID().toString(), problem -> {
                networkSends.remove(id);
                if (closed) return;
                boolean here = conversation != null && id.equals(conversation.optString("id"));
                if (!problem.isEmpty()) {
                    String restored = draft.text.isEmpty() ? text : text + "\n" + draft.text;
                    if (restored.length() <= 2000) {
                        draft.text = restored;
                        if (here) { input.setText(restored); input.setSelection(input.length()); }
                    } else if (!activity.isFinishing() && !activity.isDestroyed()) {
                        new OrbitSheet.Builder(activity).setTitle("Не удалось отправить").setMessage(text)
                                .setPositiveButton("Скопировать", (d,b) -> OrbitSheet.copy(activity, "Сообщение", text)).show();
                    }
                }
                if (here) {
                    updateComposer();
                    setNotice(problem);
                    if (active) refreshPeers();
                } else if (!problem.isEmpty()) android.widget.Toast.makeText(activity, problem, android.widget.Toast.LENGTH_LONG).show();
            });
            return;
        }
        if (outbox.full()) {
            setNotice("Очередь заполнена. Проверьте отправку сообщений.");
            return;
        }
        if ("draft".equals(voicePlaybackKey)) stopVoicePlayback();
        // Keep the text watcher attached to the empty draft. A delayed ACK must never clear
        // text the user has typed since tapping Send, even after rotating or reopening a chat.
        var submitted = new ChatSubmission(draft.text.trim(), draft.photo, draft.voice, draft.audio, draft.file);
        var item = outbox.add(id, submitted, submitted.hasAttachment());
        if (item == null) {
            setNotice("Дождитесь отправки предыдущих вложений.");
            return;
        }
        draft.photo = null;
        draft.voice = null;
        draft.audio = null;
        draft.file = null;
        input.setText("");
        attachmentNotice = "";
        setNotice("");
        updateComposer();
        enqueue(item);
    }

    private void enqueue(ChatSendQueue.Item<ChatSubmission> item) {
        if (journal == null) { dispatch(item.media); return; }
        if (!outbox.stage(item)) return;
        paintPending();
        journal.stage(item, error -> {
            if (closed) return;
            outbox.staged(item, error);
            dispatch(item.media);
        });
    }

    private void removeSubmission(ChatSendQueue.Item<ChatSubmission> item) {
        if (journal == null) {
            if (outbox.discard(item)) item.payload.discard();
            dispatch(item.media);
            return;
        }
        if (!outbox.stage(item)) return;
        paintPending();
        journal.remove(item, removed -> {
            if (closed) return;
            if (removed) outbox.complete(item);
            else outbox.staged(item, "Не удалось убрать сообщение. Проверьте хранилище телефона.");
            dispatch(item.media);
        });
    }

    private void dispatch(boolean media) {
        if (closed || restoring || journal != null && !chatVerified) return;
        var item = outbox.start(media, SystemClock.elapsedRealtime());
        paintPending();
        if (item == null) return;
        var current = link;
        var kind = item.payload.kind;
        if (kind == Kind.PHOTO && !photoAvailable() || kind == Kind.FILE && !filesAvailable() ||
                (kind == Kind.VOICE || kind == Kind.AUDIO) && !soundAvailable()) {
            submitted(item, "unsupported", null);
            return;
        }
        (media ? mediaWrites : textWrites).execute(() -> {
            try {
                var response = send(current, item);
                String state = response.optString("state");
                ui.post(() -> {
                    // A late rejection from the old address must not tear down the new route.
                    if (current != link && "denied".equals(state)) submitted(item, "", new IOException());
                    else submitted(item, state, null);
                });
            } catch (Exception error) {
                ui.post(() -> submitted(item, "", error));
            }
        });
    }

    private JSONObject send(ChatBackend current, ChatSendQueue.Item<ChatSubmission> item) throws Exception {
        var message = item.payload;
        String id = item.chat, text = message.text, request = item.request;
        if (message.kind == null) return current.sendText(id, text, request);
        if (message.kind == Kind.VOICE) return current.sendSound(id, text, request, message.bytes(), null);
        if (message.kind == Kind.AUDIO) return current.sendSound(id, text, request, message.bytes(), message.name);
        if (message.kind == Kind.PHOTO) return current.sendPhoto(id, text, request, message.bytes());
        var file = message.file();
        if (file == null || !file.source.isFile() || file.source.length() != file.length)
            throw new IllegalStateException("Вложение недоступно. Прикрепите его заново.");
        if (current instanceof OrbitLink) {
            return ((OrbitLink) current).sendFile(id, text, request, file, bytes -> ui.post(() -> {
                if (closed || !item.sending()) return;
                item.sent = bytes;
                if (active) paintPending();
            }));
        }
        return current.sendFile(id, text, request, file);
    }

    private void submitted(ChatSendQueue.Item<ChatSubmission> item, String state, Exception error) {
        if (closed) return;
        if ("denied".equals(state)) { denied.run(); return; }
        if ("queued".equals(state)) {
            outbox.complete(item);
            if (journal == null) item.payload.discard();
            else journal.remove(item, removed -> {
                if (!closed && !removed) setNotice("ПК принял сообщение. Не удалось очистить локальную копию.");
            });
            if (conversation != null && item.chat.equals(conversation.optString("id"))) {
                setNotice("");
                if (list != null) list.setSelection(Math.max(0, adapter.getCount() - 1));
            }
            messageChange.run();
        } else {
            boolean network = standalone == null && error instanceof IOException &&
                    !(error instanceof javax.net.ssl.SSLHandshakeException);
            boolean retry = network || standalone == null && "busy".equals(state) && item.media;
            String reason = "unsupported".equals(state) ? "На ПК отключён этот тип вложений." :
                    "invalid".equals(state) ? "ПК отклонил сообщение. Возможно, оно уже удалено." :
                    "no-space".equals(state) ? "На ПК недостаточно места для файла." :
                    "busy".equals(state) ? "Отправка временно недоступна." :
                    error instanceof IllegalStateException && error.getMessage() != null ? error.getMessage() :
                    standalone == null ? "ПК не подтвердил отправку." : "Не удалось сохранить сообщение.";
            long delay = outbox.fail(item, reason, retry, SystemClock.elapsedRealtime(), network);
            if (delay > 0) ui.postDelayed(() -> dispatch(item.media), delay);
            else if (journal != null && !item.waitingForPc()) journal.hold(item.request);
        }
        dispatch(item.media);
    }

    private String pendingLabel(ChatSendQueue.Item<ChatSubmission> row) {
        var message = row.payload;
        String title = message.kind == Kind.PHOTO ? "Фото" : message.kind == Kind.VOICE ? "Голосовое сообщение" :
                message.hasAttachment() ? message.name : message.text;
        if (row.staging()) return "Сохраняем  ·  " + title;
        if (row.waitingForPc()) return "Ждём подключения к ПК  ·  " + title;
        if (row.error != null) return "Нет подтверждения  ·  " + title;
        if (row.retrying()) return "Повторяем отправку  ·  " + title;
        if (!row.sending()) return "В очереди  ·  " + title;
        var file = message.file();
        if (file != null && file.length > 0 && standalone == null) {
            return (row.sent == file.length ? "Проверка" : (int)(row.sent * 100d / file.length) + "%") + "  ·  " + title;
        }
        return (standalone == null ? "На ПК" : "Сохранение") + "  ·  " + title;
    }

    private List<ChatSendQueue.Item<ChatSubmission>> pendingRows() {
        return outbox.pending(conversation == null ? null : conversation.optString("id"));
    }

    private void paintPending() {
        if (pendingBar == null || closed) return;
        var rows = pendingRows();
        pendingBar.setVisibility(rows.isEmpty() ? View.GONE : View.VISIBLE);
        if (rows.isEmpty()) return;
        var first = rows.get(0);
        for (var row : rows) if (row.error != null) { first = row; break; }
        pendingBar.setTextColor(first.error == null ? MainActivity.MINT : 0xFFFFBFA3);
        String value = pendingLabel(first) + (rows.size() > 1 ? "   +" + (rows.size() - 1) : "");
        if (!TextUtils.equals(pendingBar.getText(), value)) pendingBar.setText(value);
    }

    private void inspectPending() {
        var rows = pendingRows();
        if (rows.isEmpty()) return;
        if (rows.size() == 1) { inspect(rows.get(0)); return; }
        String[] labels = new String[rows.size()];
        for (int i = 0; i < labels.length; i++) labels[i] = pendingLabel(rows.get(i));
        new OrbitSheet.Builder(activity).setTitle("Исходящие").setItems(labels, (dialog, which) -> inspect(rows.get(which)))
                .setNegativeButton("Закрыть", null).show();
    }

    private void inspect(ChatSendQueue.Item<ChatSubmission> item) {
        if (closed || !pendingRows().contains(item)) return;
        String title = pendingLabel(item);
        var prompt = new OrbitSheet.Builder(activity).setTitle("Исходящие")
                .setMessage(item.error == null ? title : title + "\n\n" + item.error)
                .setNegativeButton("Закрыть", null);
        if (!item.staging() && !item.sending()) {
            outbox.inspecting(item, true);
            prompt.setOnDismissListener(dialog -> {
                outbox.inspecting(item, false);
                if (!closed) dispatch(item.media);
            });
        }
        if (!item.staging() && item.error != null) prompt.setPositiveButton("Повторить", (dialog, which) -> {
            if (!closed && outbox.retry(item)) enqueue(item);
        });
        if (!item.staging() && !item.sending()) prompt.destructive(OrbitSheet.BUTTON_NEUTRAL, "Убрать из очереди", (dialog, which) -> {
            if (!closed) removeSubmission(item);
        });
        prompt.show();
    }

    private void scheduleRead() {
        ui.removeCallbacks(acknowledge);
        if (active && !closed && conversation != null) ui.postDelayed(acknowledge, 300);
    }

    private void markVisible() {
        if (!active || marking || !activity.hasWindowFocus() || conversation == null || list == null) return;
        var peer = inbox.peer(conversation);
        if (peer != null && peer.unread > 0 && peer.current()) {
            for (int i = adapter.displayed.size() - 1; i >= 0; --i) {
                var item = adapter.displayed.get(i);
                if (item.optBoolean("outgoing") || !item.has("networkLine") &&
                        !peer.key().equals(item.optString("mirrorPeer"))) continue;
                int index = i + adapter.historyOffset();
                if (index >= list.getFirstVisiblePosition() && index <= list.getLastVisiblePosition())
                    NetworkSession.current().markRead(peer.profile, peer.peer, peer.session);
                break;
            }
        }
        if (networkOnly()) return;
        List<String> keys = new ArrayList<>();
        for (int position = list.getFirstVisiblePosition(); position <= list.getLastVisiblePosition() && keys.size() < PAGE_SIZE; position++) {
            JSONObject item = adapter.at(position);
            if (item != null && item.optBoolean("unread")) {
                String key = item.optString("key");
                if (!acknowledged.contains(key)) keys.add(key);
            }
        }
        if (keys.isEmpty()) return;
        marking = true;
        String id = conversation.optString("id");
        var current = link;
        run(writes, () -> current.markRead(id, keys), response -> {
            marking = false;
            if ("read".equals(response.optString("state"))) {
                if (acknowledged.size() > 900) acknowledged.clear();
                acknowledged.addAll(keys);
                scheduleRead();
            } else if ("denied".equals(response.optString("state"))) denied.run();
        }, error -> marking = false);
    }

    private int indexOf(String key) {
        for (int i = 0; i < history.size(); i++) if (key.equals(history.get(i).optString("key"))) return i;
        return -1;
    }

    private void setNotice(String value) {
        notice = value;
        showNotice();
    }

    private void setAttachmentNotice(String value) {
        attachmentNotice = value;
        showNotice();
    }

    private void showNotice() {
        if (status == null) return;
        String value = attachmentNotice.isEmpty() ? notice : attachmentNotice;
        if (!TextUtils.equals(status.getText(), value)) status.setText(value);
        int visibility = value.isEmpty() ? View.GONE : View.VISIBLE;
        if (status.getVisibility() != visibility) status.setVisibility(visibility);
    }

    private static ArrayList<JSONObject> items(JSONArray rows) {
        var result = new ArrayList<JSONObject>();
        for (int i = 0; i < rows.length(); i++) {
            JSONObject item = rows.optJSONObject(i);
            if (item != null) result.add(item);
        }
        return result;
    }

    private <T> void run(ExecutorService executor, Callable<T> operation, Consumer<T> success, Consumer<Exception> failure) {
        run(executor, operation, success, failure, ignored -> { });
    }

    private <T> void run(ExecutorService executor, Callable<T> operation, Consumer<T> success,
                         Consumer<Exception> failure, Consumer<T> discard) {
        int route = linkGeneration;
        executor.execute(() -> {
            try {
                T value = operation.call();
                activity.runOnUiThread(() -> {
                    if (!closed && linkGeneration == route) success.accept(value);
                    else discard.accept(value);
                });
            } catch (Exception error) {
                ui.post(() -> { if (!closed && linkGeneration == route) failure.accept(error); });
            }
        });
    }

    private int dp(int value) { return activity.dp(value); }

    private final class Rows extends BaseAdapter {
        private final boolean detail;

        private List<JSONObject> displayed;
        private boolean earlier;
        Rows(boolean detail) { this.detail = detail; project(); }

        private void project() {
            if (detail) {
                displayed = inbox.display(conversation, history);
                earlier = moreHistory || inbox.hasOlder(conversation);
            } else {
                displayed = conversations;
                connectedPeers = inbox.extras(conversations);
            }
        }

        int index(String key) {
            if (key == null) return -1;
            for (int i=0; i<displayed.size(); i++) if (key.equals(displayed.get(i).optString("key"))) return i;
            return -1;
        }

        int historyOffset() { return earlier ? 1 : 0; }

        JSONObject at(int index) {
            int row = index - historyOffset() - (detail ? 0 : connectedPeers.size());
            var data = displayed;
            return row >= 0 && row < data.size() ? data.get(row) : null;
        }

        String keyAt(int index) {
            JSONObject row = at(index);
            return row == null ? null : row.optString("key");
        }

        @Override public int getCount() {
            return detail ? displayed.size() + historyOffset() : connectedPeers.size() + conversations.size() + (moreChats ? 1 : 0);
        }

        @Override public Object getItem(int position) {
            return !detail && position < connectedPeers.size() ? connectedPeers.get(position) : at(position);
        }
        @Override public long getItemId(int position) { return position; }

        @Override public int getItemViewType(int position) {
            if (!detail && position < connectedPeers.size()) return 0;
            JSONObject row = at(position);
            // Attachment controls have individual players, pending media loads and actions.
            // Never hand their views to a different message.
            if (row == null || detail && withMedia(row)) return android.widget.Adapter.IGNORE_ITEM_VIEW_TYPE;
            return 0;
        }

        @Override public void notifyDataSetChanged() {
            if (this == adapter) {
                inbox.invalidate();
                project();
                if (!detail) refreshInboxActions();
            }
            super.notifyDataSetChanged();
        }

        @Override public View getView(int position, View recycled, ViewGroup parent) {
            if (!detail && position < connectedPeers.size()) {
                var peer = connectedPeers.get(position);
                var view = recycled instanceof InboxRow ? (InboxRow)recycled : new InboxRow();
                view.bind(peer.name, peer.detail, peer.unread, false, peer);
                return view;
            }
            JSONObject row = at(position);
            if (row == null) {
                var more = activity.label(detail ? "Показать ранние сообщения" : "Ещё чаты", 13, MainActivity.MINT, true);
                more.setGravity(Gravity.CENTER);
                more.setPadding(dp(8), dp(13), dp(8), dp(13));
                return more;
            }
            if (detail) {
                boolean media = withMedia(row);
                var bubble = !media && recycled instanceof MessageRow ? (MessageRow)recycled : new MessageRow();
                bubble.bind(parent, row, media);
                return bubble;
            }
            var view = recycled instanceof InboxRow ? (InboxRow)recycled : new InboxRow();
            boolean group = row.optBoolean("group");
            var peer = inbox.peer(row);
            String id = row.optString("id");
            boolean direct = standalone != null && !group && standalone.coordinator.approved(standalone.savedContact(id));
            String detail = row.optBoolean("invited") ? "Приглашение" : group ? "Группа" :
                    !row.optBoolean("canSend") ? "Контакт заблокирован" :
                    direct && OrbitChatPeers.activeContact(id) ? "На связи  ·  Интернет" :
                    standalone != null && standalone.recentlyReached(row.optString("id")) ? "В сети  ·  Локальная сеть" :
                    peer != null ? peer.detail : direct ? "Локальная сеть или интернет" : "Личный чат";
            view.bind(row.optString("name"), detail, row.optInt("unread") + (peer == null ? 0 : peer.unread)
                    + (direct ? OrbitChatPeers.contactUnread(id) : 0), group, row);
            return view;
        }
    }

    private static boolean withMedia(JSONObject row) {
        return row.has("photo") || row.has("voice") || row.has("audio") || row.has("file");
    }

    /** Inbox cells keep their child views, backgrounds and measurements while scrolling. */
    private final class InboxRow extends LinearLayout {
        final MobileAppearance look = activity.connectionTheme();
        final ChatAvatarView avatar = new ChatAvatarView(activity, 17);
        final TextView title = activity.label("", 16, MainActivity.PAPER, true);
        final TextView detail = activity.label("", 12, MainActivity.MUTED, false);
        final TextView badge = activity.label("", 12, MainActivity.MINT, true);
        final LinearLayout bar = new LinearLayout(activity);
        boolean highlighted, squared;

        InboxRow() {
            super(activity);
            setPadding(0, dp(3), 0, dp(3));
            setBaselineAligned(false);
            title.setSingleLine(true);
            title.setEllipsize(TextUtils.TruncateAt.END);
            detail.setSingleLine(true);
            detail.setEllipsize(TextUtils.TruncateAt.END);
            var name = activity.column();
            name.addView(title);
            activity.add(name, detail, 2);
            bar.setGravity(Gravity.CENTER_VERTICAL);
            bar.setBaselineAligned(false);
            bar.setPadding(dp(12), dp(10), dp(12), dp(10));
            avatar.setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
            avatar.setGravity(Gravity.CENTER);
            var place = new LayoutParams(dp(44), dp(44));
            place.rightMargin = dp(12);
            bar.addView(avatar, place);
            bar.addView(name, new LayoutParams(0, -2, 1));
            badge.setGravity(Gravity.CENTER);
            badge.setPadding(dp(8), dp(4), dp(8), dp(4));
            badge.setMinWidth(dp(25));
            badge.setTextColor(look.accentText());
            badge.setBackground(activity.shape(MainActivity.MINT, 14, 0));
            bar.addView(badge);
            addView(bar, new LayoutParams(-1, -2));
        }

        void bind(String name, String caption, int unread, boolean group, Object target) {
            setTag(target);
            boolean marked = unread > 0;
            if (bar.getBackground() == null || highlighted != marked) {
                highlighted = marked;
                bar.setBackground(MobileConnections.glass(activity, look, 19, marked));
            }
            if (avatar.getBackground() == null || squared != group) {
                squared = group;
                avatar.setBackground(MobileConnections.glass(activity, look, group ? 14 : 24, true));
            }
            title.setText(name);
            var row = target instanceof JSONObject ? (JSONObject)target : null;
            var peer = target instanceof OrbitChatPeers ? (OrbitChatPeers)target : inbox.peer(row);
            avatar.bind(name, avatarKey(row, peer));
            detail.setText(caption);
            badge.setVisibility(marked ? VISIBLE : GONE);
            if (marked) {
                badge.setText(unread > 99 ? "99+" : Integer.toString(unread));
                badge.setContentDescription(unread + " непрочитанных");
            }
        }
    }


    private void bindAttachment(LinearLayout card, JSONObject attachment, boolean outgoing, Kind kind) {
        boolean photo = kind == Kind.PHOTO, playable = attachment.optBoolean("canView");
        if (photo && playable) addInlinePhoto(card, attachment);
        if (!photo || !playable) {
            String title = photo ? "Фото" : kind == Kind.VOICE ?
                    "Голосовое  ·  " + ChatVoiceClip.duration(attachment.optInt("duration")) : attachment.optString("name");
            var name = activity.label(title, 14, MainActivity.PAPER, true);
            name.setMaxWidth((int)(activity.getResources().getDisplayMetrics().widthPixels * .71));
            name.setMaxLines(2);
            name.setEllipsize(TextUtils.TruncateAt.END);
            activity.add(card, name, 1);
        }
        var actions = new LinearLayout(activity);
        String state = attachment.optString("state");
        if (kind == Kind.FILE) {
            activity.add(card, activity.label(android.text.format.Formatter.formatShortFileSize(activity, attachment.optLong("length")),
                    11, MainActivity.MUTED, false), 2);
        }
        if (kind == Kind.FILE && playable) {
            actions.addView(activity.button("Сохранить…", false, view -> exportFile(attachment)));
        } else if (!photo && playable) {
            boolean playing = attachment.optString("id").equals(voicePlaybackKey);
            actions.addView(activity.button(playing ? "Остановить" : "Слушать", false,
                    view -> requestAttachment(attachment, "view", kind)));
        } else if (!outgoing && "offered".equals(state)) {
            actions.addView(activity.button("Принять", true, view -> requestAttachment(attachment, "accept", kind)));
            var decline = activity.button("Отклонить", false, view -> requestAttachment(attachment, "decline", kind));
            var position = new LinearLayout.LayoutParams(-2, -2);
            position.leftMargin = dp(5);
            actions.addView(decline, position);
        }
        if (actions.getChildCount() != 0) activity.add(card, actions, 4);
        String label = "";
        if ("queued".equals(state)) label = "В очереди";
        else if ("offered".equals(state)) label = outgoing ? "Ждём согласия" : "";
        else if ("accepted".equals(state)) label = standalone == null ? "Передаётся через ПК" : "Передаётся";
        else if ("complete".equals(state) && outgoing && standalone != null) label = "Получено";
        else if ("partial".equals(state)) label = "Получено не всеми";
        else if ("declined".equals(state)) label = "Отклонено";
        else if ("cancelled".equals(state)) label = "Отменено";
        else if ("failed".equals(state)) label = "Не доставлено";
        if (!label.isEmpty()) activity.add(card, activity.label(label, 11, MainActivity.MUTED, false), 3);
    }

    private void addInlinePhoto(LinearLayout card, JSONObject photo) {
        if (conversation == null) return;
        String chat = conversation.optString("id");
        String id = photo.optString("id");
        String key = chat + "/" + id;
        Bitmap bitmap = inlinePhotos.get(key);
        Integer attempts = photoFailures.get(key);
        if (bitmap == null && attempts != null && attempts >= 3) {
            activity.add(card, activity.button("Открыть фото", false, view -> requestPhoto(photo, "view")), 3);
            return;
        }
        int available = list == null || list.getWidth() == 0 ? activity.getResources().getDisplayMetrics().widthPixels : list.getWidth();
        int width = Math.min(dp(245), Math.max(dp(112), available * 7 / 10 - dp(18)));
        var bounds = new LinearLayout.LayoutParams(width, width * 3 / 5);
        if (bitmap != null) {
            var preview = new ImageView(activity);
            preview.setContentDescription("Открыть фото");
            preview.setBackground(activity.shape(0xFF17303A, 10, MainActivity.STROKE));
            preview.setClipToOutline(true);
            preview.setScaleType(ImageView.ScaleType.FIT_CENTER);
            preview.setImageBitmap(bitmap);
            preview.setOnClickListener(view -> requestPhoto(photo, "view"));
            card.addView(preview, bounds);
            return;
        }
        var pending = activity.label(attempts == null ? "Загружаем фото…" : "Ждём ответ ПК…",
                13, MainActivity.MUTED, false);
        pending.setGravity(Gravity.CENTER);
        pending.setBackground(activity.shape(0xFF17303A, 10, MainActivity.STROKE));
        card.addView(pending, bounds);
        if (!active || photoRequests.size() >= 3 || photoRequests.containsKey(key)) return;
        Object ticket = new Object();
        photoRequests.put(key, ticket);
        var current = link;
        run(mediaReads, () -> {
            var reply = current.viewPhoto(chat, id);
            return new ImageResult(reply.status, reply.bytes == null ? null : ChatPhotoDraft.preview(reply.bytes));
        }, result -> {
            if (photoRequests.get(key) != ticket) return;
            String state = result.status.optString("state");
            if ("denied".equals(state)) { denied.run(); return; }
            finishPreview(key, ticket, result.bitmap, "busy".equals(state) || "unavailable".equals(state));
        }, error -> finishPreview(key, ticket, null,
                error instanceof IOException && !(error instanceof javax.net.ssl.SSLHandshakeException)));
    }

    private void finishPreview(String key, Object ticket, Bitmap image, boolean transientError) {
        if (photoRequests.get(key) != ticket) return;
        if (image != null) {
            photoFailures.remove(key);
            inlinePhotos.put(key, image);
        } else if (active) {
            Integer prior = photoFailures.get(key);
            int attempts = transientError && standalone == null ? (prior == null ? 1 : prior + 1) : 3;
            photoFailures.put(key, attempts);
            if (attempts < 3) {
                // A rebind during backoff cannot start another read. On expiry
                // only visible bubbles will ask for the photo again.
                ui.postDelayed(() -> {
                    if (photoRequests.remove(key, ticket) && active && adapter != null) adapter.notifyDataSetChanged();
                }, attempts == 1 ? 600 : 1800);
                if (adapter != null) adapter.notifyDataSetChanged();
                return;
            }
        }
        photoRequests.remove(key);
        if (active && adapter != null) adapter.notifyDataSetChanged();
    }

    private void cancelPreviews() {
        photoRequests.clear();
        photoFailures.evictAll();
    }

    private void requestAttachment(JSONObject attachment, String action, Kind kind) {
        if (kind == Kind.PHOTO) requestPhoto(attachment, action);
        else if (kind == Kind.FILE) requestFile(attachment, "accept".equals(action));
        else requestSound(attachment, action, kind == Kind.AUDIO);
    }

    private void requestFile(JSONObject attachment, boolean accept) {
        if (!active || photoAction || conversation == null) return;
        var current = link;
        int view = viewGeneration;
        String chat = conversation.optString("id"), id = attachment.optString("id");
        photoAction = true;
        run(writes, () -> current.decideFile(chat, id, accept), response -> {
            photoAction = false;
            if (!active || view != viewGeneration) return;
            String result = response.optString("state");
            if ("denied".equals(result)) { denied.run(); return; }
            if ("updated".equals(result)) {
                setNotice(accept ? "Ждём файл от отправителя." : "Файл отклонён.");
                schedule(0);
            } else setNotice("busy".equals(result) ? "Хранилище вложений заполнено. Освободи место в чате." :
                    "Файл уже недоступен.");
        }, error -> {
            photoAction = false;
            if (active && view == viewGeneration) setNotice("Не удалось обновить передачу файла.");
        });
    }

    private void exportFile(JSONObject attachment) {
        if (!active || exportingFile || conversation == null) return;
        var current = link;
        int view = viewGeneration, route = linkGeneration;
        String chat = conversation.optString("id"), id = attachment.optString("id"), name = attachment.optString("name");
        long length = attachment.optLong("length", -1);
        if (!ChatFileDraft.validName(name) || !ChatFileDraft.validSize(length)) return;
        exportingFile = true;
        if (activity.saveChatFile(name, (uri, cleanup) -> {
            cleanup.run();
            if (uri == null || closed || route != linkGeneration) {
                if (route == linkGeneration) exportingFile = false;
                return;
            }
            if (view == viewGeneration) setNotice("Сохраняем файл…");
            run(mediaReads, () -> {
                boolean saved = false;
                try {
                    String state;
                    try (var output = activity.getContentResolver().openOutputStream(uri, "wt")) {
                        if (output == null) throw new IOException("Хранилище недоступно.");
                        state = current.downloadFile(chat, id, length, output).optString("state");
                    }
                    saved = "file".equals(state);
                    return state;
                } finally {
                    if (!saved) discardIncompleteExport(uri);
                }
            }, state -> {
                exportingFile = false;
                if ("denied".equals(state)) { denied.run(); return; }
                if (view != viewGeneration) return;
                setNotice("");
                String message = "file".equals(state) ? "Файл сохранён." : "Файл ещё недоступен.";
                android.widget.Toast.makeText(activity, message, android.widget.Toast.LENGTH_SHORT).show();
            }, error -> {
                exportingFile = false;
                if (view != viewGeneration) return;
                setNotice("");
                android.widget.Toast.makeText(activity, "Не удалось сохранить файл.", android.widget.Toast.LENGTH_SHORT).show();
            });
        })) return;
        exportingFile = false;
        setNotice("Выбор места сохранения недоступен.");
    }

    private void discardIncompleteExport(Uri uri) {
        var resolver = activity.getContentResolver();
        try {
            if (android.provider.DocumentsContract.deleteDocument(resolver, uri)) return;
        } catch (Exception ignored) { }
        try (var incomplete = resolver.openOutputStream(uri, "wt")) {
            // Providers that cannot delete the newly created document may still truncate it.
        } catch (Exception ignored) { }
    }

    private void requestSound(JSONObject attachment, String action, boolean audio) {
        if (!active || conversation == null) return;
        int view = viewGeneration;
        String chat = conversation.optString("id");
        String id = attachment.optString("id");
        var current = link;
        if (!"view".equals(action)) {
            if (photoAction) return;
            boolean accept = "accept".equals(action);
            photoAction = true;
            run(writes, () -> current.decideSound(chat, id, accept, audio), response -> {
                photoAction = false;
                if (!active || view != viewGeneration) return;
                if ("denied".equals(response.optString("state"))) { denied.run(); return; }
                if ("updated".equals(response.optString("state"))) {
                    setNotice(accept ? "Ждём аудио от отправителя." : "Аудио отклонено.");
                    schedule(0);
                } else setNotice("Аудио уже недоступно.");
            }, error -> {
                photoAction = false;
                if (active && view == viewGeneration) setNotice("Не удалось обновить вложение.");
            });
            return;
        }
        if (id.equals(voicePlaybackKey)) {
            stopVoicePlayback();
            return;
        }
        if (recording != null) return;
        int generation = ++voicePlaybackGeneration;
        run(mediaReads, () -> current.viewSound(chat, id, audio), result -> {
            if (!active || view != viewGeneration || generation != voicePlaybackGeneration) return;
            if ("denied".equals(result.status.optString("state"))) { denied.run(); return; }
            byte[] bytes = result.bytes;
            if (bytes != null && !(audio ? ChatAudioDraft.valid(attachment.optString("name"), bytes) : ChatVoiceClip.valid(bytes))) {
                setNotice("Аудиовложение повреждено.");
                return;
            }
            toggleSound(id, bytes, audio);
        }, error -> {
            if (active && view == viewGeneration && generation == voicePlaybackGeneration)
                setNotice("Не удалось открыть аудио.");
        });
    }

    private void requestPhoto(JSONObject photo, String action) {
        if (photoAction || !active || conversation == null) return;
        var current = link;
        int view = viewGeneration, mutation = historyMutation;
        String chat = conversation.optString("id");
        String id = photo.optString("id");
        photoAction = true;
        boolean opening = "view".equals(action);
        setNotice(opening ? "Открываем фото…" : "Обновляем вложение…");
        run(writes, () -> {
            if (!opening) return new ImageResult(current.decidePhoto(chat, id, "accept".equals(action)), null);
            var result = current.viewPhoto(chat, id);
            if (result.bytes == null) return new ImageResult(result.status, null);
            return new ImageResult(result.status, ChatPhotoDraft.view(result.bytes), ChatPhotoDraft.preview(result.bytes));
        }, result -> {
            photoAction = false;
            if (view != viewGeneration || mutation != historyMutation || !active) return;
            if ("denied".equals(result.status.optString("state"))) { denied.run(); return; }
            if (result.bitmap != null) {
                String key = chat + "/" + id;
                photoRequests.remove(key);
                photoFailures.remove(key);
                inlinePhotos.put(key, result.preview);
                if (adapter != null) adapter.notifyDataSetChanged();
                var image = new ImageView(activity);
                image.setImageBitmap(result.bitmap);
                image.setAdjustViewBounds(true);
                image.setScaleType(ImageView.ScaleType.FIT_CENTER);
                image.setMaxHeight((int)(activity.getResources().getDisplayMetrics().heightPixels * .66));
                new OrbitSheet.Builder(activity).setTitle("Фото").setView(image).setPositiveButton("Закрыть", null).show();
                setNotice("");
            } else if ("updated".equals(result.status.optString("state"))) {
                setNotice(standalone == null ? "Запрос передан на ПК." :
                        "accept".equals(action) ? "Ждём фото от отправителя." : "Фото отклонено.");
                schedule(0);
            } else setNotice("Фото пока недоступно.");
        }, error -> {
            photoAction = false;
            if (view == viewGeneration && active) setNotice(standalone == null ?
                    "Не удалось открыть фото через ПК." : "Не удалось открыть фото.");
        });
    }

    private static final class ImageResult {
        final JSONObject status;
        final Bitmap bitmap, preview;
        ImageResult(JSONObject status, Bitmap bitmap) { this(status, bitmap, null); }
        ImageResult(JSONObject status, Bitmap bitmap, Bitmap preview) {
            this.status = status;
            this.bitmap = bitmap;
            this.preview = preview;
        }
    }

    private boolean canDelete() { return standalone != null || activity.canDeleteChatMessages(); }

    private boolean messageOptions(JSONObject row) {
        if (row == null || !active) return false;
        String text = row.optString("text");
        if (!canDelete() && text.isEmpty()) return false;
        var selected = conversation;
        var menu = new OrbitSheet.Builder(activity).setTitle("Сообщение");
        if (!text.isEmpty()) menu.add("Скопировать текст", OrbitSymbol.COPY,
                () -> OrbitSheet.copy(activity, "Сообщение", text));
        if (canDelete()) menu.add("Удалить у себя", OrbitSymbol.DELETE, () -> {
            if (selected == conversation) confirmDelete(row);
        });
        menu.show();
        return true;
    }

    private void confirmDelete(JSONObject row) {
        var selected = conversation;
        if (selected == null || deleting || !active || !canDelete()) return;
        new OrbitSheet.Builder(activity).setTitle("Удалить у себя?")
                .setNegativeButton("Отмена", null)
                .destructive(OrbitSheet.BUTTON_POSITIVE, "Удалить", (dialog, button) -> {
                    if (selected != conversation || !active) return;
                    var peer = inbox.peer(conversation);
                    if (row.has("mirrorLine")) {
                        if (peer == null || !peer.current() || !peer.key().equals(row.optString("mirrorPeer"))) {
                            setNotice("Подключение изменилось. Откройте чат заново.");
                            return;
                        }
                        NetworkSession.current().delete(peer.profile, peer.peer, peer.session, row.optString("mirrorLine"), error -> {
                            if (selected != conversation || !active) return;
                            if (!error.isEmpty()) { setNotice(error); return; }
                            deleteMessage(selected.optString("id"), row.optString("key"));
                        });
                        return;
                    }
                    if (!row.has("networkLine")) { deleteMessage(selected.optString("id"), row.optString("key")); return; }
                    String line = row.optString("networkLine");
                    if (peer == null || !peer.current() || !row.optString("key").equals(peer.key() + "/" + line)) return;
                    NetworkSession.current().delete(peer.profile, peer.peer, peer.session, line, error -> {
                        if (selected == conversation && active && !error.isEmpty()) setNotice(error);
                    });
                }).show();
    }

    private void deleteMessage(String chat, String key) {
        if (key.isEmpty() || deleting) return;
        int view = viewGeneration;
        var current = link;
        deleting = true;
        run(writes, () -> current.deleteMessage(chat, key), response -> {
            deleting = false;
            if (view != viewGeneration || !active) return;
            if ("denied".equals(response.optString("state"))) { denied.run(); return; }
            if (!"deleted".equals(response.optString("state"))) {
                setNotice("Не удалось удалить сообщение.");
                return;
            }
            historyMutation++;
            inlinePhotos.evictAll();
            cancelPreviews();
            long revision = response.optLong("historyRevision", historyRevision);
            if (revision > historyRevision + 1 && historyRevision >= 0) {
                history.clear();
                moreHistory = false;
            } else history.removeIf(row -> key.equals(row.optString("key")));
            inbox.invalidate();
            historyRevision = revision;
            latestPage = "";
            acknowledged.remove(key);
            stopVoicePlayback();
            adapter.notifyDataSetChanged();
            schedule(0);
        }, error -> {
            deleting = false;
            if (active && view == viewGeneration) setNotice("Не удалось удалить сообщение.");
        });
    }

    private final class MessageRow extends LinearLayout {
        final LinearLayout card = activity.column();
        final TextView byline = activity.label("", 12, MainActivity.MINT, true);
        final TextView content = activity.label("", 15, MainActivity.PAPER, false);
        final TextView stamp = activity.label("", 11, MainActivity.MUTED, false);
        JSONObject message, selection;
        boolean sent;

        MessageRow() {
            super(activity);
            setPadding(dp(3), dp(3), dp(3), dp(3));
            card.setPadding(dp(13), dp(9), dp(13), dp(8));
            byline.setSingleLine(true);
            byline.setEllipsize(TextUtils.TruncateAt.END);
            stamp.setGravity(Gravity.RIGHT);
            content.setTextIsSelectable(true);
            content.setCustomSelectionActionModeCallback(new android.view.ActionMode.Callback() {
                @Override public boolean onCreateActionMode(android.view.ActionMode mode, android.view.Menu menu) {
                    selection = message;
                    if (canDelete()) menu.add(0, 0x7f100501, 10, "Удалить у себя");
                    return true;
                }
                @Override public boolean onPrepareActionMode(android.view.ActionMode mode, android.view.Menu menu) { return false; }
                @Override public boolean onActionItemClicked(android.view.ActionMode mode, android.view.MenuItem item) {
                    if (item.getItemId() != 0x7f100501) return false;
                    var selected = selection;
                    mode.finish();
                    if (selected != null && message != null && selected.optString("key").equals(message.optString("key")))
                        confirmDelete(selected);
                    return true;
                }
                @Override public void onDestroyActionMode(android.view.ActionMode mode) { selection = null; }
            });
            card.setOnLongClickListener(anchor -> messageOptions(message));
            stamp.setOnLongClickListener(anchor -> messageOptions(message));
            card.addView(byline);
            addView(card, new LayoutParams(-2, -2));
        }

        void bind(ViewGroup parent, JSONObject row, boolean media) {
            boolean outgoing = row.optBoolean("outgoing");
            if (message == null || sent != outgoing) {
                sent = outgoing;
                setGravity(outgoing ? Gravity.RIGHT : Gravity.LEFT);
                var shape = MobileConnections.glass(activity, activity.connectionTheme(), 17, outgoing);
                float r = dp(17), small = dp(6);
                shape.setCornerRadii(outgoing ? new float[]{r,r,r,r,small,small,r,r} :
                        new float[]{r,r,r,r,r,r,small,small});
                card.setBackground(shape);
            }
            message = row;
            int width = parent.getWidth() > 0 ? parent.getWidth() : activity.getResources().getDisplayMetrics().widthPixels;
            int maximum = Math.min(dp(490), Math.max(dp(120), (int)(width * .74)));
            content.setMaxWidth(maximum);
            byline.setMaxWidth(maximum);
            String author = row.optString("author");
            byline.setVisibility(author.isEmpty() ? GONE : VISIBLE);
            byline.setText(author);
            if (media) {
                JSONObject photo = row.optJSONObject("photo");
                if (photo != null) bindAttachment(card, photo, outgoing, Kind.PHOTO);
                JSONObject voice = row.optJSONObject("voice");
                if (voice != null) bindAttachment(card, voice, outgoing, Kind.VOICE);
                JSONObject audio = row.optJSONObject("audio");
                if (audio != null) bindAttachment(card, audio, outgoing, Kind.AUDIO);
                JSONObject file = row.optJSONObject("file");
                if (file != null) bindAttachment(card, file, outgoing, Kind.FILE);
            }
            if (content.getParent() == null) {
                activity.add(card, content, 0);
                activity.add(card, stamp, 4);
            }
            content.setPadding(0, author.isEmpty() && !media ? 0 : dp(3), 0, 0);
            String text = row.optString("text");
            if (!TextUtils.equals(text, content.getText())) content.setText(text);
            content.setVisibility(text.isEmpty() ? GONE : VISIBLE);
            String time = timeFormat.format(new Date(row.optLong("time")));
            if (row.has("networkLine")) time += " · Orbit";
            String delivery = row.optString("delivery");
            if ("queued".equals(delivery)) time += " · В очереди";
            if ("delivered".equals(delivery)) time += " · Доставлено";
            if ("partial".equals(delivery)) time += " · Доставлено не всем";
            if ("cancelled".equals(delivery)) time += " · Отменено";
            stamp.setText(time);
        }
    }
}
