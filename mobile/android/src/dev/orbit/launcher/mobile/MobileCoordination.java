package dev.orbit.launcher.mobile;

import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import org.json.JSONObject;

import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.Consumer;

import static dev.orbit.launcher.mobile.MobileCoordinationWire.*;
import dev.orbit.launcher.mobile.MobileResume.Delivery;
import dev.orbit.launcher.mobile.MobileResume.Progress;
import dev.orbit.launcher.mobile.MobileBotClient.Stage;

/** Each selected room has one coordinator. All state changes are serialized by
 * the main looper. Disk, Telegram send and long polling have separate workers. */
final class MobileCoordination extends MobileResume.Host {
    private static final ExecutorService disk = Executors.newSingleThreadExecutor();
    private static final ExecutorService online = Executors.newSingleThreadExecutor();
    private static final ExecutorService incoming = Executors.newSingleThreadExecutor();
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final MobileBotStore store;
    final NetworkSession host;
    private final String slot;
    private final MobileResume resume;
    private final ChatPeerLinks links;
    private final RoomChatExchange identities;
    private final Map<String,Peer> peers = new LinkedHashMap<>();
    private final Map<String,Pending> waiting = new HashMap<>();
    private final Map<String,String> offered = new HashMap<>();
    private final Map<String,String> discarded = new HashMap<>();
    private final Map<String,JSONObject> approved = new HashMap<>();
    private final Set<String> pauseOnLoad = new HashSet<>();
    private JSONObject indexed;
    private String token="", username="", status="Открываем настройки…";
    private long bot, nextSend;
    private String botIssue="";
    private Stage botStage=Stage.INPUT;
    private boolean manualOff, inboxChecked;
    private long botRetry;
    private JSONObject proxy = new JSONObject();
    private boolean loaded, closed, corrupt, enabled, autoBind, verified, polling, transmitting;
    private MobileBotClient client;
    private int generation;

    private static final class Peer {
        String contact="", signedChat="";
        Binding local, remote;
        boolean paused, manual;
        long sent, received;
        void unlink() {
            local=remote=null;
            sent=received=0;
        }
    }

    private static final class Pending {
        final String ticket;
        final Binding key;
        final long until=now()+180000;
        String ack;
        Pending(String ticket, Binding key) { this.ticket=ticket; this.key=key; }
    }

    MobileCoordination(NetworkSession host, String slot, String room, String self) {
        super(room,self);
        this.host=host;
        this.slot=slot;
        store=new MobileBotStore(host.context());
        links=new ChatPeerLinks(this,slot);
        identities=new RoomChatExchange(this);
        resume=new MobileResume(this);
        disk.execute(()->{
            byte[] data=null;
            try {
                data=store.read(slot);
                var saved=data==null ? new JSONObject() : new JSONObject(new String(data, StandardCharsets.UTF_8));
                ui.post(()->load(saved));
            } catch (Exception e) { ui.post(this::storageFailure); }
            finally { if (data!=null) Arrays.fill(data,(byte)0); }
        });
    }

    static boolean managed(JSONObject state) {
        return state.optBoolean("Managed") && !state.optBoolean("Revoked") && !state.optBoolean("Joining")
                && !state.optBoolean("NeedsApproval") && id(state.optString("Room")) && id(state.optString("Self"));
    }
    static long now() { return SystemClock.elapsedRealtime(); }
    @Override long clock() { return now(); }
    @Override boolean idle() { return !closed && host.idle(); }
    @Override JSONObject pending() { return host.state().optJSONObject("Pending"); }
    @Override void command(String action,String id,String ticket,String code,String session,Consumer<Boolean> done) {
        var request=host.command(action,"Peer",id,"Ticket",ticket,"Code",code,"Session",session);
        if (!host.coordinate(request,()->done.accept(valid() && host.state().optString("Error").isEmpty())))
            done.accept(false);
    }
    @Override void mismatch(String id) {
        pause(id,true);
        show("Коды различаются. Сверьте устройство вручную.");
    }
    private boolean valid() {
        var state=host.state();
        return !closed && host.ready && managed(state) && room.equals(state.optString("Room")) && self.equals(state.optString("Self"));
    }

