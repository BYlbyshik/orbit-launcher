"""Assemble the checked-in Orbit Transport sources in a disposable build directory."""
import argparse
from hashlib import sha256
from pathlib import Path
import shutil
import zipfile

HERE = Path(__file__).resolve().parent
CORE = HERE / "core"
DRIVER = "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51"


def insert(source, marker, value):
    if source.count(marker) != 1:
        raise ValueError(f"Expected exactly one {marker} in source")
    return source.replace(marker, value)


def prepare(target, driver=None):
    target.mkdir(parents=True, exist_ok=False)
    for path in CORE.glob("*.go"):
        shutil.copyfile(path, target / path.name)
    for name in ("go.mod", "go.sum", "THIRD_PARTY.txt", "bridge.js", "bridge.css", "call.css", "files.css"):
        shutil.copyfile(CORE / name, target / name)
    shutil.copyfile(HERE / "index.html", target / "index.html")

    # The assistant and the LAN client share SDP validation, mixer and device controls.
    assistant = HERE.parent / "Assets" / "LocalCall"
    libraries = "\n".join((assistant / path).read_text(encoding="utf-8")
                          for path in ("voice-ice.js", "call-output.js", "call-phone-voice.js"))
    phone = insert((HERE / "phone.js").read_text(encoding="utf-8"), "/* shared assistant media */", libraries)
    calls = insert((CORE / "call.js").read_text(encoding="utf-8"), "/* orbit:phone */", phone)
    calls = insert(calls, "/* orbit:screen */", (HERE / "screen.js").read_text(encoding="utf-8"))
    files = insert((CORE / "files.js").read_text(encoding="utf-8"), "/* orbit:notes */",
                   (HERE / "notes.js").read_text(encoding="utf-8"))
    (target / "call.js").write_bytes(calls.encode("utf-8"))
    (target / "files.js").write_bytes(files.encode("utf-8"))

    if driver:
        with driver.open("rb") as handle:
            if sha256(handle.read()).hexdigest() != DRIVER:
                raise ValueError("Expected the original Wintun 0.14.1 ZIP")
            handle.seek(0)
            with zipfile.ZipFile(handle) as archive:
                (target / "wintun.dll").write_bytes(archive.read("wintun/bin/amd64/wintun.dll"))
                (target / "Wintun-LICENSE.txt").write_bytes(archive.read("wintun/LICENSE.txt"))


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("target", type=Path)
    cli.add_argument("--wintun", type=Path, dest="driver")
    prepare(**vars(cli.parse_args()))
