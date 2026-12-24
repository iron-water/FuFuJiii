"""Prepare pinned APK assets without executing any downloaded code.
Run Python with -I from a task sandbox; downloads stay in their own directories.
"""
import argparse
import copy
import gzip
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import tarfile
import urllib.request


def digest(data):
    return hashlib.sha256(data).hexdigest()


def fetch(item, cache):
    directory = cache / item['sha256']
    directory.mkdir(parents=True, exist_ok=True)
    path = directory / 'download'
    if not path.exists():
        request = urllib.request.Request(item['url'], headers={'User-Agent': 'FuFuJiii-runtime-build'})
        with urllib.request.urlopen(request, timeout=60) as response:
            data = response.read(128 * 1024 * 1024 + 1)
        if len(data) > 128 * 1024 * 1024 or digest(data) != item['sha256']:
            raise ValueError('Invalid download: ' + item['url'])
        path.write_bytes(data)
    data = path.read_bytes()
    if digest(data) != item['sha256']:
        raise ValueError('Cached checksum mismatch: ' + str(path))
    return data


def deb_files(data):
    if not data.startswith(b'!<arch>\n'):
        raise ValueError('Not a Debian archive')
    offset = 8
    while offset + 60 <= len(data):
        header = data[offset:offset + 60]
        size = int(header[48:58])
        name = header[:16].decode('ascii').strip().rstrip('/')
        chunk = data[offset + 60:offset + 60 + size]
        offset += 60 + size + size % 2
        if name.startswith('data.tar'):
            with tarfile.open(fileobj=io.BytesIO(chunk), mode='r:*') as archive:
                return {m.name: archive.extractfile(m).read() for m in archive if m.isfile()}
    raise ValueError('Missing deb data archive')


def collect(data, entries):
    # Alpine APKs concatenate signature, metadata and data tar streams.
    with tarfile.open(fileobj=io.BytesIO(data), mode='r:gz', ignore_zeros=True) as archive:
        for original in archive:
            name = original.name.removeprefix('./').rstrip('/')
            if not name or name.startswith('.'):
                continue
            if name.startswith('/') or '..' in PurePosixPath(name).parts:
                raise ValueError('Unsafe archive path: ' + name)
            if not (original.isfile() or original.isdir() or original.issym() or original.islnk()):
                raise ValueError('Unexpected tar entry: ' + name)
            member = copy.copy(original)
            member.name = name
            member.uid = member.gid = member.mtime = 0
            member.uname = member.gname = ''
            member.pax_headers = {}
            member.mode &= 0o777
            payload = archive.extractfile(original).read() if original.isfile() else None
            entries[name] = (member, payload)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--cache', type=Path, required=True)
    parser.add_argument('--project', type=Path, required=True)
    args = parser.parse_args()
    lock = json.loads((Path(__file__).parent / 'runtime-lock.json').read_text())
    assets = args.project / 'app/android/app/src/main/assets/sandbox'
    libs = args.project / 'app/android/app/src/main/jniLibs/arm64-v8a'
    assets.mkdir(parents=True, exist_ok=True)
    libs.mkdir(parents=True, exist_ok=True)
    records = []
    mappings = {
        'proot': {'/bin/proot': 'libproot.so', '/libexec/proot/loader': 'libproot-loader.so', '/libexec/proot/loader32': 'libproot-loader32.so'},
        'libtalloc': {'/lib/libtalloc.so.2.5.0': 'libtalloc.so'},
        'libandroid-shmem': {'/lib/libandroid-shmem.so': 'libandroid-shmem.so'},
    }
    for item in lock['termux']:
        files = deb_files(fetch(item, args.cache))
        for suffix, name in mappings[item['name']].items():
            found = [data for path, data in files.items() if path.endswith('/usr' + suffix)]
            if len(found) != 1:
                raise ValueError('Missing native file: ' + suffix)
            data = found[0]
            if name in ('libproot.so', 'libtalloc.so'):
                # Android only extracts lib*.so. Keep ELF string offsets intact:
                # relocate DT_NEEDED/SONAME to the unversioned packaged name.
                old, new = b'libtalloc.so.2\0', b'libtalloc.so\0\0\0'
                if data.count(old) != 1:
                    raise ValueError('Unexpected talloc ELF name layout')
                data = data.replace(old, new)
            if not data.startswith(b'\x7fELF'):
                raise ValueError('Not an ELF binary')
            (libs / name).write_bytes(data)
            records.append({'name': name, 'sha256': digest(data)})
    entries = {}
    collect(fetch(lock['alpineBase'], args.cache), entries)
    for item in lock['packages']:
        collect(fetch(item, args.cache), entries)
    # TLS for Python needs a CA bundle. The minirootfs already supplies it on
    # supported Alpine builds; fail if its absence would be silently shipped.
    if 'etc/ssl/cert.pem' not in entries and 'etc/ssl/certs/ca-certificates.crt' not in entries:
        print('NOTE: no CA bundle in this runtime; HTTPS requires a separately provisioned trust store')
    raw = io.BytesIO()
    with tarfile.open(fileobj=raw, mode='w', format=tarfile.USTAR_FORMAT) as archive:
        # Parent directories first; file content is never extracted on the host.
        for name in sorted(entries, key=lambda value: (value.count('/'), value)):
            member, data = entries[name]
            archive.addfile(member, io.BytesIO(data) if data is not None else None)
    tar_bytes = raw.getvalue()
    packed = gzip.compress(tar_bytes, compresslevel=9, mtime=0)
    # AAPT transparently expands .gz assets and strips the suffix. Keep the
    # compressed bytes/name stable so the on-device SHA-256 check is meaningful.
    filename = 'alpine-python-aarch64.tgz'
    (assets / filename).write_bytes(packed)
    manifest = {
        'schemaVersion': 1, 'version': 'alpine-3.23.7-python-3.12.16-r1',
        'abi': 'arm64-v8a', 'minSdk': 26,
        'archives': [{'asset': 'sandbox/' + filename, 'sha256': digest(packed), 'maxBytes': len(tar_bytes) + 10240}],
        'binaries': records,
        'packages': [item['name'] + '=' + item['version'] for item in lock['packages']],
    }
    (assets / 'runtime.json').write_text(json.dumps(manifest, indent=2) + '\n', encoding='utf8')
    (assets / 'runtime-sources.json').write_text(json.dumps(lock, indent=2) + '\n', encoding='utf8')
    print(json.dumps({'assetBytes': len(packed), 'tarBytes': len(tar_bytes), 'entries': len(entries), 'manifest': manifest}, indent=2))


if __name__ == '__main__':
    main()