    JSONObject member(String id) {
        // A fresh object is posted for every native snapshot. Index it once
        // for the UI, the bot poller and the reconnect scheduler together.
        if (indexed!=host.state()) {
            indexed=host.state();
            approved.clear();
            var all=NetworkSession.array(indexed,"Members");
            for (int i=0;i<all.length();i++) {
                var row=all.optJSONObject(i);
                if (row!=null && row.optBoolean("Approved") && id(row.optString("ID")))
                    approved.put(row.optString("ID"),row);
            }
        }
        return approved.get(id);
    }
    private Peer peer(String id) { return peers.computeIfAbsent(id,k->new Peer()); }
    private void show(String text) {
        if (closed) return;
        status=text;
        host.refresh();
    }
    private boolean editable() {
        if (!loaded || closed || corrupt || !valid()) { host.notice(status); return false; }
        return true;
    }

    boolean automatic() { return host.automatic(); }
    boolean storageFailed() { return corrupt; }
    boolean loading() { return !loaded && !corrupt; }
    boolean enabled() { return enabled; }
    boolean connected() { return client!=null && verified; }
    boolean checking() { return client!=null && !verified && botIssue.isEmpty(); }
    boolean botFailed() { return !botIssue.isEmpty(); }
    String botHealth() {
        if (corrupt) return status;
        if (botFailed()) return botIssue;
        if (checking()) return botStage.title+"…";
        if (!connected()) return manualOff ? "Вы отключили своего бота. Токен и привязки сохранены." :
                hasToken() ? "Бот отключён. Включите Telegram для этой сети." : "Бот ещё не настроен.";
        if (!automatic()) return "Токен проверен. Приём на паузе, автосвязь выключена.";
        if (peers.values().stream().noneMatch(p->p.remote!=null && !p.paused))
            return "Токен проверен. Приём пока не проверен. Свяжите ботов или возобновите автосвязь с другом.";
        return inboxChecked ? "Telegram отвечает на запросы вашего бота." :
                "Токен проверен. Ждём первого ответа Telegram на запрос входящих сообщений…";
    }
    boolean autoBind() { return autoBind; }
    String status() { return status; }
    String username() { return username; }
    long botId() { return bot; }
    boolean hasToken() { return !token.isEmpty(); }
    JSONObject proxy() {
        try { return new JSONObject(proxy.toString()); }
        catch (Exception impossible) { throw new IllegalStateException(); }
    }
    boolean bound(String id) { return peers.containsKey(id) && peers.get(id).remote!=null; }
    ChatPeerLinks chatLinks() { return loaded && !corrupt && valid() ? links : null; }
    String directoryContact(String id) {
        var p=peers.get(id);
        return p==null ? "" : p.contact.isEmpty() ? p.signedChat : p.contact;
    }
    String directoryMember(String contact) {
        if (!ChatPeerIndex.contactId(contact)) return "";
        for (var entry:peers.entrySet())
            if (contact.equals(directoryContact(entry.getKey()))) return entry.getKey();
        return "";
    }
    @Override boolean savedContact(String id) { return peers.containsKey(id) && !peers.get(id).contact.isEmpty(); }
    boolean paused(String id) { return peers.containsKey(id) && peers.get(id).paused; }
    Set<String> pausedMembers() {
        var result = new HashSet<String>();
        peers.forEach((id, p) -> { if (p.paused) result.add(id); });
        return result;
    }
    boolean waiting(String id) { return waiting.containsKey(id); }
    boolean owns(String ticket) { return resume.owns(ticket); }
    Progress progress(String id) { return resume.progress(id); }
    long nextAttempt(String id) {
        if (!automatic() || paused(id) || member(id)==null || member(id).optBoolean("Linked")) return 0;
        if (resume.usingLan(id)) return 0;
        if (bound(id) && botRetry>now() && !eligible(id,false)) return botRetry;
        long due=resume.nextAttempt(id);
        if (due==0) return 0;
        if (eligible(id,true)) return Math.max(due,nextSend);
        return eligible(id,false) && self.compareTo(id)<0 ? due : 0;
    }

