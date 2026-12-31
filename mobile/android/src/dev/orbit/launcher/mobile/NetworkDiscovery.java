package dev.orbit.launcher.mobile;

import android.content.Context;
import android.content.SharedPreferences;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.text.InputFilter;
import android.view.View;
import android.widget.EditText;
import android.widget.LinearLayout;
import org.json.JSONObject;

import java.lang.ref.WeakReference;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.function.Consumer;

/**
 * A directory lives only as long as its network profile. Neither requests nor
 * addresses go into the message outbox. The native engine owns verification.
 */
final class NetworkDiscovery {
    interface Host {
        Context context();
        NetworkActivity activity();
        String profileId();
        String profileFor(String room);
        JSONObject state();
        boolean action(String verb,String code,String ticket,String alias,String stun,Runnable done);
        void linkedContact(String contact,String member,String ticket);
        void receiveResume(String contact,NetworkSignal signal);
        boolean watchingContacts();
        void switchToRoom(String room);
        void refresh();
        void notice(String message);
    }
    interface Sender { boolean send(String data); }

    private static final Handler ui = new Handler(Looper.getMainLooper());
    private static volatile NetworkDiscovery current;
    private static volatile LanMessenger messenger;
    // The address book is available for identity matching even with LAN off.
    // Only the active listener below may deliver discovery or resume signals.
    private static WeakReference<LanMessenger> directory = new WeakReference<>(null);
    static void opened(LanMessenger source) { directory = new WeakReference<>(source); }
    static LanMessenger contacts() { return directory.get(); }
    static void closed(LanMessenger source) {
        if (directory.get() == source) directory.clear();
    }
    private static Runnable onVisibility;
    private static boolean visible;
    private static WeakReference<Object> owner = new WeakReference<>(null);
    private static String session="",direct="";
    private static long generation;
    private static Sender outbound;

    static boolean lanVisible() { return visible; }
    static void onLanVisibility(Runnable callback) { onVisibility=callback; }
    private static void watch(boolean active) {
        if(visible==active) return;
        visible=active;
        if(onVisibility!=null) ui.post(() -> { if(onVisibility!=null) onVisibility.run(); });
    }

    static void lanActive(LanMessenger source,boolean active) {
        if(active) messenger=source;
        else if(messenger==source) messenger=null;
    }
    static boolean lanReceive(LanMessenger source,String peer,String data) {
        var target=current;
        if(target==null || messenger!=source || !NetworkSignal.validWire(data)) return false;
        ui.post(()-> {
            if(target==current && messenger==source && source.listening() && source.callContact(peer)!=null)
                target.receive(peer,data);
        });
        return true;
    }

    static void directReady(Object source,String id,Sender send) {
        if(source==null || id==null || id.isEmpty() || send==null) return;
        if(source==owner.get() && id.equals(session)) { outbound=send; return; }
        owner=new WeakReference<>(source);
        session=id;
        outbound=send;
        direct="direct/"+(++generation);
        if(current!=null) current.update();
    }
    static void directClosed(Object source) {
        if(owner.get()!=source) return;
        owner.clear();
        outbound=null;
        session=direct="";
        if(current!=null) current.update();
    }
    static void directReceive(Object source,String id,String data) {
        if(current!=null && owner.get()==source && session.equals(id) && outbound!=null &&
                NetworkSignal.validWire(data)) current.receive(direct,data);
    }

    private final Host host;
    private final SharedPreferences preferences;
    private final String key;
    private final Map<String,Item> catalog=new LinkedHashMap<>(), requests=new LinkedHashMap<>();
    private final Map<String,Long> sent=new HashMap<>(), queried=new HashMap<>(), answered=new HashMap<>();
    private final Map<String,String> connected=new HashMap<>();
    private NetworkSignal advert;
    private Flow flow;
    private long nextPoll;

    NetworkDiscovery(Host h) {
        host=h;
        preferences=host.context().getSharedPreferences("network-directory",Context.MODE_PRIVATE);
        key="publish."+host.profileId();
        current=this;
    }

    private static final class Item {
        final NetworkSignal signal;
        final long expires;
        Item(NetworkSignal data,long ttl) {
            signal=data;
            expires=SystemClock.elapsedRealtime()+ttl;
        }
    }
    private static final class Flow {
        final String peer;
        final NetworkSignal request;
        final boolean owner;
        final long started=SystemClock.elapsedRealtime();
        String alias="",stun="",ticket="",member="";
        boolean working,sent;
        Flow(String id,NetworkSignal data,boolean host) { peer=id; request=data; owner=host; }
    }

