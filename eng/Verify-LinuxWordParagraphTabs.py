"""Drive a Word ruler drag and numeric tab entry in the native X11 desktop."""

import os
from pathlib import Path
from queue import Empty, Queue
import resource
import signal
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Thread
import time
from zipfile import ZipFile


def write_fixture(path):
    with ZipFile(path, "w") as package:
        package.writestr("[Content_Types].xml", """
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
</Types>""".strip())
        package.writestr("_rels/.rels", """
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
</Relationships>""".strip())
        package.writestr("word/document.xml", """
<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
  <w:p><w:pPr><w:tabs><w:tab w:val="right" w:leader="dot" w:pos="960"/></w:tabs></w:pPr>
    <w:r><w:t>Price</w:t><w:tab/><w:t>42</w:t></w:r></w:p>
  <w:p><w:r><w:t>Price</w:t><w:tab/><w:t>42</w:t></w:r></w:p>
  <w:p><w:r><w:t>Unchanged paragraph</w:t></w:r></w:p>
  <w:p><w:pPr><w:tabs>
    <w:tab w:val="center" w:pos="1920"/>
    <w:tab w:val="decimal" w:pos="4080" w:leader="hyphen"/>
    <w:tab w:val="bar" w:pos="5300"/>
  </w:tabs><w:rPr><w:lang w:val="de-DE"/></w:rPr></w:pPr>
  <w:r><w:t>Fee</w:t><w:tab/><w:t>May</w:t><w:tab/><w:t>12,50</w:t></w:r></w:p>
  <w:p><w:pPr><w:tabs>
    <w:tab w:val="left" w:pos="1440"/><w:tab w:val="left" w:pos="1460"/>
  </w:tabs><w:ind w:left="720" w:hanging="360"/></w:pPr>
  <w:r><w:t>A</w:t><w:tab/><w:tab/><w:t>B</w:t></w:r></w:p>
  <w:p><w:pPr><w:tabs>
    <w:tab w:val="right" w:pos="960" w:leader="dot"/><w:tab w:val="decimal" w:pos="8200"/>
  </w:tabs></w:pPr>
  <w:r><w:t>Due</w:t><w:tab/><w:t>Wide text Wide text Wide text Wide text Wide text Wide text Wide text Wide text Wide text Wide text Wide text Wide text due</w:t><w:tab/><w:t>42.75</w:t></w:r></w:p>
  <w:p><w:pPr><w:tabs>
    <w:tab w:val="center" w:pos="2100"/><w:tab w:val="decimal" w:pos="5000" w:leader="hyphen"/>
  </w:tabs></w:pPr>
  <w:r><w:t>Name</w:t><w:tab/><w:t>שלום</w:t><w:tab/><w:t xml:space="preserve">ערך </w:t></w:r>
  <w:r><w:rPr><w:b/></w:rPr><w:t>12.30</w:t></w:r></w:p>
  <w:p><w:pPr><w:tabs>
    <w:tab w:val="left" w:pos="4600"/><w:tab w:val="decimal" w:pos="8400"/>
  </w:tabs></w:pPr>
  <w:r><w:t>Key</w:t><w:tab/><w:t>Wide text Wide text Wide text Wide text Wide text Wide text due</w:t><w:tab/><w:t>5.60</w:t></w:r></w:p>
  <w:p><w:pPr><w:tabs><w:tab w:val="right" w:pos="3680"/></w:tabs></w:pPr>
  <w:r><w:t>Tax</w:t><w:tab/><w:t>سعر 345.60</w:t></w:r></w:p>
  <w:p><w:pPr><w:tabs><w:tab w:val="left" w:pos="1440"/></w:tabs>
    <w:bidi w:val="0"/><w:ind w:left="360" w:firstLine="120"/><w:jc w:val="start"/></w:pPr>
  <w:r><w:t>ABC שלום 12</w:t></w:r></w:p>
  <w:p><w:pPr><w:tabs><w:tab w:val="decimal" w:pos="2720"/></w:tabs>
    <w:bidi/><w:ind w:left="240"/></w:pPr>
  <w:r><w:t>سعر</w:t><w:tab/><w:t>123.50</w:t></w:r></w:p>
  <w:sectPr><w:pgSz w:w="12240" w:h="15840"/>
    <w:pgMar w:top="1440" w:right="1440" w:bottom="1440" w:left="1440" w:header="720" w:footer="720" w:gutter="0"/>
  </w:sectPr>
</w:body></w:document>""".strip())


def xdotool(*arguments, optional=False):
    result = subprocess.run(
        ["xdotool", *map(str, arguments)], capture_output=True, text=True, check=not optional, timeout=5
    )
    return result.stdout.split()


def open_window(application, scale):
    deadline = time.monotonic() + 20
    while time.monotonic() < deadline and application.poll() is None:
        windows = xdotool("search", "--onlyvisible", "--name", r"^word-paragraph-tabs.*Jalium Works$", optional=True)
        if len(windows) == 1:
            window = windows[0]
            xdotool("windowsize", "--sync", window, round(1320 * scale), round(940 * scale))
            xdotool("windowmove", window, 70, 60)
            xdotool("windowactivate", "--sync", window)
            return window
        time.sleep(.15)
    raise RuntimeError(f"The Word ruler fixture did not open an X11 window. Exit: {application.poll()}")


