package dev.orbit.launcher.mobile;

import android.content.Context;
import android.content.SharedPreferences;
import android.os.SystemClock;

import org.json.JSONObject;

import dev.orbit.launcher.mobile.LanAttachment.Kind;
import org.json.JSONArray;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.io.EOFException;
import java.io.File;
import java.io.FileInputStream;
import java.io.OutputStream;
import java.io.RandomAccessFile;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.security.MessageDigest;
import java.net.InetSocketAddress;
import java.net.NetworkInterface;
import java.security.cert.Certificate;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.Executors;
import java.util.concurrent.RejectedExecutionException;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.ScheduledThreadPoolExecutor;
import java.util.concurrent.SynchronousQueue;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;

import javax.net.ssl.SSLServerSocket;
import javax.net.ssl.SSLSocket;

final class LanMessenger implements ChatBackend, AutoCloseable {
    private static final int PORT = 32718, MESSAGE_LIMIT = 2000;
    private static final long DELIVERY_RETRY = 13000, NAME_RETRY = 60000;
    private final LanChatStore store;
    private final LanIdentity identity;
    private final LanAvatars avatars;
    final ContactCoordinator coordinator;
    private final SharedPreferences preferences;
    private final Map<String, LanContact> contacts = new ConcurrentHashMap<>();
    private final Map<String, SSLServerSocket> listeners = new ConcurrentHashMap<>();
    private final Map<String, Long> nameDue = new ConcurrentHashMap<>();
    private final Map<String, Long> retryDue = new ConcurrentHashMap<>();
    private final Map<String, ArrayDeque<Long>> incoming = new HashMap<>();
    private final Map<String, ArrayDeque<Long>> groupOffers = new HashMap<>();
    private final Map<String, ArrayDeque<Long>> callOffers = new HashMap<>();
    private final Map<String, ArrayDeque<Long>> callRejoins = new HashMap<>();
    private final Map<String, ArrayDeque<Long>> callSignals = new HashMap<>();
    private final Map<String, java.util.LinkedHashMap<String, Long>> confirmedCallRoutes = new HashMap<>();
    private final LinkedHashSet<String> receivedCalls = new LinkedHashSet<>();
    private volatile java.util.function.Consumer<LanCallSignal> callReceiver;
    private GroupCallPresence groupCall;
    private String directPeer, directSession;
    private GroupCallProposal groupProposal;
    private final File documents;
    private final Map<String, ArrayDeque<Long>> attachmentOffers = new HashMap<>();
    private final Set<Long> receivingAttachments = ConcurrentHashMap.newKeySet();
    private final java.util.concurrent.Semaphore attachmentSlots = new java.util.concurrent.Semaphore(2);
    private final Set<SSLSocket> sockets = ConcurrentHashMap.newKeySet();
    private final java.util.concurrent.ExecutorService acceptors = Executors.newCachedThreadPool();
    private final ThreadPoolExecutor clients = new ThreadPoolExecutor(0, 4, 20, TimeUnit.SECONDS, new SynchronousQueue<>());
    // Three recipients can progress independently. The fourth slot dispatches new work.
    private final ScheduledThreadPoolExecutor deliveries = new ScheduledThreadPoolExecutor(4);
    private final Set<String> sendingTo = new HashSet<>();
    private final LanDeliveryRetry textRetry = new LanDeliveryRetry();
    private ScheduledFuture<?> textWake;
    private boolean scanQueued, rescan;
    private volatile Runnable onMessages;
    private final ScheduledThreadPoolExecutor routeWorker = new ScheduledThreadPoolExecutor(1);
    private final ScheduledThreadPoolExecutor deadlines = new ScheduledThreadPoolExecutor(1);
    // Two uploads may proceed independently. Idle queues have no polling timer.
    private final ScheduledThreadPoolExecutor attachmentWorker = new ScheduledThreadPoolExecutor(2);
    private final Map<String, LanAttachment> transferring = new HashMap<>();
    private final Map<LanAttachment, SSLSocket> streams = new ConcurrentHashMap<>();
    private final Map<String, Long> attachmentDue = new HashMap<>();
    private ScheduledFuture<?> work, attachmentWork;
    private volatile boolean active, enabled, closed;
    private static final String ROOM_SIGNAL = "network-signal-v1";
    private final Map<String, ArrayDeque<Long>> roomBudget = new HashMap<>();
    private final LinkedHashSet<String> roomReceipts = new LinkedHashSet<>();
    private final ThreadPoolExecutor roomWorkers = new ThreadPoolExecutor(2, 2, 15, TimeUnit.SECONDS,
            new java.util.concurrent.ArrayBlockingQueue<>(20));

    List<String> friendsForNetworks() {
        var peers = new ArrayList<String>();
        if (listening()) for (var c : contacts.values()) if (!c.blocked) peers.add(c.id);
        return peers;
    }

    // These are short-lived requests between authenticated contacts. Keep them out of
    // history, retries for ordinary messages and the workers carrying calls or files.
    void sendRoomSignal(String peer, String data, java.util.function.Consumer<Boolean> sent) {
        long until = SystemClock.elapsedRealtime() + 8500;
        try {
            roomWorkers.execute(() -> {
                boolean ok = false;
                try {
                    var c = permitted(peer);
                    if (listening() && c != null && until > SystemClock.elapsedRealtime()) {
                        var request = frame(ROOM_SIGNAL, UUID.randomUUID().toString(), data);
                        var reply = exchangeFrame(c, request, null, until, c.routes);
                        ok = reply != null && "ack".equals(reply.optString("Kind"));
                    }
                } catch (Exception ignored) { }
                sent.accept(ok);
            });
        } catch (java.util.concurrent.RejectedExecutionException busy) { sent.accept(false); }
    }

    private JSONObject receiveRoomSignal(String peer, String source, JSONObject message, String id) throws Exception {
        if (!listening() || !(message.opt("Text") instanceof String)) return null;
        for (String field : new String[]{"GroupId","Members","CallId","CallAction","File"})
            if (!message.isNull(field)) return null;
        String data = message.getString("Text");
        if (!NetworkSignal.validWire(data)) return null;
        String key = peer + "/" + id;
        if (roomReceipts.contains(key)) return frame("ack", id, null);
        if (!admit(roomBudget, peer, 16, 10000) || !admit(roomBudget, "global", 128, 10000))
            return frame("rate-limited", id, null);
        if (!NetworkDiscovery.lanReceive(this, peer, data)) return null;
        roomReceipts.add(key);
        if (roomReceipts.size()>512) roomReceipts.remove(roomReceipts.iterator().next());
        remember(peer, source, message);
        return frame("ack", id, null);
    }

    private boolean backgroundWork;
    private volatile String title;
    private volatile long revision;
    private volatile List<LanContact.Route> routes = Collections.emptyList();
    private boolean routeReportPending = true;

    LanMessenger(Context context) throws Exception {
        store = new LanChatStore(context);
        documents = new File(context.getFilesDir(), "local-chat-files");
        try {
            for (var contact : store.contacts()) contacts.put(contact.id, contact);
            title = store.title();
            revision = store.revision();
            identity = LanIdentity.open(peer -> permitted(peer) != null);
            purgeDocuments();
        } catch (Exception error) {
            store.close();
            throw error;
        }
        coordinator = new ContactCoordinator(context, this);
        preferences = context.getSharedPreferences("standalone-chat", Context.MODE_PRIVATE);
        avatars = new LanAvatars(context.getApplicationContext(), this);
        enabled = preferences.getBoolean("network", false);
        deliveries.setKeepAliveTime(20, TimeUnit.SECONDS);
        deliveries.setRemoveOnCancelPolicy(true);
        deliveries.allowCoreThreadTimeOut(true);
        roomWorkers.allowCoreThreadTimeOut(true);
        routeWorker.setRemoveOnCancelPolicy(true);
        attachmentWorker.setKeepAliveTime(20, TimeUnit.SECONDS);
        attachmentWorker.allowCoreThreadTimeOut(true);
        attachmentWorker.setRemoveOnCancelPolicy(true);
        deadlines.setRemoveOnCancelPolicy(true);
    }

    boolean enabled() { return enabled; }
    boolean listening() { return !routes.isEmpty() && active && enabled; }
    String title() { return title; }
    String id() { return identity.id; }

    boolean recentlyReached(String peer) {
        return listening() && permitted(peer) != null && !callAddresses(peer, "").isEmpty();
    }

    // Recently seen routes can be stale for up to 30 s. Test the pinned
    // endpoint once before calling when a verified second path also exists.
    void probeCall(String peer, long until, java.util.function.Consumer<MobileCallRoute.Probe> done) {
        try {
            roomWorkers.execute(() -> {
                var result = MobileCallRoute.Probe.UNREACHABLE;
                try {
                    var c = permitted(peer);
                    long left = until - SystemClock.elapsedRealtime();
                    if (c == null) result = MobileCallRoute.Probe.DENIED;
                    else if (listening() && left > 0) {
                        var request = frame("ping", UUID.randomUUID().toString(), null);
                        var reply = exchangeCallFrame(c, request, left, 320);
                        if (reply != null) result = "ack".equals(reply.optString("Kind"))
                                ? MobileCallRoute.Probe.ACK : MobileCallRoute.Probe.DENIED;
                    }
                } catch (Exception ignored) { }
                done.accept(result);
            });
        } catch (RejectedExecutionException stopped) { done.accept(MobileCallRoute.Probe.DENIED); }
    }