    // Hide stale channel errors when a peer reconnects manually or when a
    // different route becomes active. Only the matching native ticket is success.
    String recoveryStatus(String id) {
        var m=member(id);
        if (m==null) return "";
        var last=progress(id);
        if (paused(id)) return last!=null && last.error && last.message.startsWith("Коды не совпали")
                ? last.message : "Автосвязь с этим другом приостановлена.";
        if (m.optBoolean("Linked")) return last!=null && last.restored ? last.message : "";
        if (!automatic()) return "Автосвязь выключена в настройках сети.";
        boolean telegram=bound(id) && (enabled || checking() || botFailed());
        if (resume.usingLan(id)) return last!=null && !last.bot ? last.message : "Проверяем локальный чат…";
        if (telegram && !botIssue.isEmpty()) return botIssue;
        if (telegram && client!=null && !verified) return "Проверяем вашего бота в Telegram…";
        if (telegram && !connected() && !savedContact(id)) return "Ваш бот выключен. Подключите его выше.";
        boolean viaBot=telegram && connected();
        if (!viaBot && !eligible(id,false))
            return host.server != null && !host.server.networkServer().isEmpty() ? "" :
                    "Локальный контакт недоступен. Проверьте локальный чат.";
        if (last!=null && !last.restored && last.bot==viaBot) return last.message;
        if (viaBot) return "Ваш бот подключён. Запрос в очереди.";
        return self.compareTo(id)<0 ? "Ищем друга в локальном чате…" : "Ждём запроса из локального чата.";
    }
    private Binding request(String id) {
        var row=member(id);
        if (row==null || !row.optBoolean("Linked") || row.optString("Binding").equals(discarded.get(id))) return null;
        return Binding.read(row.optString("Binding"));
    }
    boolean requested(String id) { return !bound(id) && !waiting(id) && request(id)!=null; }
    String peerName(String id) {
        Binding b=bound(id) ? peers.get(id).remote : request(id);
        return b==null ? "" : b.username;
    }

    private void load(JSONObject saved) {
        if (closed) return;
        try {
            if (saved.length()!=0) {
                if (!room.equals(saved.optString("room")) || !self.equals(saved.optString("self"))
                        || saved.optInt("version")!=1) throw new IllegalArgumentException();
                token=saved.getString("token");
                username=saved.getString("username");
                bot=saved.getLong("bot");
                proxy=saved.getJSONObject("proxy");
                enabled=saved.getBoolean("enabled");
                autoBind=saved.getBoolean("autoBind");
                var list=saved.getJSONObject("peers");
                if (list.length()>250) throw new IllegalArgumentException();
                var keys=list.keys();
                Set<Long> remoteIds=new HashSet<>();
                while (keys.hasNext()) {
                    String m=keys.next();
                    if (!id(m) || member(m)==null) continue;
                    var obj=list.getJSONObject(m);
                    var p=peer(m);
                    p.contact=obj.optString("contact");
                    p.signedChat=obj.optString("signedChat");
                    if (!p.signedChat.isEmpty() && (!ChatPeerIndex.contactId(p.signedChat) ||
                            !p.contact.isEmpty() && !p.contact.equals(p.signedChat))) throw new IllegalArgumentException();
                    p.paused=obj.getBoolean("paused");
                    p.manual=obj.getBoolean("manual");
                    if (obj.has("remote")) {
                        p.local=Binding.read(obj.getString("local"));
                        p.remote=Binding.read(obj.getString("remote"));
                        p.sent=obj.getLong("sent");
                        p.received=obj.getLong("received");
                        if (p.local==null || p.remote==null || p.local.bot!=bot || p.remote.bot==bot ||
                                !remoteIds.add(p.remote.bot) || p.sent<0 || p.received<0) throw new IllegalArgumentException();
                    }
                }
            }
            loaded=true;
            for (var entry:deferredContacts.entrySet())
                linked(entry.getValue()[0],entry.getKey(),entry.getValue()[1]);
            deferredContacts.clear();
            links.load();
            // The local contact page may already be visible when the secure
            // directory finishes loading. Don't wait for the next network poll.
            ui.post(OrbitChatPeers::changed);
            if (!pauseOnLoad.isEmpty()) {
                for (String id:pauseOnLoad) if (member(id)!=null) peer(id).paused=true;
                pauseOnLoad.clear();
                save(null);
            }
            if (valid() && enabled && hasToken()) connect(token,proxy,true);
            else show("Telegram выключен");
            host.discovery.update();
            host.poll();
        } catch (Exception invalid) { storageFailure(); }
    }

