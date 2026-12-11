"""Drive the native print preview and tab rail with X11 input in the AOT verification session."""

import ctypes
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile


# The 50px title bar sits above the tab rail. This point is in the leading
# tab label, clear of both the Home button and the tab's close button.
TAB_LABEL_X, TAB_LABEL_Y = 112, 81


def xdotool(*arguments, optional=False):
    result = subprocess.run(
        ["xdotool", *map(str, arguments)],
        capture_output=True,
        text=True,
        check=not optional,
        timeout=5,
    )
    return result.stdout.split()


def windows(title):
    return xdotool("search", "--onlyvisible", "--name", title, optional=True)


def xprop(*arguments, optional=False):
    result = subprocess.run(
        ["xprop", *map(str, arguments)],
        capture_output=True,
        encoding="utf-8",
        errors="replace",
        env=os.environ | {"LC_ALL": "C"},
        check=not optional,
        timeout=5,
    )
    return result.stdout


def window_ids(property_line):
    # xprop prefixes the XIDs with “window id #”. Normalize to the decimal IDs from xdotool.
    return {int(value, 0) for value in re.findall(r"0[xX][0-9a-fA-F]+|[0-9]+", property_line.partition("#")[2])}


def managed_windows():
    return window_ids(xprop("-root", "_NET_CLIENT_LIST"))


def new_owned_windows(owner, baseline):
    result = []
    for window in managed_windows() - baseline:
        hints = xprop("-id", window, "WM_TRANSIENT_FOR", "WM_STATE", optional=True).splitlines()
        transient = next((line for line in hints if line.startswith("WM_TRANSIENT_FOR")), "")
        if window_ids(transient) == {owner} and any(line.strip() == "window state: Normal" for line in hints):
            result.append(window)
    return result


def wait_for(description, check, time_limit=10):
    deadline = time.monotonic() + time_limit
    while time.monotonic() < deadline:
        os.kill(application, 0)
        if result := check():
            return result
        time.sleep(0.15)
    raise RuntimeError(f"{description}. Current layout: {layout()}")


def layout():
    try:
        return json.loads((profile / "workspace.json").read_text(encoding="utf-8-sig"))["layout"]["windows"]
    except (OSError, KeyError, json.JSONDecodeError):
        return []


def wait_for_tabs(description, expected):
    def matches():
        saved = layout()
        actual = [
            [Path(tab["key"]["path"]).stem for tab in window["tabs"]]
            for window in saved
        ]
        return saved if actual == expected else None

    return wait_for(description, matches)


def document_windows():
    return windows(r"^workbook-(budget|neighbor).*Jalium Works$")


def document_window(file_name):
    return wait_for(
        f"Did not find a window for {file_name}",
        lambda: next(iter(windows(rf"^{re.escape(file_name)}.*Jalium Works$")), None),
    )


def move_pointer(window, x, y):
    xdotool("mousemove", "--window", window, x, y)


def cancel_png_settings(preview):
    # The dialog dims the existing client instead of creating a new X11 window.
    # Read one pixel in the left toolbar padding, clear of both text and the centered card.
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

    def toolbar_pixel():
        all_planes, z_pixmap = -1, 2
        image = x11.XGetImage(display, preview, 8, 24, 1, 1, all_planes, z_pixmap)
        if not image:
            raise RuntimeError("Cannot read the workbook preview toolbar")
        try:
            return x11.XGetPixel(image, 0, 0)
        finally:
            x11.XDestroyImage(image)

    try:
        uncovered = wait_for("The workbook preview toolbar did not render", toolbar_pixel)

        def open_settings():
            if toolbar_pixel() < uncovered:
                return True
            # The command can be disabled until pagination finishes.
            xdotool("key", "--clearmodifiers", "ctrl+shift+e")
            return False

        wait_for("The PNG export command did not show its settings dialog", open_settings)
        xdotool("key", "--clearmodifiers", "Escape")
        wait_for("Escape did not dismiss the PNG settings", lambda: toolbar_pixel() == uncovered)
    finally:
        x11.XCloseDisplay(display)


def drag_tab(source, target, x, y, cancel=False):
    xdotool("windowactivate", "--sync", source)
    move_pointer(source, TAB_LABEL_X, TAB_LABEL_Y)
    xdotool("mousedown", 1)
    try:
        move_pointer(source, TAB_LABEL_X + 24, TAB_LABEL_Y)
        time.sleep(0.12)
        move_pointer(target, x, y)
        time.sleep(0.2)
        if cancel:
            xdotool("key", "Escape")
    finally:
        xdotool("mouseup", 1)


