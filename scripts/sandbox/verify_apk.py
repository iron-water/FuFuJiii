"""Read-only packaged-runtime check; no device access or installation.

Usage: python scripts/sandbox/verify_apk.py path/to/candidate.apk [--track debian|alpine]
Checks the actual ZIP entries, not just pre-build asset files (AAPT rewrites .gz).
"""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import zipfile


def check_arm64(name, data):
    if data[:6] != b'\x7fELF\x02\x01' or struct.unpack_from('<H', data, 18)[0] != 183:
        raise ValueError(f'Expected AArch64 ELF64: {name}')
    start, = struct.unpack_from('<Q', data, 32)
    step, count = struct.unpack_from('<HH', data, 54)
    headers = [struct.unpack_from('<IIQQQQQQ', data, start + i * step) for i in range(count)]
    loads = [h for h in headers if h[0] == 1]
    if not loads or any(h[-1] < 16384 or (h[2] - h[3]) % 16384 for h in loads):
        raise ValueError(f'ELF not 16 KiB aligned: {name}')


def verify(apk: Path, track=None) -> dict:
    with zipfile.ZipFile(apk) as archive:
        manifest = json.loads(archive.read('assets/sandbox/runtime.json'))
        schema = manifest['schemaVersion']
        if schema not in (1, 2) or manifest['abi'] != 'arm64-v8a':
            raise ValueError('Unsupported runtime schema/ABI')
        if track is not None and schema != {'alpine': 1, 'debian': 2}[track]:
            raise ValueError(f'Runtime does not match requested track: {track}')
        checked = []
        if schema == 2:
            pinned = Path(__file__).resolve().parents[2] / 'shared/sandbox/debian/runtime.json'
            if manifest != json.loads(pinned.read_bytes()):
                raise ValueError('Debian runtime lock mismatch')
            allowed = {'assets/sandbox/runtime.json', 'assets/sandbox/launcher.sha256'}
            git = 'lib/arm64-v8a/libfufujiii_git_exec.so'
            git_hash = 'assets/sandbox/native-git.sha256'
            if git in archive.namelist() or git_hash in archive.namelist():
                allowed.add(git_hash)
                native = archive.read(git)
                check_arm64(git, native)
                if archive.read(git_hash).decode('ascii').strip().lower() != hashlib.sha256(native).hexdigest():
                    raise ValueError('Native Git SHA-256 mismatch')
                checked.append(git)
            files = [n for n in archive.namelist() if n.startswith('assets/sandbox/') and not n.endswith('/')]
            if len(files) != len(allowed) or set(files) != allowed or any('alpine-python' in n or n.endswith('/libproot-loader32.so') for n in archive.namelist()):
                raise ValueError('Unexpected runtime payload in .NET APK')
            checked.extend(sorted(allowed))
        for item in (manifest['archives'] if schema == 1 else ()):
            name = 'assets/' + item['asset']
            digest = hashlib.sha256(archive.read(name)).hexdigest()
            if digest != item['sha256']:
                raise ValueError(f'Packaged archive hash mismatch: {name}')
            checked.append(name)
        for item in manifest['binaries']:
            name = 'lib/arm64-v8a/' + item['name']
            data = archive.read(name)
            if schema == 2:
                check_arm64(name, data)
            digest = hashlib.sha256(data).hexdigest()
            if digest != item['sha256']:
                raise ValueError(f'Packaged binary hash mismatch: {name}')
            checked.append(name)
        launcher = archive.read('lib/arm64-v8a/libfufujiii_sandbox_exec.so')
        if launcher[:5] != b'\x7fELF\x02':
            raise ValueError('Missing ELF64 launcher')
        if schema == 2:
            check_arm64('launcher', launcher)
            if archive.read('assets/sandbox/launcher.sha256').decode('ascii').strip().lower() != hashlib.sha256(launcher).hexdigest():
                raise ValueError('Launcher SHA-256 mismatch')
            checked.append('lib/arm64-v8a/libfufujiii_sandbox_exec.so')
        with apk.open('rb') as source:
            apk_hash = hashlib.file_digest(source, 'sha256').hexdigest()
        return {'apk': str(apk.resolve()), 'runtimeVersion': manifest['version'],
                'verifiedEntries': checked, 'launcher': 'ELF64',
                'apkSha256': apk_hash}


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('apk', type=Path)
    parser.add_argument('--track', choices=('debian', 'alpine'), help='Require a specific release track')
    args = parser.parse_args()
    print(json.dumps(verify(args.apk, args.track), indent=2))