    // Persist counters before accepting or sending the corresponding signal.
    private void save(Runnable done) {
        if (closed || !loaded || corrupt) return;
        try {
            var list=new JSONObject();
            for (var entry:peers.entrySet()) {
                var p=entry.getValue();
                var obj=new JSONObject().put("contact",p.contact).put("paused",p.paused).put("manual",p.manual);
                if (!p.signedChat.isEmpty()) obj.put("signedChat",p.signedChat);
                if (p.remote!=null) obj.put("local",p.local.encode("")).put("remote",p.remote.encode(""))
                        .put("sent",p.sent).put("received",p.received);
                list.put(entry.getKey(),obj);
            }
            byte[] raw=new JSONObject().put("version",1).put("room",room).put("self",self).put("token",token)
                    .put("username",username).put("bot",bot).put("enabled",enabled).put("autoBind",autoBind)
                    .put("proxy",proxy).put("peers",list).toString().getBytes(StandardCharsets.UTF_8);
            int epoch=generation;
            disk.execute(()->{
                try {
                    store.write(slot,raw);
                    if (done!=null) ui.post(()->{ if (!closed && !corrupt && generation==epoch) done.run(); });
                } catch (Exception e) { ui.post(this::storageFailure); }
                finally { Arrays.fill(raw,(byte)0); }
            });
        } catch (Exception e) { storageFailure(); }
    }

    private void storageFailure() {
        if (closed) return;
        corrupt=true;
        ui.post(OrbitChatPeers::changed);
        enabled=false;
        stop();
        host.serverChanged();
        show("Не удалось открыть или сохранить защищённый профиль. Автосвязь этой сети приостановлена.");
    }
    void erase() {
        links.clear();
        eraseSettings();
    }
    private void eraseSettings() {
        disk.execute(()->{
            try { store.remove(slot); }
            catch (Exception failed) { ui.post(this::storageFailure); }
        });
    }

