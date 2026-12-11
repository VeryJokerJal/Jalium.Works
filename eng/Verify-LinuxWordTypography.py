"""Edit East Asian typography through the native Word paragraph pane and save a DOCX."""

import ctypes
from contextlib import contextmanager
import os
from pathlib import Path
import resource
import runpy
import shutil
import signal
import subprocess
import sys
from tempfile import TemporaryDirectory
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile


# Share the already verified X11 process, profile, window geometry, and polling helpers.
_desktop = runpy.run_path(str(Path(__file__).with_name("Verify-LinuxPresentationTableClipboard.py")))
xdotool = _desktop["xdotool"]
wait_for = _desktop["wait_for"]
start_document = _desktop["start_document"]
WIDTH, HEIGHT = _desktop["WINDOW_WIDTH"], _desktop["WINDOW_HEIGHT"]

SURFACE, PAPER, LINE, ACCENT = 0xFFFFFF, 0xF8F9F5, 0xDDE5DC, 0x226349
PANE_WIDTH = 322
WORD_NS = "http://schemas.openxmlformats.org/wordprocessingml/2006/main"
PARAGRAPHS = ("Corpus Word report", "Quarterly orders were confirmed.")


@contextmanager
def window_pixels(window):
    x11 = ctypes.CDLL("libX11.so.6")
    x11.XOpenDisplay.argtypes = (ctypes.c_char_p,)
    x11.XOpenDisplay.restype = ctypes.c_void_p
    x11.XGetImage.argtypes = (
        ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int, ctypes.c_int,
        ctypes.c_uint, ctypes.c_uint, ctypes.c_ulong, ctypes.c_int,
    )
    x11.XGetImage.restype = ctypes.c_void_p
    x11.XGetPixel.argtypes = (ctypes.c_void_p, ctypes.c_int, ctypes.c_int)
    x11.XGetPixel.restype = ctypes.c_ulong
    x11.XDestroyImage.argtypes = x11.XCloseDisplay.argtypes = (ctypes.c_void_p,)
    display = x11.XOpenDisplay(None)
    if not display:
        raise RuntimeError("Cannot read pixels on the isolated X11 display")

    def read(x, y, width, height, columns=None):
        image = x11.XGetImage(display, int(window), x, y, width, height, -1, 2)
        if not image:
            raise RuntimeError(f"Cannot read the Word window at {(x, y, width, height)}")
        try:
            sample = range(width) if columns is None else columns
            return [tuple(x11.XGetPixel(image, dx, dy) & 0xFFFFFF for dx in sample) for dy in range(height)]
        finally:
            x11.XDestroyImage(image)

    try:
        yield read
    finally:
        x11.XCloseDisplay(display)


def home_tools_top(pixels):
    start = 150
    colors = [row[0] for row in pixels(8, start, 1, 180)]
    # At the left gutter, the white tools follow the pale tab row and its separator.
    for index in range(16, len(colors) - 36):
        if (colors[index] == SURFACE and colors[index - 1] != SURFACE
                and colors[index - 12] == PAPER and colors[index + 34] == SURFACE):
            return start + index
    return None


def paragraph_button_x(pixels, tools_top):
    # Paragraph Format is the last button on the left side of this ribbon row.
    # Locate its ink so varying CJK fallback advances do not shift the click.
    start, width = 450, 360
    rows = pixels(start, tools_top + 9, width, 24)
    ink = [x for x in range(width) if any(row[x] < 0x808080 for row in rows)]
    if not ink:
        raise RuntimeError("The Word Home tools have no visible paragraph-format label")
    first = last = ink[-1]
    for column in reversed(ink[:-1]):
        if first - column > 12:
            break
        first = column
    if not 12 <= last - first <= 100 or last >= width - 2:
        raise RuntimeError(f"Unexpected paragraph-format label bounds in the Word ribbon: {(first, last)}")
    return start + (first + last) // 2


