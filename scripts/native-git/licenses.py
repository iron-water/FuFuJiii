"""Collect upstream notices and the material needed to rebuild this modified Git."""

from pathlib import Path
import shutil
import zipfile


SCRIPTS = ('build.ps1', 'build.py', 'verify.py', 'licenses.py', 'history_smoke.py')
MODIFIED = ('git.c', 'run-command.c', 'connect.c', 'ident.c')


def generate(source, archive, source_hash, binary, digest, ndk, date):
    directory = binary.parent
    bundle = directory / (source.name + '-source.zip')
    license_file = directory / 'LICENSE.git'
    notices = directory / 'NOTICE.git'
    shutil.copyfile(source / 'COPYING', license_file)
    parts = [f'''{source.name} for Android arm64-v8a (GPL version 2, see LICENSE.git)
Upstream release https://www.kernel.org/pub/software/scm/git/{archive.name}
SHA256 {source_hash}  {archive.name}
SHA256 {digest}  {binary.name}

Modified for local checkpoints on {date} (UTC) in {', '.join(MODIFIED)}.
The helper dispatches only local checkpoint builtins. External commands,
transport connections, lazy fetch and author domain lookups are disabled.
The library-style filename is for packaging an independent PIE executable.

Rebuild from {bundle.name} with Windows NDK {ndk} and WSL Ubuntu-26.04.
Unzip it and run from the extracted root in PowerShell 7
    pwsh ./scripts/native-git/build.ps1 -WorkDirectory .
The build uses the original tarball and applies the changes in build.py once.
The modified source files in modified/ are included for inspection.
''']
    for name in ('sha1dc/LICENSE.txt', 'reftable/LICENSE'):
        parts.append(name + '\n' + (source / name).read_text())
    header_groups = {}
    for name in ('khash.h', 'list.h', 'versioncmp.c', 'xdiff/xdiffi.c', 'xdiff/xemit.c',
                 'xdiff/xhistogram.c', 'xdiff/xmerge.c', 'xdiff/xpatience.c',
                 'xdiff/xprepare.c', 'xdiff/xutils.c'):
        text = (source / name).read_text()
        start = text.index('/*')
        comment = text[start:text.index('*/', start) + 2]
        header_groups.setdefault(comment, []).append(name)
    parts.extend(', '.join(paths) + '\n' + header for header, paths in header_groups.items())
    parts.append(Path('/usr/share/common-licenses/LGPL-2.1').read_text())
    notices.write_text('\n\n'.join(parts) + '\n', encoding='utf-8')
    with zipfile.ZipFile(bundle, 'w', compression=zipfile.ZIP_DEFLATED) as zf:
        zf.write(archive, archive.name, compress_type=zipfile.ZIP_STORED)
        for path in (license_file, notices):
            zf.write(path, path.name)
        for name in SCRIPTS:
            zf.write(Path(__file__).with_name(name), 'scripts/native-git/' + name)
        for name in MODIFIED:
            zf.write(source / name, 'modified/' + name)
    return (license_file, notices, bundle)
