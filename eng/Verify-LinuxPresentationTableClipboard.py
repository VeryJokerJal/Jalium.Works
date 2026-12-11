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
            return table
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
        widths = tuple(column.get("w") for column in table.findall("./{*}tblGrid/{*}gridCol"))
        heights = tuple(row.get("h") for row in table.findall("{*}tr"))
        tables.append((values, left_border.get("w") if left_border is not None else None, widths, heights))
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
        # From Cancel, tab through Match Destination to Keep Source.
        xdotool("key", "--clearmodifiers", "--delay", "100", "Tab", "Tab", "space")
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
        target = work / "slide-paste-destination.pptx"
        book = work / "sheet-paste-destination.xlsx"
        shutil.copyfile(presentation_fixture, deck)
        shutil.copyfile(presentation_fixture, target)
        shutil.copyfile(workbook_fixture, book)
        processes = []
        try:
            processes.append(subprocess.Popen(["openbox", "--sm-disable"], env=env, stdout=subprocess.DEVNULL))
            sender = start_document(
                desktop, work / "sender", deck, env, processes, {"powerPoint": {"zoom": 1, "slideNumber": 3}}
            )
            copied = copy_presentation_table(sender)
            left_border = copied["Rows"][0]["Cells"][0]["Style"]["Borders"]["Left"]
            if left_border["Line"] != 0:
                raise RuntimeError(f"Unexpected native projection of the source left border: {left_border!r}")
            original = copied["Presentation"]["Table"]
            if original["ColumnWidths"] != [568, 260] or [row["Height"] for row in original["Rows"]] != [68] * 4:
                raise RuntimeError("The clipboard lost the original PowerPoint table dimensions")
            print("X11 returned both the portable grid and the original PowerPoint table dimensions.", flush=True)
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
            if presentation in (sender, workbook):
                raise RuntimeError("PowerPoint paste requires a separate destination window")
            stage_x = (178 + WINDOW_WIDTH - 236) // 2
            xdotool("mousemove", "--window", presentation, stage_x, round(WINDOW_HEIGHT * .60), "click", 1)
            xdotool("key", "--clearmodifiers", "Escape")
            before = read_presentation_tables(target)
            expected = (EXPECTED_ROWS, "9525", ("7213600", "3302000"), ("863600",) * 4)
            if before != [expected]:
                raise RuntimeError(f"Unexpected source table geometry or border in the fixture: {before!r}")
            saved_at = target.stat().st_mtime_ns
            approve_table_paste(presentation, "PowerPoint", processes)
            xdotool("mousemove", "--window", presentation, stage_x, round(WINDOW_HEIGHT * .36), "click", 1)
            xdotool("key", "--clearmodifiers", "ctrl+s")

            def result():
                return read_presentation_tables(target) == [expected, expected]

            try:
                wait_for("PowerPoint did not preserve the copied table's cells, border and grid dimensions", result, processes)
            except RuntimeError as error:
                title = " ".join(xdotool("getactivewindow", "getwindowname", optional=True))
                raise RuntimeError(
                    f"{error}; target updated={target.stat().st_mtime_ns != saved_at}; "
                    f"active window={title!r}; original tables={before!r}; saved tables={read_presentation_tables(target)!r}"
                ) from error
            if deck.read_bytes() != presentation_fixture.read_bytes():
                raise RuntimeError("Copying the PowerPoint table modified the source deck")
            print("SLIDE_NATIVE_TABLE_PASTE_X11_OK: saved the editable table with exact border and grid dimensions.", flush=True)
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
