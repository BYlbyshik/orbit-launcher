package dev.orbit.launcher.mobile;

import android.webkit.WebResourceResponse;

import java.io.ByteArrayInputStream;
import java.util.HashMap;
import java.util.Collections;
import java.util.function.Supplier;

final class ProjectionFrames {
    static WebResourceResponse read(Supplier<ScreenProjectionService.Share> source, String after) {
        var projection = source.get();
        if (projection == null || !projection.open()) return blocked();
        var image = projection.next(sequence(after));
        if (source.get() != projection || !projection.open()) return blocked();
        var headers = new HashMap<String, String>();
        headers.put("Cache-Control", "no-store");
        if (image == null) {
            // A static screen is healthy. Only a new surface without an image needs a timeout.
            if (projection.needsFrame()) headers.put("X-Orbit-Waiting", "1");
            return new WebResourceResponse("image/jpeg", null, 204, "No Content", headers, new ByteArrayInputStream(new byte[0]));
        }
        headers.put("X-Orbit-Frame", Long.toString(image.number));
        return new WebResourceResponse("image/jpeg", null, 200, "OK", headers, new ByteArrayInputStream(image.jpeg));
    }

    static WebResourceResponse readAudio(Supplier<ScreenProjectionService.Share> source, String after) {
        var projection = source.get();
        if (projection == null || !projection.open() || !projection.withAudio) return blocked();
        var audio = projection.audio;
        var packet = audio == null ? null : audio.next(sequence(after));
        if (source.get() != projection || !projection.open()) return blocked();
        var headers = new HashMap<String, String>();
        headers.put("Cache-Control", "no-store");
        if (audio != null && !audio.available())
            return new WebResourceResponse("text/plain", "UTF-8", 503, "Audio unavailable", headers,
                    new ByteArrayInputStream(new byte[0]));
        if (packet == null)
            return new WebResourceResponse("application/octet-stream", null, 204, "No Content", headers,
                    new ByteArrayInputStream(new byte[0]));
        headers.put("X-Orbit-Audio", Long.toString(packet.number));
        return new WebResourceResponse("application/octet-stream", null, 200, "OK", headers,
                new ByteArrayInputStream(packet.pcm));
    }

    private static long sequence(String after) {
        try { return after == null ? 0 : Math.max(0, Long.parseLong(after)); }
        catch (NumberFormatException ignored) { return 0; }
    }

    private static WebResourceResponse blocked() {
        return new WebResourceResponse("text/plain", "UTF-8", 403, "Blocked", Collections.emptyMap(), new ByteArrayInputStream(new byte[0]));
    }

    private ProjectionFrames() { }
}
