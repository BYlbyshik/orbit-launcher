package dev.orbit.launcher.mobile;

import java.util.Arrays;
import java.util.Collections;

public final class MobileCallRosterChecks {
    private static void check(boolean value, String test) {
        if (!value) throw new AssertionError(test);
    }

    public static void main(String[] args) {
        var roster=new MobileGroupRoster();
        var allowed=Arrays.asList("A","B","C","D");
        var round=roster.start("first",null,allowed,100);
        check(round!=null && roster.start("first",null,allowed,200)==null,"overlapping rounds");
        check(!roster.receive(round,"stranger","1",201),"non-member reply");
        check(!roster.receive(round,"D","2",202),"early result");
        check(!roster.receive(round,"D","1",203),"duplicate reply");
        check(!roster.receive(round,"B","2",204),"duplicate counted");
        check(!roster.receive(round,"A","1",205),"foreign reply counted");
        check(roster.receive(round,"C",null,206),"batch incomplete");
        check(roster.members().equals(Arrays.asList("B","D")),"split call or unreachable member");
        check(roster.start("first",null,allowed,5500)==null,"active cadence");
        round=roster.start("first","1",allowed,5501);
        check(round!=null && roster.members().isEmpty(),"own session must take precedence");
        for (String id:allowed) roster.receive(round,id,id.equals("A")?"1":"2",5502);
        check(roster.members().equals(Collections.singletonList("A")),"mixed calls");
        round=roster.start("first",null,allowed,5503);
        for (String id:allowed) roster.receive(round,id,id.equals("A")||id.equals("C")?"2":"1",5504);
        check(roster.members().equals(Arrays.asList("B","D")),"desktop tie break");
        var old=roster.start("first",null,allowed,12000);
        round=roster.start("second",null,allowed,12001);
        check(round!=null && !roster.current(old) && !roster.receive(old,"A","1",12002),"previous room");
        for (String id:allowed) roster.receive(round,id,null,12003);
        check(roster.members().isEmpty() && roster.start("second",null,allowed,22000)==null,"idle cadence");
        round=roster.start("second",null,allowed,25000);
        check(round!=null,"idle poll never resumed");
        roster.clear();
        check(!roster.current(round) && !roster.receive(round,"A","2",25001),"hidden chat accepted result");
        System.out.println("Mobile group call roster: attendance, split calls, polling, stale and duplicate replies passed");
    }
}
