package dev.orbit.launcher.mobile;

import org.json.JSONObject;

import java.util.ArrayList;
import java.util.Comparator;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.function.Consumer;

import static dev.orbit.launcher.mobile.MobileCoordinationWire.*;

/** Serialized by the session thread. There is only one native handshake slot.
 * Probe independently, reserve it only for a responding, approved peer, and
 * never drive, confirm or cancel a ticket owned by a manual invitation. */
final class MobileResume {
    static abstract class Host {
        final String room,self;
        Host(String room,String self) { this.room=room; this.self=self; }
        abstract long clock();
        abstract boolean idle();
        abstract JSONObject pending();
        abstract JSONObject member(String id);
        abstract List<String> candidates();
        abstract boolean eligible(String id,boolean bot);
        boolean savedContact(String id) { return eligible(id,false); }
        abstract boolean canSend();
        abstract void transmit(String id,boolean bot,String kind,String run,String challenge,String data,Consumer<Delivery> done);
        abstract void command(String action,String id,String ticket,String code,String session,Consumer<Boolean> done);
        abstract void mismatch(String id);
    }
    private final Host host;
    MobileResume(Host host) { this.host=host; }

    // Session-local facts only. Never copy a token, address, ticket, request,
    // untrusted error or verification code into UI state or the saved profile.
    enum Delivery {
        SENT(""), CANCELLED(""), LOCAL("Телефон не смог отправить запрос."),
        LAN("Локальная отправка не подтверждена."),
        TELEGRAM("Телефон не получил подтверждение от Telegram. Проверьте интернет и прокси."),
        RECIPIENT("Telegram не подтвердил отправку. Проверьте Bot-to-Bot у обоих ботов."),
        RATE("Telegram ограничил частоту отправки."),
        PROXY("Прокси отклонил вход с этого телефона."),
        TOKEN("Telegram отклонил токен вашего бота.");
        final String text;
        Delivery(String text) { this.text=text; }
        static Delivery failure(String code) {
            switch (code) {
                case "recipient": return RECIPIENT;
                case "rate": return RATE;
                case "proxyAuth": return PROXY;
                case "token": return TOKEN;
                case "cancel": return CANCELLED;
                case "busy": case "size": case "invalid": return LOCAL;
                default: return TELEGRAM;
            }
        }
    }

    static final class Progress {
        final String message;
        final boolean bot, error, restored;
        final long attempt, reply;
        Progress(String message,boolean bot,boolean error,boolean restored,long attempt,long reply) {
            this.message=message;
            this.bot=bot;
            this.error=error;
            this.restored=restored;
            this.attempt=attempt;
            this.reply=reply;
        }
    }
    private final Map<String,Progress> reports=new HashMap<>();
    Progress progress(String id) { return reports.get(id); }
    void forget(String id) { reports.remove(id); }
    boolean usingLan(String id) {
        return current!=null && !current.bot && current.id.equals(id) || lanProbes.containsKey(id);
    }
    long nextAttempt(String id) {
        if (member().equals(id) || queue.containsKey(id)) return 0;
        var probe=probes.get(id);
        long due=retry.getOrDefault(id,0L);
        if (probe!=null && due!=0) due=Math.max(due,probe.until);
        if (host.eligible(id,false) && leader(id) && nextLan.containsKey(id))
            return due==0 ? nextLan.get(id) : Math.min(due,nextLan.get(id));
        return due;
    }
    private Progress report(String id,boolean bot,String text,boolean start,boolean reply,boolean error,boolean restored) {
        var old=reports.get(id);
        if (old!=null && old.bot!=bot) old=null;
        long stamp=host.clock();
        long attempt=start || old==null || old.restored ? stamp : old.attempt;
        long last=reply ? stamp : old==null ? -1 : old.reply;
        if (old!=null && old.message.equals(text) && attempt==old.attempt && last==old.reply
                && old.error==error && old.restored==restored) return old;
        var value=new Progress(text,bot,error,restored,attempt,last);
        reports.put(id,value);
        return value;
    }
    private void stage(Attempt a,String text) {
        report(a.id,a.bot,text,false,false,false,false);
    }

