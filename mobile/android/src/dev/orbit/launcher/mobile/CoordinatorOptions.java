package dev.orbit.launcher.mobile;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.IOException;

/** Publish endpoint and room consent together, including across a server change. */
final class CoordinatorOptions {
    static final CoordinatorOptions OFF = new CoordinatorOptions("", "", false);
    final String server, saved;
    final boolean networks;

    private CoordinatorOptions(String server, String saved, boolean networks) {
        this.server = server;
        this.saved = saved;
        this.networks = networks;
    }

    static CoordinatorOptions read(JSONObject profile) throws JSONException, IOException {
        String origin = profile.getString("Server");
        String remembered = origin.isEmpty() ? profile.optString("SavedServer") : origin;
        if (!remembered.isEmpty()) remembered = InternetContact.origin(remembered);
        // A 3.0.22 server belongs to contacts only. Never infer consent from its presence.
        return new CoordinatorOptions(origin.isEmpty() ? "" : remembered, remembered,
                Boolean.TRUE.equals(profile.opt("Networks")));
    }

    CoordinatorOptions change(String requested, boolean restore) throws IOException {
        String origin = requested.isEmpty() ? "" : InternetContact.origin(requested);
        return new CoordinatorOptions(origin, origin.isEmpty() ? saved : origin, restore);
    }

    void write(JSONObject profile) throws JSONException {
        profile.put("Server", server).put("SavedServer", saved).put("Networks", networks);
    }

    String networkServer() { return networks ? server : ""; }
}
