"""Opt-in, local-only evidence for transport_web.py. No raw state or browser logs."""
from datetime import datetime, timezone
from math import isfinite
import json
import re
import time


def now():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds")


def elapsed(start):
    return round((time.monotonic() - start) * 1000, 2)


def text_metrics(peer):
    state = peer.api("state")
    row = state["Rows"][0]
    counters = {field: value for field in ("Ack", "Sent", "Received", "Expired", "ConnectMS", "ManualWaitMS")
                if type(value := row.get(field)) in (int, float) and isfinite(value) and value >= 0}
    samples = []
    for msg in state.get("Chat") or []:
        if msg.get("From") != state.get("Device"):
            continue
        match = re.fullmatch(r"✓ ([0-9]{1,6}\.[0-9]) мс", msg.get("State", ""))
        if match:
            samples.append(float(match[1]))
    counters["ack_rtt_ms"] = {
        "n": len(samples),
        "min": min(samples, default=None), "max": max(samples, default=None),
        "mean": round(sum(samples) / len(samples), 3) if samples else None,
    }
    counters["transport_ice_pair"] = counters["transport_gather_ms"] = None
    return counters


# This probe runs only on the synthetic peers of the test, before the document
# creates its separate media connection. Expose a numeric snapshot and candidate
# types. Never export the WebRTC report, SDP, track labels or the selected IP.
PROBE = """
(() => {
    let current;
    const Original = window.RTCPeerConnection;
    window.RTCPeerConnection = class extends Original {
        constructor(...args) {
            super(...args);
            current = new WeakRef(this);
        }
    };
    window.fixtureMedia = async () => {
        const pc = current?.deref();
        if (!pc || pc.connectionState !== 'connected') return null;
        const stats = await pc.getStats();
        const sample = { at: performance.now(), route: null };
        const candidate = id => {
            const type = stats.get(id)?.candidateType;
            return ['host','srflx','prflx','relay'].includes(type) ? type : null;
        };
        for (const r of stats.values()) {
            if (r.type === 'transport') {
                const pair = stats.get(r.selectedCandidatePairId);
                if (pair) sample.route = [candidate(pair.localCandidateId), candidate(pair.remoteCandidateId)];
            }
            if (r.type !== 'inbound-rtp' && r.type !== 'outbound-rtp') continue;
            const key = r.kind;
            if (key !== 'audio' && key !== 'video') continue;
            const add = (name, value) => {
                if (Number.isFinite(value)) sample[name] = (sample[name] ?? 0) + value;
            };
            if (r.type === 'inbound-rtp') {
                add(key+'_in_bytes', r.bytesReceived);
                add(key+'_lost', r.packetsLost);
                if (key === 'video') {
                    add('decoded', r.framesDecoded);
                    add('dropped', r.framesDropped);
                }
                if (Number.isFinite(r.jitter)) sample[key+'_jitter_ms'] = +(r.jitter * 1000).toFixed(3);
            } else {
                add(key+'_out_bytes', r.bytesSent);
                if (key === 'video') add('encoded', r.framesEncoded);
            }
        }
        return sample;
    };
})();
"""


def media_interval(before, after):
    row = {"interval_ms": round(after["at"] - before["at"], 2), "media_ice_types": after["route"]}
    for kind in ("audio", "video"):
        row[kind + "_jitter_ms_end"] = after.get(kind + "_jitter_ms")
    for field in ("audio_in_bytes", "audio_out_bytes", "audio_lost", "video_in_bytes",
                  "video_out_bytes", "video_lost", "decoded", "encoded", "dropped"):
        row[field] = after[field] - before[field] if field in after and field in before else None
    return row


class Evidence:
    def __init__(self, path):
        # Never replace a previous attempt, including an incomplete one.
        self.file = path.open("x", encoding="utf-8")
        self.start = time.monotonic()
        self.result = {
            "test": "Orbit Transport 3.0 / ORB3 / ANS3", "attempts": 1,
            "profile": "direct-rtc", "started_utc": now(),
            "network": "Windows, two isolated processes on one host, local candidates only",
            "media": "Chromium synthetic devices, muted output",
            "exchange": "automated", "text": {}, "files": [], "calls": [],
        }
        self.stage = "startup"

    def record_text(self, peers):
        for role, peer in zip(("lead", "peer"), peers):
            row = self.result["text"][role] = text_metrics(peer)
            if row["ack_rtt_ms"]["n"] != row.get("Ack") or row.get("Ack") != row.get("Sent"):
                raise AssertionError("Incomplete ACK sample")

    def record_call(self, pages, before, video):
        call = {"kind": "video" if video else "audio", "caller": "peer" if video else "lead"}
        self.result["calls"].append(call)
        for role, pg, first in zip(("lead", "peer"), pages, before):
            end = pg.evaluate("fixtureMedia()")
            if not first or not end:
                raise AssertionError("Missing connection sample")
            row = call[role] = media_interval(first, end)
            required = ["audio_in_bytes", "audio_out_bytes"]
            if video:
                required += ["video_in_bytes", "video_out_bytes", "decoded", "encoded"]
            if any((row.get(field) or 0) <= 0 for field in required):
                raise AssertionError("Media counters did not increase")

    def finish(self, success):
        self.result.update(finished_utc=now(), elapsed_ms=elapsed(self.start),
                           success=success, failure_stage=None if success else self.stage)
        with self.file:
            json.dump(self.result, self.file, indent=2, allow_nan=False)
            self.file.write("\n")