    private void transmit(String id,boolean bot,String kind,String run,String challenge,String data,Consumer<Boolean> done) {
        boolean probe="probe".equals(kind) || "knock".equals(kind);
        boolean proof="compare".equals(kind);
        String text=proof ? "Сверяем коды устройств…" : bot ? "Ваш бот отправляет запрос в Telegram…" :
                "Отправляем запрос через локальный чат…";
        Progress pending=report(id,bot,text,probe,false,false,false);
        host.transmit(id,bot,kind,run,challenge,data,result->{
            // A reply may arrive before the send callback. Don't replace it
            // with an earlier event, even when both occurred in the same tick.
            if (progress(id)==pending && host.eligible(id,bot)) {
                if (result==Delivery.SENT) {
                    String sent=proof ? "Ждём сверки кода на другом устройстве…" :
                            "answer".equals(kind) ? "Устанавливаем прямое соединение…" :
                            bot ? (probe && nextLan.containsKey(id) ? "Локальная связь не установлена. " : "") +
                                    "Telegram принял запрос. Ждём ответа друга." : "Запрос отправлен по локальной сети. Ждём ответа.";
                    report(id,bot,sent,false,false,false,false);
                } else if (result!=Delivery.CANCELLED) report(id,bot,result.text,false,false,true,false);
            }
            done.accept(result==Delivery.SENT);
        });
    }
    private static final class Probe {
        final String run, challenge;
        final long until;
        Probe(String run,String challenge,long until) { this.run=run; this.challenge=challenge; this.until=until; }
    }
    private static final class Attempt {
        final String id,run,challenge,offer;
        final boolean bot,leader,vpn;
        final long until;
        long progress,resendAfter;
        String ticket="", answer="", proof="", verify="", session="";
        boolean sent,finished,compared,permitted,dropped,sending,resend;
        Attempt(String id,boolean bot,boolean leader,boolean vpn,String run,String challenge,String offer,long now) {
            this.id=id; this.bot=bot; this.leader=leader; this.vpn=vpn;
            this.run=run; this.challenge=challenge; this.offer=offer;
            until=now+150000; progress=now+30000;
        }
    }
    private final Map<String,Probe> probes=new HashMap<>();
    // Keep the LAN challenge distinct from Telegram's nonce. During the
    // bounded local check, a valid inbound bot message stays queued.
    private final Map<String,Probe> lanProbes=new HashMap<>();
    private final Map<String,Long> nextLan=new HashMap<>();
    private final Map<String,Probe> queue=new LinkedHashMap<>();
    private final Map<String,Long> retry=new HashMap<>(), replied=new HashMap<>();
    private final Map<String,Integer> failures=new HashMap<>();
    private Attempt current, cancelling;
    private long releaseAt;
    private boolean running;
    boolean active() { return current!=null || cancelling!=null; }
    boolean owns(String ticket) {
        return ticket!=null && !ticket.isEmpty() &&
                (current!=null && current.ticket.equals(ticket) || cancelling!=null && cancelling.ticket.equals(ticket));
    }
    String member() { return current==null ? "" : current.id; }
    private boolean leader(String id) { return host.self.compareTo(id)<0; }
    private boolean idle() { return !active() && host.pending()==null && host.clock()>=releaseAt; }

    void interruptBot() {
        // A bot verification failure or a proxy change must not cancel an
        // in-progress local handshake or discard its challenge.
        if (current!=null && current.bot) current.dropped=true;
        probes.clear(); queue.clear(); retry.clear(); replied.clear(); failures.clear();
    }

    void interrupt() {
        interruptBot();
        if (current!=null) current.dropped=true;
        lanProbes.clear(); nextLan.clear();
        releaseAt=host.clock()+1500;
    }
    void interrupt(String id) {
        if (current!=null && current.id.equals(id)) current.dropped=true;
        probes.remove(id); lanProbes.remove(id); nextLan.remove(id); queue.remove(id); retry.remove(id); replied.remove(id); failures.remove(id);
    }

    private void begin(String id, boolean bot,String run,String challenge,String offer) {
        if (!idle() || !host.eligible(id,bot)) return;
        var peer=host.member(id);
        if (peer==null || !peer.optBoolean("Approved") || peer.optBoolean("Linked")) return;
        probes.remove(id);
        lanProbes.remove(id);
        queue.remove(id);
        current=new Attempt(id,bot,leader(id),peer.optBoolean("Allowed"),run,challenge,offer,host.clock());
        report(id,bot,"Готовим прямое соединение…",false,!bot,false,false);
    }

