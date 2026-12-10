"""Drive real Wayland tab gestures through a private Weston/Xvfb display."""

import argparse
from contextlib import contextmanager
from dataclasses import dataclass
import json
import os
from pathlib import Path
import re
import resource
import shutil
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile


# Same title-bar and tab-rail geometry as the X11 desktop proof.
TAB_X, TAB_Y = 112, 81
DRAG_NONE, DRAG_MOVE = 0, 2
WESTON_OUTPUT = re.compile(r"x11 output .* window id (\d+)")
TOPLEVEL = re.compile(
    r"View \d+ \(role xdg_toplevel, PID (\d+), surface ID (\d+), "
    r"top-level window '([^']*)'[^\n]*\n\s*position: \((-?\d+), (-?\d+)\)"
)


@dataclass(frozen=True)
class Toplevel:
    surface: int
    title: str
    x: int
    y: int


@dataclass(frozen=True)
class NativeDrag:
    device: str
    source: str
    offer: str
    target_enter: int

    @classmethod
    def entered(cls, trace, source, target, x, y):
        start = re.search(
            rf"(wl_data_device[#@]\d+)\.start_drag\((wl_data_source[#@]\d+),\s*"
            rf"wl_surface[#@]{source.surface},", trace,
        )
        if not start:
            return None
        enter = re.search(
            rf"{re.escape(start[1])}\.enter\([^,]+,\s*wl_surface[#@]{target.surface},\s*"
            rf"{x}(?:\.0+)?,\s*{y}(?:\.0+)?,\s*(wl_data_offer[#@]\d+)\)",
            trace[start.end():],
        )
        if enter:
            return cls(start[1], start[2], enter[1], start.end() + enter.end())
        return None

    def negotiated(self, trace, action):
        offer = re.escape(self.offer)
        target_events = trace[self.target_enter:]
        requests = re.findall(rf"{offer}\.set_actions\((\d+),\s*(\d+)\)", target_events)
        selected = re.findall(rf"{offer}\.action\((\d+)\)", target_events)
        # A new offer can start at None without the compositor sending action(0).
        return requests[-1:] == [(str(action), str(action))] and (
            selected[-1:] == [str(action)] or action == DRAG_NONE and not selected
        )

    def left_target(self, trace):
        events = re.findall(rf"{re.escape(self.device)}\.(enter|leave)\(", trace[self.target_enter:])
        return events[-1:] == ["leave"]

    def device_dropped(self, trace):
        return f"{self.device}.drop()" in trace[self.target_enter:]

    def source_event(self, trace, name):
        return f"{self.source}.{name}()" in trace[self.target_enter:]


def read_trace(path, offset=0):
    with path.open("rb") as stream:
        stream.seek(offset)
        return stream.read().decode("utf-8", errors="replace")


@contextmanager
def log_gesture_failure(protocol_log, description):
    offset = protocol_log.stat().st_size
    try:
        yield offset
    except (RuntimeError, OSError, subprocess.SubprocessError):
        relevant = [line for line in read_trace(protocol_log, offset).splitlines()
                    if "wl_data_" in line or "wl_keyboard" in line]
        print(f"--- {description} Wayland trace ---", flush=True)
        for line in relevant[-100:]:
            print(line, flush=True)
        raise


@contextmanager
def process(arguments, environment, log):
    with log.open("wb") as output:
        with subprocess.Popen(
            arguments, cwd=log.parent, env=environment, stdout=output, stderr=subprocess.STDOUT,
        ) as child:
            try:
                yield child
            finally:
                if child.poll() is None:
                    child.terminate()
                    try:
                        child.wait(timeout=3)
                    except subprocess.TimeoutExpired:
                        child.kill()


def tail(path, limit=8000):
    if not path.exists():
        return ""
    with path.open("rb") as stream:
        stream.seek(max(0, path.stat().st_size - limit))
        return stream.read().decode("utf-8", errors="replace")


