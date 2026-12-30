package dev.orbit.launcher.mobile;

import java.util.HashMap;
import java.util.HashSet;
import java.util.Map;
import java.util.function.BiConsumer;
import java.util.function.Function;
import java.util.function.Predicate;
import java.util.regex.Pattern;

/** One-to-one local chat choices, subordinate to the authenticated directory. */
final class ChatPeerIndex {
    private static final Pattern ID = Pattern.compile("[0-9a-fA-F]{24}");
    private static final Pattern CONTACT = Pattern.compile("[0-9A-F]{64}");
    private final String prefix, self;
    private final Predicate<String> approved;
    private final Function<String,String> directoryContact, directoryMember;
    private final Map<String,String> choices = new HashMap<>();

    ChatPeerIndex(String room, String self, Predicate<String> approved,
                  Function<String,String> directoryContact, Function<String,String> directoryMember) {
        this.prefix = room + "/" + self + "/";
        this.self = self;
        this.approved = approved;
        this.directoryContact = directoryContact;
        this.directoryMember = directoryMember;
    }

    // Only compare messages in the same authenticated one-to-one history.
    // LAN UUIDs use hyphens, while the room engine prefixes the direction.
    static String roomLineId(String uuid, boolean outgoing) {
        if (uuid == null || uuid.length() != 36) return "";
        String id = uuid.replace("-", "").toLowerCase(java.util.Locale.ROOT);
        if (id.length() != 32) return "";
        for (int i = 0; i < id.length(); i++) if (Character.digit(id.charAt(i), 16) < 0) return "";
        return (outgoing ? "out/" : "in/") + id;
    }

    static boolean contactId(String peer) { return peer != null && CONTACT.matcher(peer).matches(); }

    private boolean eligible(String member) {
        return member != null && ID.matcher(member).matches() && !self.equals(member) && approved.test(member);
    }

    private boolean available(String member, String contact) {
        return eligible(member) && contactId(contact) && directoryContact.apply(member).isEmpty() &&
                directoryMember.apply(contact).isEmpty();
    }

    boolean load(Map<String,?> saved) {
        choices.clear();
        var seen = new HashSet<String>();
        for (var entry : saved.entrySet()) {
            if (!entry.getKey().startsWith(prefix) || !(entry.getValue() instanceof String)) continue;
            String member = entry.getKey().substring(prefix.length());
            String contact = (String) entry.getValue();
            if (!available(member, contact)) continue;
            // If two stored choices disagree, neither wins by map iteration order.
            if (seen.add(contact)) choices.put(member, contact);
            else choices.values().remove(contact);
        }
        return choices.size() != saved.size();
    }

    void write(BiConsumer<String,String> save) {
        choices.forEach((member, contact) -> save.accept(prefix + member, contact));
    }

    void clear() { choices.clear(); }
    boolean prune() { return choices.keySet().removeIf(member -> !eligible(member)); }
    boolean forget(String member) { return choices.remove(member) != null; }
    boolean confirmed(String member, String contact) {
        return choices.entrySet().removeIf(e -> member.equals(e.getKey()) || contact.equals(e.getValue()));
    }

    String contact(String member) {
        if (!eligible(member)) return "";
        String verified = directoryContact.apply(member);
        if (!verified.isEmpty()) return contactId(verified) ? verified : "";
        String choice = choices.get(member);
        return choice != null && directoryMember.apply(choice).isEmpty() ? choice : "";
    }

    String member(String contact) {
        if (!contactId(contact)) return "";
        String verified = directoryMember.apply(contact);
        if (!verified.isEmpty()) return eligible(verified) ? verified : "";
        for (var entry : choices.entrySet())
            if (contact.equals(entry.getValue()) && eligible(entry.getKey()) &&
                    directoryContact.apply(entry.getKey()).isEmpty()) return entry.getKey();
        return "";
    }

    boolean manual(String member, String contact) {
        return available(member, contact) && contact.equals(choices.get(member));
    }

    boolean link(String member, String ticket, String activeTicket, String contact, Predicate<String> saved) {
        if (ticket == null || !ID.matcher(ticket).matches() || !ticket.equals(activeTicket) ||
                !available(member, contact) || choices.containsValue(contact)) return false;
        // A deleted address-book entry can be replaced by a fresh confirmation.
        // A blocked entry still exists and must remain reserved until unlinked.
        String old = choices.get(member);
        if (old != null && saved.test(old)) return false;
        choices.put(member, contact);
        return true;
    }

    boolean unlink(String member, String contact) {
        return manual(member, contact) && choices.remove(member, contact);
    }
}
