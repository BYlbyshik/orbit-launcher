package dev.orbit.launcher.mobile;

import org.json.JSONObject;

import java.nio.charset.StandardCharsets;
import java.util.Base64;
import java.util.UUID;
import java.util.regex.Pattern;

/** Envelope matching Windows RoomSignal. Only verified channels supply peer identity. */
final class NetworkSignal {
    private static final Pattern ALPHABET = Pattern.compile("[a-zA-Z0-9_-]+");
    private static final Pattern ROOM = Pattern.compile("[a-fA-F0-9]{24}");
    private static final Pattern RUN = Pattern.compile("[a-fA-F0-9]{32}");
    static final NetworkSignal QUERY = new NetworkSignal("query","","",false,"","");
    final String type, room, name, run, code;
    final boolean internet;

    private NetworkSignal(String type, String room, String name, boolean internet, String run, String code) {
        this.type=type;
        this.room=room;
        this.name=name;
        this.internet=internet;
        this.run=run;
        this.code=code;
    }

    static NetworkSignal show(String room,String name,boolean internet) {
        return new NetworkSignal("show",room,name,internet,"","");
    }
    static NetworkSignal resume(String room,String member,String payload) {
        return new NetworkSignal("resume",room,"",false,member,payload);
    }
    NetworkSignal withdraw() { return new NetworkSignal("withdraw",room,"",false,"",""); }
    NetworkSignal ask() { return new NetworkSignal("ask",room,name,internet,UUID.randomUUID().toString().replace("-",""),""); }
    NetworkSignal reply(String verb,String value) { return new NetworkSignal(verb,room,name,internet,run,value); }
    boolean sameRoom(NetworkSignal other) {
        return other!=null && room.equals(other.room) && name.equals(other.name) && internet==other.internet;
    }
    boolean matches(NetworkSignal other) { return sameRoom(other) && run.equals(other.run); }

    String wire() {
        try {
            JSONObject data = new JSONObject().put("Type",type).put("Room",room).put("Name",name)
                .put("Internet",internet).put("Run",run).put("Code",code);
            return Base64.getUrlEncoder().withoutPadding().encodeToString(data.toString().getBytes(StandardCharsets.UTF_8));
        } catch (Exception e) { return ""; }
    }

    static boolean validWire(String wire) {
        return wire!=null && wire.length()<=43000 && ALPHABET.matcher(wire).matches();
    }
    private static JSONObject decode(String data) throws Exception {
        byte[] raw=Base64.getUrlDecoder().decode(data);
        return new JSONObject(new String(raw, StandardCharsets.UTF_8));
    }
    static NetworkSignal read(String data) {
        if(!validWire(data)) return null;
        try {
            JSONObject json=decode(data);
            for(String key:new String[]{"Type","Room","Name","Run","Code"})
                if(!(json.opt(key) instanceof String)) return null;
            if(!(json.opt("Internet") instanceof Boolean)) return null;
            String type=json.getString("Type"),room=json.getString("Room"),name=json.getString("Name"),
                run=json.getString("Run"),code=json.getString("Code");
            boolean internet=json.getBoolean("Internet");
            if(type.equals("query")) return room.isEmpty() && name.isEmpty() && !internet && run.isEmpty() && code.isEmpty() ? QUERY : null;
            if(!ROOM.matcher(room).matches()) return null;
            NetworkSignal msg=new NetworkSignal(type,room,name,internet,run,code);
            if(type.equals("resume")) return name.isEmpty() && !internet && ROOM.matcher(run).matches() &&
                !code.isEmpty() && code.length()<=30000 ? msg : null;
            if(type.equals("withdraw")) return name.isEmpty() && !internet && run.isEmpty() && code.isEmpty() ? msg : null;
            if(name.isEmpty() || name.length()>60 || !name.equals(name.trim())
                || name.codePoints().anyMatch(c->Character.isISOControl(c)||Character.getType(c)==Character.FORMAT)) return null;
            if(type.equals("show")) return run.isEmpty() && code.isEmpty() ? msg : null;
            if(!RUN.matcher(run).matches()) return null;
            if(type.equals("ask") || type.equals("decline")) return code.isEmpty()?msg:null;
            if(!(type.equals("offer") || type.equals("reply")) || code.length()>28000 ||
                !code.startsWith(type.equals("offer")?"OG3.":"GA3.") || !validWire(code.substring(4))) return null;
            // Do not hand a card for another network or discovery mode to the native engine.
            JSONObject card=decode(code.substring(4));
            if(card.has("Extended") && !(card.opt("Extended") instanceof Boolean)) return null;
            return room.equals(card.opt("Room")) && name.equals(card.opt("Name")) &&
                internet==card.optBoolean("Extended",false) ? msg : null;
        } catch (Exception invalid) { return null; }
    }
}