def desktop_lines(application):
    output = Queue()

    def collect():
        for line in application.stdout:
            print(line, end="", flush=True)
            output.put(line.strip())
        output.put(None)

    Thread(target=collect, daemon=True).start()
    return output


def read_phase(output, marker, timeout=20):
    deadline = time.monotonic() + timeout
    while (remaining := deadline - time.monotonic()) > 0:
        try:
            line = output.get(timeout=remaining)
        except Empty:
            break
        if line is None:
            raise RuntimeError(f"The native probe exited before {marker}")
        fields = line.split()
        if fields and fields[0] == marker:
            return fields[1:]
    raise RuntimeError(f"The native probe did not report {marker}")


def signal_phase(application, value):
    application.stdin.write(value + "\n")
    application.stdin.flush()


def drag_stop(application, output, window, x, y, distance):
    for _ in range(3):
        xdotool("mousemove", "--window", window, x, y)
        time.sleep(.15)
        signal_phase(application, "aim")
        hit, dx, dy = read_phase(output, "WORD_TABS_HIT")
        if hit == "yes":
            break
        adjustment = (int(dx), int(dy))
        if adjustment == (0, 0):
            raise RuntimeError("The target coordinates reached the Word window but did not hit the tab-stop handle")
        x += adjustment[0]
        y += adjustment[1]
    else:
        raise RuntimeError("The physical mouse did not reach the tab-stop handle after correcting its coordinates")

    xdotool("mousedown", 1)
    try:
        time.sleep(.15)
        signal_phase(application, "pressed")
        read_phase(output, "WORD_TABS_PRESSED")
        for fraction in (.33, .66, 1):
            xdotool("mousemove", "--window", window, x + round(distance * fraction), y)
            time.sleep(.09)
    finally:
        xdotool("mouseup", 1)
    time.sleep(.15)


def enter_position(window, x, y, store_x, store_y, value):
    xdotool("mousemove", "--window", window, x, y, "click", 1)
    xdotool("key", "--clearmodifiers", "ctrl+a")
    xdotool("type", "--delay", 45, value)
    xdotool("mousemove", "--window", window, store_x, store_y, "click", 1)
    time.sleep(.15)


def expect_clipboard(expected):
    deadline = time.monotonic() + 5
    actual = None
    while time.monotonic() < deadline:
        try:
            result = subprocess.run(["xclip", "-selection", "clipboard", "-out", "-target", "UTF8_STRING"],
                                    capture_output=True, timeout=1)
        except subprocess.TimeoutExpired:
            continue
        if result.returncode == 0:
            actual = result.stdout.decode("utf-8")
            if actual == expected:
                return
        time.sleep(.08)
    raise RuntimeError(f"Expected the logical field text {expected!r}, got {actual!r}")


def verify_field_clipboard(application, output):
    for row, keys, expected in (
        ("6", ["shift+End"], "Name\tשלום\tערך 12.30"),
        ("8", ["shift+Home"], "Tax\tسعر 345.60"),
        ("7", [], "Key\t" + "Wide text " * 6 + "due\t5.60"),
        ("10", [], "سعر\t123.50"),
    ):
        if read_phase(output, "WORD_FIELD_COPY") != [row]:
            raise RuntimeError("Unexpected field clipboard fixture")
        xdotool("key", "--clearmodifiers", *keys, "ctrl+c")
        expect_clipboard(expected)
        signal_phase(application, "copied")
    read_phase(output, "WORD_FIELD_CLIPBOARD_OK")


def verify_page_caret(application, output, window):
    x, y = read_phase(output, "WORD_FIELD_CARET")
    xdotool("mousemove", "--window", window, x, y, "click", 1)
    time.sleep(.15)
    signal_phase(application, "caret")
    read_phase(output, "WORD_FIELD_SELECT")
    xdotool("key", "--clearmodifiers", "shift+Left", "ctrl+c")
    expect_clipboard("ع")
    signal_phase(application, "selected")
    read_phase(output, "WORD_FIELD_RETURN")
    xdotool("key", "--clearmodifiers", "shift+Right")
    time.sleep(.15)
    signal_phase(application, "returned")
    for direction in ("Left", "Right"):
        read_phase(output, f"WORD_FIELD_COLLAPSE_{direction.upper()}")
        xdotool("key", "--clearmodifiers", f"shift+{direction}", direction)
        time.sleep(.15)
        signal_phase(application, direction.lower())
    read_phase(output, "WORD_FIELD_CARET_OK")
    for gesture, keys in (
        ("enter", ["End", "Right"]), ("end", ["End"]), ("home", ["Home"]),
        ("next", ["End", "Left"]), ("back", ["Right"]),
    ):
        if read_phase(output, "WORD_DIRECTION_CARET") != [gesture]:
            raise RuntimeError("Unexpected mixed paragraph caret gesture")
        xdotool("key", "--clearmodifiers", *keys)
        time.sleep(.15)
        signal_phase(application, gesture)
    read_phase(output, "WORD_DIRECTION_SELECT")
    xdotool("key", "--clearmodifiers", "shift+Right", "ctrl+c")
    expect_clipboard("1")
    signal_phase(application, "digit")
    read_phase(output, "WORD_DIRECTION_CARET_OK")
    for action in ("Toggle", "Save", "Clear", "Standard"):
        name, x, y = read_phase(output, "WORD_CACHE_BUTTON")
        if name != action:
            raise RuntimeError(f"Expected cache action {action}, got {name}")
        xdotool("mousemove", "--window", window, x, y, "click", 1)
        time.sleep(.18)
        signal_phase(application, "cache-" + name)
    read_phase(output, "WORD_CACHE_ESCAPE")
    xdotool("key", "--clearmodifiers", "Escape")
    time.sleep(.15)
    signal_phase(application, "cache-close")
    read_phase(output, "WORD_PREVIEW_CACHE_OK")