    // Chat display and block state only. Delivery and calls require permitted().
    LanContact savedContact(String peer) { return peer == null ? null : contacts.get(peer); }
    LanContact callContact(String peer) { return permitted(peer); }

    private synchronized List<String> callAddresses(String peer, String source) {
        var addresses = new LinkedHashSet<String>();
        if (LanContact.privateAddress(source)) addresses.add(source);
        var verified = confirmedCallRoutes.get(peer);
        if (verified != null) {
            long since = SystemClock.elapsedRealtime() - 30000;
            for (var entry : verified.entrySet()) {
                if (addresses.size() >= 4) break;
                if (entry.getValue() >= since) addresses.add(entry.getKey());
            }
        }
        return new ArrayList<>(addresses);
    }

    List<String> verifyCallAddresses(String peer, String source) {
        return verifyCallAddresses(peer, source, false);
    }

    List<String> verifyCallAddresses(String peer, String source, boolean repairing) {
        var contact = permitted(peer);
        if (contact == null) return Collections.emptyList();
        // The sender just proved the source address on this signal. For
        // restarts re-check any other candidates, even inside the 30s cache.
        var addresses = repairing ? new ArrayList<String>() : callAddresses(peer, source);
        if (repairing && LanContact.privateAddress(source)) addresses.add(source);
        long until = SystemClock.elapsedRealtime() + 1200;
        var routes = new ArrayList<>(contact.routes);
        routes.removeIf(route -> addresses.contains(route.address));
        for (int i = 0; i < routes.size() && addresses.size() < 4; ++i) {
            long now = SystemClock.elapsedRealtime();
            if (now >= until) break;
            var route = routes.get(i);
            if (addresses.contains(route.address)) continue;
            long deadline = now + MobileCallRoute.probeWindow(until - now, routes.size() - i, 450);
            try {
                var request = frame("ping", UUID.randomUUID().toString(), null);
                var reply = exchangeFrame(contact, request, null, deadline, Collections.singletonList(route));
                if (reply != null && "ack".equals(reply.optString("Kind")) && LanContact.privateAddress(route.address))
                    addresses.add(route.address);
            } catch (Exception ignored) { }
        }
        return permitted(peer) == null ? Collections.emptyList() : addresses;
    }

    void receiveCalls(java.util.function.Consumer<LanCallSignal> receiver) { callReceiver = receiver; }

    synchronized void advertiseDirectCall(String peer, String session) {
        directPeer = peer;
        directSession = session;
    }

    synchronized void clearDirectCall(String session) {
        if (session.equals(directSession)) {
            directPeer = null;
            directSession = null;
        }
    }

    LanGroupJoinRetry.Receipt sendCall(String peer, String session, int action, String sdp, int revision,
                     String group, String member, String target) throws Exception {
        var contact = permitted(peer);
        if (contact == null || uuid(session) == null || !LanCallSignal.valid(action, sdp, revision, group) ||
                !LanCallSignal.validMembers(action, session, group, member, target) ||
                (group != null && !canCall(peer, group, action == LanCallSignal.END))) return LanGroupJoinRetry.Receipt.CONTACT;
        var request = frame("call-v2", UUID.randomUUID().toString(), sdp)
                .put("CallId", session).put("CallAction", action).put("CallRevision", revision).put("CallScreenAudio", true)
                .put("GroupId", group).put("CallMember", member).put("CallTarget", target);
        if (action >= LanCallSignal.REPAIR_REQUEST) {
            // A retry must not queue behind a full socket timeout for every old VPN route.
            var reply = exchangeCallFrame(contact, request, 4200, 1300);
            return LanGroupJoinRetry.Receipt.from(reply == null ? null : reply.optString("Kind"));
        }
        return LanGroupJoinRetry.Receipt.from(exchange(contact, request));
    }

    private static final class GroupCallPresence {
        final String group, session;

        GroupCallPresence(String group, String session) {
            this.group = group;
            this.session = session;
        }
    }

    private static final class GroupCallProposal {
        final String group, own;
        String preferred;
        boolean reserved, decided;

        GroupCallProposal(String group, String own) {
            this.group = group;
            this.own = own;
            preferred = own;
        }

        void consider(String candidate, boolean claimsReservation) {
            if (!decided && candidate != null && (!reserved || claimsReservation) &&
                    (claimsReservation != reserved || candidate.compareTo(preferred) < 0)) {
                preferred = candidate;
                reserved = claimsReservation;
            }
        }
    }

    synchronized void proposeGroupCall(String group, String session) {
        groupProposal = new GroupCallProposal(group, session);
    }

    synchronized void advertiseGroupCall(String group, String session) {
        groupCall = new GroupCallPresence(group, session);
        messagesChanged();
    }

    synchronized String localGroupSession(String group) {
        return groupCall != null && groupCall.group.equals(group) ? groupCall.session : null;
    }

    synchronized void clearGroupCall(String group, String session) {
        if (groupCall != null && groupCall.group.equals(group) && groupCall.session.equals(session)) {
            groupCall = null;
            messagesChanged();
        }
        if (groupProposal != null && groupProposal.group.equals(group) && groupProposal.own.equals(session)) groupProposal = null;
    }

    String probeGroupCall(String peer, String group, String proposal) throws Exception {
        return probeGroupCall(peer,group,proposal,2200);
    }

    String readGroupCall(String peer, String group) throws Exception {
        if (!listening()) return null;
        return probeGroupCall(peer,group,null,1050);
    }

    private String probeGroupCall(String peer, String group, String proposal, int budget) throws Exception {
        var contact = permitted(peer);
        if (contact == null || !canCall(peer, group, false)) return null;
        var request = frame("group-call-state", UUID.randomUUID().toString(), null)
                .put("GroupId", group).put("CallProposal", proposal);
        var reply = exchangeCallFrame(contact, request, budget, 900);
        if (reply == null) return null;
        if (proposal != null) {
            synchronized (this) {
                if (groupProposal != null && groupProposal.own.equals(proposal))
                    groupProposal.consider(uuid(reply.optString("CallProposal")), reply.optBoolean("CallReserved"));
            }
        }
        return uuid(reply.optString("CallId"));
    }

    private JSONObject exchangeCallFrame(LanContact contact, JSONObject request, long budget, long perRoute) throws Exception {
        long until = SystemClock.elapsedRealtime() + budget;
        var known = callAddresses(contact.id, null);
        var candidates = new ArrayList<>(contact.routes);
        candidates.sort(Comparator.comparingInt(route -> known.contains(route.address) ? 0 : 1));
        for (int i = 0; i < candidates.size(); i++) {
            long time = SystemClock.elapsedRealtime();
            if (time >= until) break;
            int remaining = candidates.size() - i;
            long deadline = time + MobileCallRoute.probeWindow(until - time, remaining, perRoute);
            var reply = exchangeFrame(contact, request, null, deadline, Collections.singletonList(candidates.get(i)));
            if (reply != null) return reply;
        }
        return null;
    }

    synchronized boolean reserveGroupCall(String session) {
        if (groupProposal == null || !groupProposal.own.equals(session)) return false;
        groupProposal.decided = true;
        groupProposal.reserved = groupProposal.preferred.equals(session);
        return groupProposal.reserved;
    }

    private synchronized boolean canCall(String peer, String group, boolean allowLeft) throws Exception {
        var room = store.group(group, false);
        return room != null && room.members.contains(peer) && room.members.contains(id()) &&
                (room.state == LanGroup.JOINED || (allowLeft && room.state == LanGroup.LEFT));
    }

    private JSONObject groupCallReply(String peer, JSONObject request, String id) throws Exception {
        String group = uuid(request.optString("GroupId"));
        if (group == null || !canCall(peer, group, false)) return null;
        var reply = frame("group-call-state", id, null).put("GroupId", group);
        if (groupCall != null && groupCall.group.equals(group)) return reply.put("CallId", groupCall.session);
        String remote = uuid(request.optString("CallProposal"));
        if (remote != null && groupProposal != null && groupProposal.group.equals(group)) {
            groupProposal.consider(remote, false);
            return reply.put("CallProposal", groupProposal.own).put("CallReserved", groupProposal.decided && groupProposal.reserved);
        }
        return reply;
    }

    List<LanContact> contacts() {
        var list = new ArrayList<>(contacts.values());
        list.sort(Comparator.comparing(LanContact::displayName, String.CASE_INSENSITIVE_ORDER));
        return list;
    }

    synchronized void setActive(boolean value, boolean background) {
        boolean reduced = value && background;
        if (closed || active == value && backgroundWork == reduced) return;
        boolean opening = value && !active;
        if (value != active) MobileDiagnostics.note(value ? MobileJournal.Event.LAN_START : MobileJournal.Event.LAN_STOP);
        active = value;
        backgroundWork = reduced;
        reschedule(opening);
    }

    synchronized void setEnabled(boolean value) {
        if (closed || enabled == value) return;
        MobileDiagnostics.note(value ? MobileJournal.Event.LAN_START : MobileJournal.Event.LAN_STOP,
                value ? MobileJournal.Status.START : MobileJournal.Status.DISABLED);
        enabled = value;
        preferences.edit().putBoolean("network", value).apply();
        reschedule(value);
    }

