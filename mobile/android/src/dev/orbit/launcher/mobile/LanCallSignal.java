package dev.orbit.launcher.mobile;

import org.json.JSONObject;

final class LanCallSignal {
    static final int INVITE = 0, ACCEPT = 1, OFFER = 2, ANSWER = 3, END = 4, JOIN = 5, READY = 6;
    static final int REPAIR_REQUEST = 10, REPAIR_OFFER = 11, REPAIR_ANSWER = 12, DIRECT_REJOIN = 13;
    static final int SDP_LIMIT = 24 * 1024;
    final String peer, address, session, group, member, target, description;
    final int action, revision;
    final boolean screenAudio;

    private LanCallSignal(String peer, String address, String session, String group, String member, String target,
                          String description, int action, int revision, boolean screenAudio) {
        this.peer = peer;
        this.address = address;
        this.session = session;
        this.group = group;
        this.member = member;
        this.target = target;
        this.description = description;
        this.action = action;
        this.revision = revision;
        this.screenAudio = screenAudio;
    }

    static LanCallSignal receive(String peer, String address, JSONObject packet) {
        if (!LanContact.privateAddress(address)) return null;
        String session = LanMessenger.uuid(packet.optString("CallId"));
        String group = LanMessenger.uuid(packet.optString("GroupId"));
        String member = LanMessenger.uuid(packet.optString("CallMember"));
        String target = LanMessenger.uuid(packet.optString("CallTarget"));
        int action = packet.optInt("CallAction", -1);
        if ((group == null && !packet.isNull("GroupId")) || (member == null && !packet.isNull("CallMember")) ||
                (target == null && !packet.isNull("CallTarget")) || !validMembers(action, session, group, member, target))
            return null;
        int revision = packet.optInt("CallRevision", 0);
        String description = packet.isNull("Text") ? null : packet.optString("Text");
        return session != null && valid(action, description, revision, group)
                ? new LanCallSignal(peer, address, session, group, member, target, description, action, revision,
                        packet.optBoolean("CallScreenAudio"))
                : null;
    }

    static boolean validMembers(int action, String session, String group, String member, String target) {
        if (action == DIRECT_REJOIN) return group == null && target == null && member != null && !member.equals(session);
        return group == null ? member == null && target == null : member != null || target == null;
    }

    static boolean valid(int action, String sdp, int revision, String group) {
        switch (action) {
            case REPAIR_REQUEST: return revision >= 0 && sdp == null;
            case REPAIR_OFFER:
            case REPAIR_ANSWER: return revision > 0 && sdp(sdp);
            case OFFER:
            case ANSWER: return revision == 0 && sdp(sdp);
            case INVITE:
            case END: return revision == 0 && sdp == null;
            case ACCEPT:
            case DIRECT_REJOIN: return group == null && revision == 0 && sdp == null;
            case JOIN:
            case READY: return group != null && revision == 0 && sdp == null;
            default: return false;
        }
    }

    static boolean sdp(String sdp) {
        return sdp != null && sdp.length() >= 100 && sdp.length() <= SDP_LIMIT && sdp.startsWith("v=0\r\n") &&
                sdp.indexOf('\0') < 0 && sdp.contains("\r\na=fingerprint:");
    }
}