    void automatic(boolean on) {
        if (!editable()) return;
        host.automatic(on);
        if (!on) resume.interrupt();
        host.discovery.update();
        host.refresh();
        host.poll();
    }
    void autoBind(boolean on) {
        if (!editable()) return;
        autoBind=on;
        if (!on) waiting.clear();
        save(null);
        host.refresh();
        host.poll();
    }
    void proxy(JSONObject settings) {
        if (!editable()) return;
        try {
            var route = new MobileBotClient.Route(settings);
            boolean reconnect=enabled && hasToken();
            stop();
            proxy=route.json();
            save(null);
            if (reconnect) connect(token,proxy,true);
            else show("Маршрут сохранён");
        } catch (MobileBotClient.Failure e) { host.notice(e.getMessage()); }
    }
    void enable(String value,JSONObject settings) {
        if (!editable()) return;
        connect(value.trim().isEmpty()?token:value.trim(),settings,false);
    }
    private void connect(String value,JSONObject settings,boolean restoring) {
        try {
            var route=new MobileBotClient.Route(settings);
            var active=new MobileBotClient(value,route);
            stop();
            manualOff=false;
            botStage=Stage.IDENTITY;
            client=active;
            proxy=route.json();
            enabled=restoring;
            if (!restoring) save(null);
            show(botStage.title+"…");
            verify(active,value,restoring);
        } catch (MobileBotClient.Failure error) {
            botIssue=Stage.INPUT.failure(error);
            show(botIssue);
        }
    }
    private void verify(MobileBotClient active,String value,boolean restoring) {
        if (closed || active!=client) return;
        online.execute(()->{
            try {
                var own=active.verify(step->ui.post(()->{
                    if (closed || client!=active || botStage==step) return;
                    botStage=step;
                    show(botStage.title+"…");
                }));
                ui.post(()->{
                    if (closed || active!=client || !valid()) return;
                    botStage=Stage.STORE;
                    show(botStage.title+"…");
                    if (bot!=0 && bot!=own.id) {
                        for (var p:peers.values()) p.unlink();
                        for (var id:peers.keySet()) resume.forget(id);
                        autoBind=false;
                    }
                    token=value;
                    username=own.username;
                    bot=own.id;
                    enabled=true;
                    save(()->{
                        verified=true;
                        botIssue="";
                        botRetry=0;
                        show("Подключён @"+username);
                        host.poll();
                        poll();
                    });
                });
            } catch (MobileBotClient.Failure e) {
                ui.post(()->{
                    if (closed || active!=client) return;
                    if (restoring && temporary(e)) {
                        botIssue=botStage.failure(e)+" Повторим через "+(waitFor(e)/1000)+" с.";
                        botRetry=now()+waitFor(e);
                        show(botIssue);
                        ui.postDelayed(()->{
                            if (closed || active!=client) return;
                            botIssue="";
                            botRetry=0;
                            botStage=Stage.IDENTITY;
                            show(botStage.title+"…");
                            verify(active,value,true);
                        },waitFor(e));
                    } else {
                        enabled=false;
                        stop();
                        botIssue=botStage.failure(e);
                        save(null);
                        show(botIssue);
                    }
                });
            }
        });
    }
    private static boolean temporary(MobileBotClient.Failure e) {
        return "network".equals(e.code) || "rate".equals(e.code) || "timeout".equals(e.code) || "protocol".equals(e.code);
    }
    private static long waitFor(MobileBotClient.Failure e) { return Math.min(86400,Math.max(10,e.retryAfter))*1000L; }
    private void stop() {
        generation++;
        var previous=client;
        client=null;
        if (previous!=null) previous.close();
        waiting.clear();
        offered.clear();
        transmitting=polling=verified=inboxChecked=false;
        botIssue="";
        botRetry=0;
        nextSend=0;
        if (closed || corrupt) resume.interrupt();
        else resume.interruptBot();
    }
    void disable(boolean erase) {
        if (closed || !loaded && !corrupt) return;
        stop();
        enabled=false;
        manualOff=!erase && hasToken();
        if (erase) {
            token=username="";
            proxy=new JSONObject();
            bot=0;
            if (corrupt) peers.clear();
            autoBind=corrupt=false;
            loaded=true;
            for (var p:peers.values()) p.unlink();
            for (var id:peers.keySet()) resume.forget(id);
            // Removing the Telegram account does not discard the separate
            // directory identity or a user's explicit pause for a LAN peer.
            if (peers.isEmpty()) eraseSettings();
            else save(null);
        } else save(null);
        show("Telegram выключен");
        host.poll();
    }
    void close() {
        closed=true;
        stop();
        ui.removeCallbacksAndMessages(null);
    }

    void bind(String id) {
        if (!editable()) return;
        var row=member(id);
        if (!connected() || row==null || !row.optBoolean("Linked") || !id(row.optString("Ticket"))) {
            host.notice("Для привязки подключите бота и установите связь с участником.");
            return;
        }
        if (bound(id) || waiting(id)) return;
        discarded.remove(id);
        startBinding(id,row.optString("Ticket"));
        update();
        host.refresh();
    }

    private void startBinding(String id,String ticket) {
        offered.put(id,ticket);
        waiting.put(id,new Pending(ticket,Binding.create(bot,username)));
    }

    void unbind(String id) {
        if (!editable() || member(id)==null) return;
        var p=peer(id);
        discarded.put(id,member(id).optString("Binding"));
        waiting.remove(id);
        p.manual=true;
        p.unlink();
        resume.forget(id);
        // Removing a Telegram binding leaves the LAN and HTTPS choices intact.
        // The next update will stop only attempts that require this binding.
        save(null);
        host.poll();
        show("Привязка удалена на этом устройстве");
    }

    void pause(String id,boolean paused) {
        if (!editable() || member(id)==null) return;
        var p=peer(id);
        p.paused=paused;
        if (paused) waiting.remove(id);
        resume.interrupt(id);
        save(null);
        host.discovery.update();
        host.refresh();
        host.poll();
    }

