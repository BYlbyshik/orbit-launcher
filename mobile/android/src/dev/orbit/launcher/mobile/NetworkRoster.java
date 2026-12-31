package dev.orbit.launcher.mobile;

import java.util.Collection;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;

/** UI projection only. Never feed an indirect peer into chats, recovery or the VPN route list. */
final class NetworkRoster<T> {
    enum Kind { MEMBER, FORGOTTEN, OFFER, HINT, DIRECTORY }
    enum Request { NONE, ASK, ACCEPT, WAIT, ACCEPTED, DECLINED, EXPIRED }

    static final class Entry<T> {
        final Kind kind;
        final String name;
        final T value;
        Entry(Kind kind, String name, T value) {
            this.kind = kind;
            this.name = name;
            this.value = value;
        }
    }

    private final String self;
    private final Map<String, Entry<T>> rows = new LinkedHashMap<>();
    private final Map<String, Integer> names = new HashMap<>();

    NetworkRoster(String self) { this.self = self; }

    // Call in precedence order. A forwarded request replaces the generic hint
    // for that peer. The administrator's opaque handles are a separate namespace.
    void add(Kind kind, String id, String name, T value) {
        if (id.isEmpty() || (kind != Kind.DIRECTORY && id.equals(self))) return;
        String key = (kind == Kind.DIRECTORY ? "directory/" : "member/") + id;
        if (rows.containsKey(key)) return;
        name = name.trim();
        rows.put(key, new Entry<>(kind, name, value));
        if (!name.isEmpty()) names.merge(name.toLowerCase(Locale.ROOT), 1, Integer::sum);
    }

    boolean repeated(String name) { return names.getOrDefault(name.trim().toLowerCase(Locale.ROOT), 0) > 1; }
    Collection<Entry<T>> entries() { return rows.values(); }

    static Request introduction(boolean online, boolean supported, String ticket, String run,
                                boolean incoming, boolean outgoing) {
        if (!online || ticket.isEmpty()) return Request.NONE;
        if (incoming || outgoing) {
            if (run.isEmpty() || incoming == outgoing) return Request.NONE;
            return incoming ? Request.ACCEPT : Request.WAIT;
        }
        return supported && run.isEmpty() ? Request.ASK : Request.NONE;
    }

    static Request vpn(boolean approved, boolean linked, String ticket, boolean supported,
                       String incoming, boolean outgoing, String reply) {
        if (!approved || !linked || ticket.isEmpty()) return Request.NONE;
        if (!incoming.isEmpty()) return Request.ACCEPT;
        if (outgoing) return Request.WAIT;
        if ("accepted".equals(reply)) return Request.ACCEPTED;
        if ("declined".equals(reply)) return Request.DECLINED;
        if ("expired".equals(reply)) return Request.EXPIRED;
        return supported ? Request.ASK : Request.NONE;
    }
}
