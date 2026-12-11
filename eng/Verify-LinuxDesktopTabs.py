"""Drive the native desktop tab rail with X11 input in the AOT verification session."""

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


def enter_a1(window, value, commit):
    xdotool("windowactivate", "--sync", window)
    xdotool("key", "ctrl+Home", "F2")
    time.sleep(0.15)
    xdotool("key", "ctrl+a")
    xdotool("type", "--delay", 40, value)
    if commit:
        xdotool("key", "Return")


def saved_cells(path):
    try:
        with ZipFile(path) as archive:
            sheet = ET.fromstring(archive.read("xl/worksheets/sheet1.xml"))
        return tuple(
            sheet.findtext(f'.//{{*}}c[@r="{address}"]/{{*}}v')
            for address in ("A1", "B2")
        )
    except (OSError, BadZipFile, KeyError, ET.ParseError):
        return ()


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
wait_for_tabs("Initial tabs were not recorded", [[budget, neighbor]])
primary = document_window(neighbor)
print("Opened workbook-budget.xlsx in the native Linux desktop.", flush=True)

# Use the real workbook command and identify the native preview by its title.
source_before_preview = neighbor_path.read_bytes()
preview_title = rf"^{re.escape(neighbor)}(\.xlsx)? · 打印预览$"
xdotool("windowactivate", "--sync", primary)
xdotool("key", "ctrl+p")
preview = wait_for(
    "The workbook print command did not open a preview",
    lambda: next(iter(windows(preview_title)), None),
)
if preview == primary:
    raise RuntimeError("Workbook print preview did not open a separate window")
xdotool("windowactivate", "--sync", preview)
xdotool("key", "alt+F4")
wait_for("The workbook print preview did not close", lambda: not windows(preview_title))
wait_for_tabs("Print preview changed the workspace layout", [[budget, neighbor]])
if neighbor_path.read_bytes() != source_before_preview:
    raise RuntimeError("Opening print preview changed the workbook file")
print("EXCEL_PRINT_PREVIEW_OK: opened and closed the native workbook preview.", flush=True)

xdotool("windowsize", "--sync", primary, 1060, 710)
xdotool("windowmove", primary, 32, 35)
drag_tab(primary, primary, 580, TAB_LABEL_Y)
wait_for_tabs("Dragging the leading tab did not reorder the source rail", [[neighbor, budget]])

# Start with real unsaved input in the tab that will cross windows.
move_pointer(primary, TAB_LABEL_X, TAB_LABEL_Y)
xdotool("click", 1)
enter_a1(primary, "7418", commit=True)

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
enter_a1(primary, "5317", commit=False)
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