    void lan(String id,String payload) {
        if (!host.eligible(id,false) || payload==null || payload.length()>30000) return;
        JSONObject s;
        try { s=new JSONObject(payload); }
        catch (Exception malformed) { return; }
        if (!host.room.equals(s.opt("Room")) || !host.self.equals(s.opt("To")) || !id.equals(s.opt("From"))
                || !(s.opt("Data") instanceof String) || !(s.opt("Challenge") instanceof String)) return;
        String kind=s.optString("Kind"), run=s.optString("Run"), challenge=s.optString("Challenge"), data=s.optString("Data");
        if (!nonce(run)) return;
        var probe=lanProbes.get(id);
        long now=host.clock();
        if ("probe".equals(kind)) {
            if (leader(id) || !idle() || !challenge.isEmpty() || !data.isEmpty() ||
                    probe!=null && probe.run.equals(run) && probe.until>now) return;
            String answer=run();
            lanProbes.put(id,new Probe(run,answer,now+15000));
            nextLan.put(id,now+30000);
            report(id,false,"Получен локальный запрос.",true,false,false,false);
            transmit(id,false,"ready",run,answer,"",ok->{});
            return;
        }
        if (!nonce(challenge)) return;
        if ("cancel".equals(kind) || "ready".equals(kind)) {
            if (!data.isEmpty()) return;
        } else if ("knock".equals(kind) || !valid(kind,data)) return;
        if (current!=null) {
            if (!current.bot && current.id.equals(id) && current.run.equals(run) && current.challenge.equals(challenge)) {
                if ("cancel".equals(kind)) {
                    current.dropped=true;
                    report(id,false,"Другое устройство отменило попытку.",false,false,true,false);
                }
                else observe(current,kind,data);
                update();
            }
            return;
        }
        if (probe==null || !probe.run.equals(run) || probe.until<=now || !idle()) return;
        if (leader(id) ? !"ready".equals(kind) : !"offer".equals(kind) || !probe.challenge.equals(challenge)) return;
        begin(id,false,run,challenge,data);
        update();
    }

    void bot(String id,String kind,String run,String data) {
        if (!host.eligible(id,true) || !nonce(run) || !valid(kind,data)) return;
        long now=host.clock();
        var a=current;
        if ("knock".equals(kind) || "offer".equals(kind) && !leader(id)) {
            if (a!=null && a.id.equals(id)) {
                if (!a.bot || a.compared || a.finished || !a.answer.isEmpty() || !a.verify.isEmpty()) return;
                if (a.leader || a.run.equals(run)) {
                    if (a.sent && (a.leader || "offer".equals(kind))) a.resend=true;
                    update();
                    return;
                }
                // A new authenticated offer from a restarted leader supersedes
                // only this peer's own unconfirmed attempt.
                if (!"offer".equals(kind)) return;
                a.dropped=true;
            }
            var old=queue.get(id);
            if (old!=null && old.until>now && !"offer".equals(kind)
                    && (!old.challenge.isEmpty() || echo(id,old.run))) return;
            boolean reply=echo(id,run);
            if (!usingLan(id)) report(id,true,reply ? "Бот друга ответил. Готовим соединение…" : "Получен запрос от бота друга.",
                    !reply,reply,false,false);
            queue.put(id,new Probe(run,data,now+150000));
        } else if (a!=null && a.bot && a.id.equals(id) && a.run.equals(run)) observe(a,kind,data);
        update();
    }

    private boolean echo(String id,String run) {
        var p=probes.get(id);
        return p!=null && p.until>host.clock() && p.run.equals(run);
    }

    private void observe(Attempt a,String kind,String data) {
        if (!a.sent || a.dropped) return;
        if ("answer".equals(kind) && a.leader && !a.finished && a.answer.isEmpty()) {
            a.answer=data;
            report(a.id,a.bot,"Устанавливаем прямое соединение…",false,true,false,false);
        }
        if ("compare".equals(kind)) {
            if (!a.proof.isEmpty() && !a.proof.equals(data)) {
                a.dropped=true;
                report(a.id,a.bot,"Код друга изменился. Попытка отменена.",false,false,true,false);
            } else if (a.proof.isEmpty()) {
                a.proof=data;
                report(a.id,a.bot,"Сверяем коды устройств…",false,true,false,false);
            }
        }
    }

    void update() {
        if (!host.idle() || running) return;
        running=true;
        try {
            if (current!=null) step(current);
            else if (idle()) {
                reconnect();
                if (current!=null) step(current);
            }
        } finally { running=false; }
    }

