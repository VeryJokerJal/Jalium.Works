"""Drive the native print preview and tab rail with X11 input in the AOT verification session."""

from contextlib import contextmanager
import ctypes
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from tempfile import TemporaryDirectory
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


def wait_for(description, check, time_limit=10, *, pid=None, directory=None):
    deadline = time.monotonic() + time_limit
    while time.monotonic() < deadline:
        os.kill(application if pid is None else pid, 0)
        if result := check():
            return result
        time.sleep(0.15)
    raise RuntimeError(f"{description}. Current layout: {layout(directory)}")


def layout(directory=None):
    directory = profile if directory is None else directory
    try:
        return json.loads((directory / "workspace.json").read_text(encoding="utf-8-sig"))["layout"]["windows"]
    except (OSError, KeyError, json.JSONDecodeError):
        return []


def tab_names(saved):
    return [[Path(tab["key"]["path"]).stem for tab in window["tabs"]] for window in saved]


def wait_for_tabs(description, expected, **wait_options):
    def matches():
        saved = layout(wait_options.get("directory"))
        return saved if tab_names(saved) == expected else None

    return wait_for(description, matches, **wait_options)


def document_windows():
    return windows(r"^workbook-(budget|neighbor).*Jalium Works$")


def document_window(file_name, **wait_options):
    return wait_for(
        f"Did not find a window for {file_name}",
        lambda: next(iter(windows(rf"^{re.escape(file_name)}.*Jalium Works$")), None),
        **wait_options,
    )


def move_pointer(window, x, y):
    xdotool("mousemove", "--window", window, x, y)


@contextmanager
def x11_pixels():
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

    def read(window, x, y, width=1, height=1, step=1):
        all_planes, z_pixmap = -1, 2
        image = x11.XGetImage(display, int(window), x, y, width, height, all_planes, z_pixmap)
        if not image:
            raise RuntimeError(f"Cannot read the pixels of X11 client {window}")
        try:
            return tuple(x11.XGetPixel(image, ox, oy) for oy in range(0, height, step) for ox in range(0, width, step))
        finally:
            x11.XDestroyImage(image)

    try:
        yield read
    finally:
        x11.XCloseDisplay(display)


def cancel_png_settings(preview):
    # The dialog dims the existing client. Sample clear toolbar padding.
    with x11_pixels() as pixels:
        def toolbar_pixel():
            return pixels(preview, 8, 24)[0]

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


def drag_tab(source, target, x, y, cancel=False, check_target=None):
    xdotool("windowactivate", "--sync", source)
    move_pointer(source, TAB_LABEL_X, TAB_LABEL_Y)
    xdotool("mousedown", 1)
    try:
        move_pointer(source, TAB_LABEL_X + 24, TAB_LABEL_Y)
        time.sleep(0.12)
        move_pointer(target, x, y)
        time.sleep(0.2)
        if check_target is not None:
            check_target()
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


def recovered_input(recovery_id, directory=None):
    directory = profile if directory is None else directory
    recovery = directory / "Recovery" / (recovery_id.replace("-", "") + ".json")
    try:
        record = json.loads(recovery.read_text(encoding="utf-8-sig"))
        return record["model"]["sheets"][0]["cells"]["A1"]["input"]
    except (OSError, KeyError, IndexError, json.JSONDecodeError):
        return None


def stop_process(process):
    if process.poll() is not None:
        return
    process.terminate()
    try:
        process.wait(timeout=2)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=2)


