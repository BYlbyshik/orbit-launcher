package dev.orbit.launcher.mobile;

import android.content.Context;
import android.content.SharedPreferences;

/**
 * Main-looper chat identities for one selected network. A directory contact
 * comes from an authenticated LAN exchange. A user's explicit choice only
 * groups chats on this device and must never authorize discovery or resume.
 */
final class ChatPeerLinks {
    private final MobileCoordination owner;
    private final SharedPreferences preferences;
    private final ChatPeerIndex index;

    ChatPeerLinks(MobileCoordination owner, String profile) {
        this.owner = owner;
        preferences = owner.host.context().getSharedPreferences("orbit-chat-links-v1-" + profile, Context.MODE_PRIVATE);
        index = new ChatPeerIndex(owner.room, owner.self, id -> owner.member(id) != null,
                owner::directoryContact, owner::directoryMember);
    }

    private static ChatPeerLinks current(String profile) {
        var network = NetworkSession.current();
        if (network == null || profile == null || !profile.equals(network.profileId()) || network.coordination == null)
            return null;
        return network.coordination.chatLinks();
    }

    void load() {
        if (index.load(preferences.getAll())) save();
    }

    private void save() {
        var edit = preferences.edit().clear();
        index.write(edit::putString);
        edit.apply();
    }

    void clear() {
        index.clear();
        preferences.edit().clear().apply();
    }

    void prune() { if (index.prune()) save(); }
    void forget(String member) { if (index.forget(member)) save(); }
    void confirmed(String member, String contact) {
        if (index.confirmed(member, contact)) save();
    }

    boolean unassigned(String member, String contact) {
        return index.contact(member).isEmpty() && index.member(contact).isEmpty();
    }

    static boolean canRoute(String profile, String member, String contact) {
        var links = current(profile);
        return links != null && !contact.isEmpty() && contact.equals(links.index.contact(member)) &&
                links.owner.chatRoute(member, contact);
    }

    // Choosing an alternate recipient automatically requires a fresh proof on
    // this particular edge. Grouping two histories manually is insufficient.
    static boolean sameCaller(String profile, String member, String contact) {
        var links = current(profile);
        return links != null && !contact.isEmpty() && contact.equals(links.index.contact(member))
                && links.owner.signedCallRoute(member, contact);
    }

    static String lanId(String profile, String member) { return lanId(null, profile, member); }

    private static LanContact saved(LanMessenger lan, String profile, String member) {
        var links = current(profile);
        return links == null ? null : NetworkDiscovery.savedContact(lan, links.index.contact(member));
    }

    // A linked chat must not reappear as an independent, writable network
    // chat when its LAN contact has been blocked. Resolve identity separately.
    static String lanId(LanMessenger lan, String profile, String member) {
        var contact = saved(lan, profile, member);
        return contact == null ? "" : contact.id;
    }

    static boolean blocked(LanMessenger lan, String profile, String member) {
        var contact = saved(lan, profile, member);
        return contact != null && contact.blocked;
    }

    static String networkId(String profile, String contact) { return networkId(null, profile, contact); }

    static String networkId(LanMessenger lan, String profile, String contact) {
        var links = current(profile);
        if (links == null || NetworkDiscovery.savedContact(lan, contact) == null) return "";
        return links.index.member(contact);
    }

    static boolean manual(String profile, String member, String contact) {
        var links = current(profile);
        return links != null && links.index.manual(member, contact);
    }

    // Called only after the user compares and confirms both identities. A
    // reconnect or profile switch while the dialog is open invalidates it.
    static boolean link(LanMessenger lan, String profile, String member, String ticket, String contact) {
        var links = current(profile);
        if (links == null || !NetworkDiscovery.knownContact(lan, contact)) return false;
        var row = links.owner.member(member);
        if (row == null || !row.optBoolean("Linked") || !links.index.link(member, ticket, row.optString("Ticket"),
                contact, prior -> NetworkDiscovery.savedContact(lan, prior) != null)) return false;
        links.save();
        OrbitChatPeers.changed();
        return true;
    }

    static boolean unlink(String profile, String member, String contact) {
        var links = current(profile);
        if (links == null || !links.index.unlink(member, contact)) return false;
        links.save();
        OrbitChatPeers.changed();
        return true;
    }
}
