"""Select part of a PDF's text with real X11 input and read the clipboard."""

import ctypes
import os
from pathlib import Path
import resource
import signal
import subprocess
import sys
from tempfile import TemporaryDirectory
import time


PAGE_WIDTH, PAGE_HEIGHT = 520, 370
LINE = "left alpha bravo right"
LINE_LEFT, LINE_BASELINE, FONT_SIZE = 46, 230, 28
MARKS = ((44, 330, (249, 26, 152)), (476, 36, (13, 198, 220)))
WINDOW_WIDTH, WINDOW_HEIGHT = 1160, 820


def make_document():
    commands = [f"BT /F1 {FONT_SIZE} Tf {LINE_LEFT} {LINE_BASELINE} Td ({LINE}) Tj ET\n"]
    for x, y, color in MARKS:
        red, green, blue = (channel / 255 for channel in color)
        commands.append(f"{red:.6f} {green:.6f} {blue:.6f} rg {x - 12} {y - 12} 24 24 re f\n")
    stream = "".join(commands).encode("ascii")
    objects = (
        b"<< /Type /Catalog /Pages 2 0 R >>",
        b"<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        (f"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PAGE_WIDTH} {PAGE_HEIGHT}] "
         "/Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>").encode("ascii"),
        b"<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>",
        f"<< /Length {len(stream)} >>\nstream\n".encode("ascii") + stream + b"endstream",
    )
    document = bytearray(b"%PDF-1.4\n")
    offsets = []
    for number, content in enumerate(objects, 1):
        offsets.append(len(document))
        document.extend(f"{number} 0 obj\n".encode("ascii") + content + b"\nendobj\n")
    xref = len(document)
    document.extend(f"xref\n0 {len(objects) + 1}\n0000000000 65535 f \n".encode("ascii"))
    for offset in offsets:
        document.extend(f"{offset:010} 00000 n \n".encode("ascii"))
    document.extend(f"trailer\n<< /Size {len(objects) + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n".encode("ascii"))
    return bytes(document)


def xdotool(*arguments, optional=False):
    result = subprocess.run(
        ["xdotool", *map(str, arguments)], capture_output=True, text=True, check=not optional, timeout=5
    )
    return result.stdout.split()


def wait_for(description, check, processes, limit=12):
    deadline = time.monotonic() + limit
    while time.monotonic() < deadline:
        for process in processes:
            if process.poll() is not None:
                raise RuntimeError(f"{description}: a child exited with code {process.returncode}")
        if value := check():
            return value
        time.sleep(0.15)
    raise RuntimeError(description)


def page_transform(width, centers):
    (left, top), (right, bottom) = centers
    scale_x = (right - left) / (MARKS[1][0] - MARKS[0][0])
    scale_y = (bottom - top) / (MARKS[0][1] - MARKS[1][1])
    if scale_x <= 0 or scale_y <= 0 or abs(scale_x - scale_y) > .08:
        return None
    # The reader centers this page with no side panels open. X11 can report
    # the new client size while the old frame is still visible after a resize.
    center = left + (PAGE_WIDTH / 2 - MARKS[0][0]) * scale_x
    if abs(width - WINDOW_WIDTH) > 16 or abs(center - width / 2) > 16:
        return None
    return left, top, scale_x, scale_y


def locate_paper(window, processes):
    # Each fiducial is part of the PDF, so it follows the real rendered page through layout and zoom.
    x11 = ctypes.CDLL("libX11.so.6")
    x11.XOpenDisplay.argtypes = (ctypes.c_char_p,)
    x11.XOpenDisplay.restype = ctypes.c_void_p
    x11.XCloseDisplay.argtypes = (ctypes.c_void_p,)
    x11.XGetImage.argtypes = (
        ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int, ctypes.c_int,
        ctypes.c_uint, ctypes.c_uint, ctypes.c_ulong, ctypes.c_int,
    )
    x11.XGetImage.restype = ctypes.c_void_p
    x11.XGetPixel.argtypes = (ctypes.c_void_p, ctypes.c_int, ctypes.c_int)
    x11.XGetPixel.restype = ctypes.c_ulong
    x11.XDestroyImage.argtypes = (ctypes.c_void_p,)
    display = x11.XOpenDisplay(None)
    if not display:
        raise RuntimeError("Cannot open the isolated X11 display")

    def read_marks():
        geometry = dict(item.split("=", 1) for item in xdotool("getwindowgeometry", "--shell", window) if "=" in item)
        width, height = int(geometry["WIDTH"]), int(geometry["HEIGHT"])
        all_planes, z_pixmap = -1, 2
        image = x11.XGetImage(display, int(window), 0, 0, width, height, all_planes, z_pixmap)
        if not image:
            return None
        candidates = [[], []]
        try:
            for y in range(0, height, 5):
                for x in range(0, width, 5):
                    pixel = x11.XGetPixel(image, x, y)
                    red, green, blue = (pixel >> 16) & 255, (pixel >> 8) & 255, pixel & 255
                    if abs(red - 249) <= 4 and abs(green - 26) <= 4 and abs(blue - 152) <= 4:
                        candidates[0].append((x, y))
                    if abs(red - 13) <= 4 and abs(green - 198) <= 4 and abs(blue - 220) <= 4:
                        candidates[1].append((x, y))
        finally:
            x11.XDestroyImage(image)

        centers = []
        for points in candidates:
            if len(points) < 4:
                return None
            x, y = zip(*points)
            centers.append(((min(x) + max(x)) / 2, (min(y) + max(y)) / 2))
        return page_transform(width, centers)

    try:
        return wait_for("The resized X11 window did not show the centered PDF page markers", read_marks, processes)
    finally:
        x11.XCloseDisplay(display)


