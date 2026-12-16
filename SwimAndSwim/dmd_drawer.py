"""Standalone evaluation worker adapted from DMD Drawer v1.2.12."""
import json
from copy import deepcopy
from datetime import datetime, timezone
from dataclasses import asdict
NATIVE_SIZE = (912,1140)
"""Windows USB bridge for the Mightex Polygon1000 and Micro-Manager adapter."""

import ctypes as ct
import os
import re
import sys
from contextlib import suppress
from pathlib import Path

import numpy as np




class _DeviceProperties(ct.Structure):
    _fields_ = [
        ("module", ct.c_char * 32),
        ("version", ct.c_int * 3),
        ("has_config", ct.c_int),
    ]


class MightexUSB:
    name = "Mightex USB"
    size = NATIVE_SIZE

    @classmethod
    def open(cls, path):
        if sys.platform != "win32" or ct.sizeof(ct.c_void_p) != 8:
            raise RuntimeError("The Polygon SDK requires 64-bit Windows Python.")
        if path.name.lower() != "mt_polygon1000_sdk.dll":
            raise ValueError("Select MT_Polygon1000_SDK.dll from the PolyScan folder.")
        search_path = os.add_dll_directory(str(path.parent))
        try:
            return cls(ct.CDLL(str(path)), path.parent, search_path)
        except BaseException:
            search_path.close()
            raise

    def __init__(self, sdk, folder, search_path=None):
        self.sdk = sdk
        self.search_path = search_path
        self.index = 1
        self.initialized = self.connected = False
        for name, args in {
            "InitDevice": [ct.c_int],
            "UnInitDevice": [],
            "ConnectDev": [ct.c_int],
            "DisconnectDev": [ct.c_int],
            "SetDeGhostFlag": [ct.c_int, ct.c_int],
            "GetDevProperty": [ct.c_int, ct.POINTER(_DeviceProperties)],
            "LoadDevConfigFile": [ct.c_int, ct.c_char_p],
            "SetDevStaticImageFromMemory": [ct.c_int, ct.c_void_p, ct.c_int],
        }.items():
            function = getattr(sdk, f"MTPLG_{name}")
            function.argtypes, function.restype = args, ct.c_int
        try:
            count = sdk.MTPLG_InitDevice(-1)
            self.initialized = True
            if count < 0:
                self.check(count, "device scan")
            if count == 0:
                raise RuntimeError(
                    "The SDK found 0 Polygon1000 devices.\n\n"
                    "Close PolyScan, Micro-Manager, and any other DMD controller. "
                    "Check Task Manager for an earlier DMD Drawer Python process.\n"
                    "With the excitation source disabled, power-cycle the Polygon "
                    "and reconnect its USB cable directly to the PC.\n"
                    "If PolyScan also cannot detect it, check the device name and "
                    "status in Windows Device Manager. For a driver error, use "
                    "the Polygon1000 driver supplied with PolyScan.\n"
                    "Close PolyScan before retrying this connection."
                )
            if count != 1:
                raise RuntimeError(f"Expected one Polygon1000. The SDK found {count}.")
            self.check(sdk.MTPLG_ConnectDev(self.index), "USB connect")
            self.connected = True
            self.check(sdk.MTPLG_SetDeGhostFlag(self.index, 1), "deghost setup")
            self.note = self._load_configuration(folder)
        except BaseException:
            # The factory method owns the DLL search handle until initialization succeeds.
            self.search_path = None
            with suppress(RuntimeError, OSError):
                self.close()
            raise

    @staticmethod
    def check(code, operation):
        if code:
            raise RuntimeError(f"Mightex {operation} failed (SDK code {code}).")

    def _load_configuration(self, folder):
        info = _DeviceProperties()
        self.check(
            self.sdk.MTPLG_GetDevProperty(self.index, ct.byref(info)),
            "device properties",
        )
        if info.has_config:
            return ""
        module = info.module.decode("ascii", errors="replace")
        if re.fullmatch(r"[A-Za-z0-9_-]+", module):
            program_data = Path(os.environ.get("ProgramData", r"C:\ProgramData"))
            for directory in (folder, program_data / "Mightex" / "MTPLG Config"):
                path = directory / f"{module}.dcg"
                if path.is_file():
                    encoding = "mbcs" if sys.platform == "win32" else "utf-8"
                    self.check(
                        self.sdk.MTPLG_LoadDevConfigFile(
                            self.index, str(path).encode(encoding)
                        ),
                        "factory configuration",
                    )
                    return ""
        return "The SDK did not find the unit’s factory .dcg file."

    def display(self, mask):
        if not self.connected:
            raise RuntimeError("The USB session is closed.")
        if mask.shape != self.size[::-1] or mask.dtype != np.uint8:
            raise ValueError("The pattern must match the Polygon1000 native frame.")
        packed = np.packbits(mask, axis=1, bitorder="big")
        self.check(
            self.sdk.MTPLG_SetDevStaticImageFromMemory(
                self.index, packed.ctypes.data, 0
            ),
            "static pattern upload",
        )

    def close(self):
        errors = []
        try:
            if self.connected:
                self.connected = False
                code = self.sdk.MTPLG_DisconnectDev(self.index)
                if code:
                    errors.append(f"disconnect {code}")
        finally:
            try:
                if self.initialized:
                    self.initialized = False
                    code = self.sdk.MTPLG_UnInitDevice()
                    if code:
                        errors.append(f"uninitialize {code}")
            finally:
                if self.search_path:
                    self.search_path.close()
                    self.search_path = None
        if errors:
            raise RuntimeError("Mightex cleanup failed: " + ", ".join(errors))

    def blank(self):
        self.display(np.zeros(self.size[::-1], dtype=np.uint8))


