package dev.orbit.launcher.mobile;

import org.json.JSONObject;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.function.Consumer;

import static dev.orbit.launcher.mobile.MobileCoordinationWire.*;

/** Runs without Android, a real network or any Telegram credentials. */
public final class MobileCoordinationChecks {
    static final String ROOM="a".repeat(24), A="1".repeat(24), B="2".repeat(24), OFFLINE="3".repeat(24);
    static final String TICKET="5".repeat(24);
    private static void check(boolean ok,String message) {
        if (!ok) throw new AssertionError(message);
    }

    private static void packets() throws Exception {
        // Test vector generated from the desktop serializer and AesGcm with
        // synthetic alternating FB FF key bytes and nonce bytes 00 through 0B.
        String binding="eyJCb3QiOjEyMzQ1Njc4LCJVc2VybmFtZSI6ImV4YW1wbGVfYm90IiwiS2V5IjoiXHUwMDJCLy83Ly92L1x1MDAyQi8vNy8vdi9cdTAwMkIvLzcvL3YvXHUwMDJCLy83Ly92L1x1MDAyQi8vNy8vdi9cdTAwMkIvOD0iLCJOb25jZSI6ImFiYWJhYmFiYWJhYmFiYWJhYmFiYWJhYmFiYWJhYmFiIiwiQWNrIjoiY2RjZGNkY2RjZGNkY2RjZGNkY2RjZGNkY2RjZGNkY2QifQ";
        String vector="ORBIT1.AAECAwQFBgcICQoLRXQ6Yd34ceD6RkN6NbbvVulhp5YiQe36jGmMVmO19DmY3cBHrBYMYej51cYv3DBB08fdA1vDd6XA5Ecsg7YBGWrhtaHeydenGx93ASCKiABT2SjKvdsmYk/Q2pYcYB/tivAJIWvTPsdsDmObWpZUORV/rKOoTktxMktSc96o6ZWk2lxb";
        var first=Binding.read(binding);
        check(first!=null && first.encode("cd".repeat(16)).equals(binding),"noncanonical desktop binding");
        check(Binding.read(binding+"=")==null && Binding.read("not valid")==null,"accepted bad binding");
        var second=Binding.create(87654321,"other_bot");
        String ack=second.encode(first.nonce);
        check(Binding.read(ack).ack.equals(first.nonce),"binding echo");
        long now=1720000000;
        var msg=open(ROOM,B,A,second,first,first.bot,vector,now,41);
        check(msg!=null && msg.getString("Kind").equals("offer") && msg.getString("Data").equals("OG3.Abcdefghi")
                && msg.getString("Attempt").equals("61".repeat(16)),"desktop envelope");
        check(open(ROOM,B,A,second,first,first.bot,vector,now,42)==null,"replay");
        check(open(ROOM,B,A,second,first,first.bot,vector,now+181,0)==null,"expired");
        check(open(ROOM,B,A,second,first,first.bot,vector,now-31,0)==null,"future");
        check(open(ROOM,B,A,second,first,1,vector,now,0)==null,"wrong sender");
        check(open(ROOM,B,OFFLINE,second,first,first.bot,vector,now,0)==null,"wrong member");
        check(open(OFFLINE,B,A,second,first,first.bot,vector,now,0)==null,"wrong room");
        check(open(ROOM,B,A,second,first,first.bot,vector.substring(0,40)+"F"+vector.substring(41),now,0)==null,"changed tag");
        for (String kind:Arrays.asList("knock","offer","answer","compare")) {
            String data=kind.equals("knock")?"":kind.equals("compare")?"ABCD 1234 EFGH":
                    (kind.equals("offer")?"OG3.":"GA3.")+"z".repeat(27500);
            var wire=seal(ROOM,A,B,first,second,kind,run(),data,now,43);
            var back=open(ROOM,B,A,second,first,first.bot,wire,now,42);
            check(back!=null && data.equals(back.getString("Data")),"roundtrip "+kind);
        }
        check(NetworkSignal.read(NetworkSignal.resume(ROOM,A,"{}").wire()).run.equals(A),"resume envelope");
        check(NetworkSignal.read(NetworkSignal.resume(ROOM,run(),"{}").wire())==null,"invalid contact ID length");
    }

    private static JSONObject fields(Object... args) {
        try {
            var obj=new JSONObject();
            for(int i=0;i<args.length;i+=2) obj.put((String)args[i],args[i+1]);
            return obj;
        } catch (Exception e) { throw new AssertionError(e); }
    }

