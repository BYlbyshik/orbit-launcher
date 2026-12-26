"""Assemble an isolated build from the user's unmodified local distribution."""
import argparse
from hashlib import sha256
from pathlib import Path
import shutil
import zipfile

HERE = Path(__file__).resolve().parent
SOURCE = "61a5b2fd68e59c0449e8506164b5f7063e8060af56dafe7fc231eef423d4d361"
DRIVER = "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51"


def verified(path, digest):
    handle = path.open("rb")
    if sha256(handle.read()).hexdigest() != digest:
        handle.close()
        raise ValueError(f"Unexpected version of {path.name}")
    handle.seek(0)
    return zipfile.ZipFile(handle)


# Indices apply exclusively to the pinned distribution above. Keep the protocol
# engine, crypto, ORB2/3 negotiation, RTC, F1 and C1 in the private package.
AFTER = {
    "engine.go": {
        41: "lan *ipLink; bulk *bulkLink; chatRevision uint64",
        74: "e.chatRevision++",
        81: "e.chatRevision++",
        287: """link := newLink(ctx, p.ID, side)
            defer link.close()
            bulk := newBulk(ctx)
            defer bulk.shutdown()
        """,
        316: "e.lan = nil; e.bulk=nil",
        435: """var bulkData,bulkControls <-chan bulkMessage
        if enabled && !up.IsZero() && pausedAt.IsZero() && ext.ready() {
            bulkControls=bulk.ctrl
            if len(activeOut)==0 && len(extra)==0 && len(link.outbound)==0 &&
                (w.buffered==nil || w.buffered()<192*1024) {bulkData=bulk.data}
        }""",
        436: """
        case ctl := <-bulkControls:
            if err:=send("file2",ctl.id,ctl.body);err!=nil {return finish(err)}
        case payload := <-bulkData:
            if bulk.validPacket(payload) {
                if err:=send("file2",payload.id,payload.body);err!=nil {return finish(err)}
            }
        case ctl := <-link.commands:
            if enabled && !up.IsZero() {
                if err := send("lan1",p.ID,ctl); err != nil {return finish(err)}
            }
        case frame := <-link.outbound:
            if pausedAt.IsZero() && enabled && ext.ready() && link.valid(frame) && (w.buffered == nil || w.buffered() < 96*1024) {
                if err := send("lan1",p.ID,frame.body); err != nil {return finish(err)}
            }
        """,
        521: """case "file2":
            if enabled && !up.IsZero() && ext.Capable {
                if v.Text=="cap" && v.ID==p.ID {
                    bulk.mu.Lock(); bulk.view.Capable=true; bulk.mu.Unlock()
                } else if ext.ready() {
                    bulk.receive(v.ID,v.Text)
                }
            }
        case "lan1":
            if enabled && v.ID==p.ID && !up.IsZero() && ext.Capable {
                link.receive(v.Text,ext.ready())
            }
        """,
        # Freeze the initial verification code at welcome. The public panel
        # only populates its display copy. Mesh compares the live code against
        # this independent session snapshot and refuses any later mismatch.
        568: "if enabled && ext!=nil && ext.Verify==\"\" && e.view.Verify!=\"\" { ext.Verify=e.view.Verify }",
        569: "e.lan = link; link.online = up; e.bulk=bulk",
        577: 'if err == nil {err = send("lan1",p.ID,"cap")}; if err==nil {err=send("file2",p.ID,"cap")}',
        650: "bulk.tick(now)",
        599: "if !enabled || up.IsZero() || !link.trusted(ext) {continue}",
        662: "link.withdraw()",
    },
    "direct.go": {249: "e.view = View{Device:id}"},
    "wire.go": {21: "buffered func() uint64", 430: "w.buffered = dc.BufferedAmount"},
}


