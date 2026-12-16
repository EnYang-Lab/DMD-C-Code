"""Startup-only test using the same pipe protocol as the C# host."""
from pathlib import Path
import base64
import os
import subprocess
import sys

log = Path(os.environ['TEMP']) / 'BehaveAndScanSPIM-check.txt'
print('Report:', log)
with log.open('w', encoding='utf8') as f:
    def report(text):
        print(text, flush=True)
        print(text, file=f, flush=True)
    report('Testing ' + sys.executable)
    report('Waiting for device initialization and shutdown (up to 5 minutes)...')
    worker = Path(__file__).with_name('dmd_bridge.py')
    sdk = r'C:\Program Files\Mightex\PolyScan\MT_Polygon1000_SDK.dll'
    p = subprocess.Popen([sys.executable, '-I', '-u', str(worker), sdk, '--bnc'],
                         stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    try:
        black = base64.b64encode(bytes(912 * 1140 // 8))
        trial = b'ARM 1000 ' + black + b'\nBLANK\n'
        output, _ = p.communicate(trial * 2 + b'QUIT\n', timeout=300)
    except subprocess.TimeoutExpired:
        p.kill()
        output, _ = p.communicate()
        report('Timeout. Test worker terminated. Blanking unconfirmed. Keep illumination off.')
    report(output.decode('utf8', 'replace'))
    lines = output.splitlines()
    if p.returncode == 0 and b'BNC_READY' in lines and lines.count(b'OK') == 4 and b'CLOSED' in lines:
        if any(line.startswith(b'MISSING_DCG ') for line in lines):
            report('WARNING: factory configuration unavailable. Verify geometry before use.')
        report('PASS: BNC setup and two blank arm/disarm cycles succeeded. No NI trigger sent. Optical state unverified.')
    else:
        report('FAIL: keep illumination off. Exit code ' + str(p.returncode))
        sys.exit(1)