def enter_first_column(window, value, commit, row=1):
    xdotool("windowactivate", "--sync", window)
    xdotool("key", "ctrl+Home", *(["Down"] * (row - 1)), "F2")
    time.sleep(0.15)
    xdotool("key", "ctrl+a")
    xdotool("type", "--delay", 40, value)
    if commit:
        xdotool("key", "Return")


def saved_sheet(path):
    try:
        with ZipFile(path) as archive:
            return ET.fromstring(archive.read("xl/worksheets/sheet1.xml"))
    except (OSError, BadZipFile, KeyError, ET.ParseError):
        return None


def saved_values(sheet, addresses):
    return tuple(sheet.findtext(f'.//{{*}}c[@r="{address}"]/{{*}}v') for address in addresses)


def saved_cells(path):
    sheet = saved_sheet(path)
    return saved_values(sheet, ("A1", "B2")) if sheet is not None else ()


def saved_text_split(path):
    sheet = saved_sheet(path)
    formula = sheet.find('.//{*}c[@r="A5"]/{*}f') if sheet is not None else None
    if formula is None:
        return None
    return (formula.text, formula.get("t"), formula.get("ref")), saved_values(sheet, ("A5", "B5", "A6", "B6"))


def recovered_input(recovery_id):
    recovery = profile / "Recovery" / (recovery_id.replace("-", "") + ".json")
    try:
        record = json.loads(recovery.read_text(encoding="utf-8-sig"))
        return record["model"]["sheets"][0]["cells"]["A1"]["input"]
    except (OSError, KeyError, IndexError, json.JSONDecodeError):
        return None


application = int(sys.argv[1])
profile, budget_path, neighbor_path = map(Path, sys.argv[2:5])
budget, neighbor = budget_path.stem, neighbor_path.stem
original_budget, original_neighbor = budget_path.read_bytes(), neighbor_path.read_bytes()

wait_for("Native desktop did not open its two workbooks", document_windows, time_limit=35)
initial_layout = wait_for_tabs("Initial tabs were not recorded", [[budget, neighbor]])
primary = document_window(neighbor)
print("Opened workbook-budget.xlsx in the native Linux desktop.", flush=True)

# Find the new visible transient using its native owner. X11 clients need not publish a PID
# and the xdotool title search depends on how the server exposes non-ASCII titles.
owner = int(primary)
baseline = managed_windows()
if owner not in baseline:
    raise RuntimeError(f"The workbook is not a managed X11 client: {owner}")
xdotool("windowactivate", "--sync", primary)
xdotool("key", "ctrl+p")
previews = wait_for(
    "The workbook print command did not show a new owned preview",
    lambda: new_owned_windows(owner, baseline),
)
if len(previews) != 1:
    raise RuntimeError(f"Expected one new workbook preview, found {previews}")
preview = previews[0]
title = " | ".join(xprop("-id", preview, "_NET_WM_NAME", "WM_NAME", optional=True).splitlines())
xdotool("windowactivate", "--sync", preview)
if xdotool("getactivewindow") != [str(preview)] or preview not in new_owned_windows(owner, baseline):
    raise RuntimeError(f"The workbook print preview lost activation or ownership: {preview}")
cancel_png_settings(preview)
if xdotool("getactivewindow") != [str(preview)] or preview not in new_owned_windows(owner, baseline):
    raise RuntimeError("Canceling PNG settings did not return focus to the workbook print preview")
print("EXCEL_PNG_SETTINGS_OK: opened and canceled PNG settings in the workbook print preview.", flush=True)
xdotool("key", "--clearmodifiers", "alt+F4")
wait_for("The workbook print preview did not close", lambda: preview not in managed_windows())
if owner not in managed_windows():
    raise RuntimeError("Closing print preview also closed the workbook window")
after_preview = wait_for_tabs("Print preview changed the workspace layout", [[budget, neighbor]])
if after_preview[0].get("activeTabIndex") != initial_layout[0].get("activeTabIndex"):
    raise RuntimeError("Print preview changed the active workbook tab")