    private void bindings() {
        if (!connected()) return;
        if (autoBind) {
            var members=NetworkSession.array(host.state(),"Members");
            for (int i=0;i<members.length();i++) {
                var row=members.optJSONObject(i);
                if (row==null || !row.optBoolean("Linked") || !row.optBoolean("Approved")) continue;
                String id=row.optString("ID"), ticket=row.optString("Ticket");
                if (!id(id) || !id(ticket) || self.equals(id) || ticket.equals(offered.get(id))
                        || bound(id) || waiting(id) || paused(id) || peer(id).manual) continue;
                startBinding(id,ticket);
            }
        }
        for (String id:new ArrayList<>(waiting.keySet())) {
            var w=waiting.get(id);
            var row=member(id);
            if (row==null || !row.optBoolean("Linked") || !w.ticket.equals(row.optString("Ticket")) || now()>=w.until) {
                waiting.remove(id);
                continue;
            }
            var other=request(id);
            if (other!=null && (other.bot==bot || w.key.key.equals(other.key) ||
                    peers.values().stream().anyMatch(x->x.remote!=null && x.remote.bot==other.bot))) {
                waiting.remove(id);
                show("Для каждого устройства нужен отдельный бот.");
                continue;
            }
            String echo=other==null ? "" : other.nonce;
            if (!echo.equals(w.ack)) {
                if (!host.idle()) return;
                host.coordinate(host.command("bind","Code",w.key.encode(echo),"Peer",id,"Ticket",w.ticket),()->{
                    if (closed || waiting.get(id)!=w) return;
                    if (!host.state().optString("Error").isEmpty()) {
                        waiting.remove(id);
                        show("Не удалось передать запрос. Проверьте соединение с участником.");
                    } else {
                        w.ack=echo;
                        show("Запрос передан напрямую. Подтвердите привязку на втором устройстве.");
                    }
                });
                return;
            }
            if (other==null || !other.ack.equals(w.key.nonce)) continue;
            waiting.remove(id);
            var p=peer(id);
            p.local=w.key;
            resume.forget(id);
            p.remote=other;
            p.sent=p.received=0;
            p.paused=p.manual=false;
            save(this::poll);
            show("Привязка готова · @"+other.username);
        }
    }

    boolean manual(JSONObject request) {
        String action=request.optString("Action");
        var active = pending();
        if (active != null && active.optBoolean("Coordinated") &&
                active.optString("Ticket").equals(request.optString("Ticket"))) {
            host.notice("Автосвязь уже идёт. Чтобы остановить её, поставьте участника на паузу.");
            return false;
        }
        if (owns(request.optString("Ticket")) && !"cancel".equals(action)) {
            host.notice("Сначала приостановите автоматическое подключение.");
            return false;
        }
        if ("cancel".equals(action) && owns(request.optString("Ticket"))) resume.interrupt();
        return true;
    }
    void applied(JSONObject request) {
        String member=request.optString("Peer");
        switch (request.optString("Action")) {
            case "cancel":
                if (!owns(request.optString("Ticket"))) return;
                member=resume.member();
                // fall through
            case "disconnect":
                if (!id(member)) return;
                if (!loaded) pauseOnLoad.add(member);
                waiting.remove(member);
                peer(member).paused=true;
                resume.interrupt(member);
                save(null);
                break;
            case "forget":
            case "revoke-member":
                remove(member);
                save(null);
                break;
            case "allow-chat":
            case "allow-vpn":
                if (!loaded || corrupt) return;
                var members=NetworkSession.array(host.state(),"Members");
                for (int i=0;i<members.length();i++) {
                    var r=members.optJSONObject(i);
                    if (r!=null && r.optBoolean("Approved") && request.optString("Ticket").equals(r.optString("Ticket"))
                            && paused(r.optString("ID"))) { peer(r.optString("ID")).paused=false; save(null); }
                }
                break;
        }
    }
    private void remove(String id) {
        links.forget(id);
        resume.interrupt(id);
        resume.forget(id);
        pauseOnLoad.remove(id);
        deferredContacts.remove(id);
        waiting.remove(id);
        offered.remove(id);
        discarded.remove(id);
        peers.remove(id);
    }

