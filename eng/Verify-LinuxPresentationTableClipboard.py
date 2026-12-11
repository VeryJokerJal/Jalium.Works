"""Copy an editable slide table across distinct native X11 Works processes."""

import base64
import ctypes
import json
import os
from pathlib import Path
import resource
import shutil
import signal
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile
from tempfile import TemporaryDirectory


EXPECTED_ROWS = (
    ("评审范围", "决策"),
    ("主配色与字体", "确认方向"),
    ("关键触点的应用示例", "现场审阅"),
    ("交付物与验收范围", "冻结范围"),
)
TABLE_MIME = "application/x-jalium-clipboard-format-" + (
    base64.urlsafe_b64encode(b"Jalium Works Table 1").decode("ascii").rstrip("=")
)
WINDOW_WIDTH, WINDOW_HEIGHT = 1320, 900


def xdotool(*args, optional=False):
    result = subprocess.run(
        ["xdotool", *map(str, args)], capture_output=True, text=True, check=not optional, timeout=5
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


def start_document(desktop, profile, document, env, processes, editor_view=None):
    profile.mkdir()
    preferences = {
        "initialized": True,
        "openPaths": [str(document)],
        "activeDocument": {"path": str(document)},
    }
    if editor_view is not None:
        preferences["editorViews"] = [{"key": {"path": str(document)}, "view": editor_view}]
    (profile / "workspace.json").write_text(json.dumps(preferences), encoding="utf-8")
    processes.append(subprocess.Popen([desktop], env=env | {"JALIUM_WORKS_DATA": str(profile)}))
    windows = wait_for(
        f"The native desktop did not open {document.name}",
        lambda: xdotool("search", "--onlyvisible", "--name", rf"^{document.stem}.*Jalium Works$", optional=True),
        processes,
        limit=25,
    )
    if len(windows) != 1:
        raise RuntimeError(f"Expected one window for {document.name}, found {windows}")
    window = windows[0]
    xdotool("windowsize", "--sync", window, WINDOW_WIDTH, WINDOW_HEIGHT)
    xdotool("windowmove", window, 70, 70)
    xdotool("windowactivate", "--sync", window)
    return window


def selection(target):
    try:
        result = subprocess.run(
            ["xclip", "-selection", "clipboard", "-out", "-target", target], capture_output=True, timeout=2
        )
    except subprocess.TimeoutExpired:
        return b""
    return result.stdout if result.returncode == 0 else b""


def copy_presentation_table(sender):
    # The 178px navigator and 236px inspector flank the canvas. Slide 3's
    # table spans its center. Allow for the variable height of the ribbon.
    stage_x = (178 + WINDOW_WIDTH - 236) // 2
    deadline = time.monotonic() + 10
    positions = (0.60, 0.53, 0.66, 0.48)
    attempt = 0
    while time.monotonic() < deadline:
        fraction = positions[attempt % len(positions)]
        attempt += 1
        xdotool("mousemove", "--window", sender, stage_x, round(WINDOW_HEIGHT * fraction), "click", 1)
        # A cell click starts a cell selection. Escape leaves the whole table selected.
        xdotool("key", "--clearmodifiers", "Escape", "ctrl+c")
        if payload := selection(TABLE_MIME):
            table = json.loads(payload.rstrip(b"\0"))
            values = tuple(tuple(cell["Text"] for cell in row["Cells"]) for row in table["Rows"])
            if len(table["ColumnWidths"]) != 2 or values != EXPECTED_ROWS:
                raise RuntimeError(f"X11 delivered the Works table format with unexpected rows: {values!r}")
            return
        time.sleep(0.15)
    targets = selection("TARGETS").decode("utf-8", errors="replace").strip()
    raise RuntimeError(f"PowerPoint did not publish an editable X11 table selection; targets: {targets!r}")


def read_workbook_rows(path):
    try:
        with ZipFile(path) as archive:
            sheet = ET.fromstring(archive.read("xl/worksheets/sheet1.xml"))
            strings = (
                ET.fromstring(archive.read("xl/sharedStrings.xml")).findall("./{*}si")
                if "xl/sharedStrings.xml" in archive.namelist() else []
            )
    except (OSError, BadZipFile, KeyError, ET.ParseError):
        return ()

    def shared_text(node):
        return "".join(text.text or "" for text in node.findall(".//{*}t"))

    def read_cell(address):
        cell = sheet.find(f'.//{{*}}c[@r="{address}"]')
        if cell is None:
            return ""
        kind, value = cell.get("t"), cell.findtext("{*}v", "")
        if kind == "inlineStr":
            return shared_text(cell)
        if kind == "s":
            return shared_text(strings[int(value)])
        return value

    return tuple(tuple(read_cell(f"{column}{row}") for column in "AB") for row in range(1, 5))


def read_presentation_tables(path):
    try:
        with ZipFile(path) as archive:
            slide = ET.fromstring(archive.read("ppt/slides/slide3.xml"))
    except (OSError, BadZipFile, KeyError, ET.ParseError):
        return ()

    tables = []
    for table in slide.findall(".//{*}tbl"):
        values = tuple(
            tuple("".join(run.text or "" for run in cell.findall(".//{*}t")) for cell in row.findall("{*}tc"))
            for row in table.findall("{*}tr")
        )
        left_border = table.find("./{*}tr/{*}tc/{*}tcPr/{*}lnL")
        tables.append((values, left_border.get("w") if left_border is not None else None))
    return tables


def approve_table_paste(receiver, application, processes):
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

    def backdrop():
        # The paste review is an in-window modal that dims the surrounding chrome.
        all_planes, z_pixmap = -1, 2
        image = x11.XGetImage(display, int(receiver), 8, 82, 1, 1, all_planes, z_pixmap)
        if not image:
            raise RuntimeError(f"Cannot read the {application} window backdrop")
        try:
            return x11.XGetPixel(image, 0, 0)
        finally:
            x11.XDestroyImage(image)

    try:
        uncovered = wait_for(f"The native {application} window did not render", backdrop, processes)
        xdotool("key", "--clearmodifiers", "ctrl+v")
        wait_for(f"{application} did not show its table paste review", lambda: backdrop() < uncovered, processes)
        # The dialog starts at Cancel, then tabs to Match Destination and Keep Source.
        xdotool("key", "--clearmodifiers", "Tab", "Tab", "space")
        wait_for(f"{application} did not close its table paste review", lambda: backdrop() == uncovered, processes)
    finally:
        x11.XCloseDisplay(display)


def verify(desktop, presentation_fixture, workbook_fixture, temporary_root):
    env = dict(os.environ)
    for name in ("WAYLAND_DISPLAY", "WAYLAND_SOCKET", "DBUS_SESSION_BUS_ADDRESS"):
        env.pop(name, None)
    env.update(NO_AT_BRIDGE="1", XDG_SESSION_TYPE="x11", JALIUM_WINDOW_SYSTEM="x11")

    with TemporaryDirectory(prefix="presentation-table-clipboard-", dir=temporary_root) as directory:
        work = Path(directory)
        deck = work / "presentation-clipboard-source.pptx"
        target = work / "presentation-clipboard-target.pptx"
        book = work / "presentation-clipboard-target.xlsx"
        shutil.copyfile(presentation_fixture, deck)
        shutil.copyfile(presentation_fixture, target)
        shutil.copyfile(workbook_fixture, book)
        processes = []
        try:
            processes.append(subprocess.Popen(["openbox", "--sm-disable"], env=env, stdout=subprocess.DEVNULL))
            sender = start_document(
                desktop, work / "sender", deck, env, processes, {"powerPoint": {"zoom": 1, "slideNumber": 3}}
            )
            copy_presentation_table(sender)
            print("X11 returned the native clipboard format and four editable PowerPoint table rows.", flush=True)
            workbook = start_document(desktop, work / "workbook", book, env, processes)
            xdotool("mousemove", "--window", workbook, WINDOW_WIDTH // 2, WINDOW_HEIGHT // 2, "click", 1)
            xdotool("key", "--clearmodifiers", "ctrl+Home")
            approve_table_paste(workbook, "Excel", processes)
            xdotool("key", "--clearmodifiers", "ctrl+s")
            wait_for("Excel did not save the copied table to A1:B4", lambda: read_workbook_rows(book) == EXPECTED_ROWS, processes)
            print("PRESENTATION_TABLE_CLIPBOARD_X11_OK: pasted and saved the editable table in Excel.", flush=True)

            presentation = start_document(
                desktop, work / "presentation", target, env, processes, {"powerPoint": {"zoom": 1, "slideNumber": 3}}
            )
            stage_x = (178 + WINDOW_WIDTH - 236) // 2
            xdotool("mousemove", "--window", presentation, stage_x, round(WINDOW_HEIGHT * .60), "click", 1)
            xdotool("key", "--clearmodifiers", "Escape")
            approve_table_paste(presentation, "PowerPoint", processes)
            xdotool("key", "--clearmodifiers", "ctrl+s")
            # The native projection maps the fixture's .75pt border to .55pt (6985 EMU).
            # The generic HTML import would use the default .75pt border.
            wait_for(
                "PowerPoint did not save the native table and its clipboard border",
                lambda: (EXPECTED_ROWS, "6985") in read_presentation_tables(target),
                processes,
            )
            if deck.read_bytes() != presentation_fixture.read_bytes():
                raise RuntimeError("Copying the PowerPoint table modified the source deck")
            print("SLIDE_NATIVE_TABLE_PASTE_X11_OK: pasted and saved an editable drawing table in PowerPoint.", flush=True)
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
        raise SystemExit(f"Clipboard verification interrupted by signal {signum}")

    signal.signal(signal.SIGTERM, stop)
    verify(*(Path(value).resolve(strict=True) for value in sys.argv[1:5]))