    private static String name(String peer) {
        if(peer.equals(direct) && outbound!=null) return "Собеседник Orbit";
        var lan=messenger;
        var person=lan!=null && lan.listening()?lan.callContact(peer):null;
        return person==null?null:person.displayName();
    }

    private void send(String peer,NetworkSignal signal,Consumer<Boolean> callback) {
        String data=signal.wire();
        if(name(peer)==null || !NetworkSignal.validWire(data)) { callback.accept(false); return; }
        if(peer.equals(direct)) {
            boolean ok=false;
            try { ok=outbound!=null && outbound.send(data); } catch(RuntimeException ignored) { }
            callback.accept(ok);
        } else {
            var lan=messenger;
            if(lan==null) { callback.accept(false); return; }
            lan.sendRoomSignal(peer,data,ok->ui.post(()->{
                if(current==this) callback.accept(ok && messenger==lan);
            }));
        }
    }
    private void send(String peer,NetworkSignal signal) { send(peer,signal,ok->{}); }

    // Keep blocked contacts visible in the merged chat even with LAN off.
    // Only the permitted contact can be used to bind or communicate.
    static LanContact savedContact(LanMessenger source,String peer) {
        var lan=source==null ? directory.get() : source;
        return ChatPeerIndex.contactId(peer) && lan!=null && !peer.equals(lan.id()) ? lan.savedContact(peer) : null;
    }

    static boolean knownContact(LanMessenger source,String peer) {
        var saved=savedContact(source,peer);
        return saved!=null && !saved.blocked;
    }

    boolean trusted(String peer) {
        var lan=messenger;
        return current==this && lan!=null && lan.listening() && knownContact(lan,peer);
    }

    void resume(String peer,String member,String data,Consumer<Boolean> done) {
        if(!trusted(peer)) { done.accept(false); return; }
        send(peer,NetworkSignal.resume(host.state().optString("Room"),member,data),done);
    }

    private void withdraw() {
        if(advert!=null) {
            for(String peer:new ArrayList<>(sent.keySet())) send(peer,advert.withdraw());
            for(var e:requests.entrySet()) send(e.getKey(),e.getValue().signal.reply("decline",""));
        }
        advert=null;
        sent.clear();
        requests.clear();
    }
    void close() {
        if(current!=this) return;
        if(flow!=null && flow.ticket.isEmpty()) send(flow.peer,flow.request.reply("decline",""));
        withdraw();
        flow=null;
        current=null;
        watch(false);
    }
    private static boolean established(JSONObject s) {
        return !s.optString("Room").isEmpty() && !s.optString("Self").isEmpty() && !s.optBoolean("Joining");
    }
    private static boolean mayAdvertise(JSONObject s) {
        return established(s) && s.optBoolean("CanInvite") && !s.optBoolean("Revoked") && !s.optBoolean("NeedsApproval");
    }
    boolean isPublishing() { return advert!=null; }
    void setVisible(boolean value) {
        if(current!=this) return;
        var s=host.state();
        var edit=preferences.edit();
        if(value && mayAdvertise(s)) edit.putString(key,s.optString("Room"));
        else edit.remove(key);
        edit.apply();
        update();
        host.refresh();
    }

    boolean busy() { return flow!=null; }
    boolean automatic(String ticket) {
        return flow!=null && (flow.working && flow.ticket.isEmpty() || !flow.ticket.isEmpty() && flow.ticket.equals(ticket));
    }
    private boolean free() {
        return current==this && !busy() && host.state().optJSONObject("Pending")==null &&
            !host.state().optBoolean("Joining");
    }