    private void reschedule(boolean opening) {
        NetworkDiscovery.lanActive(this,networkOn());
        if (work != null) { work.cancel(false); work = null; }
        if (attachmentWork != null) { attachmentWork.cancel(false); attachmentWork = null; }
        if (enabled && active) {
            if (opening) {
                retryDue.clear();
                textRetry.reachable(null);
                announceAll();
            }
            long delay = backgroundWork ? 8000 : 2400;
            work = routeWorker.scheduleWithFixedDelay(this::tick, 0, delay, TimeUnit.MILLISECONDS);
            if (opening) attachmentDue.clear();
            wakeAttachments();
        } else stopNetwork();
    }

    synchronized void rename(String name) {
        store.rename(name);
        title = store.title();
        revision = store.revision();
        announceAll();
    }

    void announceAll() {
        for (var contact : contacts.values()) if (!contact.blocked) nameDue.put(contact.id, 0L);
    }

    String contactCode() throws Exception {
        var local = routes;
        if (local.isEmpty() || !listening()) throw new IOException("Сначала включи сеть и подключись к Wi-Fi или VPN.");
        return new LanContact(id(), title, local, null, revision, false).code();
    }

    synchronized void addContact(String code) throws Exception {
        var card = InternetContact.parse(code);
        var imported = card.peer;
        if (id().equals(imported.id)) throw new IllegalArgumentException("Это твой собственный код.");
        var known = contacts.get(imported.id);
        if (card.universal() && (!coordinator.accepts(card) || known != null && known.blocked))
            throw new IllegalArgumentException("Проверь координатор и блокировку контакта.");
        imported = new LanContact(imported.id, known != null && known.revision > 0 ? known.name : imported.name,
                known != null && imported.routes.isEmpty() ? known.routes : imported.routes,
                known == null ? null : known.alias, known == null ? 0 : known.revision, known != null && known.blocked,
                card.universal() || known == null ? card.server : known.internetServer,
                card.universal() || known == null ? card.key : known.internetKey);
        store.save(imported, known == null);
        contacts.put(imported.id, imported);
        if (known != null && (!known.internetKey.equals(imported.internetKey) ||
                !known.internetServer.equals(imported.internetServer))) TransportActivity.revoke(known.id);
        forgotRetries(imported.id);
        textRetry.reachable(imported.id);
        if (!imported.blocked) nameDue.put(imported.id, 0L);
        wakeOutbox();
    }

    synchronized void alias(String id, String alias) throws Exception {
        var peer = contacts.get(id);
        if (peer == null) return;
        String cleaned = alias.trim();
        if (!cleaned.isEmpty() && !LanContact.validName(cleaned))
            throw new IllegalArgumentException("Псевдоним может содержать до 48 знаков.");
        update(new LanContact(id, peer.name, peer.routes, cleaned.isEmpty() ? null : cleaned, peer.revision, peer.blocked,
                peer.internetServer, peer.internetKey));
    }

    synchronized void block(String id, boolean blocked) throws Exception {
        var peer = contacts.get(id);
        if (peer == null || peer.blocked == blocked) return;
        update(new LanContact(id, peer.name, peer.routes, peer.alias, peer.revision, blocked,
                peer.internetServer, peer.internetKey));
        if (blocked) {
            avatars.revoke(id);
            TransportActivity.revoke(id);
            forgotRetries(id);
            nameDue.remove(id);
            store.blockPending(id);
            interruptStreams(item -> id.equals(item.peer));
        } else nameDue.put(id, 0L);
    }

    synchronized void remove(String id) {
        store.remove(id);
        contacts.remove(id);
        avatars.revoke(id);
        TransportActivity.revoke(id);
        interruptStreams(item -> id.equals(item.peer));
        forgotRetries(id);
        nameDue.remove(id);
        incoming.remove(id);
        groupOffers.remove(id);
        callOffers.remove(id);
        callRejoins.remove(id);
        callSignals.remove(id);
        confirmedCallRoutes.remove(id);
        attachmentOffers.remove(id);
    }

    private void forgotRetries(String id) { retryDue.keySet().removeIf(key -> key.startsWith(id + "/")); }

    synchronized LanGroup group(String chat) throws Exception {
        return chat.startsWith(LanGroup.PREFIX) ? store.group(chat, true) : null;
    }

    boolean canWrite(LanGroup room) {
        return room.state == LanGroup.JOINED && room.members.stream().anyMatch(peer -> permitted(peer) != null);
    }

    synchronized void createGroup(String title, List<String> peers) throws Exception {
        if (!LanContact.validName(title)) throw new IllegalArgumentException("Назови группу. Максимум 48 знаков.");
        var members = new LinkedHashSet<String>();
        members.add(id());
        for (String peer : peers) {
            if (permitted(peer) == null) throw new IllegalArgumentException("Выбери доступные контакты.");
            members.add(peer);
        }
        if (members.size() < 3 || members.size() > LanGroup.CAPACITY)
            throw new IllegalArgumentException("Выбери от 2 до 7 контактов.");
        var room = new LanGroup(UUID.randomUUID().toString(), title.trim(), id(), new ArrayList<>(members), LanGroup.JOINED);
        if (!store.saveGroup(room, true)) throw new IllegalStateException("Достигнут лимит групп.");
    }

    synchronized void decideGroup(String chat, boolean join) throws Exception {
        var room = group(chat);
        if (room == null || room.state == LanGroup.LEFT || join && room.state != LanGroup.INVITED) return;
        if (join && permitted(room.owner) == null)
            throw new IllegalStateException("Организатор должен быть в списке доступных контактов.");
        store.decide(room, join);
        if (!join) interruptStreams(item -> chat.equals(item.chat));
    }

    private boolean readable(String chat) throws Exception {
        if (contacts.containsKey(chat)) return true;
        var room = group(chat);
        return room != null && room.state != LanGroup.LEFT;
    }

    private void update(LanContact contact) throws Exception {
        store.save(contact, false);
        contacts.put(contact.id, contact);
    }

    private LanContact permitted(String id) {
        var contact = contacts.get(id);
        return contact == null || contact.blocked ? null : contact;
    }

    void requestChatAvatar(String id) { avatars.open(id != null && permitted(id) != null ? id : ""); }
    void avatarChanged() { avatars.changed(); }

    boolean canLoadAvatar(String peer) { return listening() && permitted(peer) != null; }
    JSONObject fetchAvatar(String peer, String requestId, String cached) throws Exception {
        var known = permitted(peer);
        if (known == null || !listening()) return null;
        return exchangeFrame(known,frame(LanAvatars.GET,requestId,cached),null,SystemClock.elapsedRealtime()+4200);
    }

    @Override public JSONObject chats(int start) throws Exception { return store.conversations(start); }

    @Override public JSONObject messages(String chat, String before) throws Exception {
        return readable(chat) ? store.history(chat, before) : state("unavailable");
    }

    @Override public synchronized JSONObject sendText(String chat, String text, String requestId) throws Exception {
        text = text.trim();
        if (text.isEmpty() || text.length() > MESSAGE_LIMIT) return state("invalid");
        String id = uuid(requestId);
        if (id == null) return state("invalid");
        var room = group(chat);
        if (room == null) {
            if (permitted(chat) == null) return state("unavailable");
            store.enqueue(chat, id(), id, text, Collections.singletonList(chat), Collections.emptyList());
        } else {
            if (!canWrite(room)) return state("unavailable");
            var peers = new ArrayList<String>();
            var skipped = new ArrayList<String>();
            for (String peer : room.members) {
                if (peer.equals(id())) continue;
                (permitted(peer) != null ? peers : skipped).add(peer);
            }
            store.enqueue(chat, id(), id, text, peers, skipped);
        }
        wakeOutbox();
        return state("queued");
    }

    @Override public JSONObject sendPhoto(String chat, String text, String requestId, byte[] image) throws Exception {
        return queueAttachment(chat, text, requestId, image, Kind.PHOTO, null);
    }

    @Override public JSONObject sendSound(String chat, String text, String requestId, byte[] bytes, String name) throws Exception {
        if (name == null)
            return ChatVoiceClip.valid(bytes) ? queueAttachment(chat, text, requestId, bytes, Kind.VOICE, null) : state("invalid");
        return ChatAudioDraft.valid(name, bytes) ? queueAttachment(chat, text, requestId, bytes, Kind.AUDIO, name) : state("invalid");
    }

    private JSONObject queueAttachment(String chat, String text, String requestId, byte[] data,
                                       Kind kind, String name) throws Exception {
        return queueAttachment(chat, text, requestId, data, data.length, LanAttachment.digest(data), kind, name, null);
    }

    @Override public JSONObject sendFile(String chat, String text, String requestId, ChatFileDraft file) throws Exception {
        return queueAttachment(chat, text, requestId, null, file.length, file.digest, Kind.FILE, file.name, file.source);
    }