@contextmanager
def file_clipboard(paths, wait_options):
    payload = ("\r\n".join(path.as_uri() for path in paths) + "\r\n").encode()
    owner = subprocess.Popen(
        ["xclip", "-quiet", "-in", "-selection", "clipboard", "-target", "text/uri-list"],
        stdin=subprocess.PIPE,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    try:
        with owner.stdin as stream:
            stream.write(payload)

        def selection_is_ready():
            offered = subprocess.run(
                ["xclip", "-out", "-selection", "clipboard", "-target", "text/uri-list"],
                capture_output=True,
                timeout=3,
            )
            return offered.returncode == 0 and offered.stdout == payload

        wait_for("The isolated X11 clipboard did not offer workbook files", selection_is_ready, **wait_options)
        yield
    finally:
        stop_process(owner)


def check_tab_capacity():
    executable = os.readlink(f"/proc/{application}/exe")
    with TemporaryDirectory(prefix="tab-capacity-", dir=profile) as scratch:
        directory = Path(scratch)
        source_path = directory / "capacity-source.xlsx"
        target_paths = [directory / f"capacity-receiver-{index:02d}.xlsx" for index in range(24)]
        source_path.write_bytes(original_neighbor)
        for path in target_paths:
            path.write_bytes(original_budget)

        target_tabs = [path.stem for path in target_paths]
        source_tabs = [source_path.stem]
        target_width = 1060

        # Restore the starting files without activating and rendering each workbook in turn.
        starting_paths = [source_path, *target_paths[:-1]]
        preferences = {
            "initialized": True,
            "openPaths": [str(path) for path in starting_paths],
            "activeDocument": {"path": str(target_paths[0])},
        }
        (directory / "workspace.json").write_text(json.dumps(preferences), encoding="utf-8")
        instance = subprocess.Popen([executable], env=os.environ | {"JALIUM_WORKS_DATA": str(directory)})
        wait_options = {"pid": instance.pid, "directory": directory}
        try:
            target = document_window(target_tabs[0], time_limit=150, **wait_options)
            wait_for_tabs("The capacity probe did not restore its starting files", [source_tabs + target_tabs[:-1]], **wait_options)
            xdotool("windowsize", "--sync", target, target_width, 710)
            xdotool("windowmove", target, 32, 35)
            drag_tab(target, target, 300, 280)
            wait_for_tabs("The capacity probe could not detach its source tab", [target_tabs[:-1], source_tabs], **wait_options)
            source = document_window(source_path.stem, **wait_options)
            xdotool("windowsize", "--sync", source, target_width, 710)
            xdotool("windowmove", source, 840, 240)

            with file_clipboard(target_paths[-1:], wait_options):
                xdotool("windowactivate", "--sync", target)
                xdotool("key", "--clearmodifiers", "ctrl+v")
                wait_for_tabs("Pasting the final workbook did not fill the receiving rail",
                              [target_tabs, source_tabs], time_limit=35, **wait_options)

            # Capture a real unsaved edit in the window whose only tab will be moved.
            edit = "9462"
            enter_a1(source, edit, commit=True)

            def retained_edit():
                saved = layout(directory)
                if tab_names(saved) != [target_tabs, source_tabs]:
                    return None
                recovery = saved[1]["tabs"][0]["key"].get("recoveryId")
                return recovery if recovery and recovered_input(recovery, directory) == edit else None

            recovery = wait_for("The full workspace or source edit was not restored", retained_edit, **wait_options)
            original_windows = managed_windows()
            geometry = [xdotool("getwindowgeometry", "--shell", item) for item in (target, source)]
            drop_x = 560
            with x11_pixels() as pixels:
                def hint_region():
                    # The hint is right-aligned below the rail, well away from the drop point.
                    return pixels(target, target_width - 176, 98, 160, 72, step=2)

                before = hint_region()

                def hint_is_visible():
                    return sum(first != after for first, after in zip(before, hint_region())) > 40

                def check_blocked_hover():
                    wait_for("The full window did not show its tab capacity hint", hint_is_visible, **wait_options)
                    move_pointer(target, drop_x, 280)
                    wait_for("The capacity hint did not clear outside the rail", lambda: not hint_is_visible(), **wait_options)
                    move_pointer(target, drop_x, TAB_LABEL_Y)
                    wait_for("The capacity hint did not return over the full tab rail", hint_is_visible, **wait_options)

                drag_tab(source, target, drop_x, TAB_LABEL_Y, check_target=check_blocked_hover)
                wait_for("The capacity hint did not clear after rejection", lambda: not hint_is_visible(), **wait_options)

            if (managed_windows() != original_windows
                    or [xdotool("getwindowgeometry", "--shell", item) for item in (target, source)] != geometry
                    or retained_edit() != recovery or source_path.read_bytes() != original_neighbor):
                raise RuntimeError("Dropping on a full rail changed the window placement, tabs, or unsaved source edit")

            xdotool("windowactivate", "--sync", target)
            xdotool("key", "--clearmodifiers", "ctrl+w")
            remaining = target_tabs[:-1]
            wait_for_tabs("Closing a tab did not make room in the receiving window", [remaining, source_tabs], **wait_options)
            drag_tab(source, target, drop_x, TAB_LABEL_Y)

            def moved_with_edit():
                saved = layout(directory)
                if len(saved) != 1:
                    return False
                names = tab_names(saved)[0]
                if names.count(source_path.stem) != 1 or [name for name in names if name != source_path.stem] != remaining:
                    return False
                key = saved[0]["tabs"][names.index(source_path.stem)]["key"]
                return key.get("recoveryId") == recovery and recovered_input(recovery, directory) == edit

            wait_for("The free slot did not accept the same tab and unsaved edit", moved_with_edit, **wait_options)
            wait_for("The emptied source window did not close", lambda: int(source) not in managed_windows(), **wait_options)
            if int(target) not in managed_windows() or source_path.read_bytes() != original_neighbor:
                raise RuntimeError("Accepting the tab replaced the target window or saved the source implicitly")
            print("TAB_CAPACITY_FEEDBACK_X11_OK: full rail showed and cleared its hint, preserved the source, and accepted the tab after a slot opened.", flush=True)
        finally:
            stop_process(instance)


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
check_tab_capacity()