    void update() {
        if(current!=this) return;
        var s=host.state();
        String room=s.optString("Room");
        NetworkSignal ad=mayAdvertise(s) && room.equals(preferences.getString(key,""))
            ? NetworkSignal.show(room,s.optString("Name"),!s.optString("Stun").isEmpty()):null;
        boolean changed=advert==null ? ad!=null : !advert.sameRoom(ad);
        if(changed) {
            withdraw();
            advert=ad;
            nextPoll=0;
        }
        watch(host.activity()!=null || flow!=null || advert!=null || host.watchingContacts());
        long now=SystemClock.elapsedRealtime();
        if(now>=nextPoll || (!direct.isEmpty() && !queried.containsKey(direct) && host.activity()!=null)) {
            nextPoll=now+3500;
            changed|=catalog.entrySet().removeIf(x->x.getValue().expires<=now || name(x.getKey())==null);
            changed|=requests.entrySet().removeIf(x->x.getValue().expires<=now || name(x.getKey())==null);
            answered.values().removeIf(expiry->expiry<=now);
            sent.keySet().removeIf(p->name(p)==null);
            queried.keySet().removeIf(p->name(p)==null);
            var lan=messenger;
            var recipients=lan==null ? new ArrayList<String>() : lan.friendsForNetworks();
            if(outbound!=null) recipients.add(0,direct);
            // Bound bursts even for a long list of contacts. Call and message queues are separate.
            int remaining=6;
            for(String peer:recipients) {
                if(remaining==0) break;
                if(advert!=null && now>=sent.getOrDefault(peer,0L)) {
                    sent.put(peer,now+40000);
                    send(peer,advert);
                    remaining--;
                }
                if(remaining>0 && host.activity()!=null && now>=queried.getOrDefault(peer,0L)) {
                    queried.put(peer,now+35000);
                    send(peer,NetworkSignal.QUERY);
                    remaining--;
                }
            }
        }
        if(changed) host.refresh();
        Flow f=flow;
        if(f==null || f.working) return;
        var pending=s.optJSONObject("Pending");
        if(f.ticket.isEmpty()) {
            if(pending!=null || now-f.started>=120000 || name(f.peer)==null)
                finish(f,"Срок заявки истёк или друг отключился.");
            return;
        }
        if(pending==null || !f.ticket.equals(pending.optString("Ticket"))) {
            if(!f.member.isEmpty() && linked(f.member)) {
                connected.put(f.peer,f.member);
                if(trusted(f.peer)) host.linkedContact(f.peer,f.member,f.ticket);
            }
            finish(f,"");
            return;
        }
        if(!pending.optString("Peer").isEmpty()) f.member=pending.optString("Peer");
        String code=pending.optString("Code");
        if(!f.sent && !code.isEmpty() && pending.optString("Stage").equals(f.owner?"offer":"answer")) {
            f.sent=true;
            send(f.peer,f.request.reply(f.owner?"offer":"reply",code),ok->{
                if(!ok) finish(f,"Не удалось передать код. Обменяйтесь кодами вручную.");
            });
        }
    }

    private boolean linked(String id) {
        var list=host.state().optJSONArray("Members");
        if(id==null || list==null) return false;
        for(int i=0;i<list.length();i++) {
            var item=list.optJSONObject(i);
            if(item!=null && id.equals(item.optString("ID")) && item.optBoolean("Linked")) return true;
        }
        return false;
    }

    private void receive(String peer,String data) {
        if(current!=this || name(peer)==null) return;
        var msg=NetworkSignal.read(data);
        if(msg==null) return;
        long now=SystemClock.elapsedRealtime();
        switch(msg.type) {
            case "resume":
                if(trusted(peer)) host.receiveResume(peer,msg);
                return;
            case "query":
                if(advert!=null && now+37000>=sent.getOrDefault(peer,0L)) {
                    sent.put(peer,now+40000);
                    send(peer,advert);
                }
                return;
            case "show":
                var old=catalog.put(peer,new Item(msg,80000));
                if(old==null || !old.signal.sameRoom(msg)) host.refresh();
                return;
            case "withdraw":
                var existing=catalog.get(peer);
                if(existing!=null && existing.signal.room.equals(msg.room)) {
                    catalog.remove(peer);
                    host.refresh();
                }
                return;
            case "ask":
                if(!msg.sameRoom(advert) || requests.size()>=32 || requests.containsKey(peer)
                    || answered.getOrDefault(peer+msg.run,0L)>now || flow!=null && flow.peer.equals(peer)) return;
                requests.put(peer,new Item(msg,120000));
                host.refresh();
                return;
            case "decline":
                var request=requests.get(peer);
                if(request!=null && request.signal.matches(msg)) {
                    requests.remove(peer);
                    host.refresh();
                }
                break;
        }
        Flow f=flow;
        if(f==null || !f.peer.equals(peer) || !f.request.matches(msg) || f.working) return;
        if(f.ticket.isEmpty() && msg.type.equals("decline")) {
            finish(f,"Заявка отклонена или отменена.");
            return;
        }
        var state=host.state();
        var pending=state.optJSONObject("Pending");
        if(msg.type.equals("offer") && !f.owner && f.ticket.isEmpty() && now-f.started<120000 &&
           pending==null && !state.optBoolean("Joining") && (!established(state) || msg.room.equals(state.optString("Room"))))
            exchange(f,"answer",msg.code);
        else if(msg.type.equals("reply") && f.owner && f.sent && pending!=null &&
                pending.optString("Stage").equals("offer") && f.ticket.equals(pending.optString("Ticket")))
            exchange(f,"finish",msg.code);
    }

