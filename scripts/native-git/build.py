"""Build the local-only Git helper from a pinned release in WSL with a Windows NDK."""

import argparse
from datetime import datetime, timezone
import hashlib
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

import history_smoke
import licenses
from verify import verify_builtins, verify_elf

VERSION = '2.55.1'
ARCHIVE = f'git-{VERSION}.tar.xz'
SOURCE_SHA256 = '7bc345dba23c9089fa71bcf4e793d13d204fdc99b96abc118b3a29c18159eb16'
NDK_VERSION = '27.0.12077973'
API = 26
BINARY = 'libfufujiii_git_exec.so'
BUILTINS = ('add', 'cat-file', 'checkout-index', 'commit-tree', 'diff', 'for-each-ref', 'init',
            'log', 'ls-files', 'ls-tree', 'merge-base', 'read-tree', 'rev-list', 'rev-parse',
            'update-ref', 'version', 'write-tree')


def restrict_git(source):
    # Preserve upstream setup flags, including checkout-index's multiline entry.
    path = source / 'git.c'
    text = path.read_text()
    start = text.index('static struct cmd_struct commands[] = {\n')
    end = text.index('\n};', start)
    entries = [m for m in re.finditer(r'\{ "([^"]+)",[^{}]+\},', text[start:end])
               if m[1] in BUILTINS]
    if tuple(m[1] for m in entries) != BUILTINS:
        raise ValueError('unexpected Git command table')
    table = 'static struct cmd_struct commands[] = {\n'
    text = text[:start] + table + '\n'.join('\t' + m[0] for m in entries) + text[end:]
    # Only dispatch the selected builtins. Never resolve aliases or git-* from PATH.
    start = text.index('static int run_argv(struct strvec *args)\n{')
    end = text.index('\n}', start)
    text = text[:start] + '''static int run_argv(struct strvec *args)
{
	handle_builtin(args);
	die("command disabled in offline Git");''' + text[end:]
    start = text.index('\tcmd = argv[0];', text.index('int cmd_main('))
    text = text[:start] + '''\tfetch_if_missing = 0;
\tsetenv("GIT_ALLOW_PROTOCOL", "", 1);
\tsetenv("GIT_TERMINAL_PROMPT", "0", 1);
\tsetenv("GIT_PAGER", "cat", 1);
\tsetenv("GIT_TEMPLATE_DIR", "", 0);
\tsetenv("GIT_CONFIG_NOSYSTEM", "1", 0);
\tsetenv("GIT_CONFIG_GLOBAL", "/dev/null", 0);
''' + text[start:]
    path.write_text(text)

    # Disable even indirect launches (hooks, pagers, filters, SSH and helpers).
    # A missing author domain must never cause a DNS query.
    for filename, name, body in (
        ('run-command.c', 'int start_command', 'die("external commands disabled in offline Git");'),
        ('run-command.c', 'int sane_execvp', 'die("exec disabled in offline Git");'),
        ('connect.c', 'struct child_process *git_connect', 'die("transport disabled in offline Git");'),
        ('ident.c', 'int canonical_name', 'return -1;'),
    ):
        path = source / filename
        text = path.read_text()
        start = text.index('\n{\n', text.index(name + '(')) + 3
        end = text.index('\n}\n\n', start)
        path.write_text(text[:start] + '\t' + body + text[end:])