    private synchronized JSONObject queueAttachment(String chat, String text, String requestId, byte[] data,
                                                    long length, String digest, Kind kind, String name, File draft) throws Exception {
        String caption = text.trim();
        String request = uuid(requestId);
        if (request == null || caption.length() > MESSAGE_LIMIT || !LanAttachment.validSize(length, kind) ||
                kind == Kind.FILE && !ChatFileDraft.validName(name)) return state("invalid");
        var room = group(chat);
        var peers = new ArrayList<String>();
        if (room == null) {
            if (permitted(chat) != null) peers.add(chat);
        } else if (canWrite(room)) {
            for (String peer : room.members) if (!peer.equals(id()) && permitted(peer) != null) peers.add(peer);
        }
        if (peers.isEmpty()) return state("unavailable");
        File staged = draft == null ? null : document(LanChatStore.documentKey(0, request), false);
        boolean moved = false, queued = false;
        try {
            if (staged != null && !staged.isFile()) {
                Files.move(draft.toPath(), staged.toPath(), StandardCopyOption.ATOMIC_MOVE);
                moved = true;
            }
            queued = store.queueAttachment(chat, id(), request, caption, digest, data, length, peers, kind, name);
            if (queued) wakeAttachments();
            return state(queued ? "queued" : "busy");
        } finally {
            if (moved && !queued) Files.move(staged.toPath(), draft.toPath(), StandardCopyOption.ATOMIC_MOVE);
            purgeDocuments();
        }
    }

    @Override public JSONObject decidePhoto(String chat, String photo, boolean accept) throws Exception {
        return decideAttachment(chat, photo, accept, Kind.PHOTO);
    }

    @Override public JSONObject decideSound(String chat, String id, boolean accept, boolean audio) throws Exception {
        return decideAttachment(chat, id, accept, audio ? Kind.AUDIO : Kind.VOICE);
    }

    @Override public JSONObject decideFile(String chat, String id, boolean accept) throws Exception {
        return decideAttachment(chat, id, accept, Kind.FILE);
    }

    private synchronized JSONObject decideAttachment(String chat, String attachment, boolean accept, Kind kind) throws Exception {
        var offer = store.incomingAttachment(chat, attachmentSequence(attachment));
        if (offer == null || offer.kind != kind || offer.state != LanAttachment.OFFERED || !canTransfer(offer)) return state("unavailable");
        if (accept && kind == Kind.FILE) return state(store.acceptDocument(offer, documents) ? "updated" : "busy");
        return state(store.updateAttachment(offer, accept ? LanAttachment.ACCEPTED : LanAttachment.DECLINED, null) ? "updated" : "unavailable");
    }

    @Override public MediaReply viewPhoto(String chat, String photo) throws Exception {
        byte[] image = readAttachment(chat, photo, Kind.PHOTO);
        return new MediaReply(state(image == null ? "unavailable" : "photo"), image);
    }

    @Override public MediaReply viewSound(String chat, String id, boolean audio) throws Exception {
        byte[] bytes = readAttachment(chat, id, audio ? Kind.AUDIO : Kind.VOICE);
        return new MediaReply(state(bytes == null ? "unavailable" : "sound"), bytes);
    }

    @Override public JSONObject downloadFile(String chat, String id, long expectedLength, OutputStream destination) throws Exception {
        File source;
        long length;
        synchronized (this) {
            if (!readable(chat)) return state("unavailable");
            long sequence = attachmentSequence(id);
            String key = store.documentKey(chat, sequence);
            length = store.documentLength(chat, sequence);
            if (key == null || !ChatFileDraft.validSize(length) || length != expectedLength) return state("unavailable");
            source = document(key, false);
        }
        try (var input = new FileInputStream(source)) {
            if (source.length() != length || ChatFileDraft.copy(input, destination, length, null) != length)
                throw new IOException("Сохранённый файл недоступен.");
        }
        return state("file");
    }

    private File document(String key, boolean partial) throws IOException {
        if (key == null || !key.matches("(in-[1-9][0-9]*|out-[a-f0-9-]{36})"))
            throw new IOException("Файл недоступен.");
        if (!documents.isDirectory() && !documents.mkdirs() && !documents.isDirectory())
            throw new IOException("Хранилище вложений недоступно.");
        return new File(documents, key + (partial ? ".part" : ".blob"));
    }

    private void purgeDocuments() {
        var list = documents.listFiles();
        if (list == null || list.length == 0) return;
        var keep = store.documentKeys();
        for (File file : list) {
            String name = file.getName();
            if ((name.endsWith(".part") || name.endsWith(".blob")) && !keep.contains(name.substring(0, name.length() - 5)))
                file.delete();
        }
    }

    private synchronized byte[] readAttachment(String chat, String attachment, Kind kind) throws Exception {
        return !closed && readable(chat) ? store.attachmentBytes(chat, attachmentSequence(attachment), kind) : null;
    }

    private static long attachmentSequence(String attachment) {
        try { return Long.parseLong(attachment); }
        catch (NumberFormatException ignored) { return 0; }
    }

    private synchronized boolean textActive(LanChatStore.Pending pending) {
        return networkOn() && store.stillPending(pending);
    }

    private synchronized boolean targetActive(String peer, String wire) {
        return networkOn() && permitted(peer) != null && store.pendingAttachment(peer, wire);
    }

    private void interruptStreams(java.util.function.Predicate<LanAttachment> matches) {
        // Closing a TLS stream can block. Never do that on the chat UI thread.
        streams.forEach((item, socket) -> {
            if (matches.test(item)) deadlines.execute(() -> closeSocket(socket));
        });
    }

    private synchronized boolean canTransfer(LanAttachment attachment) throws Exception {
        if (closed) return false;
        if (permitted(attachment.peer) == null) return false;
        if (attachment.group == null) return true;
        var room = group(attachment.chat);
        return room != null && room.state == LanGroup.JOINED && room.members.contains(attachment.peer);
    }

    @Override public synchronized JSONObject deleteMessage(String chat, String key) throws Exception {
        boolean deleted = readable(chat) && store.deleteMessage(chat, key);
        if (deleted) {
            long sequence = LanChatStore.sequence(key);
            interruptStreams(item -> item.message == sequence && chat.equals(item.chat));
            purgeDocuments();
            wakeOutbox();
            wakeAttachments();
        }
        return state(deleted ? "deleted" : "unavailable");
    }

    @Override public JSONObject markRead(String chat, List<String> seen) throws Exception {
        if (!readable(chat)) return state("unavailable");
        store.read(chat, seen);
        return state("read");
    }

    void observeMessages(Runnable listener) { onMessages = listener; }

    private void messagesChanged() {
        var notify = onMessages;
        if (notify != null) notify.run();
    }

    private synchronized void wakeOutbox() {
        if (!listening() || closed || sendingTo.size() >= 3) return;
        if (scanQueued) { rescan = true; return; }
        cancelTextWake();
        scanQueued = true;
        deliveries.execute(this::dispatchMessages);
    }

    private void cancelTextWake() {
        if (textWake != null) { textWake.cancel(false); textWake = null; }
    }

    private void dispatchMessages() {
        long next = Long.MAX_VALUE;
        try {
            // SQLite exposes the oldest undelivered row per recipient and conversation.
            var pending = store.pending();
            var keys = new HashSet<String>();
            for (var message : pending) keys.add(message.peer + "/" + message.conversation);
            synchronized (this) {
                textRetry.retain(keys, SystemClock.elapsedRealtime());
                for (var message : pending) {
                    if (!listening() || closed || sendingTo.size() >= 3) return;
                    String key = message.peer + "/" + message.conversation;
                    if (permitted(message.peer) == null || sendingTo.contains(message.peer)) continue;
                    long due = textRetry.due(key, message.sequence);
                    if (due > SystemClock.elapsedRealtime()) {
                        next = Math.min(next, due);
                        continue;
                    }
                    sendingTo.add(message.peer);
                    deliveries.execute(() -> deliverMessage(message, key));
                }
            }
        } catch (android.database.SQLException error) {
            next = SystemClock.elapsedRealtime() + DELIVERY_RETRY;
        } finally {
            synchronized (this) {
                scanQueued = false;
                if (rescan) { rescan = false; wakeOutbox(); }
                else if (next != Long.MAX_VALUE && listening() && !closed)
                    textWake = deliveries.schedule(this::wakeOutbox,
                            Math.max(1, next - SystemClock.elapsedRealtime()), TimeUnit.MILLISECONDS);
            }
        }
    }

    private void deliverMessage(LanChatStore.Pending pending, String key) {
        try {
            var peer = permitted(pending.peer);
            if (!listening() || peer == null) return;
            var request = frame(pending.group == null ? "text" : "group-text", pending.id, pending.text);
            if (pending.group != null) request.put("GroupId", pending.group);
            String receipt = exchange(peer, request, pending);
            if ("ack".equals(receipt) || pending.group != null && "group-declined".equals(receipt)) {
                store.delivered(pending, "group-declined".equals(receipt));
                MobileDiagnostics.note(MobileJournal.Event.LAN_MESSAGE, "ack".equals(receipt) ?
                        MobileJournal.Status.OK : MobileJournal.Status.DENIED);
                synchronized (this) { textRetry.delivered(key); }
                messagesChanged();
            } else {
                MobileDiagnostics.note(MobileJournal.Event.LAN_MESSAGE, "rate-limited".equals(receipt) ?
                        MobileJournal.Status.LIMITED : MobileJournal.Status.UNREACHABLE);
                synchronized (this) {
                    if (networkOn()) textRetry.failed(key, pending.sequence, SystemClock.elapsedRealtime(), "rate-limited".equals(receipt));
                }
            }
        } catch (Exception error) {
            MobileDiagnostics.failure(MobileJournal.Event.LAN_MESSAGE, error);
            synchronized (this) {
                if (networkOn()) textRetry.failed(key, pending.sequence, SystemClock.elapsedRealtime(), false);
            }
        } finally {
            synchronized (this) {
                sendingTo.remove(pending.peer);
                wakeOutbox();
            }
        }
    }

