"""Assemble the checked-in Orbit Transport sources in a disposable build directory."""
import argparse
from base64 import b64encode
from hashlib import sha256
import json
import os
from pathlib import Path
import shutil
import subprocess
import zipfile

HERE = Path(__file__).resolve().parent
CORE = HERE / "core"
DRIVER = "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51"
ICE = "github.com/pion/ice/v4"
PION = {
    ICE: ("v4.2.1", "h1:XPRYXaLiFq3LFDG7a7bMrmr3mFr27G/gtXN3v/TVfxY="),
    "github.com/pion/webrtc/v4": ("v4.2.9", "h1:DZIh1HAhPIL3RvwEDFsmL5hfPSLEpxsQk9/Jir2vkJE="),
}


def insert(source, marker, value):
    if source.count(marker) != 1:
        raise ValueError(f"Expected exactly one {marker} in source")
    return source.replace(marker, value)


def go_tool(executable=None):
    if executable is None and os.environ.get("GOROOT"):
        executable = Path(os.environ["GOROOT"]) / "bin" / ("go.exe" if os.name == "nt" else "go")
    if executable is None:
        executable = shutil.which("go")
    if not executable or not Path(executable).is_file():
        raise SystemExit("Go 1.26.4 is required. Set PATH, set GOROOT, or pass --go /path/to/go.")
    return str(Path(executable).resolve())


def prepare_ice(target, executable):
    """Keep the upstream cache immutable, including on Windows and Android builds."""
    def go(*args):
        return subprocess.check_output([executable, *args], cwd=target,
                                       env=dict(os.environ, GOWORK="off", GOTOOLCHAIN="local"))

    # Check before downloading. Go still authenticates modules against the
    # checked-in go.sum using the build's normal proxy and checksum settings.
    module = json.loads(go("mod", "edit", "-json"))
    versions = {r["Path"]: r["Version"] for r in module["Require"]}
    sums = (target / "go.sum").read_text(encoding="utf-8").splitlines()
    if module.get("Replace"):
        raise ValueError("Expected the original Orbit go.mod before ICE preparation")
    for path, (version, digest) in PION.items():
        if versions.get(path) != version or f"{path} {version} {digest}" not in sums:
            raise ValueError(f"Review the ICE scheduler before changing {path} {version}")
    for path, (version, digest) in PION.items():
        resolved = json.loads(go("mod", "download", "-json", path))
        if (resolved.get("Path"), resolved.get("Version"), resolved.get("Sum")) != (path, version, digest):
            raise ValueError(f"Unexpected resolved Pion dependency: {path}")
        if path == ICE:
            archive = resolved["Zip"]

    # Recompute Go's h1 file-list hash, independent of ZIP compression or
    # the writable state of a previously extracted module cache directory.
    prefix = f"{ICE}@{PION[ICE][0]}/"
    local = target / "orbitice"
    with zipfile.ZipFile(archive) as source:
        manifest = sha256()
        for name in sorted(source.namelist()):
            manifest.update(f"{sha256(source.read(name)).hexdigest()}  {name}\n".encode())
        if "h1:" + b64encode(manifest.digest()).decode() != PION[ICE][1]:
            raise ValueError("Unexpected Pion ICE archive contents")
        for name in source.namelist():
            relative = name[len(prefix):]
            if not name.startswith(prefix) or ".." in Path(relative).parts or Path(relative).is_absolute():
                raise ValueError("Invalid ICE module entry")
            output = local / relative
            output.parent.mkdir(parents=True, exist_ok=True)
            output.write_bytes(source.read(name))

    # Pion 4.2.1 has no per-agent adaptive interval API. Invoke a read-only
    # policy only on an explicitly configured Orbit network. Do not alter the
    # ICE state machine, selected pair, consent, keepalives or retransmits.
    agent = local / "agent.go"
    text = agent.read_text(encoding="utf-8")
    text = insert(text, "// Agent represents the ICE agent.", """// OrbitCheckPolicy is implemented only by Orbit's paced STUN transport.
type OrbitCheckPolicy interface {
	OrbitCheckInterval(time.Duration, time.Duration) time.Duration
	OrbitBindingLimit(int, uint16) uint16
}

// Agent represents the ICE agent.""")
    text = insert(text, "updateInterval(a.checkInterval)", """period := a.checkInterval
			if policy, ok := a.net.(OrbitCheckPolicy); ok && !checkingDuration.IsZero() {
				period = policy.OrbitCheckInterval(time.Since(checkingDuration), period)
			}
			updateInterval(period)""")
    marker = "func (a *Agent) pingAllCandidates() {"
    text = insert(text, marker, marker + """
	limit := a.maxBindingRequests
	if policy, ok := a.net.(OrbitCheckPolicy); ok {
		limit = policy.OrbitBindingLimit(len(a.checklist), limit)
	}""")
    text = insert(text, "p.bindingRequestCount > a.maxBindingRequests", "p.bindingRequestCount > limit")
    agent.write_bytes(text.encode("utf-8"))
    go("mod", "edit", f"-replace={ICE}=./orbitice")


def prepare(target, driver=None, go=None):
    executable = go_tool(go)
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
    prepare_ice(target, executable)


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("target", type=Path)
    cli.add_argument("--wintun", type=Path, dest="driver")
    cli.add_argument("--go", type=Path, help="Go executable when the toolchain is outside PATH")
    prepare(**vars(cli.parse_args()))