def recovered_input(profile, recovery_id):
    recovery = profile / "Recovery" / (recovery_id.replace("-", "") + ".json")
    try:
        record = json.loads(recovery.read_text(encoding="utf-8-sig"))
        return record["model"]["sheets"][0]["cells"]["A1"]["input"]
    except (OSError, KeyError, IndexError, json.JSONDecodeError):
        return None


def saved_cells(path):
    try:
        with ZipFile(path) as package:
            sheet = ET.fromstring(package.read("xl/worksheets/sheet1.xml"))
        return tuple(
            sheet.findtext(f'.//{{*}}c[@r="{address}"]/{{*}}v')
            for address in ("A1", "B2")
        )
    except (OSError, BadZipFile, KeyError, ET.ParseError):
        return ()


class TabProbe:
    def __init__(self, application, output, environment, profile):
        self.application = application
        self.output = output
        self.environment = environment
        self.profile = profile

    def layout(self):
        try:
            data = json.loads((self.profile / "workspace.json").read_text(encoding="utf-8-sig"))
            return data["layout"]["windows"]
        except (OSError, KeyError, json.JSONDecodeError):
            return []

    def wait(self, description, check, timeout=10):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if self.application.poll() is not None:
                raise RuntimeError(f"The Wayland desktop exited with {self.application.returncode}.")
            if result := check():
                return result
            time.sleep(0.12)
        raise RuntimeError(f"{description}. Current layout: {self.layout()}")

    def wait_tabs(self, description, expected):
        def matches():
            layout = self.layout()
            actual = [
                [Path(tab["key"]["path"]).stem for tab in window["tabs"]]
                for window in layout
            ]
            return layout if actual == expected else None

        return self.wait(description, matches)

    def wait_saved(self, path, expected):
        try:
            self.wait(f"{path.name} did not save A1 and B2 as {expected}", lambda: saved_cells(path) == expected)
        except RuntimeError as error:
            raise RuntimeError(f"{error}. Saved A1 and B2: {saved_cells(path)}") from error

    def windows(self):
        scene = subprocess.run(
            ["weston-debug", "scene-graph"], env=self.environment, check=True,
            capture_output=True, text=True, timeout=4,
        ).stdout
        return [
            Toplevel(int(surface), title, int(x), int(y))
            for pid, surface, title, x, y in TOPLEVEL.findall(scene)
            if int(pid) == self.application.pid
        ]

    def window(self, title):
        return self.wait(
            f"Weston did not map the window for {title}",
            lambda: next((window for window in self.windows() if window.title.startswith(title)), None),
            timeout=35,
        )

    def input(self, *args):
        subprocess.run(["xdotool", *map(str, args)], check=True, timeout=8)

    def move(self, window, x, y):
        self.input("mousemove", "--window", self.output, window.x + x, window.y + y)

    def place(self, window, x, y):
        if (window.x, window.y) == (x, y):
            return window
        # Weston owns placement. Its Super+left binding moves the real toplevel.
        self.move(window, 200, 200)
        self.input("sleep", ".12", "keydown", "Super_L", "mousedown", 1, "sleep", ".12")
        try:
            self.input("mousemove", "--window", self.output, x + 200, y + 200, "sleep", ".15")
        finally:
            self.input("mouseup", 1, "keyup", "Super_L")
        return self.wait(
            f"Weston did not move native surface {window.surface}",
            lambda: next((item for item in self.windows()
                          if (item.surface, item.x, item.y) == (window.surface, x, y)), None),
        )

    def select_first_tab(self, window):
        self.move(window, TAB_X, TAB_Y)
        self.input("click", 1, "sleep", ".15")

    def drag(self, window, x, y, cancel=False):
        self.move(window, TAB_X, TAB_Y)
        self.input("mousedown", 1)
        try:
            self.move(window, TAB_X + 24, TAB_Y)
            time.sleep(0.15)
            self.move(window, x, y)
            time.sleep(0.25)
            if cancel:
                self.input("key", "Escape", "sleep", ".15")
        finally:
            self.input("mouseup", 1)

    def focus_grid(self, window):
        # The shared fixture shows ordinary cells below the ribbon at this point.
        self.move(window, 560, 390)
        self.input("click", 1, "sleep", ".15")

    def edit_a1(self, value, commit):
        self.input("key", "ctrl+Home", "sleep", ".12", "key", "F2", "sleep", ".15")
        self.input("key", "ctrl+a", *value)
        if commit:
            self.input("key", "Return")

    def drag_across(self, protocol_log, offset, source, target, x, y, action, description, leave=False):
        def trace():
            return read_trace(protocol_log, offset)

        def negotiated():
            events = trace()
            drag = NativeDrag.entered(events, source, target, x, y)
            return drag if drag and drag.negotiated(events, action) else None

        def has_source_focus():
            focus = re.findall(r"wl_keyboard[#@]\d+\.(enter|leave)\([^,]+,\s*wl_surface[#@](\d+)",
                               read_trace(protocol_log))
            return focus[-1:] == [("enter", str(source.surface))]

        self.select_first_tab(source)
        self.wait(description + " did not focus the native source surface", has_source_focus)
        self.move(source, TAB_X, TAB_Y)
        self.input("mousedown", 1)
        try:
            self.move(source, TAB_X + 24, TAB_Y)
            time.sleep(0.15)
            self.move(source, 300, 260)
            time.sleep(0.18)
            self.move(target, x, y)
            drag = self.wait(description + f" did not enter the target at ({x}, {y}) with action {action}", negotiated)
            if leave:
                # The bottom of this isolated Weston output is below both test toplevels.
                self.input("mousemove", "--window", self.output, 1520, 1350)
                self.wait(description + " did not leave the receiving rail", lambda: drag.left_target(trace()))
            before_release = trace()
            if drag.device_dropped(before_release) or drag.source_event(before_release, "destroy"):
                raise RuntimeError(description + " ended before the pointer button was released.")
        finally:
            self.input("mouseup", 1)

        self.wait(description + " did not destroy its native drag source",
                  lambda: drag.source_event(trace(), "destroy"))
        events = trace()
        if action == DRAG_MOVE and not leave:
            if not drag.device_dropped(events) or not drag.source_event(events, "dnd_finished"):
                raise RuntimeError(description + " did not complete a native drop.")
        else:
            if (drag.device_dropped(events) or drag.source_event(events, "dnd_drop_performed")
                    or drag.source_event(events, "dnd_finished")):
                raise RuntimeError(description + " unexpectedly delivered a native drop.")
            if not drag.source_event(events, "cancelled"):
                raise RuntimeError(description + " did not report native cancellation.")

    def assert_detached_stable(self, description, primary, secondary, budget, neighbor):
        # Rejected drags have no new workspace revision. Check both sources of truth
        # after the protocol has ended and during the subsequent dispatcher turns.
        for _ in range(6):
            surfaces = {window.surface: window.title for window in self.windows()}
            if (surfaces.keys() != {primary.surface, secondary.surface}
                    or not surfaces[primary.surface].startswith(budget)
                    or not surfaces[secondary.surface].startswith(neighbor)):
                raise RuntimeError(f"{description} changed the native toplevels: {surfaces}")
            layout = self.layout()
            tabs = [[Path(tab["key"]["path"]).stem for tab in window["tabs"]] for window in layout]
            if tabs != [[budget], [neighbor]]:
                raise RuntimeError(f"{description} changed tab ownership: {tabs}")
            time.sleep(0.15)

    def run(self, budget_path, neighbor_path, protocol_log):
        budget, neighbor = budget_path.stem, neighbor_path.stem
        original_budget, original_neighbor = budget_path.read_bytes(), neighbor_path.read_bytes()
        primary = self.window(neighbor)
        self.wait_tabs("Initial tabs were not recorded", [[budget, neighbor]])
        self.input("windowfocus", self.output)
        primary = self.place(primary, 72, 96)
        self.drag(primary, 580, TAB_Y)
        self.wait_tabs("Wayland in-window drag did not reorder the tabs", [[neighbor, budget]])
        self.select_first_tab(primary)
        self.edit_a1("7418", commit=True)

        self.drag(primary, 300, 280, cancel=True)
        if [window.surface for window in self.windows()] != [primary.surface]:
            raise RuntimeError("Canceling the tear-off created a native toplevel.")
        self.wait_tabs("Canceling the tear-off changed the workspace", [[neighbor, budget]])

        self.drag(primary, 300, 280)
        detached = self.wait_tabs("Tearing off the tab did not create a workspace", [[budget], [neighbor]])
        secondary = self.window(neighbor)
        if secondary.surface == primary.surface:
            raise RuntimeError("The detached tab still uses the original Wayland surface.")
        recovery_id = detached[1]["tabs"][0]["key"].get("recoveryId")
        if not recovery_id:
            raise RuntimeError("The detached workbook has no recovery identity.")
        self.wait("Detaching lost the edit", lambda: recovered_input(self.profile, recovery_id) == "7418")
        if neighbor_path.read_bytes() != original_neighbor:
            raise RuntimeError("Detaching saved the workbook implicitly.")

        secondary = self.place(secondary, 1580, 220)
        # Weston 13 owns the keyboard during native DnD. Leaving the target and
        # releasing on its background exercise native cancellation independently
        # of the local Escape gesture tested before handoff.
        for y, action, leave, description in (
            (TAB_Y, DRAG_MOVE, True, "Leaving the receiving rail for the desktop"),
            (390, DRAG_NONE, False, "Releasing over the receiving workbook body"),
        ):
            with log_gesture_failure(protocol_log, description) as offset:
                self.drag_across(protocol_log, offset, secondary, primary, 560, y, action, description, leave)
                self.assert_detached_stable(description, primary, secondary, budget, neighbor)

        self.select_first_tab(primary)
        self.window(budget)
        self.focus_grid(primary)
        self.edit_a1("5316", commit=True)

        def target_baseline():
            layout = self.layout()
            if not layout or not layout[0]["tabs"]:
                return None
            identity = layout[0]["tabs"][0]["key"].get("recoveryId")
            return identity if identity and recovered_input(self.profile, identity) == "5316" else None

        target_recovery = self.wait(
            "The receiving grid did not commit the focus-check value to A1", target_baseline, timeout=18,
        )
        self.focus_grid(primary)
        self.edit_a1("5317", commit=False)
        if recovered_input(self.profile, target_recovery) != "5316" or budget_path.read_bytes() != original_budget:
            raise RuntimeError("Preparing the receiving cell draft unexpectedly committed or saved it.")

        description = "Reattaching over the receiving rail"
        with log_gesture_failure(protocol_log, description) as offset:
            self.drag_across(protocol_log, offset, secondary, primary, 560, TAB_Y, DRAG_MOVE, description)
            reattached = self.wait_tabs("A drop on the first rail did not reattach the tab", [[budget, neighbor]])
            if (reattached[0]["tabs"][1]["key"].get("recoveryId") != recovery_id
                    or recovered_input(self.profile, recovery_id) != "7418"):
                raise RuntimeError("Reattaching the workbook lost its unsaved edit or recovery identity.")
            if budget_path.read_bytes() != original_budget or neighbor_path.read_bytes() != original_neighbor:
                raise RuntimeError("Moving the tab saved a workbook implicitly.")
            self.wait("The empty detached native toplevel did not close",
                      lambda: [window.surface for window in self.windows()] == [primary.surface])

        if reattached[0]["tabs"][0]["key"].get("recoveryId") != target_recovery:
            raise RuntimeError("The receiving workbook changed recovery identity.")
        self.wait(
            "The receiving workbook draft did not become the committed A1 value during transfer",
            lambda: recovered_input(self.profile, target_recovery) == "5317", timeout=18,
        )
        self.focus_grid(primary)
        self.input("key", "ctrl+s")
        self.wait_saved(neighbor_path, ("7418", "7439"))
        self.select_first_tab(primary)
        self.focus_grid(primary)
        self.input("key", "ctrl+s")
        self.wait_saved(budget_path, ("5317", "5338"))
        print("WAYLAND_TAB_REATTACH_OK: native drop closed the detached surface and both XLSX edits saved.", flush=True)