    private void tick() {
        if (!networkOn()) return;
        try {
            refreshListeners();
            if (!listening()) return;
            long now = SystemClock.elapsedRealtime();
            if (deliverInvitation(now)) {
                wakeOutbox();
                wakeAttachments();
            }
            for (var entry : nameDue.entrySet()) {
                if (!networkOn() || entry.getValue() > now) continue;
                var peer = permitted(entry.getKey());
                if (peer != null && !"ack".equals(exchange(peer, frame("ping", UUID.randomUUID().toString(), null))))
                    nameDue.replace(peer.id, entry.getValue(), now + NAME_RETRY);
                break;
            }
        } catch (Exception ignored) {
            MobileDiagnostics.failure(MobileJournal.Event.LAN_EXCHANGE, ignored);
            // A transient socket or storage error leaves queued messages available for the next pass.
        }
    }

    private boolean deliverInvitation(long now) throws Exception {
        for (var invitation : store.invitations()) {
            var peer = permitted(invitation.peer);
            String key = invitation.peer + "/invite/" + invitation.group.id;
            if (peer == null || retryDue.getOrDefault(key, 0L) > now) continue;
            var request = frame("group-invite", UUID.randomUUID().toString(), invitation.group.name)
                    .put("GroupId", invitation.group.id).put("Members", new JSONArray(invitation.group.members));
            if ("ack".equals(exchange(peer, request))) {
                store.invited(invitation);
                retryDue.remove(key);
                return true;
            }
            retryDue.put(key, SystemClock.elapsedRealtime() + DELIVERY_RETRY);
            break;
        }
        return false;
    }

    private boolean networkOn() { return active && enabled && !closed; }

    private void refreshListeners() throws IOException {
        var available = new LinkedHashSet<String>();
        var adapters = NetworkInterface.getNetworkInterfaces();
        if (adapters == null) {
            MobileDiagnostics.note(MobileJournal.Event.LAN_NO_ROUTE, MobileJournal.Status.OFFLINE);
            stopNetwork();
            return;
        }
        for (var adapter : Collections.list(adapters)) {
            if (!adapter.isUp() || adapter.isLoopback()) continue;
            for (var address : Collections.list(adapter.getInetAddresses()))
                if (LanContact.privateAddress(address)) available.add(address.getHostAddress());
        }
        synchronized (this) {
            if (!networkOn()) return;
            for (var entry : listeners.entrySet()) {
                if (!available.contains(entry.getKey()) && listeners.remove(entry.getKey(), entry.getValue()))
                    closeSocket(entry.getValue());
            }
            for (String address : available) {
                if (listeners.size() >= LanContact.ROUTE_LIMIT) break;
                if (listeners.containsKey(address)) continue;
                SSLServerSocket server = (SSLServerSocket) identity.tls.getServerSocketFactory().createServerSocket();
                try {
                    server.setReuseAddress(true);
                    server.setNeedClientAuth(true);
                    server.setEnabledProtocols(protocols(server.getSupportedProtocols()));
                    server.bind(new InetSocketAddress(address, PORT), 8);
                    listeners.put(address, server);
                    acceptors.execute(() -> accept(address, server));
                } catch (IOException | RuntimeException error) {
                    MobileDiagnostics.failure(MobileJournal.Event.LAN_BIND, error);
                    closeSocket(server);
                }
            }
            var bound = new ArrayList<LanContact.Route>();
            for (String address : listeners.keySet()) bound.add(new LanContact.Route(address, PORT));
            boolean changed = routes.size() != bound.size() || !routes.containsAll(bound);
            routes = bound;
            if (changed || routeReportPending) MobileDiagnostics.note(bound.isEmpty() ? MobileJournal.Event.LAN_NO_ROUTE : MobileJournal.Event.LAN_ROUTES,
                    bound.isEmpty() ? MobileJournal.Status.OFFLINE : MobileJournal.Status.OK);
            routeReportPending = false;
            if (changed) avatars.routeChanged();
            if (changed && !bound.isEmpty()) {
                textRetry.reachable(null);
                announceAll();
                wakeOutbox();
                attachmentDue.clear();
                wakeAttachments();
            }
        }
    }

    private synchronized void stopNetwork() {
        if (attachmentWork != null) { attachmentWork.cancel(false); attachmentWork = null; }
        cancelTextWake();
        routes = Collections.emptyList();
        routeReportPending = true;
        avatars.routeChanged();
        for (var server : listeners.values()) closeSocket(server);
        listeners.clear();
        for (var socket : sockets) closeSocket(socket);
        sockets.clear();
    }

    private void accept(String address, SSLServerSocket server) {
        try {
            while (networkOn() && !server.isClosed()) {
                var socket = (SSLSocket) server.accept();
                if (!LanContact.privateAddress(socket.getInetAddress()) || !networkOn()) { closeSocket(socket); continue; }
                try { clients.execute(() -> receive(socket)); }
                catch (RejectedExecutionException error) { closeSocket(socket); }
            }
        } catch (IOException ignored) {
            // Closing the listener also interrupts accept.
        } finally {
            listeners.remove(address, server);
            closeSocket(server);
        }
    }

    private void receive(SSLSocket socket) {
        sockets.add(socket);
        ScheduledFuture<?> deadline = null;
        try (SSLSocket connection = socket) {
            if (!networkOn()) return;
            deadline = deadlines.schedule(() -> closeSocket(socket), 5, TimeUnit.SECONDS);
            connection.setTcpNoDelay(true);
            connection.setSoTimeout(2500);
            connection.startHandshake();
            String peer = fingerprint(connection);
            if (permitted(peer) == null) return;
            var frame = read(connection);
            if ("file-upload".equals(frame.optString("Kind"))) {
                deadline.cancel(false);
                deadline = null;
                connection.setSoTimeout(LanTransferWatch.IDLE_MS);
                receiveAttachmentBytes(peer, frame, connection);
                return;
            }
            JSONObject reply = receive(peer, connection.getInetAddress().getHostAddress(), frame);
            if (reply != null && networkOn() && permitted(peer) != null) write(connection, reply);
        } catch (Exception ignored) {
            // Bad frames, expired connections, and unknown contacts do not get a reply.
        } finally {
            if (deadline != null) deadline.cancel(false);
            sockets.remove(socket);
        }
    }

    private synchronized JSONObject receive(String peer, String source, JSONObject frame) throws Exception {
        if (!networkOn() || permitted(peer) == null || frame.optInt("Version") != 1) return null;
        String id = uuid(frame.optString("Id"));
        if (id == null) return null;
        String kind = frame.optString("Kind");
        if (ROOM_SIGNAL.equals(kind)) return receiveRoomSignal(peer,source,frame,id);
        if (LanAvatars.GET.equals(kind)) return avatars.reply(peer,id,frame);
        if ("file-offer".equals(kind) || "file-cancel".equals(kind)) {
            var reply = receiveAttachmentControl(peer, frame, "file-cancel".equals(kind));
            if (reply != null) remember(peer, source, frame);
            return reply;
        }
        if ("group-call-state".equals(kind)) return groupCallReply(peer, frame, id);
        if ("direct-call-state".equals(kind))
            return frame(kind, id, null).put("CallId", peer.equals(directPeer) ? directSession : null);
        if ("call-v2".equals(kind) || "call".equals(kind)) {
            var receiver = callReceiver;
            var signal = LanCallSignal.receive(peer, source, frame);
            if (receiver == null || signal == null ||
                    (signal.group != null && !canCall(peer, signal.group, false))) return null;
            String key = peer + "/" + id;
            if (receivedCalls.contains(key)) return frame("ack", id, null);
            if ((signal.action == LanCallSignal.INVITE && !admit(callOffers, peer, 3, 30000)) ||
                    (signal.action == LanCallSignal.DIRECT_REJOIN && !admit(callRejoins, peer, 5, 30000)) ||
                    !admit(callSignals, peer, 34, 10000)) return frame("rate-limited", id, null);
            receivedCalls.add(key);
            if (receivedCalls.size() > 1024) receivedCalls.remove(receivedCalls.iterator().next());
            remember(peer, source, frame);
            receiver.accept(signal);
            return frame("ack", id, null);
        }
        if ("group-invite".equals(kind)) {
            if (!receiveInvite(peer, frame)) return null;
        } else if ("text".equals(kind) && frame.isNull("GroupId") || "group-text".equals(kind)) {
            String text = frame.optString("Text", "");
            if (text.trim().isEmpty() || text.length() > MESSAGE_LIMIT) return null;
            LanGroup room = null;
            if ("group-text".equals(kind)) {
                String groupId = uuid(frame.optString("GroupId"));
                if (groupId == null) return null;
                room = store.group(groupId, false);
                if (room == null || !room.members.contains(peer)) return null;
            }
            String conversation = room == null ? peer : room.conversation();
            if (!store.received(conversation, peer, id)) {
                if (room != null && room.state != LanGroup.JOINED)
                    return room.state == LanGroup.LEFT ? frame("group-declined", id, null) : null;
                if (!admit(incoming, peer, 12, 10000)) return frame("rate-limited", id, null);
                store.receive(conversation, peer, id, text);
                messagesChanged();
            }
        } else if (!"ping".equals(kind)) return null;
        remember(peer, source, frame);
        return frame("ack", id, null);
    }