"""Build the trial schedule and rasterize saved ROI polygons."""

import math
import random
from dataclasses import dataclass

import numpy as np
from PIL import Image, ImageDraw

INTERVAL_S = 5
REPEATS = 3


@dataclass(frozen=True)
class Stimulation:
    duration_s: float = 0.5
    frequency_hz: float | None = None

    def __post_init__(self):
        if not 0 < self.duration_s <= 1:
            raise ValueError(
                "Stimulation duration must be greater than 0 and at most 1 s."
            )
        if self.frequency_hz is not None and not (
            math.isfinite(self.frequency_hz) and self.frequency_hz > 0
        ):
            raise ValueError("Enter a positive pulse frequency.")

    def windows(self, onset):
        if self.frequency_hz is None:
            yield onset, onset + self.duration_s
            return
        period = 1 / self.frequency_hz
        for index in range(math.ceil(self.duration_s * self.frequency_hz)):
            start = index * period
            if start < self.duration_s:
                yield onset + start, onset + min(start + period / 2, self.duration_s)


def schedule(roi_ids, rng=None):
    if not roi_ids or len(set(roi_ids)) != len(roi_ids):
        raise ValueError("Evaluation needs at least one ROI with unique IDs.")
    rng = random.Random() if rng is None else rng
    trials = []
    for repeat in range(1, REPEATS + 1):
        order = list(roi_ids)
        rng.shuffle(order)
        for roi_id in order:
            trials.append(
                {
                    "roi_id": roi_id,
                    "repeat": repeat,
                    "onset_s": INTERVAL_S * (len(trials) + 1),
                }
            )
    return trials, INTERVAL_S * (len(trials) + 1)


def polygon_mask(points, size):
    points = np.asarray(points, dtype=float)
    if (
        points.ndim != 2
        or points.shape[1] != 2
        or len(points) < 3
        or not np.isfinite(points).all()
    ):
        raise ValueError("An ROI polygon needs at least three finite [x, y] vertices.")
    mask = Image.new("L", size)
    ImageDraw.Draw(mask).polygon(
        [tuple(map(int, point)) for point in np.rint(points)], fill=255
    )
    return np.asarray(mask)

"""Write JSON beside its destination before committing it."""

