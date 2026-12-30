package dev.orbit.launcher.mobile;

import java.util.HashMap;
import java.util.HashSet;
import java.util.Map;
import java.util.Set;

final class ChatPeerIndexChecks {
    private static void check(boolean ok, String detail) {
        if (!ok) throw new AssertionError(detail);
    }

    public static void main(String[] args) {
        String room = "0".repeat(24), self = "1".repeat(24);
        String a = "a".repeat(24), b = "b".repeat(24), token = "2".repeat(24);
        String x = "D".repeat(64), y = "E".repeat(64);
        var roster = new HashSet<>(Set.of(a, b, self));
        var verified = new HashMap<String,String>();
        var index = new ChatPeerIndex(room, self, roster::contains,
                id -> verified.getOrDefault(id, ""),
                contact -> verified.entrySet().stream().filter(e -> contact.equals(e.getValue()))
                        .map(Map.Entry::getKey).findFirst().orElse(""));
        var savedContacts = Set.of(x,y);
        check(!index.link(self, token, token, x, savedContacts::contains) &&
                !index.link("3".repeat(24), token, token, x, savedContacts::contains),
                "exclude self and unapproved peers");
        check(!index.link(a, token, "", x, savedContacts::contains) &&
                !index.link(a, token, "4".repeat(24), x, savedContacts::contains) &&
                !index.link(a, "", "", x, savedContacts::contains), "require a current ticket");
        check(!index.link(a, token, token, "Alice", savedContacts::contains) &&
                !index.link(a, token, token, "192.168.0.2", savedContacts::contains),
                "names and addresses are not identities");
        check(index.link(a, token, token, x, savedContacts::contains) && index.manual(a, x), "explicit choice");
        check(index.member(x).equals(a) && index.contact(a).equals(x), "both directions");
        check(!index.link(a, token, token, y, savedContacts::contains) &&
                !index.link(b, token, token, x, savedContacts::contains),
                "never silently reassign a contact or a member");
        var saved = new HashMap<String,String>();
        index.write(saved::put);
        String prefix = room + "/" + self + "/";
        check(saved.equals(Map.of(prefix + a, x)), "scope by room and local identity");
        index.clear();
        check(!index.load(saved) && index.manual(a, x), "restore choice after reopening");
        check(index.load(Map.of(b + "/" + self + "/" + a, x, room + "/" + b + "/" + a, x)) &&
                index.contact(a).isEmpty(), "ignore a different room or local identity");
        check(index.load(Map.of(prefix + a, x, prefix + b, x)) && index.member(x).isEmpty(),
                "ambiguous stored links fail closed");
        check(index.load(Map.of(prefix + a, 17, prefix + b, "alias")) && index.contact(b).isEmpty(),
                "ignore damaged entries");
        index.load(saved);
        check(index.link(a, token, token, y, y::equals) && index.member(x).isEmpty(),
                "allow explicit replacement after contact deletion");
        index.load(saved);
        check(!index.unlink(a, y) && index.unlink(a, x) && index.member(x).isEmpty(),
                "unlink must match the displayed pair");
        check(index.link(a, token, token, x, savedContacts::contains) &&
                index.link(b, token, token, y, savedContacts::contains), "two distinct choices");
        verified.put(a, y);
        check(index.contact(a).equals(y) && index.member(y).equals(a) && index.contact(b).isEmpty() &&
                index.member(x).isEmpty(), "directory takes precedence on both sides");
        check(index.confirmed(a, y) && !index.unlink(a, y) && !index.link(a, token, token, x, savedContacts::contains) &&
                !index.link(b, token, token, y, savedContacts::contains), "manual edits cannot override the directory");
        var after = new HashMap<String,String>();
        index.write(after::put);
        check(after.isEmpty(), "no directory data copied to manual preferences");
        check(index.load(saved) && !index.manual(a, x), "stale choices cannot override a restored directory");
        verified.clear();
        check(index.member(x).isEmpty() && index.contact(b).isEmpty(), "overridden choices stay removed");
        index.load(saved);
        roster.remove(a);
        check(index.member(x).isEmpty() && index.contact(a).isEmpty() && index.prune(), "revocation");
        roster.add(a);
        check(index.contact(a).isEmpty(), "approval does not reinstate a revoked choice");
        index.load(saved);
        check(index.forget(a) && index.member(x).isEmpty(), "forget member");
        String uuid = "ED73695E-5432-4821-BDEA-965043BBDA93";
        String same = ChatPeerIndex.roomLineId(uuid, false);
        check(same.equals("in/ed73695e54324821bdea965043bbda93"), "same GUID across transports");
        check(!same.equals(ChatPeerIndex.roomLineId(uuid, true)), "do not collapse opposite directions");
        check(!same.equals(ChatPeerIndex.roomLineId(uuid.substring(0,35) + "0", false)), "distinct messages");
        check(ChatPeerIndex.roomLineId("", false).isEmpty(), "ignore missing transport IDs");
        System.out.println("Chat peer identity checks passed.");
    }
}