    private String attachmentChat(String peer, JSONObject request) throws Exception {
        if (request.isNull("GroupId")) return peer;
        String group = uuid(request.optString("GroupId"));
        if (group == null) return null;
        var room = store.group(group, false);
        return room != null && room.members.contains(peer) ? room.conversation() : null;
    }

    private JSONObject receiveAttachmentControl(String peer, JSONObject request, boolean cancel) throws Exception {
        var packet = request.optJSONObject("File");
        String wire = packet == null ? null : uuid(packet.optString("Id"));
        String chat = attachmentChat(peer, request);
        if (wire == null || chat == null) return null;
        var offer = store.incomingAttachment(chat, peer, wire);
        if (cancel) {
            if (offer != null && offer.state >= LanAttachment.COMPLETE) return attachmentResult(request, wire, offer.state);
            if (offer != null) {
                if (store.updateAttachment(offer, LanAttachment.CANCELLED, null)) {
                    interruptStreams(item -> item.message == offer.message);
                    messagesChanged();
                }
                if (offer.kind == Kind.FILE) purgeDocuments();
            }
            else if (!store.received(chat, peer, wire)) {
                if (!admit(attachmentOffers, peer, 6, 60000)) return null;
                store.cancelAttachmentOffer(chat, peer, wire);
            }
            return attachmentResult(request, wire, LanAttachment.CANCELLED);
        }
        boolean voice = packet.optBoolean("Voice"), photo = packet.optBoolean("Photo");
        String name = packet.optString("Name");
        long length = packet.optLong("Length", -1);
        boolean document = packet.optBoolean("Document");
        if (voice && photo || document && (photo || voice))
            return attachmentResult(request, wire, LanAttachment.DECLINED);
        Kind kind = voice ? Kind.VOICE : photo ? Kind.PHOTO :
                !document && ChatAudioDraft.supportedName(name) && LanAttachment.validSize(length, Kind.AUDIO) ? Kind.AUDIO : Kind.FILE;
        if ((kind == Kind.FILE || kind == Kind.AUDIO) && (!ChatFileDraft.validName(name) || !LanAttachment.validSize(length, kind)))
            return attachmentResult(request, wire, LanAttachment.DECLINED);
        String digest = LanAttachment.offeredDigest(packet);
        String caption = LanAttachment.caption(request);
        if (kind == Kind.VOICE && !ChatVoiceClip.NAME.equals(name) || kind == Kind.PHOTO && !LanAttachment.PHOTO_NAME.equals(name) ||
                !LanAttachment.validSize(length, kind) ||
                digest == null || request.optString("Text", "").length() > MESSAGE_LIMIT) return null;
        if (offer != null) return attachmentResult(request, wire, offer.kind == kind && offer.length == length &&
                offer.name.equals(name) &&
                offer.digest.equals(digest) && offer.caption.equals(caption) ? offer.state : LanAttachment.DECLINED);
        var room = group(chat);
        if (room != null && room.state != LanGroup.JOINED)
            return room.state == LanGroup.INVITED ? null : attachmentResult(request, wire, LanAttachment.DECLINED);
        if (store.received(chat, peer, wire)) return attachmentResult(request, wire, LanAttachment.CANCELLED);
        if (!admit(attachmentOffers, peer, 6, 60000)) return null;
        boolean added = store.receiveAttachment(chat, peer, wire, caption, digest, length, kind, kind == Kind.FILE || kind == Kind.AUDIO ? name : null);
        // A temporary capacity limit is not the recipient's decision to decline.
        if (!added) return null;
        purgeDocuments();
        messagesChanged();
        return attachmentResult(request, wire, LanAttachment.OFFERED);
    }

    private JSONObject attachmentResult(JSONObject request, String wire, int state) throws Exception {
        return attachmentResult(request, wire, state, 0);
    }

    private JSONObject attachmentResult(JSONObject request, String wire, int state, long offset) throws Exception {
        var result = frame("file-result", request.getString("Id"), null).put("File", LanAttachment.packet(wire, state, offset));
        if (!request.isNull("GroupId")) result.put("GroupId", request.getString("GroupId"));
        return result;
    }

    private void receiveAttachmentBytes(String peer, JSONObject request, SSLSocket socket) throws Exception {
        var packet = request.optJSONObject("File");
        String wire = packet == null ? null : uuid(packet.optString("Id"));
        if (request.optInt("Version") != 1 || uuid(request.optString("Id")) == null || wire == null) return;
        LanAttachment offer;
        int initial;
        synchronized (this) {
            if (!networkOn() || permitted(peer) == null) return;
            String chat = attachmentChat(peer, request);
            if (chat == null) return;
            offer = store.incomingAttachment(chat, peer, wire);
            initial = offer != null && canTransfer(offer) ? offer.state : LanAttachment.DECLINED;
        }
        if (initial != LanAttachment.ACCEPTED) {
            write(socket, attachmentResult(request, wire, initial));
            return;
        }
        if (!attachmentSlots.tryAcquire()) return;
        boolean receiving = receivingAttachments.add(offer.message);
        try (var watch = LanTransferWatch.start(deadlines, offer.length, () -> closeSocket(socket))) {
            if (!receiving) return;
            synchronized (this) {
                if (!stillAccepting(offer)) return;
                streams.put(offer, socket);
            }
            if (offer.kind == Kind.FILE) {
                receiveDocument(offer, request, socket, watch);
                return;
            }
            write(socket, attachmentResult(request, wire, LanAttachment.ACCEPTED));
            byte[] data = new byte[Math.toIntExact(offer.length)];
            var input = socket.getInputStream();
            int checkAt = 0;
            for (int offset = 0; offset < data.length;) {
                if (!networkOn() || permitted(peer) == null) return;
                if (offset >= checkAt) {
                    synchronized (this) { if (!stillAccepting(offer)) return; }
                    checkAt = offset + 262144;
                }
                int count = input.read(data, offset, Math.min(16384, data.length - offset));
                if (count < 0) throw new EOFException();
                offset += count;
                watch.progress();
            }
            boolean valid = offer.digest.equals(LanAttachment.digest(data)) && validAttachment(offer, data);
            int result = valid ? LanAttachment.COMPLETE : LanAttachment.FAILED;
            synchronized (this) {
                if (!networkOn() || !canTransfer(offer) || !store.updateAttachment(offer, result, valid ? data : null)) return;
                messagesChanged();
            }
            write(socket, attachmentResult(request, wire, result));
        } finally {

            streams.remove(offer, socket);
            if (receiving) receivingAttachments.remove(offer.message);
            attachmentSlots.release();
        }
    }

    private void receiveDocument(LanAttachment offer, JSONObject request, SSLSocket socket, LanTransferWatch watch) throws Exception {
        File complete = document(offer.documentKey, false);
        File partial = document(offer.documentKey, true);
        File source = complete.isFile() ? complete : partial;
        if (source == partial) {
            try (var target = new RandomAccessFile(partial, "rw")) {
                long offset = target.length();
                if (offset > offer.length) {
                    target.setLength(0);
                    offset = 0;
                }
                target.seek(offset);
                write(socket, attachmentResult(request, offer.id, LanAttachment.ACCEPTED, offset));
                var buffer = new byte[65536];
                var input = socket.getInputStream();
                long nextCheck = offset;
                while (offset < offer.length) {
                    if (!networkOn() || permitted(offer.peer) == null) return;
                    if (offset >= nextCheck) {
                        synchronized (this) { if (!stillAccepting(offer)) return; }
                        nextCheck = offset + Math.min(offer.length - offset, 1024 * 1024);
                    }
                    int count = input.read(buffer, 0, (int)Math.min(buffer.length, offer.length - offset));
                    if (count < 0) throw new EOFException();
                    target.write(buffer, 0, count);
                    offset += count;
                    watch.progress();
                }
            }
        }

        boolean valid = source.length() == offer.length && offer.digest.equals(fileDigest(source));
        int result = valid ? LanAttachment.COMPLETE : LanAttachment.FAILED;
        synchronized (this) {
            if (!stillAccepting(offer)) return;
            if (valid && source == partial) Files.move(partial.toPath(), complete.toPath(), StandardCopyOption.ATOMIC_MOVE);
            if (!store.updateAttachment(offer, result, null)) return;
            messagesChanged();
            if (!valid) purgeDocuments();
        }
        write(socket, attachmentResult(request, offer.id, result));
    }

    private boolean stillAccepting(LanAttachment offer) throws Exception {
        if (!networkOn() || !canTransfer(offer)) return false;
        var current = store.incomingAttachment(offer.chat, offer.peer, offer.id);
        return current != null && current.message == offer.message && current.state == LanAttachment.ACCEPTED;
    }

    private static String fileDigest(File source) throws Exception {
        var hash = MessageDigest.getInstance("SHA-256");
        var buffer = new byte[65536];
        try (var input = new FileInputStream(source)) {
            int read;
            while ((read = input.read(buffer)) != -1) hash.update(buffer, 0, read);
        }
        return LanAttachment.hexDigest(hash.digest());
    }

    private void sendDocument(String peer, String wire, File source, long offset, long length,
                              OutputStream output, LanTransferWatch watch) throws IOException {
        var buffer = new byte[16384];
        long checkAt = offset;
        try (var input = new RandomAccessFile(source, "r")) {
            input.seek(offset);
            while (offset < length) {
                if (!networkOn() || permitted(peer) == null || !source.isFile()) throw new IOException("Передача остановлена.");
                if (offset >= checkAt) {
                    if (!targetActive(peer, wire)) throw new IOException("Отправка отменена.");
                    checkAt = offset + Math.min(length - offset, 1024 * 1024);
                }
                int count = input.read(buffer, 0, (int)Math.min(buffer.length, length - offset));
                if (count < 0) throw new EOFException();
                output.write(buffer, 0, count);
                offset += count;
                watch.progress();
            }
        }
    }