import json
import os
import tempfile
from contextlib import ExitStack
from pathlib import Path


def _stage(path, data, cleanup):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as output:
        staged = Path(output.name)
        cleanup.callback(staged.unlink, missing_ok=True)
        output.write(data)
        output.flush()
        os.fsync(output.fileno())
    return staged


def write_json(path, document, mirror=None):
    """Save a document and optionally a second, byte-identical copy.

    Stage both writes first. The brainmap sidecar is the authoritative copy.
    Restore the previous mirror if the sidecar cannot be replaced.
    """
    data = (json.dumps(document, indent=2, allow_nan=False) + "\n").encode()
    with ExitStack() as cleanup:
        primary = _stage(path, data, cleanup)
        if mirror is None:
            primary.replace(path)
            return
        copy = _stage(mirror, data, cleanup)
        backup = (
            _stage(mirror, mirror.read_bytes(), cleanup) if mirror.exists() else None
        )
        copy.replace(mirror)
        try:
            primary.replace(path)
        except OSError as error:
            try:
                if backup is None:
                    mirror.unlink()
                else:
                    backup.replace(mirror)
            except OSError as rollback:
                raise OSError(
                    f"Could not save {path} or restore {mirror}: {error}; {rollback}"
                ) from error
            raise

def utc_now():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds")


def session_plan(rois, size, stimulation, channels, quiet_s):
    trials, duration = schedule([roi["id"] for roi in rois["rois"]])
    return {
        "version": 1,
        "armed_at_utc": utc_now(),
        "triggered_at_utc": None,
        "roi_document": deepcopy(rois),
        "dmd_size": list(size),
        "stimulation": asdict(stimulation),
        "channels": list(channels),
        "quiet_s": quiet_s,
        "expected_duration_s": duration,
        "trials": trials,
        "pulses": [],
        "outcome": "waiting",
    }


import csv
import hashlib
import threading
import time
import traceback

# Stopwatch.GetTimestamp and QueryPerformanceCounter share a clock on Windows.
def counter():
    if os.name != "nt":
        return time.monotonic()
    ticks, freq = ct.c_longlong(), ct.c_longlong()
    if not ct.windll.kernel32.QueryPerformanceFrequency(ct.byref(freq)) or not ct.windll.kernel32.QueryPerformanceCounter(ct.byref(ticks)):
        raise OSError('No performance counter')
    return ticks.value / freq.value


def send(message):
    print('DRAWER ' + message, flush=True)


class Host:
    """The host owns the NI input. Only the host may start this sequence."""
    def __init__(self, rate):
        self.rate = rate
        self.stop = threading.Event()
        self.go = threading.Event()
        self.first = self.origin = self.t0 = None
        self.rows = 0
        self.error = None
        self.anchors = []
        self.last = counter()

    def listen(self):
        try:
            for line in os.fdopen(os.dup(sys.stdin.fileno()), 'r', encoding='utf-8-sig'):
                args = line.split()
                if args[0] == 'STOP':
                    self.rows = int(args[1])
                    return
                if args[0] != 'CLOCK' or len(args) != 7:
                    raise ValueError("Invalid acquisition message")
                origin, first, rows, acquired, ticks, freq = map(int, args[1:])
                now = counter()
                qpc = ticks / freq
                if abs(qpc - now) > 0.5 or first < 0 or origin < first or acquired < origin:
                    raise RuntimeError("Stale or invalid camera clock")
                self.last, self.rows = now, rows
                self.anchors.append((qpc, acquired))
                if not self.go.is_set():
                    self.origin, self.first = origin, first
                    self.t0 = qpc - (acquired - origin) / self.rate
                    self.go.set()
                elif self.first != first or self.origin != origin:
                    raise RuntimeError('Camera origin changed during acquisition')
            raise RuntimeError('Behavior process disconnected')
        except Exception as exc:
            self.error = str(exc)
        finally:
            self.stop.set()

    def wait(self, deadline):
        while not self.stop.is_set():
            now = counter()
            if now - self.last > 0.5:
                raise RuntimeError('No behavior clock update for 500 ms')
            if deadline <= now:
                return True
            self.stop.wait(min(.004, deadline-now))
        return False


