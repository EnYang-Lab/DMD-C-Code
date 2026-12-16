"""Local Polygon SDK worker. Run by BehaveAndScanSPIM over private stdin/stdout pipes."""
import sys
import time

started = time.monotonic()
starting = True

def stage(text):
    if starting:
        print(f"{time.monotonic()-started:.3f}s {text}", file=sys.stderr, flush=True)

stage("Python started: " + sys.executable + " " + sys.version.split()[0])
import base64
import ctypes as c
import os
from pathlib import Path
import re
import threading

SIZE = 912 * 1140 // 8
BLACK = bytes(SIZE)
I = c.c_int


class Properties(c.Structure):
    _fields_ = [('module', c.c_char * 32), ('version', I * 3), ('configured', I)]


class Sequence(c.Structure):
    _fields_ = [(k, c.c_uint if k == 'us' else I) for k in
                'bits count reserved1 trigger delay reserved2 us reserved3 edge'.split()]


class Marker(c.Structure):
    _fields_ = [(k, I) for k in 'enabled delay width edge reserved'.split()]


class Polygon:
    def __init__(self, path, bnc=False):
        if sys.platform != 'win32' or c.sizeof(c.c_void_p) != 8:
            raise RuntimeError('Select 64-bit Windows Python 3.8 or newer')
        if path.name.lower() != 'mt_polygon1000_sdk.dll' or not path.is_file():
            raise FileNotFoundError(str(path))
        self.search = os.add_dll_directory(str(path.parent))
        stage('Loading ' + str(path))
        self.sdk = c.CDLL(str(path))
        self.connected = self.sequence = self.started = False
        for name, args in {
            'InitDevice': [I], 'UnInitDevice': [], 'ConnectDev': [I],
            'DisconnectDev': [I], 'SetDeGhostFlag': [I,I],
            'GetDevProperty': [I,c.POINTER(Properties)],
            'LoadDevConfigFile': [I,c.c_char_p],
            'SetDevStaticImageFromMemory': [I,c.c_void_p,I],
        }.items():
            fn = getattr(self.sdk, 'MTPLG_' + name)
            fn.argtypes, fn.restype = args, I
        stage('Calling MTPLG_InitDevice')
        count = self.sdk.MTPLG_InitDevice(-1)
        stage('Device scan returned ' + str(count))
        try:
            if count != 1:
                raise RuntimeError(f'Expected one Polygon, SDK returned {count}. Close Drawer and PolyScan.')
            self.call('ConnectDev')
            self.connected = True
            self.call('SetDeGhostFlag', 1)
            info = Properties()
            self.call('GetDevProperty', c.byref(info))
            self.missing_config = None
            if not info.configured:
                name = info.module.decode('ascii')
                if not re.fullmatch('[A-Za-z0-9_-]+', name):
                    raise ValueError('Invalid Polygon module name')
                folders = [path.parent, Path(os.environ['ProgramData']) / 'Mightex' / 'MTPLG Config']
                if os.getenv('DMD_DCG_FOLDER'):
                    folders.insert(0, Path(os.environ['DMD_DCG_FOLDER']))
                for folder in folders:
                    config = folder / (name + '.dcg')
                    if config.is_file():
                        stage('Loading exact module configuration ' + str(config))
                        self.call('LoadDevConfigFile', str(config).encode('mbcs'))
                        break
                else:
                    self.missing_config = name + '.dcg'
                    stage('WARNING: missing factory configuration ' + self.missing_config)
            self.bnc = bnc
            if bnc:
                # TRIG OUT is session-wide. The SDK rejects changes during display.
                self.call('SetDevTrigSetting', Marker(1, 0, 1000, 1, 0))
            self.blank()
        except BaseException:
            self.close()
            raise

    def call(self, name, *args):
        if not starting and name in ('SetDevDisplayMode','SetDevPtnSetting','SetDevTrigSetting','SetDevPtnFromMemory','StartPattern'):
            print('Calling MTPLG_' + name, file=sys.stderr, flush=True)
        stage('Calling MTPLG_' + name)
        result = getattr(self.sdk, 'MTPLG_' + name)(1, *args)
        stage(name + ' returned ' + str(result))
        if result:
            raise RuntimeError(f'{name} failed, SDK code {result}')

    def show(self, frame):
        self.call('SetDevStaticImageFromMemory', c.c_char_p(frame), 0)

    def arm(self, frame, ms):
        if not self.bnc:
            raise RuntimeError('ARM requires BNC startup')
        self.call('SetDevDisplayMode', 1)
        self.sequence = True
        self.call('SetDevPtnSetting', Sequence(1, 1, 0, 2, 0, 0, ms * 1000, 0, 1))
        self.call('SetDevPtnFromMemory', 1, c.c_char_p(frame))
        self.started = True
        self.call('StartPattern')

    def blank(self):
        try:
            if self.sequence:
                try:
                    if self.started:
                        self.call('StopPattern')
                        self.started = False
                finally:
                    self.call('SetDevDisplayMode', 0)
                self.sequence = False
        finally:
            self.show(BLACK)

    def close(self):
        try:
            if self.connected:
                try:
                    self.blank()
                finally:
                    self.call('DisconnectDev')
        finally:
            stage('Calling MTPLG_UnInitDevice')
            self.sdk.MTPLG_UnInitDevice()
            self.search.close()