    private boolean validAttachment(LanAttachment attachment, byte[] data) {
        if (attachment.kind == Kind.VOICE) return ChatVoiceClip.valid(data);
        if (attachment.kind == Kind.AUDIO) return ChatAudioDraft.valid(attachment.name, data);
        try {
            ChatPhotoDraft.view(data).recycle();
            return true;
        } catch (IOException error) { return false; }
    }

    // A newly queued cancellation should not inherit the original upload's backoff.
    private static String retryKey(LanAttachment item) {
        return item.state == LanAttachment.CANCELLED ? "cancel:" + item.id : item.id;
    }

    private synchronized void wakeAttachments() {
        if (!listening() || closed || transferring.size() >= 2) return;
        if (attachmentWork != null) {
            if (attachmentWork.getDelay(TimeUnit.MILLISECONDS) <= 0) return;
            attachmentWork.cancel(false);
        }
        attachmentWork = attachmentWorker.schedule(this::dispatchAttachments, 0, TimeUnit.MILLISECONDS);
    }

    private synchronized void dispatchAttachments() {
        attachmentWork = null;
        if (!listening() || closed || transferring.size() >= 2) return;
        long next = Long.MAX_VALUE;
        try {
            // Only metadata is read. The store caps pending messages and cancellations.
            var pending = store.pendingAttachments();
            var keys = new HashSet<String>();
            for (var item : pending) keys.add(retryKey(item));
            attachmentDue.keySet().retainAll(keys);
            long now = SystemClock.elapsedRealtime();
            for (var item : pending) {
                if (transferring.containsKey(item.id)) continue;
                long due = attachmentDue.getOrDefault(retryKey(item), 0L);
                if (due > now) {
                    next = Math.min(next, due - now);
                    continue;
                }
                transferring.put(item.id, item);
                attachmentWorker.execute(() -> sendAttachment(item));
                if (transferring.size() >= 2) return;
            }
        } catch (RuntimeException unavailable) {
            next = 8000;
        }
        if (next != Long.MAX_VALUE)
            attachmentWork = attachmentWorker.schedule(this::dispatchAttachments, next, TimeUnit.MILLISECONDS);
    }

    private void sendAttachment(LanAttachment attachment) {
        boolean answered = false;
        try {
            var peer = permitted(attachment.peer);
            if (attachment.state == LanAttachment.CANCELLED) {
                cancelRemoteAttachment(attachment, peer);
                return;
            }
            if (peer == null || !canTransfer(attachment)) {
                synchronized (this) {
                    if (networkOn()) store.updateTarget(attachment, LanAttachment.CANCELLED);
                }
                return;
            }
            var packet = LanAttachment.packet(attachment.id, LanAttachment.OFFERED, 0)
                    .put("Name", attachment.name).put("Length", attachment.length)
                    .put("Digest", attachment.digest);
            if (attachment.kind == Kind.VOICE) packet.put("Voice", true);
            if (attachment.kind == Kind.PHOTO) packet.put("Photo", true);
            if (attachment.kind == Kind.FILE) packet.put("Document", true);
            var offer = frame("file-offer", UUID.randomUUID().toString(), attachment.caption).put("File", packet);
            if (attachment.group != null) offer.put("GroupId", attachment.group);
            JSONObject reply = exchangeFrame(peer, offer, null);
            if (reply == null) return;
            answered = true;
            int saved = attachment.state;
            int state = attachmentState(offer, reply, attachment.state);
            if (state == LanAttachment.ACCEPTED && networkOn() && canTransfer(attachment)) {
                synchronized (this) {
                    if (!networkOn() || !store.pendingAttachment(peer.id, attachment.id)) return;
                    if (state != saved) {
                        store.updateTarget(attachment, state);
                        saved = state;
                        messagesChanged();
                    }
                }
                var upload = frame("file-upload", UUID.randomUUID().toString(), null)
                        .put("File", LanAttachment.packet(attachment.id, LanAttachment.OFFERED, 0));
                if (attachment.group != null) upload.put("GroupId", attachment.group);
                if (attachment.kind == Kind.FILE) {
                    var source = document(attachment.documentKey, false);
                    state = !source.isFile() || source.length() != attachment.length ? LanAttachment.FAILED :
                            attachmentState(upload, exchangeFrame(peer, upload, null, Long.MAX_VALUE, peer.routes, source, null), state);
                } else {
                    byte[] data = readAttachment(attachment.chat, Long.toString(attachment.message), attachment.kind);
                    state = data == null ? LanAttachment.FAILED : attachmentState(upload, exchangeFrame(peer, upload, data), state);
                }
            }
            synchronized (this) {
                if (networkOn() && state != saved) {
                    store.updateTarget(attachment, state);
                    MobileDiagnostics.note(MobileJournal.Event.LAN_ATTACHMENT,
                            state == LanAttachment.COMPLETE ? MobileJournal.Status.OK :
                            state == LanAttachment.DECLINED ? MobileJournal.Status.DENIED :
                            state == LanAttachment.CANCELLED ? MobileJournal.Status.CANCELLED :
                            state == LanAttachment.FAILED ? MobileJournal.Status.FAILED : MobileJournal.Status.PENDING);
                    messagesChanged();
                }
            }
        } catch (Exception ignored) {
            MobileDiagnostics.failure(MobileJournal.Event.LAN_ATTACHMENT, ignored);
            // The durable queue retries when a route or storage becomes available again.
        } finally {
            synchronized (this) {
                transferring.remove(attachment.id);
                long delay = answered ? (backgroundWork ? 8000 : 2400) : (backgroundWork ? 24000 : 8000);
                attachmentDue.put(retryKey(attachment), SystemClock.elapsedRealtime() + delay);
                wakeAttachments();
            }
        }
    }

    private void cancelRemoteAttachment(LanAttachment attachment, LanContact peer) throws Exception {
        boolean done = peer == null;
        if (peer != null) {
            var request = frame("file-cancel", UUID.randomUUID().toString(), null)
                    .put("File", LanAttachment.packet(attachment.id, LanAttachment.OFFERED, 0));
            if (attachment.group != null) request.put("GroupId", attachment.group);
            done = exchangeFrame(peer, request, null) != null;
        }
        synchronized (this) {
            if (networkOn()) store.settleCancellation(attachment.id, done);
        }
    }

    private int attachmentState(JSONObject request, JSONObject reply, int fallback) {
        if (reply == null || !"file-result".equals(reply.optString("Kind")) ||
                !java.util.Objects.equals(groupId(request), groupId(reply))) return fallback;
        var packet = reply.optJSONObject("File");
        var requested = request.optJSONObject("File");
        if (packet == null || requested == null || !requested.optString("Id").equals(uuid(packet.optString("Id")))) return fallback;
        int state = packet.optInt("State", -1);
        return state >= LanAttachment.OFFERED && state <= LanAttachment.FAILED ? state : fallback;
    }

    private static String groupId(JSONObject frame) {
        return frame.isNull("GroupId") ? null : frame.optString("GroupId");
    }

    private boolean receiveInvite(String peer, JSONObject frame) throws Exception {
        String groupId = uuid(frame.optString("GroupId"));
        String title = frame.optString("Text");
        var listed = frame.optJSONArray("Members");
        if (groupId == null || !LanContact.validName(title) || listed == null ||
                listed.length() < 3 || listed.length() > LanGroup.CAPACITY) return false;
        var members = new LinkedHashSet<String>();
        for (int i = 0; i < listed.length(); i++) {
            String member = listed.optString(i);
            if (!LanContact.validId(member) || !members.add(member.toUpperCase(Locale.ROOT))) return false;
        }
        if (!members.contains(id()) || !members.contains(peer)) return false;
        var list = new ArrayList<>(members);
        var existing = store.group(groupId, false);
        if (existing != null)
            return existing.owner.equals(peer) && existing.name.equals(title) && existing.members.equals(list);
        return admit(groupOffers, peer, 3, 60000) &&
                store.saveGroup(new LanGroup(groupId, title, peer, list, LanGroup.INVITED), false);
    }

    private boolean admit(Map<String, ArrayDeque<Long>> budgets, String peer, int limit, long period) {
        long now = SystemClock.elapsedRealtime();
        var times = budgets.computeIfAbsent(peer, ignored -> new ArrayDeque<>());
        while (!times.isEmpty() && now - times.peekFirst() >= period) times.removeFirst();
        if (times.size() >= limit) return false;
        times.addLast(now);
        return true;
    }

    private String exchange(LanContact peer, JSONObject request) throws Exception {
        return exchange(peer, request, null);
    }

    private String exchange(LanContact peer, JSONObject request, LanChatStore.Pending pending) throws Exception {
        long sentRevision = revision;
        JSONObject reply = exchangeFrame(peer, request, null, Long.MAX_VALUE, peer.routes, null, pending);
        if (reply == null) return null;
        String kind = reply.optString("Kind");
        if ("ack".equals(kind)) {
            if (sentRevision == revision && avatars.revision().equals(request.opt("AvatarHash")))
                nameDue.remove(peer.id);
            return kind;
        }
        return "group-declined".equals(kind) || "rate-limited".equals(kind) ? kind : null;
    }

