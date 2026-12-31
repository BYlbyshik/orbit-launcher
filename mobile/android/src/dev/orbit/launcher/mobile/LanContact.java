package dev.orbit.launcher.mobile;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.IOException;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Base64;
import java.util.List;
import java.util.Locale;

final class LanContact {
    private static final String PREFIX = "orbit-chat1:";
    static final int ROUTE_LIMIT = 8;
    final String id, name, alias, internetServer, internetKey;
    final long revision;
    final boolean blocked;
    final List<Route> routes;

    static final class Route {
        final String address;
        final int port;
        Route(String address, int port) { this.address = address; this.port = port; }
        @Override public boolean equals(Object other) {
            return other instanceof Route && ((Route) other).port == port && ((Route) other).address.equals(address);
        }
        @Override public int hashCode() { return 31 * address.hashCode() + port; }
    }

    LanContact(String id, String name, List<Route> routes, String alias, long revision, boolean blocked) {
        this(id, name, routes, alias, revision, blocked, "", "");
    }

    LanContact(String id, String name, List<Route> routes, String alias, long revision, boolean blocked,
               String internetServer, String internetKey) {
        this.id = id;
        this.internetServer = internetServer;
        this.internetKey = internetKey;
        this.name = name;
        this.routes = new ArrayList<>(routes);
        this.alias = alias;
        this.revision = revision;
        this.blocked = blocked;
    }

    String displayName() { return alias == null || alias.isEmpty() ? name : alias; }

    LanContact refreshed(String value, long next, Route learned) {
        List<Route> addresses = routes;
        if (learned != null && (routes.isEmpty() || !routes.get(0).equals(learned))) {
            addresses = new ArrayList<>(routes);
            addresses.remove(learned);
            addresses.add(0, learned);
            if (addresses.size() > ROUTE_LIMIT) addresses.remove(ROUTE_LIMIT);
        }
        if (next <= revision || !validName(value)) { value = name; next = revision; }
        if (next == revision && addresses == routes) return this;
        return new LanContact(id, value.trim(), addresses, alias, next, blocked, internetServer, internetKey);
    }

    static boolean validId(String value) { return value != null && value.matches("[0-9a-fA-F]{64}"); }

    static boolean validName(String value) {
        return value != null && !value.trim().isEmpty() && value.length() <= 48 &&
                value.chars().noneMatch(Character::isISOControl);
    }

    static LanContact fromCode(String code) throws Exception {
        code = code.trim();
        if (code.length() > 4096 || !code.startsWith(PREFIX)) throw new IOException("Нужен код контакта Orbit.");
        var json = new JSONObject(new String(Base64.getDecoder().decode(code.substring(PREFIX.length())),
                StandardCharsets.UTF_8));
        String id = json.getString("Id");
        String name = json.getString("Name");
        var routes = readRoutes(json.getJSONArray("Routes"));
        if (!validId(id) || !validName(name) || routes.isEmpty()) throw new IOException("Некорректный код контакта.");
        return new LanContact(id.toUpperCase(Locale.ROOT), name.trim(), routes, null, 0, false);
    }

    String code() throws Exception {
        var exported = new JSONObject().put("Id", id).put("Name", name).put("Routes", writeRoutes(routes));
        return PREFIX + Base64.getEncoder().encodeToString(exported.toString().getBytes(StandardCharsets.UTF_8));
    }

    static JSONArray writeRoutes(List<Route> routes) throws Exception {
        var json = new JSONArray();
        for (var route : routes) json.put(new JSONObject().put("Address", route.address).put("Port", route.port));
        return json;
    }

    static List<Route> readRoutes(JSONArray json) throws Exception {
        if (json.length() > ROUTE_LIMIT) throw new IOException("Слишком много адресов контакта.");
        var routes = new ArrayList<Route>();
        for (int i = 0; i < json.length(); i++) {
            var entry = json.getJSONObject(i);
            String address = entry.getString("Address");
            int port = entry.getInt("Port");
            if (!privateAddress(address) || port < 1024 || port > 65535) continue;
            var route = new Route(address, port);
            if (!routes.contains(route)) routes.add(route);
        }
        return routes;
    }

    static boolean privateAddress(String text) {
        if (text == null || !text.matches("(?:[0-9]{1,3}\\.){3}[0-9]{1,3}")) return false;
        int[] parts = java.util.Arrays.stream(text.split("\\.")).mapToInt(Integer::parseInt).toArray();
        for (int part : parts) if (part > 255) return false;
        return parts[0] == 10 || parts[0] == 172 && parts[1] >= 16 && parts[1] <= 31 ||
                parts[0] == 192 && parts[1] == 168 || parts[0] == 169 && parts[1] == 254 ||
                parts[0] == 100 && parts[1] >= 64 && parts[1] <= 127;
    }

    static boolean privateAddress(InetAddress address) {
        return address instanceof Inet4Address && privateAddress(address.getHostAddress());
    }
}