def prepare(folder, path, baseline, rate):
    raw = (folder/'applied roi.json').read_bytes()
    doc = json.loads(raw.decode('utf-8-sig'))
    pattern = json.loads((folder/'dmd pattern.json').read_text(encoding='utf-8-sig'))
    corners = np.asarray(pattern['dmd_coordinates'], dtype=float)
    if (tuple(pattern['dmd_size']) != NATIVE_SIZE or corners.shape != (4,2)
            or not np.isfinite(corners).all() or not doc.get('affine_timestamp') or doc.get('version') != 1):
        raise ValueError('Invalid shared DMD calibration or ROI document')
    saved = doc.get('_calibration')
    if saved and any(pattern[k] != saved[k] for k in ('dmd_size','dmd_coordinates')):
        raise ValueError('ROI calibration differs from shared DMD pattern')
    stim = Stimulation()
    plan = session_plan(doc, NATIVE_SIZE, stim, ['Dev1/ai2','Dev1/ai3'], .1)
    # Replace the native first 5 s wait with the requested baseline.
    shift = baseline - INTERVAL_S
    for trial in plan['trials']:
        trial['onset_s'] += shift
    plan['expected_duration_s'] += shift
    plan.update(baseline_s=baseline, sample_rate_hz=rate, controller='Drawer USB via C#',
                timing='USB acknowledgments mapped to NI samples, no optical feedback')
    masks = {}
    for roi in doc['rois']:
        if not isinstance(roi['id'],str) or not roi['id'].strip() or not 1 <= roi['stack_id'] <= doc['dimensions'][0]:
            raise ValueError('Invalid ROI ID or plane')
        mask = polygon_mask(roi['dmd_coordinates'], NATIVE_SIZE)
        if not mask.any():
            raise ValueError('Empty DMD mask for '+roi['id'])
        masks[roi['id']] = mask
    with open(path+'.rois.json','xb') as stream:
        stream.write(raw)
    with open(path+'.order.csv','x',newline='',encoding='utf8') as stream:
        writer = csv.writer(stream)
        writer.writerow(['position','roi_number','roi_id','stack_id','class_id','roi_sha256','repeat','planned_on_s'])
        byid = {r['id']:(i,r) for i,r in enumerate(doc['rois'],1)}
        digest = hashlib.sha256(raw).hexdigest()
        for i,t in enumerate(plan['trials'],1):
            j,r = byid[t['roi_id']]
            writer.writerow([i,j,r['id'],r['stack_id'],r['class_id'],digest,t['repeat'],t['onset_s']])
    write_json(Path(path+'.evaluation.json'),plan)
    return stim, plan, masks


def play(device, host, stim, plan, masks, path):
    # Drawer v1.2.12 play loop with the host's camera epoch and cancellation.
    t0 = host.t0
    plan.update(triggered_at_utc=utc_now(), outcome='running', origin_ai=host.origin)
    for index, trial in enumerate(plan['trials'], 1):
        for on, off in stim.windows(trial['onset_s']):
            if not host.wait(t0+on):
                return
            if counter() >= t0+off:
                raise RuntimeError('Missed display deadline. No catch-up pulse sent.')
            item = dict(roi_id=trial['roi_id'],trial=index,planned_on_s=on,planned_off_s=off,
                        on_command_s=counter()-t0,on_s=None,off_s=None)
            plan['pulses'].append(item)
            try:
                if host.stop.is_set():
                    return
                device.display(masks[trial['roi_id']])
                item['on_s'] = counter()-t0
                if item['on_s'] >= off:
                    raise RuntimeError('Upload exceeded the scheduled window')
                complete = host.wait(t0+off)
            finally:
                device.blank()
                item['off_s'] = counter()-t0
            write_json(Path(path+'.evaluation.json'), plan)
            if not complete:
                return
    if not host.wait(t0+plan['expected_duration_s']):
        return
    plan['outcome'] = 'completed'
    host.wait(float('inf'))


