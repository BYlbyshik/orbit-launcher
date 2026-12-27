package dev.orbit.launcher.mobile;

import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Objects;

/** UI-thread state for the one visible group. Only the authenticated peer
 * itself can report attendance. No invite or proposal counts as a join. */
final class MobileGroupRoster {
    static final class Round {
        final List<String> peers;
        private final HashMap<String,String> responses=new HashMap<>();
        Round(List<String> peers) { this.peers=peers; }
    }

    private String room, local;
    private List<String> peers=Collections.emptyList(), attending=Collections.emptyList();
    private long due;
    private volatile Round pending;

    void clear() {
        pending=null;
        due=0;
        room=local=null;
        peers=attending=Collections.emptyList();
    }

    boolean current(Round round) { return pending!=null && pending==round; }
    List<String> members() { return attending; }

    Round start(String room,String local,List<String> allowed,long now) {
        if (!room.equals(this.room) || !Objects.equals(local,this.local) || !allowed.equals(peers)) {
            clear();
            this.room=room;
            this.local=local;
            peers=new ArrayList<>(allowed);
        }
        if (pending!=null || peers.isEmpty() || now<due) return null;
        pending=new Round(peers);
        return pending;
    }

    boolean receive(Round round,String peer,String session,long now) {
        if (!current(round) || !round.peers.contains(peer) || round.responses.containsKey(peer)) return false;
        round.responses.put(peer,session);
        if (round.responses.size()!=peers.size()) return false;
        pending=null;
        // Never combine callers from two split sessions. Prefer our own
        // session, otherwise the largest one with the desktop tie-break.
        var counts=new HashMap<String,Integer>();
        String chosen=local;
        int best=0;
        if (local==null) for (String id:round.responses.values()) {
            if (id==null) continue;
            int votes=counts.merge(id,1,Integer::sum);
            if (votes>best || votes==best && id.compareTo(chosen)<0) {
                chosen=id;
                best=votes;
            }
        }
        var result=new ArrayList<String>();
        if (chosen!=null) for (String id:peers) if (chosen.equals(round.responses.get(id))) result.add(id);
        attending=result;
        due=now+(chosen==null ? 12000 : 5500);
        return true;
    }
}