def compile_git(source, jobs, *, host=False):
    # Command-line make variables override Git's host uname and builtin list.
    # cmd_version is supplied by libgit.a (help.c), cmd_init_db by init-db.o.
    objects = ['builtin/' + ('init-db' if name == 'init' else name) + '.o'
               for name in BUILTINS if name != 'version']
    toolchain = (['CC=cc', 'AR=ar'] if host else [
        'uname_S=Android', 'uname_M=aarch64', f'CC=clang.exe --target=aarch64-linux-android{API}',
        'AR=llvm-ar.exe',
    ])
    subprocess.run([
        'make', '--jobserver-style=pipe', f'-j{jobs}', 'git', 'prefix=/nonexistent',
        *toolchain, 'BUILTIN_OBJS=' + ' '.join(objects),
        'NO_RUST=1', 'NO_CURL=1', 'NO_OPENSSL=1', 'NO_PERL=1', 'NO_PYTHON=1',
        'NO_GETTEXT=1', 'NO_ICONV=1', 'NO_TCLTK=1', 'NO_UNIX_SOCKETS=1',
        'NO_GECOS_IN_PWENT=1', 'NO_PTHREADS=1', 'CSPRNG_METHOD=arc4random',
        'HAVE_CLOCK_GETTIME=1', 'HAVE_CLOCK_MONOTONIC=1', 'HAVE_GETDELIM=1', 'HAVE_DEV_TTY=1',
        'DEFAULT_PAGER=cat', 'COMPUTE_HEADER_DEPENDENCIES=yes',
        'CFLAGS=-Os -ffunction-sections -fdata-sections -fPIE -D_FORTIFY_SOURCE=2 -fstack-protector-strong',
        'LDFLAGS=-pie -Wl,-z,max-page-size=16384,-z,relro,-z,now,--gc-sections,--no-undefined',
    ], cwd=source, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--work', type=Path, default=Path.cwd())
    parser.add_argument('--archive', type=Path)
    parser.add_argument('--verify-only', action='store_true')
    parser.add_argument('--check-history', action='store_true',
                        help='also exercise ProjectHistory on a temporary WSL build of the same sources')
    parser.add_argument('--output', type=Path)
    parser.add_argument('--ndk', required=True, type=Path)
    parser.add_argument('--jobs', type=int, choices=range(1, 17), default=6)
    args = parser.parse_args()
    if args.verify_only and args.check_history:
        parser.error('--check-history requires a source build')
    history_smoke.check_contract(BUILTINS, BINARY)
    work = args.work.resolve()
    archive = (args.archive or work / ARCHIVE).resolve()
    output = (args.output or work / 'out').resolve()
    ndk = args.ndk.resolve()
    revision = (ndk / 'source.properties').read_text()
    if f'Pkg.Revision = {NDK_VERSION}' not in revision.splitlines():
        raise ValueError(f'expected Android NDK {NDK_VERSION}')
    tools = ndk / 'toolchains/llvm/prebuilt/windows-x86_64/bin'
    for tool in ('clang.exe', 'llvm-ar.exe', 'llvm-strip.exe', 'llvm-readelf.exe', 'llvm-nm.exe'):
        if not (tools / tool).is_file():
            raise FileNotFoundError(tools / tool)
    os.environ['PATH'] = str(tools) + os.pathsep + os.environ['PATH']
    os.environ.update(LC_ALL='C', TZ='UTC')
    if args.verify_only:
        verify_elf(output / BINARY, API, VERSION)
        return
    work.mkdir(parents=True, exist_ok=True)
    stage = Path(tempfile.mkdtemp(prefix='git-build-', dir=work))
    print(f'Building in {stage}', flush=True)
    os.environ.update(TMP=str(stage), TEMP=str(stage), TMPDIR=str(stage),
                      WSLENV='TMP/p:TEMP/p:TMPDIR/p:' + os.environ.get('WSLENV', ''))
    # Work only on the exact bytes checked here, never on an existing source tree.
    pinned = stage / ARCHIVE
    shutil.copyfile(archive, pinned)
    if hashlib.sha256(pinned.read_bytes()).hexdigest() != SOURCE_SHA256:
        raise ValueError(f'SHA256 mismatch for {ARCHIVE}')
    subprocess.run(['tar', '-xJf', pinned, '--no-same-owner'], cwd=stage, check=True)
    source = stage / f'git-{VERSION}'
    restrict_git(source)
    date = datetime.now(timezone.utc).date().isoformat()
    for name in licenses.MODIFIED:
        with (source / name).open('a') as stream:
            stream.write(f'\n/* Modified {date} UTC for the offline Android checkpoint helper. */\n')
    if args.check_history:
        host = stage / 'host'
        host.mkdir()
        subprocess.run(['tar', '-xJf', pinned, '--no-same-owner'], cwd=host, check=True)
        host_source = host / source.name
        for name in licenses.MODIFIED:
            shutil.copyfile(source / name, host_source / name)
        compile_git(host_source, args.jobs, host=True)
        (host_source / 'git').rename(host / BINARY)
        history_smoke.exercise(host / BINARY, VERSION, BUILTINS)
    compile_git(source, args.jobs)
    verify_builtins(source / 'git', BUILTINS)
    subprocess.run(['llvm-strip.exe', '--strip-all', '-o', '../' + BINARY, 'git'], cwd=source, check=True)
    binary = stage / BINARY
    checksum = stage / (BINARY + '.sha256')
    checksum.write_bytes(hashlib.sha256(binary.read_bytes()).hexdigest().encode('ascii'))
    digest = verify_elf(binary, API, VERSION)
    materials = licenses.generate(source, pinned, SOURCE_SHA256, binary, digest, NDK_VERSION, date)
    output.mkdir(parents=True, exist_ok=True)
    for path in (*materials, binary, checksum):
        shutil.copyfile(path, output / path.name)
    print(f'Wrote helper, digest, licenses and source bundle to {output}')


if __name__ == '__main__':
    main()