def export(plan, host, path):
    # Map acknowledgments using nearby AI clock anchors, never synthesized TTLs.
    rate = host.rate
    events = [(0,0,0,'',0)]
    def sample(seconds):
        when = host.t0 + seconds
        qpc, value = min(host.anchors,key=lambda pair:abs(pair[0]-when))
        return max(events[-1][0], round(value + (when-qpc)*rate))
    for p in plan['pulses']:
        if p['on_s'] is None:
            continue
        i, rid = p['trial'],p['roi_id']
        p['on_ai'] = sample(p['on_s'])
        events.append((p['on_ai'],1,i,rid,round(1000*plan['stimulation']['duration_s'])))
        if p['off_s'] is None:
            events.append((max(p['on_ai'],host.first+host.rows),-1,i,rid,0))
        else:
            p['off_ai'] = sample(p['off_s'])
            events.append((p['off_ai'],0,i,rid,0))
    digest = hashlib.sha256(Path(path+'.order.csv').read_bytes()).hexdigest()
    with open(path+'.csv','x',newline='',encoding='utf8') as out:
        writer = csv.writer(out)
        writer.writerow('ai_sample command_on pulse_id roi_id requested_ms mode sample_rate_hz drawer_order_sha256'.split())
        for row in events:
            writer.writerow([*row,'Usb',rate,digest])
    with open(path+'.bin','xb') as out:
        for k in range(0,host.rows,65536):
            rows = np.empty(min(host.rows-k,65536),dtype=[('ai','<i8'),('on','i1'),('id','<i4'),('feedback','i1')])
            rows['ai'] = np.arange(len(rows))+host.first+k
            idx = np.searchsorted([e[0] for e in events],rows['ai'],side='right')-1
            rows['on'] = np.array([e[1] for e in events])[idx]
            rows['id'] = np.array([e[2] if e[1]==1 else 0 for e in events])[idx]
            rows['feedback'] = -1
            rows.tofile(out)
    plan["imaging_end_s"] = None if host.origin is None else (host.first+host.rows-host.origin)/rate
    plan.update(saved_samples=host.rows, first_saved_ai=host.first, origin_ai=host.origin,
                clock_anchors=host.anchors)
    write_json(Path(path+'.evaluation.json'),plan)
    return len(events[1::2]), events[1][0] if len(events)>1 else -1


def run(folder, path, sdk, baseline, rate, opener=MightexUSB.open):
    stim, plan, masks = prepare(folder,path,baseline,rate)
    host = Host(rate)
    device = opener(sdk)
    errors = []
    try:
        device.blank()
        plan['device_note'] = device.note
        threading.Thread(target=host.listen,daemon=True).start()
        send('READY')
        while not host.go.wait(.02):
            if host.stop.is_set():
                break
        if host.go.is_set() and not host.stop.is_set():
            play(device,host,stim,plan,masks,path)
        if host.error:
            raise RuntimeError(host.error)
    except BaseException as exc:
        errors.append(str(exc))
    finally:
        try:
            device.blank()
        except Exception as exc:
            errors.append('Blank unconfirmed: '+str(exc))
        try:
            device.close()
        except Exception as exc:
            errors.append('Disconnect error: '+str(exc))
        if errors:
            plan.update(outcome='error',error=' | '.join(errors))
        elif plan['outcome'] != 'completed':
            plan['outcome']='imaging_ended_early' if host.go.is_set() else 'cancelled'
        count,first = export(plan,host,path)
    if errors:
        raise RuntimeError(plan['error'])
    send(f"DONE {count} {first} {plan['outcome']}")


if __name__ == '__main__':
    try:
        folder,path,sdk,baseline,rate=sys.argv[1:]
        run(Path(folder),path,Path(sdk),int(baseline)/1000,int(rate))
    except BaseException as exc:
        traceback.print_exc()
        send('ERROR '+ascii(str(exc)))
        sys.exit(1)