    // This pin groups existing chats only. Keeping it separate from contact
    // prevents a signature from granting LAN discovery, resume or bot access.
    void pinChat(String id,String contact) {
        if (!valid() || corrupt || !loaded || !identities.confirmed(id,contact) ||
                NetworkDiscovery.savedContact(null,contact)==null || !links.unassigned(id,contact)) return;
        peer(id).signedChat=contact;
        save(null);
    }

    boolean signedCallRoute(String id, String contact) {
        return identities.confirmed(id, contact);
    }

    boolean chatRoute(String id,String contact) {
        var row=member(id);
        if (!valid() || row==null || !row.optBoolean("Linked")) return false;
        // A saved signed association is for history. Each replacement edge
        // must independently prove possession before carrying a private chat.
        var p=peers.get(id);
        if (p!=null && !p.signedChat.isEmpty() || !row.optString("ChatProof").isEmpty())
            return identities.confirmed(id,contact);
        return true;
    }

    // Only the mTLS directory flow can supply a contact. A matching name,
    // a LAN address or an arbitrary chat message can never create this link.
    private final Map<String,String[]> deferredContacts=new HashMap<>();
    void linked(String contact,String id,String ticket) {
        var row=member(id);
        if (!valid() || corrupt || !host.discovery.trusted(contact) || row==null ||
                !row.optBoolean("Linked") || !id(ticket) || !ticket.equals(row.optString("Ticket"))) return;
        if (!loaded) { deferredContacts.put(id,new String[]{contact,ticket}); return; }
        for (var entry:peers.entrySet())
            if (!id.equals(entry.getKey()) && contact.equals(directoryContact(entry.getKey()))) return;
        var p=peer(id);
        if (!directoryContact(id).isEmpty() && !directoryContact(id).equals(contact)) return;
        boolean changed=!contact.equals(p.contact);
        p.contact=contact;
        links.confirmed(id,contact);
        if (changed) ui.post(OrbitChatPeers::changed);
        p.paused=false;
        save(null);
    }
    boolean watchingContacts() {
        if (closed || !loaded || corrupt || !automatic()) return false;
        for (var entry:peers.entrySet()) {
            var p=entry.getValue();
            if (p.paused || p.contact.isEmpty()) continue;
            var row=member(entry.getKey());
            if (row!=null && !row.optBoolean("Linked")) return true;
        }
        return false;
    }
    boolean active() {
        if (closed) return false;
        if (resume.active() || !waiting.isEmpty() || !corrupt && identities.pending()) return true;
        if (!loaded || corrupt || !automatic()) return false;
        for (var p:peers.values())
            if (!p.paused && (!p.contact.isEmpty() || connected() && p.remote!=null)) return true;
        return false;
    }

    void update() {
        if (closed) return;
        if (!valid()) {
            if (host.state().optBoolean("Revoked")) erase();
            close();
            return;
        }
        if (loaded && !corrupt) {
            links.prune();
            boolean changed=false;
            for (String id:new ArrayList<>(peers.keySet())) {
                if (member(id)!=null) continue;
                remove(id);
                changed=true;
            }
            if (changed) save(null);
            bindings();
            identities.update();
            poll();
        }
        resume.update();
    }

    List<String> candidates() { return new ArrayList<>(peers.keySet()); }