def check_desktop(executable, fixture, work):
    runtime = work / "rt"
    runtime.mkdir(mode=0o700)
    profile = work / "profile"
    profile.mkdir()
    (profile / "workspace.json").write_text('{"initialized":true}', encoding="utf-8")
    budget, neighbor = profile / "workbook-budget.xlsx", profile / "workbook-neighbor.xlsx"
    shutil.copyfile(fixture, budget)
    shutil.copyfile(fixture, neighbor)

    weston_log, weston_output = work / "weston.log", work / "weston-output.log"
    protocol_log = work / "desktop.log"
    compositor_env = os.environ | {"XDG_RUNTIME_DIR": str(runtime), "WAYLAND_DISPLAY": "tab"}
    compositor_env.pop("WAYLAND_SOCKET", None)
    desktop_env = compositor_env | {
        "JALIUM_WORKS_DATA": str(profile), "JALIUM_WINDOW_SYSTEM": "wayland",
        "NO_AT_BRIDGE": "1", "XDG_SESSION_TYPE": "wayland", "WAYLAND_DEBUG": "client",
        "TMPDIR": str(work), "XDG_CACHE_HOME": str(work / "cache"),
    }
    desktop_env.pop("DISPLAY", None)
    desktop_env.pop("DBUS_SESSION_BUS_ADDRESS", None)
    command = [
        "weston", "--backend=x11-backend.so", "--renderer=pixman", "--debug", "--no-config",
        "--width=2800", "--height=1500", "--idle-time=0",
        "--socket=tab", f"--log={weston_log}",
    ]
    try:
        with process(command, compositor_env, weston_output) as compositor:
            for _ in range(100):
                if compositor.poll() is not None:
                    raise RuntimeError("Weston exited before initializing its nested X11 output.")
                output = WESTON_OUTPUT.search(tail(weston_log))
                if output and (runtime / "tab").is_socket():
                    break
                time.sleep(0.05)
            else:
                raise RuntimeError("Weston did not initialize a Wayland socket and nested X11 output.")
            with process([executable, budget, neighbor], desktop_env, protocol_log) as application:
                TabProbe(application, output[1], desktop_env, profile).run(budget, neighbor, protocol_log)
    except (RuntimeError, OSError, subprocess.SubprocessError) as error:
        for log in (weston_log, weston_output, protocol_log):
            if content := tail(log):
                print(f"--- {log.name} ---\n{content}", flush=True)
        raise SystemExit(str(error)) from error


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("desktop", type=Path, help="published Linux desktop executable")
    parser.add_argument("fixture", type=Path, help="eng/compatibility/fixtures/workbook-budget.xlsx")
    parser.add_argument("--temporary-root", type=Path, help="parent for the isolated test files")
    parser.add_argument("--under-xvfb", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args()
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    for tool in ("xvfb-run", "weston", "weston-debug", "xdotool"):
        if not shutil.which(tool):
            parser.error(f"{tool} is required")
    desktop, fixture = args.desktop.resolve(strict=True), args.fixture.resolve(strict=True)
    if args.under_xvfb:
        if not os.environ.get("DISPLAY") or args.temporary_root is None:
            parser.error("the nested probe requires its isolated Xvfb display and temporary root")
        check_desktop(desktop, fixture, args.temporary_root)
        return

    with tempfile.TemporaryDirectory(prefix="wlt-", dir=args.temporary_root) as temporary:
        command = [
            "xvfb-run", "-a", "-s", "-screen 0 2900x1600x24 -dpi 96",
            sys.executable, Path(__file__).resolve(), desktop, fixture, "--under-xvfb",
            "--temporary-root", temporary,
        ]
        environment = os.environ | {"TMPDIR": temporary}
        raise SystemExit(subprocess.run(command, env=environment).returncode)


if __name__ == "__main__":
    main()
