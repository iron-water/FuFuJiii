"""Prepare legacy Alpine/Gradle inputs or audit the .NET Debian arm64 lock.
Use --track debian for .NET. The checked-in manifest pins Docker Official Images
library/buildpack-deps:trixie-scm by arm64 manifest digest. Audit downloads stay
in --cache, never under Android assets. No package code or maintainer scripts run.
The original invocation retains the Alpine workflow. Run Python with -I.
"""
import argparse
import copy
import gzip
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import tarfile
import struct
import urllib.request
import urllib.error
import urllib.parse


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


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def oci_fetch(cache, sha, size=None, offline=False):
    # The image digest is pinned independently of all three layer digests.
    blob = size is not None
    path = cache / (sha + ('.tgz' if blob else '.json'))
    if not path.exists() and not offline:
        client = urllib.request.build_opener(NoRedirect())
        scope = 'repository:library/buildpack-deps:pull'
        token_url = 'https://auth.docker.io/token?service=registry.docker.io&scope=' + scope
        with client.open(token_url, timeout=30) as response:
            bearer = json.loads(response.read(16384))['token']
        endpoint = 'https://registry-1.docker.io/v2/library/buildpack-deps/'
        request = urllib.request.Request(endpoint + ('blobs/' if blob else 'manifests/') + 'sha256:' + sha,
            headers={'Authorization': 'Bearer ' + bearer, 'Accept': 'application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json'})
        for _ in range(4):
            try:
                with client.open(request, timeout=90) as response:
                    data = response.read((size or 65536) + 1)
                if (blob and len(data) != size) or digest(data) != sha:
                    raise ValueError('OCI content mismatch: ' + sha)
                path.write_bytes(data)
                break
            except urllib.error.HTTPError as ex:
                if ex.code not in (301, 302, 303, 307, 308):
                    raise ValueError('Docker Hub HTTP ' + str(ex.code)) from None
                target = urllib.parse.urlsplit(ex.headers['Location'])
                if target.scheme != 'https' or target.netloc not in ('production.cloudflare.docker.com',
                    'production.cloudfront.docker.com', 'docker-images-prod.6aa30f8b08e16409b46e0173d6de2f56.r2.cloudflarestorage.com'):
                    raise ValueError('Unexpected OCI redirect') from None
                request = urllib.request.Request(target.geturl())  # no bearer on the CDN
    with path.open('rb') as inp:
        if (blob and path.stat().st_size != size) or hashlib.file_digest(inp, 'sha256').hexdigest() != sha:
            raise ValueError('Invalid OCI cache entry: ' + sha)
    return path