def reply(msg):
    print(msg, flush=True)


def serve(device):
    # Input may block indefinitely. Keep SDK access serialized and bound each exposure.
    gate = threading.Lock()
    timer = None
    errors = []

    def timeout(token):
        with gate:
            if timer is token:
                try:
                    device.blank()
                except Exception as exc:
                    errors.append(exc)

    try:
        global starting
        stage('Initial blank accepted. Sending READY')
        if getattr(device, 'missing_config', None):
            reply('MISSING_DCG ' + device.missing_config)
        reply('BNC_READY' if getattr(device, 'bnc', False) else 'READY')
        starting = False
        for line in sys.stdin.buffer:
            parts = line.split()
            with gate:
                if errors:
                    raise errors[0]
                if parts in ([b'QUIT'], [b'BLANK']):
                    if timer:
                        timer.cancel()
                        timer = None
                    if parts == [b'QUIT']:
                        break
                    device.blank()
                    reply('OK')
                    continue
                # One externally triggered pattern, held armed for a finite NI waveform.
                # Exposure remains the pulse width. Only the watchdog spans the train.
                train = parts[:1] == [b'TRAIN']
                if train:
                    if not device.bnc or len(parts) != 4:
                        raise ValueError('TRAIN requires BNC, width, duration and a pattern')
                    hold = int(parts[2])
                    if not 1 <= int(parts[1]) < hold <= 60000:
                        raise ValueError('Invalid train duration')
                    parts = [b'ARM', parts[1], parts[3]]
                if timer or len(parts) != 3 or parts[0] not in (b'ARM', b'USB'):
                    raise ValueError('Invalid command or missing BLANK')
                ms = int(parts[1])
                frame = base64.b64decode(parts[2], validate=True)
                if len(frame) != SIZE or not 1 <= ms <= 4294967:
                    raise ValueError('Invalid frame size or duration')
                if parts[0] == b'ARM':
                    device.arm(frame, ms)
                else:
                    device.show(frame)
                # BNC duration is set by firmware. Allow time for the host trigger.
                timer = threading.Timer((hold if train else ms) / 1000 + (0.5 if parts[0] == b'ARM' else 0),
                                        lambda: timeout(threading.current_thread()))
                timer.daemon = True
                timer.start()
                reply('OK')
    except Exception as exc:
        # Send the original error before disconnect, which can outlast the command timeout.
        print(repr(exc), file=sys.stderr, flush=True)
        reply('ERROR ' + ascii(str(exc)))
        raise SystemExit(1) from exc
    finally:
        with gate:
            if timer:
                timer.cancel()
                timer = None
            device.close()
    reply('CLOSED')


if __name__ == '__main__':
    try:
        serve(Polygon(Path(sys.argv[1]).resolve(), sys.argv[2:] == ['--bnc']))
    except Exception as error:
        print(repr(error), file=sys.stderr, flush=True)
        reply('ERROR ' + ascii(str(error)))
        sys.exit(1)