    boolean eligible(String id,boolean telegram) {
        if (!valid() || !loaded || corrupt || !automatic() || id.equals(self)) return false;
        var row=member(id);
        var p=peers.get(id);
        if (row==null || row.optBoolean("Linked") || p==null || p.paused) return false;
        if (telegram) return connected() && p.remote!=null;
        return host.discovery.trusted(p.contact);
    }
    void receive(String contact,NetworkSignal signal) {
        if (room.equals(signal.room) && eligible(signal.run,false) && peers.get(signal.run).contact.equals(contact))
            resume.lan(signal.run,signal.code);
    }
    boolean canSend() { return connected() && !transmitting && now()>=nextSend; }
    void transmit(String id,boolean telegram,String kind,String run,String challenge,String data,Consumer<Delivery> done) {
        if (!eligible(id,telegram)) { done.accept(Delivery.CANCELLED); return; }
        var p=peer(id);
        if (!telegram) {
            try {
                String msg=new JSONObject().put("Room",room).put("From",self).put("To",id)
                        .put("Kind",kind).put("Run",run).put("Challenge",challenge).put("Data",data).toString();
                if (msg.length()>30000) { done.accept(Delivery.LOCAL); return; }
                host.discovery.resume(p.contact,self,msg,ok->done.accept(ok ? Delivery.SENT : Delivery.LAN));
            } catch (org.json.JSONException invalid) { done.accept(Delivery.LOCAL); }
            return;
        }
        if (!canSend()) { done.accept(Delivery.LOCAL); return; }
        String text;
        var target=p.remote;
        var active=client;
        try {
            text=seal(room,self,id,p.local,target,kind,run,data,System.currentTimeMillis()/1000,++p.sent);
        } catch (Exception failure) { done.accept(Delivery.LOCAL); return; }
        transmitting=true;
        save(()->{
            if (!eligible(id,true) || peer(id).remote!=target || active!=client) {
                transmitting=false;
                done.accept(Delivery.CANCELLED);
                return;
            }
            online.execute(()->{
                try {
                    active.send(target.bot,target.username,text);
                    ui.post(()->{
                        if (closed || client!=active) return;
                        transmitting=false;
                        nextSend=now()+1050;
                        done.accept(eligible(id,true) && peer(id).remote==target ? Delivery.SENT : Delivery.CANCELLED);
                    });
                } catch (MobileBotClient.Failure e) {
                    ui.post(()->{
                        if (closed || client!=active) return;
                        transmitting=false;
                        nextSend=now()+waitFor(e);
                        done.accept(Delivery.failure(e.code));
                    });
                }
            });
        });
    }

    private void poll() {
        if (closed || !connected() || polling || !automatic()) return;
        Set<Long> allowed=new HashSet<>();
        for (var e:peers.entrySet())
            if (e.getValue().remote!=null && !e.getValue().paused && member(e.getKey())!=null)
                allowed.add(e.getValue().remote.bot);
        if (allowed.isEmpty()) return;
        var active=client;
        polling=true;
        incoming.execute(()->{
            try {
                var result=active.poll(allowed);
                ui.post(()->{
                    if (closed || client!=active) return;
                    if (!inboxChecked || !botIssue.isEmpty()) {
                        inboxChecked=true;
                        botIssue="";
                        botRetry=0;
                        show("Подключён @"+username);
                    }
                    for (var message:result) process(message);
                    schedulePoll(active,300);
                });
            } catch (MobileBotClient.Failure e) {
                ui.post(()->{
                    if (closed || client!=active) return;
                    if (!temporary(e)) {
                        stop();
                        enabled=false;
                        save(null);
                    } else {
                        botRetry=now()+waitFor(e);
                        schedulePoll(active,waitFor(e));
                    }
                    botIssue=Stage.INBOX.failure(e)+(temporary(e) ? " Повторим через "+(waitFor(e)/1000)+" с." : "");
                    show(botIssue);
                });
            }
        });
    }
    private void schedulePoll(MobileBotClient active,long delay) {
        ui.postDelayed(()->{
            if (closed || active!=client) return;
            polling=false;
            poll();
        },delay);
    }
    private void process(MobileBotClient.Message message) {
        for (var entry:peers.entrySet()) {
            var id=entry.getKey();
            var p=entry.getValue();
            var remote=p.remote;
            if (remote==null || message.sender.id!=remote.bot || !eligible(id,true)) continue;
            var signal=open(room,self,id,p.local,remote,remote.bot,message.text,System.currentTimeMillis()/1000,p.received);
            if (signal==null) return;
            p.received=signal.optLong("Sequence");
            save(()->{
                if (eligible(id,true) && peer(id).remote==remote)
                    resume.bot(id,signal.optString("Kind"),signal.optString("Attempt"),signal.optString("Data"));
            });
            return;
        }
    }
}