def combo_rows(pixels, tab_y):
    start = tab_y + 25
    # All four selectors request 34 DIP, with a 38 DIP minimum in the default
    # Jalium theme. Sample their center away from labels, arrows, and padding.
    rows = pixels(WIDTH - 220, start, 126, min(460, HEIGHT - 90 - start), (0, 60, 125))
    strokes = [
        y for y in range(2, len(rows) - 2)
        if rows[y][0] == rows[y][1] == rows[y][2] and 0x606060 < rows[y][0] < 0xFAFAFA
        and all(pixel > rows[y][0] for pixel in rows[y - 2] + rows[y + 2])
    ]
    edges = [y for index, y in enumerate(strokes) if index == 0 or y - strokes[index - 1] > 1]
    selectors = []
    index = 0
    while index + 1 < len(edges):
        first, second = edges[index:index + 2]
        index += 1
        if 31 <= second - first <= 40:
            selectors.append(start + (first + second) // 2)
            index += 1
    return selectors, [start + y for y in edges]


def click(window, x, y):
    xdotool("mousemove", "--window", window, x, y, "click", 1)


def choose(window, y, index):
    click(window, WIDTH - 145, y)
    # A pointer click opens and focuses the ComboBox. Escape closes the popup
    # without losing focus. Home and Down select by the documented item order.
    xdotool("key", "--clearmodifiers", "--delay", 120, "Escape", "Home", *(["Down"] * index))


def saved_typography(path):
    ns = {"w": WORD_NS}
    value = f"{{{WORD_NS}}}val"
    try:
        with ZipFile(path) as archive:
            document = ET.fromstring(archive.read("word/document.xml"))
            settings = ET.fromstring(archive.read("word/settings.xml")) if "word/settings.xml" in archive.namelist() else None
    except (OSError, BadZipFile, KeyError, ET.ParseError):
        return None

    paragraphs = document.findall("./w:body/w:p", ns)
    text = tuple("".join(node.text or "" for node in paragraph.findall(".//w:t", ns)) for paragraph in paragraphs)
    flags = tuple(tuple(node.get(value) for node in paragraph.findall("./w:pPr/w:autoSpaceDE", ns)) for paragraph in paragraphs)
    compression = tuple(node.get(value) for node in settings.findall("./w:characterSpacingControl", ns)) if settings is not None else ()
    return text, flags, compression


def format_document(window, path, processes):
    with window_pixels(window) as pixels:
        tools_top = wait_for("The Word Home toolbar did not render", lambda: home_tools_top(pixels), processes)
        button_x = paragraph_button_x(pixels, tools_top)
        click(window, WIDTH // 2, tools_top + 190)
        xdotool("key", "--clearmodifiers", "ctrl+Home")

        pane_start = WIDTH - PANE_WIDTH
        probe_y = tools_top + 200
        before = pixels(pane_start - 2, probe_y, 5, 1)[0]
        click(window, button_x, tools_top + 21)
        wait_for(
            f"The paragraph-format button at {(button_x, tools_top + 21)} did not open its right-side pane",
            lambda: LINE in (after := pixels(pane_start - 2, probe_y, 5, 1)[0]) and after != before,
            processes,
        )

        # Tools row (+45), pane top padding (+14), header (+32) and gap (+12), then its 34 DIP tabs.
        tab_y = tools_top + 120
        click(window, WIDTH - 65, tab_y)

        def east_asian_controls():
            selectors, _ = combo_rows(pixels, tab_y)
            return selectors if len(selectors) == 4 else None

        try:
            _, latin_spacing, _, compression = wait_for(
                "The Chinese typography tab did not display its four option selectors", east_asian_controls, processes,
            )
        except RuntimeError as error:
            raise RuntimeError(f"{error}; tab center y={tab_y}, observed selector centers and edges: {combo_rows(pixels, tab_y)}") from error

        choose(window, latin_spacing, 3)
        choose(window, compression, 2)

        def enabled_apply_y():
            top = HEIGHT - 140
            green = [top + offset for offset, row in enumerate(pixels(WIDTH - 24, top, 1, 110)) if row[0] == ACCENT]
            return (green[0] + green[-1]) // 2 if len(green) >= 12 else None

        apply_y = wait_for("The typography changes did not enable Apply", enabled_apply_y, processes)
        click(window, WIDTH - 49, apply_y)
        xdotool("key", "--clearmodifiers", "ctrl+s")

    expected = (PARAGRAPHS, (("0",), ()), ("compressPunctuation",))
    try:
        wait_for("Word did not save the chosen East Asian typography", lambda: saved_typography(path) == expected, processes)
    except RuntimeError as error:
        raise RuntimeError(f"{error}; DOCX typography: {saved_typography(path)!r}, expected {expected!r}") from error


def verify(desktop, fixture, temporary_root):
    env = dict(os.environ)
    for name in ("WAYLAND_DISPLAY", "WAYLAND_SOCKET", "DBUS_SESSION_BUS_ADDRESS"):
        env.pop(name, None)
    env.update(NO_AT_BRIDGE="1", XDG_SESSION_TYPE="x11", JALIUM_WINDOW_SYSTEM="x11")

    with TemporaryDirectory(prefix="word-typography-", dir=temporary_root) as directory:
        work = Path(directory)
        document = work / "word-typography.docx"
        shutil.copyfile(fixture, document)
        if saved_typography(document) != (PARAGRAPHS, ((), ()), ()):
            raise RuntimeError("The Word report fixture no longer has two plain paragraphs")
        processes = []
        try:
            processes.append(subprocess.Popen(["openbox", "--sm-disable"], env=env, stdout=subprocess.DEVNULL))
            window = start_document(desktop, work / "profile", document, env, processes)
            format_document(window, document, processes)
            print("WORD_EAST_ASIAN_TYPOGRAPHY_X11_OK: saved the selected paragraph and document settings to DOCX.", flush=True)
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
        raise SystemExit(f"Word typography verification interrupted by signal {signum}")

    signal.signal(signal.SIGTERM, stop)
    verify(*(Path(value).resolve(strict=True) for value in sys.argv[1:4]))
