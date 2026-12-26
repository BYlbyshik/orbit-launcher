package dev.orbit.launcher.mobile;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

final class LanGroup {
    static final String PREFIX = "group:";
    static final int CAPACITY = 8;
    static final int INVITED = 0, JOINED = 1, LEFT = 2;

    final String id, name, owner;
    final List<String> members;
    final int state;

    LanGroup(String id, String name, String owner, List<String> members, int state) {
        this.id = id;
        this.name = name;
        this.owner = owner;
        this.members = Collections.unmodifiableList(new ArrayList<>(members));
        this.state = state;
    }

    String conversation() { return PREFIX + id.replace("-", ""); }
}
