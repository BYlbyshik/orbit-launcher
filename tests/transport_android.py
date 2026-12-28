"""Isolated API 34 OrbitDirect35 with -no-audio and two emulated cameras.
Use a private SDK adb server and an empty disposable profile, never a personal device.
Install 3.0.3 (or 3.0.5 Preview 1 with --preview) with -g on a 720x1280, density 240 ATD.
Requires Pillow and Playwright's Chromium. Use --video to include the live call.
For a focused ICE check use --video-only --caller both. Keep --host-candidates
off for normal browser behaviour, and opt in only for a separate NAT control.
All invitations, comparison codes and media stay in temporary test processes.
"""
import argparse
from io import BytesIO
from PIL import Image
from contextlib import ExitStack
from pathlib import Path
import re
import subprocess
import sys
import shutil
import tempfile
import time
import xml.etree.ElementTree as ET
from playwright.sync_api import sync_playwright
from transport_pair import boot


class Mobile:
    def __init__(self, adb, port, serial, preview, apk_version=None):
        self.package = "dev.orbit.launcher.mobile" + (".preview" if preview else "")
        if not (adb.is_absolute() and adb.is_file() and 1024 <= port <= 65535 and port != 5037
                and re.fullmatch(r"127\.0\.0\.1:\d+", serial)):
            raise ValueError("Choose only the private test emulator")
        self.base = [str(adb), "-P", str(port), "-s", serial]
        expected = {"ro.kernel.qemu": "1", "ro.build.version.sdk": "34", "ro.boot.qemu.avd_name": "OrbitDirect35",
                    "vendor.qemu.sf.fake_camera": "both"}
        # The network-only fixture has no cameras or audio devices.
        if preview and apk_version in ("3.0.8-preview.1", "3.0.10-preview.1", "3.0.11-preview.1", "3.0.14-preview.1"):
            expected["ro.boot.qemu.avd_name"] = "Orbit308QA"
            expected["vendor.qemu.sf.fake_camera"] = "none"
        if any(self.run("shell", "getprop", name).strip() != value for name, value in expected.items()):
            raise RuntimeError("Not the disposable API 34 phone")
        info = self.run("shell", "dumpsys", "package", self.package)
        version = apk_version or ("3.0.5-preview.1" if preview else "3.0.3")
        if not any(line.strip() == "versionName=" + version for line in info.splitlines()):
            raise RuntimeError("Unexpected installed version")
        if not all("android.permission." + p + ": granted=true" in info for p in ("CAMERA", "RECORD_AUDIO")):
            raise RuntimeError("Install with -g on the disposable AVD")
        if "720x1280" not in self.run("shell", "wm", "size"):
            raise RuntimeError("Requires the test viewport")

    def raw(self, *args, data=None):
        proc = subprocess.run([*self.base, *args], input=data, capture_output=True, timeout=16)
        if proc.returncode:
            raise RuntimeError("Android emulator command failed")
        return proc.stdout

    def run(self, *args, data=None):
        return self.raw(*args, data=data).decode("utf-8", "ignore")

    def ui(self):
        tree = self.run("exec-out", "uiautomator", "dump", "/dev/tty")
        if "<hierarchy" not in tree or "</hierarchy>" not in tree:
            return []
        contents = tree[tree.index("<hierarchy"):tree.index("</hierarchy>") + len("</hierarchy>")]
        return [v.attrib for v in ET.fromstring(contents).iter("node") if v.attrib.get("package") == self.package]

    @staticmethod
    def names(node):
        return [x for x in (node.get("text", ""), node.get("content-desc", "")) if x]

    @staticmethod
    def coords(node):
        x1, y1, x2, y2 = map(int, re.findall(r"-?\d+", node["bounds"]))
        if x1 < 0 or y1 < 0 or x1 >= x2 or y1 >= y2 or x2 > 720 or y2 > 1280:
            raise RuntimeError("Control outside the test viewport")
        return str((x1 + x2) // 2), str((y1 + y2) // 2)

    def locate(self, label, timeout=16):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            for node in self.ui():
                if any(re.fullmatch(label, s, re.I) for s in self.names(node)) and node["enabled"] == "true":
                    return node
        raise TimeoutError("Android control " + label[:60])

    def tap(self, target):
        node = self.locate(target) if isinstance(target, str) else target
        self.run("shell", "input", "tap", *self.coords(node))
        time.sleep(.35)

    def launch(self):
        self.run("shell", "am", "force-stop", self.package)
        self.run("shell", "am", "start", "-n", self.package + "/.MainActivity")
        if self.package.endswith(".preview"):
            self.tap("Сети")
            self.tap("Обменяться кодами")
        else:
            self.tap("Прямая связь")
        self.locate("Приглашение друга")

    def reveal(self, label):
        for _ in range(3):
            for node in self.ui():
                if any(re.fullmatch(label, s, re.I) for s in self.names(node)) and node["enabled"] == "true" and node["bounds"] != "[0,0][0,0]":
                    return node
            self.run("shell", "input", "swipe", "318", "914", "318", "298", "340")
            time.sleep(.65)
        return self.locate(label, 4)

    def paste_offer(self, code):
        if not re.fullmatch(r"ORB3\.[a-zA-Z0-9._=-]+", code):
            raise ValueError("Unexpected invitation")
        self.locate("Приглашение друга")
        fields = [x for x in self.ui() if x["class"].endswith("EditText") and x["enabled"] == "true"]
        if len(fields) != 1:
            raise RuntimeError("Unexpected number of invitation fields")
        self.tap(fields[0])
        self.run("shell", "-T", data=("input text '" + code + "'\n").encode())
        time.sleep(.5)
        if "mInputShown=true" in self.run("shell", "dumpsys", "input_method"):
            self.run("shell", "input", "keyevent", "4")
        self.tap("Подготовить ответ")

    def read_match(self, pattern):
        deadline = time.monotonic() + 16
        while time.monotonic() < deadline:
            for node in self.ui():
                for text in self.names(node):
                    match = re.search(pattern, text)
                    if match:
                        return match[1]
        raise TimeoutError("Missing accessibility verification field")


def expect(page, expression, timeout=16):
    deadline = time.monotonic() + timeout
    while not page.evaluate(expression):
        if time.monotonic() >= deadline:
            raise TimeoutError("PC verification")
        page.wait_for_timeout(100)


def start(stack, binary, host_candidates):
    copy = Path(stack.enter_context(tempfile.TemporaryDirectory())) / "OrbitTransport.exe"
    shutil.copyfile(binary, copy)
    peer = stack.enter_context(boot(copy, False))
    pw = stack.enter_context(sync_playwright())
    options = [
        "--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream", "--mute-audio",
        "--disable-background-networking", "--disable-background-timer-throttling", "--autoplay-policy=no-user-gesture-required",
    ]
    # The AOSP guest NAT does not forward Chromium's mDNS candidate names.
    # This applies only to the isolated browser and never to an installed profile.
    if host_candidates:
        options.append("--disable-features=WebRtcHideLocalIpsWithMdns")
    browser = pw.chromium.launch(headless=True, args=options)
    stack.callback(browser.close)
    page = browser.new_page(viewport={"width": 1180, "height": 780})
    page.set_default_timeout(18500)
    # Only candidate classes and connection states leave Chromium. Do not retain
    # or print any ICE addresses, SDPs, credentials, codes or session URLs.
    page.add_init_script(r"""(() => {
        const Peer = window.RTCPeerConnection;
        window.iceTrace = [];
        const record = (items, address) => {
            const kind = !address ? "unknown" : /\.local\.?$/i.test(address) ? "mdns"
                : /^\d+\.\d+\.\d+\.\d+$/.test(address) ? "ipv4"
                : address.includes(":") ? "ipv6" : "other";
            if (!items.includes(kind)) items.push(kind);
        };
        window.RTCPeerConnection = class extends Peer {
            constructor(...args) {
                super(...args);
                const item = {local: [], remote: [], ice: []};
                window.iceTrace.push(item);
                const readRemote = () => {
                    const sdp = this.remoteDescription?.sdp;
                    if (!sdp) return;
                    for (const row of sdp.split(/\r?\n/)) {
                        if (row.startsWith("a=candidate:")) record(item.remote, row.split(/\s+/)[4]);
                    }
                };
                this.addEventListener("iceconnectionstatechange", () => {
                    item.ice.push(this.iceConnectionState);
                    readRemote();
                });
                this.addEventListener("signalingstatechange", readRemote);
                this.addEventListener("icecandidate", e => {
                    if (e.candidate) record(item.local, e.candidate.address);
                });
            }
        };
    })()""")
    try:
        page.goto(peer.base)
    except Exception:
        raise RuntimeError("Cannot load local test origin") from None
    page.click("#begin")
    expect(page, "document.querySelector('#outCode').value.startsWith('ORB3.')")
    return page


def pair(page, phone):
    phone.paste_offer(page.input_value("#outCode"))
    reply = phone.read_match(r"(ANS3\.[a-zA-Z0-9._=-]+)")
    page.fill("#back", reply)
    page.click("#finish")
    page.wait_for_selector("#trustPair:visible", timeout=23000)
    check = phone.read_match(r"Код сверки (.+)")
    groups = re.sub(r"\W", "", check)
    if not groups or groups != re.sub(r"\W", "", page.inner_text("#groups")):
        raise RuntimeError("Verification mismatch")
    page.click("#trustPair")
    phone.tap("Все три группы совпадают")
    page.wait_for_selector("#msg:visible")
    print("PASS local ORB3, matching verification, both consents", flush=True)

def record(page, phone):
    phone.tap("Записать голосовое сообщение")
    phone.tap("Включить")
    phone.locate("Идёт запись .*")
    phone.tap("Остановить")
    phone.locate("Прослушайте перед отправкой")
    if page.is_visible("#ofAccept"):
        raise RuntimeError("Premature delivery before offer")
    phone.tap("Предложить")
    page.wait_for_selector("#ofAccept:visible")
    if page.is_visible("#previewAccepted") or page.is_visible("#ofSave"):
        raise RuntimeError("Media arrived before approval")
    page.click("#ofAccept")
    page.click("#previewAccepted")
    expect(page, "document.querySelector('#acceptedMedia audio')?.currentTime > .1")
    page.click("#ofClear")
    print("PASS phone voice draft, explicit offer, PC consent, playback", flush=True)


def return_voice(page, phone):
    page.click("#voiceNote")
    page.wait_for_selector("#draftStop:visible")
    page.wait_for_timeout(10000)
    page.click("#draftStop")
    page.click("#draftOffer")
    expect(page, "document.querySelector('#ofStatus').innerText.includes('Ждём решения')")
    time.sleep(1.7)
    incoming = phone.locate("Принять")
    if any("Прослушать" in phone.names(x) for x in phone.ui()):
        raise RuntimeError("Audio preview before approval")
    phone.tap(incoming)
    phone.tap(phone.reveal("Прослушать"))
    expect(page, "document.querySelector('#ofStatus').innerText.includes('подтвердил SHA-256')")
    # The AOSP test image has no sound device. A short clip can reach its
    # end before the accessibility dump. Check non-zero decoded timing in
    # the native player, not the instantaneous label of its play/pause button.
    phone.locate("play|pause|Воспроизвести|Пауза")
    deadline = time.monotonic() + 14
    while time.monotonic() < deadline:
        for node in phone.ui():
            if node["class"].endswith("SeekBar") and any(
                re.search(r"[1-9]", name) for name in phone.names(node)
            ):
                print("PASS incoming audio consent, transfer digest and player timing", flush=True)
                return
    raise TimeoutError("No timeline for incoming Android audio")

def photo(page, phone):
    color = (17, 211, 110)
    fixture = Image.new("RGB", (192, 96), color)
    fixture.paste((225, 76, 43), (96, 0, 192, 96))
    stream = BytesIO()
    fixture.save(stream, "PNG")
    with page.expect_file_chooser() as picker:
        page.click("#ofChoose")
    picker.value.set_files({"name":"Synthetic.png","mimeType":"image/png","buffer":stream.getvalue()})
    page.click("#ofSend")
    expect(page, "document.querySelector('#ofStatus').innerText.includes('Ждём решения')")
    time.sleep(1.7)
    phone.tap("Принять")
    phone.tap(phone.reveal("Открыть фото"))
    # Android secures the window. Verify layout via accessibility and the
    # sender's authenticated transfer status, never read screen pixels.
    photo = phone.reveal("Принятое фото")
    left, top, right, bottom = map(int, re.findall(r"-?\d+", photo["bounds"]))
    if not (photo["class"].endswith("Image") and bottom - top >= 80 and abs((right-left) - 2*(bottom-top)) <= 5):
        raise RuntimeError("Incorrect preview layout")
    expect(page, "document.querySelector('#ofStatus').innerText.includes('подтвердил SHA-256')")
    print("PASS incoming photo consent, transfer digest and 2:1 image layout", flush=True)


def invite_from_phone(page, phone):
    phone.tap("Видео")
    # Depending on the client version, Android may ask for media either
    # before signalling or after the desktop accepts the incoming call.
    deadline = time.monotonic() + 24
    accepted = consented = False
    while time.monotonic() < deadline:
        if not accepted and page.is_visible("#callAccept"):
            page.click("#callAccept")
            accepted = True
        if not consented:
            for node in phone.ui():
                if node["enabled"] == "true" and any(name.lower() == "включить" for name in phone.names(node)):
                    phone.tap(node)
                    consented = True
                    break
        if accepted and consented:
            return
        page.wait_for_timeout(100)
    raise TimeoutError("Missing video consent")


def video(page, phone, caller):
    page.evaluate("window.iceTrace.length = 0")
    try:
        if caller == "android":
            invite_from_phone(page, phone)
        else:
            page.click("#callVideo")
            time.sleep(2)
            phone.tap("Ответить|Принять|Принять видео|Ответить с камерой|Ответить с видео")
            phone.tap("Включить")
        page.wait_for_selector("#orbitCall[data-state=connected]", state="attached", timeout=30000)
    finally:
        print("ICE caller", caller, page.evaluate("window.iceTrace"), flush=True)
    expect(page, """() => {
        const d = document.querySelector('#callStats').dataset;
        return +d.inAudio>0 && +d.outAudio>0 && +d.inFrames>0 && +d.outFrames>0;
    }""", timeout=22)
    keys = ("inAudio", "outAudio", "inFrames", "outFrames")
    a = page.eval_on_selector("#callStats", "el=>({...el.dataset})")
    page.wait_for_timeout(2400)
    b = page.eval_on_selector("#callStats", "el=>({...el.dataset})")
    delta = {key: int(b[key]) - int(a[key]) for key in keys}
    if min(delta.values()) <= 0:
        raise RuntimeError("Stalled synthetic media")
    print("PASS growing audio and video counters", caller, delta, flush=True)
    page.click("#callEnd")
    page.wait_for_selector("#orbitCall[data-state=idle]",state="attached")
    phone.locate("Видео")

def run(args):
    with ExitStack() as stack:
        phone = Mobile(args.adb, args.port, args.serial, args.preview, args.apk_version)
        phone.launch()
        page = start(stack, args.binary, args.host_candidates)
        pair(page, phone)
        if args.video or args.video_only:
            for caller in (("desktop", "android") if args.caller == "both" else (args.caller,)):
                video(page, phone, caller)
        if args.video_only:
            phone.tap("Чаты" if args.preview else "Вернуться в Orbit")
            return
        record(page, phone)
        return_voice(page, phone)
        phone.tap("Убрать из памяти")
        phone.run("shell", "input", "swipe", "290", "305", "290", "1080", "470")
        photo(page, phone)
        phone.tap("Чаты" if args.preview else "Вернуться в Orbit")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("binary", type=Path)
    cli.add_argument("--adb", type=Path, required=True)
    cli.add_argument("--port", type=int, required=True)
    cli.add_argument("--serial", required=True)
    cli.add_argument("--preview", action="store_true")
    cli.add_argument("--apk-version", help="Exact Android versionName for a newer test build")
    cli.add_argument("--video", action="store_true")
    cli.add_argument("--video-only", action="store_true", help="Check ICE and two-way media without attachments")
    cli.add_argument("--caller", choices=["desktop", "android", "both"], default="desktop")
    cli.add_argument("--host-candidates", action="store_true",
                     help="Permit Chromium LAN candidates on the disposable NAT guest")
    cli.add_argument("--virtual-media", action="store_true", required=True,
                     help="Only an isolated OrbitDirect35 AVD with -no-audio and two emulated cameras")
    try:
        run(cli.parse_args())
    except Exception as error:
        # Playwright exceptions may carry a temporary origin. Keep those, SDP and
        # test codes out of reports, including failure traces.
        import traceback
        steps = [f"{frame.name}:{frame.lineno}" for frame in traceback.extract_tb(error.__traceback__)
                 if Path(frame.filename) == Path(__file__)]
        sys.exit(f"FAIL {type(error).__name__} at {' > '.join(steps)}")