def read_clipboard():
    try:
        result = subprocess.run(
            ["xclip", "-selection", "clipboard", "-out", "-target", "UTF8_STRING"], capture_output=True, timeout=1
        )
    except subprocess.TimeoutExpired:
        return ""
    return result.stdout.decode("utf-8", errors="replace") if result.returncode == 0 else ""


def paper_point(paper, x, y):
    left, top, scale_x, scale_y = paper
    return round(left + (x - MARKS[0][0]) * scale_x), round(top + (MARKS[0][1] - y) * scale_y)


def select_text(window, paper, first, last):
    def screen_point(index):
        # Courier's advance is 0.6 em. Both endpoints are inside their ink boxes.
        x = LINE_LEFT + (index + .5) * FONT_SIZE * .6
        y = LINE_BASELINE + FONT_SIZE * .22
        return paper_point(paper, x, y)

    start, end = screen_point(first), screen_point(last)
    xdotool("mousemove", "--window", window, *start, "mousedown", 1)
    try:
        for step in range(1, 5):
            x = round(start[0] + (end[0] - start[0]) * step / 4)
            y = round(start[1] + (end[1] - start[1]) * step / 4)
            xdotool("mousemove", "--window", window, x, y)
            time.sleep(.06)
    finally:
        xdotool("mouseup", 1)
    xdotool("key", "--clearmodifiers", "ctrl+c")


def verify(desktop, temporary_root):
    env = dict(os.environ)
    for name in ("WAYLAND_DISPLAY", "WAYLAND_SOCKET", "DBUS_SESSION_BUS_ADDRESS"):
        env.pop(name, None)
    env.update(NO_AT_BRIDGE="1", XDG_SESSION_TYPE="x11", JALIUM_WINDOW_SYSTEM="x11")
    with TemporaryDirectory(prefix="pdf-text-selection-", dir=temporary_root) as directory:
        profile = Path(directory)
        file = profile / "pdf-text-selection.pdf"
        source = make_document()
        file.write_bytes(source)
        (profile / "workspace.json").write_text('{"initialized":true,"recoveryEnabled":false}', encoding="utf-8")
        processes = []
        try:
            processes.append(subprocess.Popen(["openbox", "--sm-disable"], env=env, stdout=subprocess.DEVNULL))
            processes.append(subprocess.Popen([desktop, file], env=env | {"JALIUM_WORKS_DATA": str(profile)}))
            windows = wait_for(
                "The desktop did not open the PDF",
                lambda: xdotool("search", "--onlyvisible", "--name", r"^pdf-text-selection.*Jalium Works$", optional=True),
                processes,
                limit=25,
            )
            if len(windows) != 1:
                raise RuntimeError(f"Expected one PDF reader window, found {windows}")
            window = windows[0]
            xdotool("windowsize", "--sync", window, WINDOW_WIDTH, WINDOW_HEIGHT)
            xdotool("windowmove", window, 65, 55)
            xdotool("windowactivate", "--sync", window)
            paper = None
            for expected, backward in (("alpha bravo", False), ("bravo right", True)):
                first = LINE.index(expected)
                last = first + len(expected) - 1
                if backward:
                    first, last = last, first
                actual = ""

                def matches_clipboard():
                    nonlocal actual, paper
                    paper = locate_paper(window, processes)
                    select_text(window, paper, first, last)
                    actual = read_clipboard()
                    return actual == expected

                try:
                    wait_for(f"Did not copy PDF selection {expected!r}", matches_clipboard, processes, limit=6)
                except RuntimeError as error:
                    raise RuntimeError(f"{error}; clipboard: {actual!r}; PDF page origin/scale: {paper!r}") from error
            xdotool("mousemove", "--window", window, *paper_point(paper, 250, 170), "click", 1)
            xdotool("key", "--clearmodifiers", "ctrl+c")
            for _ in range(5):
                time.sleep(.15)
                actual = read_clipboard()
                if actual != "bravo right":
                    raise RuntimeError(f"Copying after clicking blank paper changed the clipboard: {actual!r}")
            if file.read_bytes() != source:
                raise RuntimeError("Selecting text modified the source PDF")
            print("PDF_TEXT_SELECTION_X11_OK: copied only the selected text with forward and reverse X11 drags.", flush=True)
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
        raise SystemExit(f"PDF selection verification interrupted by signal {signum}")

    signal.signal(signal.SIGTERM, stop)
    verify(*(Path(value).resolve(strict=True) for value in sys.argv[1:3]))