def prepare(archive, target, driver):
    target.mkdir(parents=True, exist_ok=False)
    with verified(archive, SOURCE) as src:
        assets = {"go.mod", "go.sum", "THIRD_PARTY.txt", *(name + suffix for name in ("bridge", "call", "files")
                                       for suffix in (".js", ".css"))}
        for entry in src.namelist():
            root, _, name = entry.partition("/")
            if root != "OrbitNetworkLab" or "/" in name or "\\" in name:
                continue
            if name in {"app.go", "android.go", "desktop.go"} or name.endswith("_test.go"):
                continue
            if name not in assets and not name.endswith(".go"):
                continue
            data = src.read(entry)
            if name == "files.js":
                # Hook the pinned F1 renderer, session changes and module init.
                rows = data.decode("utf8").splitlines()
                if "progress(t)" not in rows[112] or "window.OrbitFiles" not in rows[388]:
                    raise ValueError("Unexpected F1 media hooks")
                rows.insert(388, (HERE / "notes.js").read_text(encoding="utf-8"))
                rows.insert(376, "    orbitNotes?.refresh(ctx);")
                rows.insert(113, "    orbitNotes?.draw();")
                data = ("\n".join(rows) + "\n").encode()
            if name == "call.js":
                # Keep the C1 offer shape and the existing permission / track
                # teardown paths. An optional video transceiver may start empty.
                rows = data.decode("utf8").splitlines()
                for pos in (326, 330, 336):
                    if "video(c)" not in rows[pos - 1]:
                        raise ValueError("Unexpected video source hook")
                    rows[pos - 1] = rows[pos - 1].replace("video(c)", "(video(c) && !c.orbitNoCamera)", 1)
                # Phone media is negotiated only by the approved PC assistant.
                # Reuse the LAN call's SDP validation, mixer and device controls.
                assistant = HERE.parent / "Assets" / "LocalCall"
                libraries = "\n".join((assistant / path).read_text(encoding="utf-8")
                                      for path in ("voice-ice.js", "call-output.js", "call-phone-voice.js"))
                phone = (HERE / "phone.js").read_text(encoding="utf-8").replace("/* shared assistant media */", libraries)
                hooks = {
                    83: "orbitScreen.draw(); orbitPhone?.draw();",
                    184: "orbitPhone?.retire(c,true); orbitScreen.retire(c);",
                    289: """if (current(c) && obj.type==='offer' && c.orbitNoCamera) {
                      const link=c.pc.getTransceivers().find(t=>t.receiver.track.kind==='video');
                      if(link) link.direction='sendrecv';
                    }""",
                    311: "orbitPhone?.retire(c); if(c.orbitSharing) orbitScreen.retire(c);",
                    352: "if(c.orbitNoCamera && c.caller) pc.addTransceiver('video',{direction:'sendrecv'});",
                    418: "if(kind==='audio' && orbitPhone?.toggle()) return;",
                    424: (HERE / "screen.js").read_text(encoding="utf-8") + "\n" + phone,
                }
                for pos, value in sorted(hooks.items(), reverse=True):
                    rows.insert(pos, value)
                data = ("\n".join(rows) + "\n").encode()
            if name in AFTER:
                rows = data.decode("utf8").splitlines()
                for pos, value in sorted(AFTER[name].items(), reverse=True):
                    rows.insert(pos, value)
                data = ("\n".join(rows) + "\n").encode()
            (target / name).write_bytes(data)
    if driver:
        with verified(driver, DRIVER) as src:
            (target / "wintun.dll").write_bytes(src.read("wintun/bin/amd64/wintun.dll"))
            (target / "Wintun-LICENSE.txt").write_bytes(src.read("wintun/LICENSE.txt"))
    shutil.copyfile(HERE / "index.html", target / "index.html")
    for path in (HERE / "core").glob("*.go"):
        dest = target / path.name
        if dest.exists():
            raise ValueError(f"Refusing to overwrite {dest.name}")
        shutil.copyfile(path, dest)


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("archive", type=Path)
    cli.add_argument("target", type=Path)
    cli.add_argument("--wintun", type=Path, dest="driver")
    prepare(**vars(cli.parse_args()))