    private void exchange(Flow f,String action,String code) {
        if(flow!=f || f.working || current!=this) return;
        f.working=true;
        host.refresh();
        boolean queued=host.action(action,code,f.ticket,f.alias,f.stun,()->{
            if(flow!=f || current!=this) return;
            f.working=false;
            var state=host.state();
            var ticket=state.optJSONObject("Pending");
            String error=state.optString("Error");
            if(ticket==null || !error.isEmpty() || ticket.optString("Ticket").isEmpty() ||
                !f.ticket.isEmpty() && !f.ticket.equals(ticket.optString("Ticket"))) {
                if(f.ticket.isEmpty()) send(f.peer,f.request.reply("decline",""));
                finish(f,error.isEmpty()?"Обмен кодами прерван. Повторите заявку.":error);
                return;
            }
            f.ticket=ticket.optString("Ticket");
            update();
            host.refresh();
        });
        if(!queued && current==this && flow==f) {
            if(f.ticket.isEmpty()) send(f.peer,f.request.reply("decline",""));
            finish(f,"Дождитесь предыдущей операции и повторите заявку.");
        }
    }

    private void finish(Flow f,String problem) {
        if(current!=this || flow!=f) return;
        flow=null;
        if(!problem.isEmpty()) host.notice(problem);
        host.refresh();
    }

    private void decide(String peer,Item item,boolean yes) {
        if(current!=this || requests.get(peer)!=item) return;
        if(yes && (!free() || item.expires<=SystemClock.elapsedRealtime() || name(peer)==null ||
                !item.signal.sameRoom(advert))) {
            host.notice("Заявка устарела или уже идёт обмен кодами.");
            return;
        }
        requests.remove(peer);
        answered.put(peer+item.signal.run,SystemClock.elapsedRealtime()+180000);
        if(!yes) {
            send(peer,item.signal.reply("decline",""));
            host.refresh();
        } else {
            flow=new Flow(peer,item.signal,true);
            exchange(flow,"offer","");
        }
    }

    private void request(String peer,NetworkSignal ad,String alias,String route) {
        var currentCard=catalog.get(peer);
        var s=host.state();
        if(!free() || currentCard==null || !ad.sameRoom(currentCard.signal) ||
            currentCard.expires<=SystemClock.elapsedRealtime() || name(peer)==null ||
            established(s) && (!ad.room.equals(s.optString("Room")) || !route.equals(s.optString("Stun")))) {
            host.notice("Сеть недоступна или идёт другой обмен кодами.");
            return;
        }
        if(ad.internet!=!route.isEmpty() || alias.isEmpty()) { host.notice("Проверьте имя и режим подключения.");return; }
        Flow f=new Flow(peer,ad.ask(),false);
        f.alias=alias;
        f.stun=route;
        flow=f;
        host.refresh();
        send(peer,f.request,ok->{if(!ok) finish(f,"Не удалось доставить заявку. Проверьте связь с другом.");});
    }