    private void reconnect() {
        long now=host.clock();
        probes.values().removeIf(x->x.until<=now);
        lanProbes.values().removeIf(x->x.until<=now);
        queue.entrySet().removeIf(e->e.getValue().until<=now || !host.eligible(e.getKey(),true));
        var all=host.candidates();
        all.sort(Comparator.comparingLong(id->nextLan.getOrDefault(id,0L)));
        int budget=3;
        for (String id:all) {
            boolean bot=host.eligible(id,true), lan=host.eligible(id,false);
            if (!bot && !lan) { interrupt(id); continue; }
            var waiting=lanProbes.get(id);
            boolean ready=lan && leader(id) && waiting!=null && waiting.run.isEmpty();
            if (!host.savedContact(id) || !ready && nextLan.getOrDefault(id,0L)>now) continue;
            // Only the elected leader sends a LAN probe. Give the other side
            // the same short window to receive it, even while chat starts up.
            if (lan && leader(id)) {
                if (budget==0) continue;
                budget--;
                startLan(id,bot);
            } else if (bot) {
                nextLan.put(id,now+30000);
                lanProbes.put(id,new Probe("","",now+5000));
                report(id,false,lan ? "Ждём запроса из локального чата…" : "Проверяем локальный чат…",true,false,false,false);
            }
        }
        if (host.canSend()) {
            for (String id:new ArrayList<>(queue.keySet())) {
                if (preferLan(id,now)) continue;
                var entry=queue.get(id);
                if (!entry.challenge.isEmpty() || leader(id) && echo(id,entry.run)) {
                    begin(id,true,entry.run,"",entry.challenge);
                    return;
                }
                if (replied.getOrDefault(id,0L)>now) continue;
                queue.remove(id);
                knock(id,leader(id)?null:entry.run);
                return;
            }
        }
        all.sort(Comparator.comparingLong(id->retry.getOrDefault(id,0L)));
        for (String id:all) {
            if (retry.getOrDefault(id,0L)>now || probes.containsKey(id) || preferLan(id,now)) continue;
            if (host.canSend() && host.eligible(id,true)) knock(id,null);
        }
    }

    private boolean preferLan(String id,long now) {
        return lanProbes.containsKey(id) || host.eligible(id,false) && nextLan.getOrDefault(id,0L)<=now;
    }

    private void startLan(String id,boolean bot) {
        long now=host.clock();
        var probe=new Probe(run(),"",now+5000);
        lanProbes.put(id,probe);
        nextLan.put(id,now+(bot ? 30000 : 5000));
        transmit(id,false,"probe",probe.run,"","",ok->{
            if (lanProbes.get(id)!=probe) return;
            if (!ok) {
                lanProbes.remove(id);
                if (!bot) {
                    int count=Math.min(3,failures.getOrDefault(id,0)+1);
                    failures.put(id,count);
                    nextLan.put(id,host.clock()+count*6000L);
                }
            } else if (!bot) failures.remove(id);
        });
    }

    private void knock(String id,String echo) {
        long now=host.clock();
        String run=echo==null ? run() : echo;
        if (leader(id)) probes.put(id,new Probe(run,"",now+30000));
        int count=failures.getOrDefault(id,0);
        failures.put(id,Math.min(4,count+1));
        retry.put(id,now+(count==0?15000:count<3?90000:240000));
        if (leader(id) || echo!=null) replied.put(id,now+8000);
        transmit(id,true,"knock",run,"","",ok->{
            if (!ok) { failures.remove(id); retry.put(id,host.clock()+15000); }
        });
    }

    private void end(Attempt a,JSONObject pending) {
        current=null;
        releaseAt=host.clock()+1500;
        retry.put(a.id,host.clock()+(a.bot?15000:5000));
        var peer=host.member(a.id);
        var last=progress(a.id);
        if (peer!=null && peer.optBoolean("Linked") && a.permitted && !a.ticket.isEmpty()
                && a.ticket.equals(peer.optString("Ticket"))) {
            report(a.id,a.bot,"Прямая связь восстановлена.",false,false,false,true);
            retry.remove(a.id);
            nextLan.remove(a.id);
        } else if (last!=null && !last.error && host.eligible(a.id,a.bot) && !queue.containsKey(a.id)) {
            String failure=a.sending ? (a.bot ? "Telegram не подтвердил отправку вовремя." : "Истекло время локальной отправки.") :
                    a.compared ? "Не удалось подтвердить разрешения." :
                    !a.verify.isEmpty() ? "Сверка кода не завершена." :
                    a.leader && a.sent && a.answer.isEmpty() ? "Не дождались ответа на приглашение." :
                    "Прямое соединение не установлено.";
            report(a.id,a.bot,failure,false,false,true,false);
        }
        if (!a.ticket.isEmpty() && pending!=null && a.ticket.equals(pending.optString("Ticket"))
                && a.id.equals(pending.optString("Peer"))) {
            if (!a.bot && host.eligible(a.id,false))
                host.transmit(a.id,false,"cancel",a.run,a.challenge,"",ok->{});
            cancelling=a;
            host.command("cancel",a.id,a.ticket,"","",ok->{ if (cancelling==a) cancelling=null; });
        }
    }