def verify(desktop, temporary_root, expected_dpi):
    env = dict(os.environ)
    for name in ("WAYLAND_DISPLAY", "WAYLAND_SOCKET", "DBUS_SESSION_BUS_ADDRESS"):
        env.pop(name, None)
    env.update(NO_AT_BRIDGE="1", XDG_SESSION_TYPE="x11", JALIUM_WINDOW_SYSTEM="x11", LC_ALL="C.UTF-8")

    with TemporaryDirectory(prefix="word-paragraph-tabs-", dir=temporary_root) as directory:
        profile = Path(directory)
        document = profile / "word-paragraph-tabs.docx"
        write_fixture(document)
        (profile / "workspace.json").write_text('{"initialized":true,"recoveryEnabled":false}', encoding="utf-8")
        processes = []
        try:
            processes.append(subprocess.Popen(["openbox", "--sm-disable"], env=env, stdout=subprocess.DEVNULL))
            application = subprocess.Popen(
                [desktop, document], text=True, bufsize=1, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                env=env | {"JALIUM_WORKS_DATA": str(profile), "JALIUM_WORKS_VERIFY_WORD_PARAGRAPH_TABS": "1"},
            )
            processes.append(application)
            output = desktop_lines(application)
            try:
                scale, = read_phase(output, "WORD_TABS_OPEN", timeout=25)
            except RuntimeError as error:
                raise RuntimeError(f"Word did not start at {expected_dpi} DPI, exit code {application.poll()}") from error
            scale = float(scale)
            if abs(scale * 96 - expected_dpi) > 1:
                raise RuntimeError(f"Expected {expected_dpi} DPI, Jalium reported scale {scale}")
            window = open_window(application, scale)
            signal_phase(application, "window-ready")

            x, y, distance = map(int, read_phase(output, "WORD_TABS_DRAG"))
            drag_stop(application, output, window, x, y, distance)
            signal_phase(application, "dragged")
            x, y, store_x, store_y, position = read_phase(output, "WORD_TABS_INPUT")
            enter_position(window, int(x), int(y), int(store_x), int(store_y), position)
            signal_phase(application, "typed")

            for action in ("rtl", "apply"):
                x, y = read_phase(output, f"WORD_DIRECTION_{action.upper()}")
                xdotool("mousemove", "--window", window, x, y, "click", 1)
                time.sleep(.18)
                signal_phase(application, action)
            read_phase(output, "WORD_DIRECTION_EDIT_OK")
            read_phase(output, "WORD_FIELD_LAYOUT_OK")
            read_phase(output, "WORD_FIELD_REFLOW_OK")
            read_phase(output, "WORD_CONTINUOUS_TAB_EDIT_OK")
            verify_field_clipboard(application, output)
            x, y = read_phase(output, "WORD_TABS_CELL")
            xdotool("mousemove", "--window", window, x, y, "click", 1)
            xdotool("key", "--clearmodifiers", "F2")
            time.sleep(.2)
            signal_phase(application, "cell")
            read_phase(output, "WORD_CONTINUOUS_CELL_TABS_OK")
            verify_page_caret(application, output, window)
            read_phase(output, "WORD_TABS_NATIVE_VERIFIED")
            if application.wait(timeout=5) != 0:
                raise RuntimeError("The desktop reported failure after the Word ruler verification")
            print(f"WORD_PARAGRAPH_TABS_X11_OK {expected_dpi} DPI, scale {scale}: alignment, undo, copy and caret movement.", flush=True)
        finally:
            for process in reversed(processes):
                if process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(timeout=2)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait(timeout=2)


if __name__ == "__main__":
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))

    def stop(signum, _frame):
        raise SystemExit(f"Word ruler verification interrupted by signal {signum}")

    signal.signal(signal.SIGTERM, stop)
    verify(Path(sys.argv[1]).resolve(strict=True), Path(sys.argv[2]).resolve(strict=True),
           int(sys.argv[3]) if len(sys.argv) > 3 else 96)