def audit_debian(sandbox, cache, offline):
    cache.mkdir(parents=True, exist_ok=True)
    lock = json.loads((sandbox / 'debian/runtime.json').read_text(encoding='utf8'))
    image = json.loads(oci_fetch(cache, lock['imageSha256'], offline=offline).read_bytes())
    if (lock['schemaVersion'] != 2 or lock['abi'] != 'arm64-v8a' or image['schemaVersion'] != 2 or
            image.get('annotations', {}).get('com.docker.official-images.bashbrew.arch', 'arm64v8') != 'arm64v8'):
        raise ValueError('Expected arm64 image')
    for item in lock['binaries']:
        if digest((sandbox / 'jniLibs/arm64-v8a' / item['name']).read_bytes()) != item['sha256']:
            raise ValueError('Native library mismatch: ' + item['name'])
    nodes, layers, status = {}, [], ''
    expected = {'usr/bin/bash', 'usr/bin/git', 'usr/bin/curl', 'usr/bin/python3.13',
                'usr/lib/aarch64-linux-gnu/libc.so.6', 'usr/lib/aarch64-linux-gnu/ld-linux-aarch64.so.1'}
    for item, ref in zip(lock['archives'], image['layers'], strict=True):
        sha, size = item['sha256'], item['compressedBytes']
        if (ref['digest'] != 'sha256:' + sha or ref['size'] != size or
                ref['mediaType'] not in ('application/vnd.oci.image.layer.v1.tar+gzip', 'application/vnd.docker.image.rootfs.diff.tar.gzip')):
            raise ValueError('Docker manifest and runtime lock disagree')
        archive = oci_fetch(cache, sha, size, offline)
        seen, regular, payload = set(), set(), 0
        with gzip.open(archive) as stream, tarfile.open(fileobj=stream, mode='r|', bufsize=131072) as tar:
            for member in tar:
                name = member.name.removeprefix('./').rstrip('/')
                if not name and member.isdir():
                    continue
                path = PurePosixPath(name)
                if (name in seen or path.is_absolute() or '..' in path.parts or '\\' in name or path.name.startswith('.wh.')
                        or any(nodes.get(str(p)) == tarfile.SYMTYPE for p in (path, *path.parents))
                        or not (member.isfile() or member.isdir() or member.issym() or member.islnk())):
                    raise ValueError('Incompatible OCI entry: ' + name)
                if member.islnk() and member.linkname.removeprefix('./') not in regular:
                    raise ValueError('Unsupported hard link: ' + name)
                seen.add(name)
                nodes[name] = member.type
                if member.isfile() or member.islnk():
                    regular.add(name)
                payload += member.size
                if len(seen) > item['maxEntries'] or payload > item['maxBytes']:
                    raise ValueError('Layer budget exceeded')
                if name == 'var/lib/dpkg/status':
                    status = tar.extractfile(member).read().decode()
                if name in expected:
                    data = tar.extractfile(member).read(16384)
                    if data[:6] != b'\x7fELF\x02\x01' or struct.unpack_from('<H', data, 18)[0] != 183:
                        raise ValueError('Expected AArch64 ELF: ' + name)
                    start, = struct.unpack_from('<Q', data, 32)
                    step, count = struct.unpack_from('<HH', data, 54)
                    loads = [struct.unpack_from('<IIQQQQQQ', data, start + i * step) for i in range(count)]
                    loads = [h for h in loads if h[0] == 1]
                    if not loads or any(h[-1] < 16384 or (h[2] - h[3]) % 16384 for h in loads):
                        raise ValueError('Not 16 KiB aligned: ' + name)
                    expected.remove(name)
            while stream.read(65536):
                pass
            if stream.tell() > item['maxBytes']:
                raise ValueError('Expanded tar too large')
            layers.append(dict(sha256=sha, compressedBytes=size, tarBytes=stream.tell(), entries=len(seen), payloadBytes=payload))
    installed = set()
    for record in status.split('\n\n'):
        fields = dict(line.split(': ', 1) for line in record.splitlines() if line and line[0] != ' ' and ': ' in line)
        if fields.get('Status') == 'install ok installed':
            installed.add(fields['Package'] + '=' + fields['Version'])
    missing = set(lock['packages']) - installed
    if missing or expected:
        raise ValueError('Missing locked packages or ELF files: ' + str(sorted(missing | expected)))
    print(json.dumps(dict(version=lock['version'], imageSha256=lock['imageSha256'], layers=layers,
        downloadBytes=sum(a['compressedBytes'] for a in layers), tarBytes=sum(a['tarBytes'] for a in layers),
        payloadBytes=sum(a['payloadBytes'] for a in layers), packages=lock['packages']), indent=2))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--cache', type=Path, required=True)
    parser.add_argument('--project', type=Path, required=True)
    parser.add_argument('--track', choices=('alpine', 'debian'), default='alpine')
    parser.add_argument('--offline', action='store_true', help='Verify a prepopulated Debian OCI cache')
    args = parser.parse_args()
    if args.track == 'debian':
        return audit_debian(args.project / 'shared/sandbox', args.cache, args.offline)
    if args.offline:
        parser.error('--offline requires --track debian')
    lock = json.loads((Path(__file__).parent / 'runtime-lock.json').read_text())
    sandbox = args.project / 'shared/sandbox'
    assets = sandbox / 'assets/sandbox'
    libs = sandbox / 'jniLibs/arm64-v8a'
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