    private void command(Attempt a,String action,String data,String session) {
        if (a.dropped || !host.eligible(a.id,a.bot)) { end(a,host.pending()); return; }
        boolean start=a.ticket.isEmpty();
        host.command(action,a.id,a.ticket,data,session,ok->{
            if (a!=current) return;
            if (!ok) { a.dropped=true; return; }
            if (start) {
                var p=host.pending();
                if (p==null || !a.id.equals(p.optString("Peer")) || !id(p.optString("Ticket"))) {
                    a.dropped=true;
                    return;
                }
                a.ticket=p.optString("Ticket");
            }
            a.progress=host.clock()+30000;
        });
    }

    private void send(Attempt a,String kind,String data) {
        a.sending=true;
        transmit(a.id,a.bot,kind,a.run,a.challenge,data,ok->{
            if (a!=current) return;
            a.sending=false;
            if (!ok) a.dropped=true;
            else a.progress=host.clock()+30000;
            update();
        });
    }

    private void step(Attempt a) {
        var p=host.pending();
        long now=host.clock();
        if (a.dropped || now>=a.until || now>=a.progress || !host.eligible(a.id,a.bot)) {
            end(a,p);
            return;
        }
        if (a.ticket.isEmpty()) {
            if (p!=null) end(a,p);
            else command(a,a.leader?"offer":"answer",a.offer,"");
            return;
        }
        if (p==null || !a.ticket.equals(p.optString("Ticket")) || !a.id.equals(p.optString("Peer"))) {
            end(a,p);
            return;
        }
        if (a.sending) return;
        String stage=p.optString("Stage"), code=p.optString("Code"), session=p.optString("Session");
        boolean canSend=!a.bot || host.canSend();
        if ("checking".equals(stage)) stage(a,"Устанавливаем прямое соединение…");
        if (a.leader && a.sent && !a.finished && !a.answer.isEmpty() && "offer".equals(stage)) {
            a.finished=true;
            command(a,"finish",a.answer,"");
        } else if ((!a.sent || a.resend && now>=a.resendAfter && !a.finished) && canSend &&
                (a.leader?"offer":"answer").equals(stage) && !code.isEmpty()) {
            if (!valid(stage,code)) { end(a,p); return; }
            a.sent=true;
            a.resend=false;
            a.resendAfter=now+4000;
            send(a,stage,code);
        } else if ("verify".equals(stage) && a.sent && p.optBoolean("Capable") && !session.isEmpty()) {
            String verify=p.optString("Verify");
            if (!valid("compare",verify)) return;
            if (a.verify.isEmpty()) {
                if (!canSend) return;
                a.verify=verify;
                a.session=session;
                send(a,"compare",verify);
                return;
            }
            if (!verify.equals(a.verify) || !session.equals(a.session) || !a.proof.isEmpty() && !verify.equals(a.proof)) {
                report(a.id,a.bot,"Коды не совпали. Сверьте устройство вручную.",false,false,true,false);
                end(a,p);
                host.mismatch(a.id);
                return;
            }
            if (a.proof.isEmpty() || a.compared || p.optBoolean("Local")) return;
            a.compared=true;
            stage(a,"Коды совпали. Подтверждаем соединение…");
            command(a,"confirm","",session);
        } else if ("allow".equals(stage) && !a.permitted && !p.optBoolean("Local") && !session.isEmpty()) {
            if (!a.compared || a.verify.isEmpty() || !a.proof.equals(a.verify)) { end(a,p); return; }
            a.permitted=true;
            stage(a,"Восстанавливаем прежние разрешения…");
            // Android requires an explicit grant. Preserve a pre-existing VPN
            // grant only if it is still present. Never start the VPN service.
            boolean vpn=a.vpn && host.member(a.id).optBoolean("Allowed");
            command(a,vpn?"allow-vpn":"allow-chat","",session);
        }
    }
}