    private JSONObject exchangeFrame(LanContact peer, JSONObject request, byte[] payload) throws Exception {
        return exchangeFrame(peer, request, payload, Long.MAX_VALUE);
    }

    private JSONObject exchangeFrame(LanContact peer, JSONObject request, byte[] payload, long until) throws Exception {
        return exchangeFrame(peer, request, payload, until, peer.routes);
    }

    private JSONObject exchangeFrame(LanContact peer, JSONObject request, byte[] payload, long until,
                                     List<LanContact.Route> candidates) throws Exception {
        return exchangeFrame(peer, request, payload, until, candidates, null, null);
    }

    private JSONObject exchangeFrame(LanContact peer, JSONObject request, byte[] payload, long until,
                                     List<LanContact.Route> candidates, File file, LanChatStore.Pending pending) throws Exception {
        String kind = request.optString("Kind");
        // Some Android TLS providers omit the local certificate on a resumed session.
        String target = "file-offer".equals(kind) || "file-upload".equals(kind)
                ? request.getJSONObject("File").getString("Id") : null;
        boolean freshHandshake = LanAvatars.GET.equals(kind) || ROOM_SIGNAL.equals(kind) || kind.startsWith("file-") || "call-v2".equals(kind) || "group-call-state".equals(kind)
                || "text".equals(kind) || "group-text".equals(kind) || "group-invite".equals(kind);
        for (var route : candidates) {
            long remaining = until - SystemClock.elapsedRealtime();
            if (remaining <= 0 || !networkOn() || permitted(peer.id) == null) return null;
            if (pending != null && !textActive(pending)) return null;
            ScheduledFuture<?> deadline = null;
            LanAttachment activeStream = null;
            SSLSocket socket = null;
            MobileJournal.Event stage = MobileJournal.Event.LAN_TCP;
            try {
                var tls = freshHandshake ? identity.freshContext() : identity.tls;
                socket = (SSLSocket) tls.getSocketFactory().createSocket();
                sockets.add(socket);
                SSLSocket connection = socket;
                deadline = deadlines.schedule(() -> closeSocket(connection), Math.min(4200, remaining), TimeUnit.MILLISECONDS);
                socket.setEnabledProtocols(protocols(socket.getSupportedProtocols()));
                socket.setTcpNoDelay(true);
                socket.setSoTimeout(2100);
                socket.connect(new InetSocketAddress(route.address, route.port), (int)Math.min(1300, remaining));
                stage = MobileJournal.Event.LAN_TLS;
                socket.startHandshake();
                if (!peer.id.equals(fingerprint(socket)) || socket.getSession().getLocalCertificates() == null) {
                    MobileDiagnostics.note(stage, MobileJournal.Status.DENIED);
                    continue;
                }
                if (!networkOn() || permitted(peer.id) == null) continue;
                stage = MobileJournal.Event.LAN_EXCHANGE;
                // A delete or group exit can commit while connecting. Never replay a cancelled row on another route.
                if (LanAvatars.GET.equals(kind) && !avatars.current(peer.id, request.optString("Id"))) return null;
                if (pending != null && !textActive(pending)) return null;
                if (target != null) {
                    synchronized (this) {
                        if (!targetActive(peer.id, target)) return null;
                        activeStream = transferring.get(target);
                        if (activeStream == null) return null;
                        streams.put(activeStream, socket);
                    }
                }
                write(socket, request);
                var reply = read(socket);
                if (!matches(request, reply) || !expectedReply(request, reply)) continue;
                if ((payload != null || file != null) && attachmentState(request, reply, -1) == LanAttachment.ACCEPTED) {
                    long length = file == null ? payload.length : file.length();
                    long offset = reply.getJSONObject("File").optLong("Offset", -1);
                    if (offset < 0 || offset > length) continue;
                    deadline.cancel(false);
                    socket.setSoTimeout(LanTransferWatch.IDLE_MS);
                    try (var watch = LanTransferWatch.start(deadlines, length - offset, () -> closeSocket(connection))) {
                        var output = socket.getOutputStream();
                        if (file != null) sendDocument(peer.id, target, file, offset, length, output, watch);
                        else for (int position = (int)offset, checkAt = position; position < payload.length;) {
                            if (!networkOn() || permitted(peer.id) == null) return null;
                            if (position >= checkAt) {
                                if (!targetActive(peer.id, target)) return null;
                                checkAt = position + 262144;
                            }
                            int count = Math.min(16384, payload.length - position);
                            output.write(payload, position, count);
                            position += count;
                            watch.progress();
                        }
                        output.flush();
                        reply = read(socket);
                        if (!matches(request, reply) || !expectedReply(request, reply)) continue;
                    }
                }
                synchronized (this) {
                    if (permitted(peer.id) == null || !networkOn()) return null;
                    remember(peer.id, route.address, reply);
                }
                return reply;
            } catch (Exception ignored) {
                if (networkOn()) MobileDiagnostics.failure(stage, ignored);
                // Try another advertised address for the same pinned identity.
            } finally {
                if (deadline != null) deadline.cancel(false);
                if (activeStream != null) streams.remove(activeStream, socket);
                if (socket != null) { sockets.remove(socket); closeSocket(socket); }
            }
        }
        return null;
    }

    private boolean matches(JSONObject request, JSONObject reply) {
        return reply.optInt("Version") == 1 && request.optString("Id").equals(uuid(reply.optString("Id")));
    }

    private boolean expectedReply(JSONObject request, JSONObject reply) {
        if (LanAvatars.GET.equals(request.optString("Kind"))) return LanAvatars.RESULT.equals(reply.optString("Kind"));
        if (request.optString("Kind").startsWith("file-")) return attachmentState(request, reply, -1) >= 0;
        String kind = reply.optString("Kind");
        if ("group-call-state".equals(request.optString("Kind")))
            return "group-call-state".equals(kind) && request.optString("GroupId").equals(uuid(reply.optString("GroupId")));
        return "ack".equals(kind) || "group-declined".equals(kind) || "rate-limited".equals(kind);
    }

    private void remember(String peer, String source, JSONObject frame) throws Exception {
        var known = permitted(peer);
        if (known == null) return;
        avatars.observe(peer,frame);
        if (LanContact.privateAddress(source)) {
            var routes = confirmedCallRoutes.computeIfAbsent(peer, ignored -> new java.util.LinkedHashMap<>());
            routes.remove(source);
            routes.put(source, SystemClock.elapsedRealtime());
            if (routes.size() > 4) routes.remove(routes.keySet().iterator().next());
        }
        int port = frame.optInt("ListenPort");
        LanContact.Route learned = LanContact.privateAddress(source) && port >= 1024 && port <= 65535
                ? new LanContact.Route(source, port) : null;
        var current = known.refreshed(frame.optString("AdvertisedName", ""), frame.optLong("NameRevision"), learned);
        if (current != known) update(current);
        if (learned != null && ("ping".equals(frame.optString("Kind")) || !current.routes.equals(known.routes))
                && textRetry.reachable(peer)) wakeOutbox();
    }

    private JSONObject frame(String kind, String id, String text) throws Exception {
        var packet = new JSONObject().put("Version", 1).put("Kind", kind).put("Id", id)
                .put("AdvertisedName", title).put("NameRevision", revision).put("ListenPort", routes.isEmpty() ? 0 : PORT);
        if (text != null) packet.put("Text", text);
        if ("ping".equals(kind) || "ack".equals(kind)) packet.put("AvatarHash", avatars.revision());
        return packet;
    }

    private static JSONObject state(String value) throws Exception { return new JSONObject().put("state", value); }

    static String uuid(String value) {
        try {
            var id = UUID.fromString(value);
            String output = id.toString();
            return !output.equalsIgnoreCase(value) || id.getMostSignificantBits() == 0 && id.getLeastSignificantBits() == 0 ? null : output;
        } catch (IllegalArgumentException error) { return null; }
    }

    private static String[] protocols(String[] supported) {
        return java.util.Arrays.stream(supported).filter(value -> value.equals("TLSv1.2") || value.equals("TLSv1.3")).toArray(String[]::new);
    }

    private static String fingerprint(SSLSocket socket) throws Exception {
        Certificate[] chain = socket.getSession().getPeerCertificates();
        return LanIdentity.fingerprint(chain[0]);
    }

    private static JSONObject read(SSLSocket socket) throws Exception {
        return new JSONObject(OrbitFrames.PEER.read(new DataInputStream(socket.getInputStream())));
    }

    private static void write(SSLSocket socket, JSONObject value) throws Exception {
        OrbitFrames.PEER.write(new DataOutputStream(socket.getOutputStream()), value.toString());
    }

    private static void closeSocket(java.io.Closeable socket) {
        try { socket.close(); } catch (IOException ignored) { }
    }

    @Override public synchronized void close() {
        if (closed) return;
        closed = true;
        if (work != null) work.cancel(true);
        if (attachmentWork != null) attachmentWork.cancel(true);
        stopNetwork();
        onMessages = null;
        NetworkDiscovery.lanActive(this,false);
        avatars.close();
        roomWorkers.shutdownNow();
        deliveries.shutdownNow();
        routeWorker.shutdownNow();
        attachmentWorker.shutdownNow();
        acceptors.shutdownNow();
        clients.shutdownNow();
        deadlines.shutdownNow();
        store.close();
    }
}