if neighbor_path.read_bytes() != original_neighbor or budget_path.read_bytes() != original_budget:
    raise RuntimeError("Opening print preview changed a workbook file")
print(f"EXCEL_PRINT_PREVIEW_OK: opened and closed X11 client {preview} for {owner}. {title}", flush=True)

xdotool("windowsize", "--sync", primary, 1060, 710)
xdotool("windowmove", primary, 32, 35)
drag_tab(primary, primary, 580, TAB_LABEL_Y)
wait_for_tabs("Dragging the leading tab did not reorder the source rail", [[neighbor, budget]])

# Start with real unsaved input in the tab that will cross windows.
move_pointer(primary, TAB_LABEL_X, TAB_LABEL_Y)
xdotool("click", 1)
enter_first_column(primary, "7418", commit=True)

drag_tab(primary, primary, 300, 280, cancel=True)
time.sleep(0.35)
if document_windows() != [primary]:
    raise RuntimeError("Canceling the tear-off created another document window")
wait_for_tabs("Canceling the tear-off changed tab order", [[neighbor, budget]])

drag_tab(primary, primary, 300, 280)
detached = wait_for_tabs("Tearing off the tab did not create a second workspace", [[budget], [neighbor]])
secondary = document_window(neighbor)
if secondary == primary:
    raise RuntimeError("The detached tab still belongs to the source native window")
recovery_id = detached[1]["tabs"][0]["key"].get("recoveryId")
if not recovery_id or recovered_input(recovery_id) != "7418" or neighbor_path.read_bytes() != original_neighbor:
    raise RuntimeError("Detaching did not retain the unsaved workbook edit")

# Expose both rails before crossing onto the first window.
xdotool("windowsize", "--sync", secondary, 1040, 700)
xdotool("windowmove", secondary, 840, 240)
# Keep a pending editor buffer on the receiver as the incoming tab takes focus.
xdotool("windowactivate", "--sync", primary)
move_pointer(primary, TAB_LABEL_X, TAB_LABEL_Y)
xdotool("click", 1)
enter_first_column(primary, "5317", commit=False)
drag_tab(secondary, primary, 560, TAB_LABEL_Y)
reattached = wait_for_tabs("Dropping on the first rail did not move the tab back", [[budget, neighbor]])
if (reattached[0]["tabs"][1]["key"].get("recoveryId") != recovery_id
        or recovered_input(recovery_id) != "7418" or neighbor_path.read_bytes() != original_neighbor):
    raise RuntimeError("The moved tab lost its unsaved edit or saved it implicitly")
if budget_path.read_bytes() != original_budget:
    raise RuntimeError("Moving a tab implicitly saved the receiving workbook")
wait_for("Moving the last tab back did not destroy the empty detached window",
         lambda: not xdotool("getwindowgeometry", "--shell", secondary, optional=True))

xdotool("windowactivate", "--sync", primary)
xdotool("key", "ctrl+s")
wait_for("The transferred workbook did not save the edit and its recalculated formula",
         lambda: saved_cells(neighbor_path) == ("7418", "7439"))
move_pointer(primary, TAB_LABEL_X, TAB_LABEL_Y)
xdotool("click", 1)
xdotool("key", "ctrl+s")
wait_for("The receiving workbook did not save the pending edit and its recalculated formula",
         lambda: saved_cells(budget_path) == ("5317", "5338"))
print("Native Linux tab reorder, drag cancellation, detach, and reattach preserved both edits.", flush=True)

# Enter the text and formula through the grid's ordinary cell edit path.
enter_first_column(primary, "north,west;south,east", commit=True, row=3)
enter_first_column(primary, '=TEXTSPLIT(A3,",",";")', commit=True, row=5)
enter_first_column(primary, "left,right;near,far", commit=True, row=3)
xdotool("key", "ctrl+s")
expected = (('_xlfn.TEXTSPLIT(A3,",",";")', "array", "A5:B6"), ("left", "right", "near", "far"))
try:
    wait_for("TEXTSPLIT did not save its recalculated spill and dynamic formula",
             lambda: saved_text_split(budget_path) == expected)
except RuntimeError as error:
    raise RuntimeError(f"{error}; saved TEXTSPLIT content: {saved_text_split(budget_path)!r}") from error
print("EXCEL_TEXT_SPLIT_X11_OK: entered the formula and saved its recalculated two-dimensional spill.", flush=True)