    static final class Fake extends MobileResume.Host {
        final MobileResume resume=new MobileResume(this);
        final ArrayDeque<Runnable> outbound;
        final List<String> actions=new ArrayList<>();
        final boolean bot;
        long time=1;
        Fake target;
        boolean allowed=true, online, vpn, mismatch;
        String verify="A1B2 3456 ABCD";
        JSONObject pending;
        Fake(String id,boolean tg,ArrayDeque<Runnable> queue) { super(ROOM,id); bot=tg; outbound=queue; }
        long clock() {return time;}
        boolean idle() {return true;}
        boolean canSend() {return bot;}
        JSONObject pending() {return pending;}
        JSONObject member(String id) {return fields("Approved",allowed,"Linked",online,"Allowed",vpn);}
        List<String> candidates() {return new ArrayList<>(Arrays.asList(OFFLINE,target.self));}
        boolean eligible(String id,boolean tg) {return allowed && !online && bot==tg && candidates().contains(id);}
        void mismatch(String id) {mismatch=true; allowed=false;}
        void transmit(String id,boolean tg,String kind,String run,String challenge,String data,Consumer<Boolean> done) {
            check(tg==bot,"channel");
            if (id.equals(OFFLINE)) {done.accept(bot); return;}
            check(id.equals(target.self),"unknown peer");
            outbound.add(()->{
                if (tg) target.resume.bot(self,kind,run,data);
                else target.resume.lan(self,fields("Room",ROOM,"From",self,"To",id,"Kind",kind,
                        "Run",run,"Challenge",challenge,"Data",data).toString());
                done.accept(true);
            });
        }
        void command(String action,String id,String ticket,String code,String session,Consumer<Boolean> done) {
            check(id.equals(target.self),"an offline peer occupied the only ticket");
            if (!ticket.isEmpty() && !action.equals("cancel")) check(resume.owns(ticket),"foreign command");
            actions.add(action);
            switch (action) {
                case "offer":
                case "answer":
                    check(pending==null && ticket.isEmpty(),"duplicate start");
                    pending=fields("Stage",action,"Code",action.equals("offer")?"OG3.abcdefghi":"GA3.abcdefgh",
                            "Ticket",TICKET,"Peer",id);
                    break;
                case "finish":
                    check(code.equals("GA3.abcdefgh"),"answer");
                    verify();
                    target.verify();
                    break;
                case "confirm":
                    check(session.equals("verify-session"),"confirm session");
                    pending=fields("Stage","allow","Session","allow-session","Ticket",TICKET,"Peer",id);
                    break;
                case "allow-chat":
                case "allow-vpn":
                    check(session.equals("allow-session"),"allow session");
                    check(!action.equals("allow-vpn") || vpn,"escalated rights");
                    pending=null;
                    online=true;
                    break;
                case "cancel":
                    check(ticket.equals(TICKET),"cancelled unrelated ticket");
                    pending=null;
                    break;
                default: throw new AssertionError(action);
            }
            done.accept(true);
        }
        void verify() {
            pending=fields("Stage","verify","Capable",true,"Session","verify-session","Verify",verify,
                    "Ticket",TICKET,"Peer",target.self);
        }
        void tick() {
            time+=250;
            resume.update();
        }
    }

    private static void pair(boolean bot,boolean differentCodes,boolean revoke) {
        var queue=new ArrayDeque<Runnable>();
        var a=new Fake(A,bot,queue);
        var b=new Fake(B,bot,queue);
        a.target=b;
        b.target=a;
        b.vpn=true;
        if (differentCodes) b.verify="BEEF DEAD BEEF";
        for (int tick=0;tick<150;tick++) {
            a.tick();
            b.tick();
            if (revoke && b.actions.contains("answer")) b.vpn=false;
            if (!queue.isEmpty()) queue.remove().run();
        }
        if (differentCodes) {
            check(a.mismatch || b.mismatch,"mismatch undetected");
            check(!a.online && !b.online && !a.actions.contains("confirm") && !b.actions.contains("confirm"),"mismatch auto-confirmed");
        } else {
            check(a.online && b.online,"did not connect "+bot+" "+a.actions+" "+b.actions);
            check(a.actions.equals(Arrays.asList("offer","finish","confirm","allow-chat")),"leader actions");
            check(b.actions.equals(Arrays.asList("answer","confirm",revoke?"allow-chat":"allow-vpn")),"follower rights");
            check(!a.resume.active() && !b.resume.active(),"linked ticket still reserved");
        }
    }

    private static void cancellation() {
        var queue=new ArrayDeque<Runnable>();
        var a=new Fake(A,false,queue);
        var b=new Fake(B,false,queue);
        a.target=b;
        b.target=a;
        a.pending=fields("Ticket","manual","Peer",B);
        a.tick();
        check(queue.isEmpty(),"probe during manual handshake");
        a.pending=null;
        a.tick();
        queue.remove().run();
        queue.remove().run();
        check(a.resume.owns(TICKET),"no ticket reservation after ready");
        a.resume.interrupt();
        check(a.resume.owns(TICKET),"cancel lost target before native response");
        a.tick();
        check(a.actions.equals(Arrays.asList("offer","cancel")),"manual interrupt");
        b.resume.lan(A,fields("Kind","offer","Room",ROOM,"From",A,"To",B,"Run",run(),"Challenge",run(),"Data","OG3.0123456").toString());
        check(b.actions.isEmpty(),"unsolicited offer");
    }
    public static void main(String[] args) throws Exception {
        packets();
        for (boolean telegram:new boolean[]{false,true}) {
            pair(telegram,false,false);
            pair(telegram,false,true);
            pair(telegram,true,false);
        }
        cancellation();
        System.out.println("Mobile coordination: .NET vectors, LAN and Telegram pair, consent, replay and interruption passed");
    }
}