    private void prompt(String peer,NetworkSignal ad) {
        var a=host.activity();
        if(a==null || current!=this) return;
        var s=host.state();
        String known=host.profileFor(ad.room);
        if((established(s) && !ad.room.equals(s.optString("Room"))) ||
            (known!=null && !known.equals(host.profileId()))) {
            host.switchToRoom(ad.room);
            return;
        }
        boolean saved=established(s);
        if(saved && ad.internet!=!s.optString("Stun").isEmpty()) {
            host.notice("Выберите такой же режим подключения, как у друга.");
            return;
        }
        var content=new LinearLayout(a);
        content.setOrientation(LinearLayout.VERTICAL);
        var info=new android.widget.TextView(a);
        var theme=MobileConnections.theme(a);
        info.setTextColor(theme.panelText());
        info.setTextSize(15 * theme.scale / 100f);
        info.setText("После одобрения Orbit передаст другу адреса подключения. Сверьте код и выберите права. VPN остаётся выключенным."+
            (ad.internet ? "\n\nСлужба STUN увидит ваш IP и UDP-порт." : ""));
        content.addView(info);
        var alias=new EditText(a);
        alias.setHint("Имя в сети");
        alias.setSingleLine();
        alias.setFilters(new InputFilter[]{new InputFilter.LengthFilter(30)});
        alias.setText(saved?s.optString("Alias"):messenger==null?"":messenger.title());
        OrbitSheet.styleInput(a,alias);
        if(!saved) {
            var params=new LinearLayout.LayoutParams(-1,-2);
            params.topMargin=a.dp(10);
            content.addView(alias,params);
        }
        var stun=new EditText(a);
        stun.setHint("Адрес STUN");
        stun.setSingleLine();
        stun.setText(saved?s.optString("Stun"):"stun:stun.l.google.com:19302");
        OrbitSheet.styleInput(a,stun);
        if(ad.internet && !saved) {
            var params=new LinearLayout.LayoutParams(-1,-2);
            params.topMargin=a.dp(8);
            content.addView(stun,params);
        }
        var dialog=new OrbitSheet.Builder(a).setTitle(ad.name).setView(content)
            .setPositiveButton("Отправить заявку",null).setNegativeButton("Отмена",null).create();
        if(dialog.getWindow()!=null) dialog.getWindow().addFlags(android.view.WindowManager.LayoutParams.FLAG_SECURE);
        dialog.show();
        dialog.getButton(OrbitSheet.BUTTON_POSITIVE).setOnClickListener(v->{
            String who=alias.getText().toString().trim();
            String route=ad.internet ? stun.getText().toString().trim():"";
            if(who.isEmpty()) { alias.setError("Введите имя"); return; }
            if(ad.internet && (!route.startsWith("stun:") || route.length()>270)) {
                stun.setError("Адрес в формате stun:имя:порт"); return;
            }
            dialog.dismiss();
            request(peer,ad,who,route);
        });
    }

    View panel() {
        var a=host.activity();
        if(a==null || current!=this) return null;
        var box=a.card();
        Flow waiting=flow;
        if(waiting!=null) {
            box.addView(a.label(waiting.request.name,17,NetworkActivity.PAPER,true));
            box.addView(a.label(waiting.working || !waiting.ticket.isEmpty() ?
                "Обмениваемся кодами…" : "Заявка отправлена. Ждём ответа друга.",14,NetworkActivity.MUTED,false));
            if(!waiting.working && waiting.ticket.isEmpty()) box.addView(a.button("Отменить заявку",false,()->{
                if(flow!=waiting || waiting.working || !waiting.ticket.isEmpty()) return;
                send(waiting.peer,waiting.request.reply("decline",""));
                finish(waiting,"");
            }));
            return box;
        }
        for(var e:requests.entrySet()) {
            String peer=e.getKey(),who=name(peer);
            var item=e.getValue();
            if(who==null) continue;
            box.addView(a.label(who+" хочет войти",17,NetworkActivity.PAPER,true));
            box.addView(a.label("Приглашение передаст другу адреса подключения. Доступ выбирается после сверки.",14,NetworkActivity.MUTED,false));
            box.addView(a.row(a.button("Пригласить",true,()->decide(peer,item,true)),
                a.button("Отклонить",false,()->decide(peer,item,false))));
        }
        boolean first=true;
        for(var e:catalog.entrySet()) {
            String peer=e.getKey(),who=name(peer);
            var ad=e.getValue().signal;
            if(who==null || e.getValue().expires<=SystemClock.elapsedRealtime()) continue;
            boolean same=ad.room.equals(host.state().optString("Room"));
            if(same && linked(connected.get(peer))) continue;
            if(first) { box.addView(a.label("Сети друзей",15,NetworkActivity.MINT,true)); first=false; }
            box.addView(a.label(ad.name,19,NetworkActivity.PAPER,true));
            box.addView(a.label(who+(ad.internet?"  ·  Через интернет":"  ·  Локальная сеть"),14,NetworkActivity.MUTED,false));
            boolean switchRooms=!same && (established(host.state()) || host.profileFor(ad.room)!=null);
            box.addView(a.button(switchRooms?"Перейти":same?"Связаться":"Запросить вход",true,()->prompt(peer,ad)));
        }
        return box.getChildCount()==0?null:box;
    }
}
