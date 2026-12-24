"""Read-only packaged-runtime check; no device access or installation.

Usage: python scripts/sandbox/verify_apk.py path/to/candidate.apk
Checks the actual ZIP entries, not just pre-build asset files (AAPT rewrites .gz).
"""
import argparse
import hashlib
import json
from pathlib import Path
import zipfile


def verify(apk: Path) -> dict:
    with zipfile.ZipFile(apk) as archive:
        manifest = json.loads(archive.read('assets/sandbox/runtime.json'))
        if manifest['schemaVersion'] != 1 or manifest['abi'] != 'arm64-v8a':
            raise ValueError('Unsupported runtime schema/ABI')
        checked = []
        for item in manifest['archives']:
            name = 'assets/' + item['asset']
            digest = hashlib.sha256(archive.read(name)).hexdigest()
            if digest != item['sha256']:
                raise ValueError(f'Packaged archive hash mismatch: {name}')
            checked.append(name)
        for item in manifest['binaries']:
            name = 'lib/arm64-v8a/' + item['name']
            digest = hashlib.sha256(archive.read(name)).hexdigest()
            if digest != item['sha256']:
                raise ValueError(f'Packaged binary hash mismatch: {name}')
            checked.append(name)
        launcher = archive.read('lib/arm64-v8a/libfufujiii_sandbox_exec.so')
        if launcher[:5] != b'\x7fELF\x02':
            raise ValueError('Missing ELF64 launcher')
        with apk.open('rb') as source:
            apk_hash = hashlib.file_digest(source, 'sha256').hexdigest()
        return {'apk': str(apk.resolve()), 'runtimeVersion': manifest['version'],
                'verifiedEntries': checked, 'launcher': 'ELF64',
                'apkSha256': apk_hash}


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('apk', type=Path)
    args = parser.parse_args()
    print(json.dumps(verify(args.apk), indent=2))
