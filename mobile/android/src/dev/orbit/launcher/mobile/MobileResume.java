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
        abstract boolean canSend();
        abstract void transmit(String id,boolean bot,String kind,String run,String challenge,String data,Consumer<Boolean> done);
        abstract void command(String action,String id,String ticket,String code,String session,Consumer<Boolean> done);
        abstract void mismatch(String id);
    }
    private final Host host;
    MobileResume(Host host) { this.host=host; }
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

    void interrupt() {
        if (current!=null) current.dropped=true;
        probes.clear(); queue.clear(); retry.clear(); replied.clear(); failures.clear();
        releaseAt=host.clock()+1500;
    }
    void interrupt(String id) {
        if (current!=null && current.id.equals(id)) current.dropped=true;
        probes.remove(id); queue.remove(id); retry.remove(id); replied.remove(id); failures.remove(id);
    }

    private void begin(String id, boolean bot,String run,String challenge,String offer) {
        if (!idle() || !host.eligible(id,bot)) return;
        var peer=host.member(id);
        if (peer==null || !peer.optBoolean("Approved") || peer.optBoolean("Linked")) return;
        probes.remove(id);
        queue.remove(id);
        current=new Attempt(id,bot,leader(id),peer.optBoolean("Allowed"),run,challenge,offer,host.clock());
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
        var probe=probes.get(id);
        long now=host.clock();
        if ("probe".equals(kind)) {
            if (leader(id) || !idle() || !challenge.isEmpty() || !data.isEmpty() ||
                    probe!=null && probe.run.equals(run) && probe.until>now) return;
            String answer=run();
            probes.put(id,new Probe(run,answer,now+15000));
            host.transmit(id,false,"ready",run,answer,"",ok->{});
            return;
        }
        if (!nonce(challenge)) return;
        if ("cancel".equals(kind) || "ready".equals(kind)) {
            if (!data.isEmpty()) return;
        } else if ("knock".equals(kind) || !valid(kind,data)) return;
        if (current!=null) {
            if (!current.bot && current.id.equals(id) && current.run.equals(run) && current.challenge.equals(challenge)) {
                if ("cancel".equals(kind)) current.dropped=true;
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
        if ("answer".equals(kind) && a.leader && !a.finished && a.answer.isEmpty()) a.answer=data;
        if ("compare".equals(kind)) {
            if (!a.proof.isEmpty() && !a.proof.equals(data)) a.dropped=true;
            else a.proof=data;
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
        queue.entrySet().removeIf(e->e.getValue().until<=now || !host.eligible(e.getKey(),true));
        var all=host.candidates();
        for (String id:all)
            if (!host.eligible(id,true) && !host.eligible(id,false)) interrupt(id);
        if (host.canSend()) {
            for (String id:new ArrayList<>(queue.keySet())) {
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
        int budget=3;
        for (String id:all) {
            if (retry.getOrDefault(id,0L)>now || probes.containsKey(id)) continue;
            if (host.eligible(id,false) && leader(id)) {
                String run=run();
                probes.put(id,new Probe(run,"",now+5000));
                retry.put(id,now+5000);
                host.transmit(id,false,"probe",run,"","",ok->{
                    var probe=probes.get(id);
                    if (probe==null || !probe.run.equals(run)) return;
                    if (ok) failures.remove(id);
                    else {
                        int count=Math.min(3,failures.getOrDefault(id,0)+1);
                        failures.put(id,count);
                        retry.put(id,host.clock()+count*6000L);
                    }
                });
                if (--budget==0) break;
            } else if (host.canSend() && host.eligible(id,true)) knock(id,null);
        }
    }

    private void knock(String id,String echo) {
        long now=host.clock();
        String run=echo==null ? run() : echo;
        if (leader(id)) probes.put(id,new Probe(run,"",now+30000));
        int count=failures.getOrDefault(id,0);
        failures.put(id,Math.min(4,count+1));
        retry.put(id,now+(count==0?15000:count<3?90000:240000));
        if (leader(id) || echo!=null) replied.put(id,now+8000);
        host.transmit(id,true,"knock",run,"","",ok->{
            if (!ok) { failures.remove(id); retry.put(id,host.clock()+15000); }
        });
    }

    private void end(Attempt a,JSONObject pending) {
        current=null;
        releaseAt=host.clock()+1500;
        retry.put(a.id,host.clock()+(a.bot?15000:5000));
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
        host.transmit(a.id,a.bot,kind,a.run,a.challenge,data,ok->{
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
                end(a,p);
                host.mismatch(a.id);
                return;
            }
            if (a.proof.isEmpty() || a.compared || p.optBoolean("Local")) return;
            a.compared=true;
            command(a,"confirm","",session);
        } else if ("allow".equals(stage) && !a.permitted && !p.optBoolean("Local") && !session.isEmpty()) {
            if (!a.compared || a.verify.isEmpty() || !a.proof.equals(a.verify)) { end(a,p); return; }
            a.permitted=true;
            // Android requires an explicit grant. Preserve a pre-existing VPN
            // grant only if it is still present. Never start the VPN service.
            boolean vpn=a.vpn && host.member(a.id).optBoolean("Allowed");
            command(a,vpn?"allow-vpn":"allow-chat","",session);
        }
    }
}
