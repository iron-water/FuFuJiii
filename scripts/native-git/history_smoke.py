"""Exercise the ProjectHistory command sequence on a disposable, host-native build."""

import os
from pathlib import Path
import re
import stat
import subprocess
import tempfile

from verify import require


COMMANDS = {'init', 'add', 'ls-files', 'write-tree', 'rev-parse', 'commit-tree', 'update-ref',
            'for-each-ref', 'rev-list', 'merge-base', 'read-tree', 'diff'}


def check_contract(builtins, filename):
    missing = (COMMANDS | {'version'}) - set(builtins)
    require(not missing, f'missing ProjectHistory commands {missing}')
    # A git-* basename would dispatch a dashed builtin before parsing global options.
    require(filename == 'libfufujiii_git_exec.so', 'unexpected Android argv[0]')


def exercise(binary, version, builtins):
    # DrvFS permissions on /mnt/c cannot reliably model the executable bit.
    with tempfile.TemporaryDirectory(prefix='fufujiii-git-', dir='/tmp') as fixture:
        print(f'WSL disposable fixture {fixture}', flush=True)
        exercise_history(binary, version, builtins, Path(fixture))
    require(not Path(fixture).exists(), 'fixture cleanup failed')
    print('WSL disposable fixture removed', flush=True)


def exercise_history(binary, version, builtins, fixture):
    repo = fixture / 'history.git'
    root = fixture / 'project'
    repo.mkdir()
    root.mkdir()
    branch = 'refs/heads/history'
    env = {
        'HOME': str(repo), 'XDG_CONFIG_HOME': str(repo), 'GIT_CONFIG_NOSYSTEM': '1',
        'GIT_CONFIG_GLOBAL': str(repo / 'no-global-config'), 'GIT_ATTR_NOSYSTEM': '1',
        'GIT_TERMINAL_PROMPT': '0', 'GIT_NO_REPLACE_OBJECTS': '1', 'GIT_ALLOW_PROTOCOL': '',
        'GIT_AUTHOR_NAME': 'Workspace', 'GIT_COMMITTER_NAME': 'Workspace',
        'GIT_AUTHOR_EMAIL': 'local@workspace.invalid', 'GIT_COMMITTER_EMAIL': 'local@workspace.invalid',
        'LC_ALL': 'C', 'TZ': 'UTC',
    }
    options = ['--no-pager', f'--git-dir={repo}', f'--work-tree={root}', '-c', 'core.bare=false',
               '-c', f'core.hooksPath={repo}/disabled-hooks', '-c', 'core.fsmonitor=false',
               '-c', 'core.autocrlf=false', '-c', 'gc.auto=0', '-c', 'core.filemode=true',
               '-c', 'protocol.allow=never', '-c', 'submodule.recurse=false']
    seen = set()

    def run(cwd, *args):
        result = subprocess.run([binary, *args], cwd=cwd, env=env, stdin=subprocess.DEVNULL,
                                capture_output=True, timeout=60, umask=0o022)
        require(result.returncode == 0, f'{args}: {result.stderr!r}')
        return result.stdout.decode().strip()

    def git(command, *args):
        seen.add(command)
        return run(root, *options, command, *args)

    def tip():
        return git('for-each-ref', '--format=%(objectname)', branch)

    def capture():
        current = tip()
        git('add', '--all', '--', '.')
        modes = git('ls-files', '--format=%(objectmode)').splitlines()
        require(modes and '160000' not in modes, 'unexpected index modes')
        tree = git('write-tree')
        if current and git('rev-parse', '--verify', current + '^{tree}') == tree:
            return current
        parent = ['-p', current] if current else []
        commit = git('commit-tree', tree, *parent, '-m', 'Workspace checkpoint')
        require(re.fullmatch('[0-9a-f]{40}', commit), 'unexpected checkpoint ID')
        git('update-ref', branch, commit, current or '0' * 40)
        return commit

    require(run(repo, '--version') == f'git version {version}', 'unexpected git version')
    (repo / 'workspace.lock').touch()
    run(repo, 'init', '--bare', '--initial-branch=history', '--template=', '.')
    seen.add('init')
    require((repo / 'HEAD').read_text().strip() == 'ref: ' + branch, 'wrong HEAD')
    (repo / 'info').mkdir(exist_ok=True)
    (repo / 'info/attributes').write_text('* -text -ident -filter -working-tree-encoding !eol\n')
    require(tuple(run(repo, '--list-cmds=builtins').splitlines()) == builtins, 'builtin table mismatch')
    require(not tip(), 'unexpected initial history')
    path = root / 'checkpoint.txt'
    left, right, link = (root / name for name in ('left', 'right', 'current'))
    left.write_bytes(b'left\n')
    right.write_bytes(b'right\n')

    def set_state(target, left_mode, right_mode, content):
        # The two target files change mode only. Their bytes are deliberately constant.
        path.write_bytes(content)
        left.chmod(left_mode)
        right.chmod(right_mode)
        link.unlink(missing_ok=True)
        link.symlink_to(target)

    def check_state(label, commit, target, left_mode, right_mode, content):
        require(link.is_symlink() and os.readlink(link) == target, f'{label} symlink')
        require(link.read_bytes() == (target + '\n').encode(), f'{label} linked bytes')
        require(path.read_bytes() == content, f'{label} checkpoint bytes')
        modes = [stat.S_IMODE(p.lstat().st_mode) for p in (left, right)]
        require(modes == [left_mode, right_mode], f'{label} file modes {modes}')
        expected = {'current': '120000', 'left': f'100{left_mode:o}', 'right': f'100{right_mode:o}'}
        rows = run(root, *options, 'ls-tree', '--format=%(path) %(objectmode)', commit,
                   '--', 'current', 'left', 'right')
        require(dict(row.split() for row in rows.splitlines()) == expected, f'{label} tree modes')
        require(run(root, *options, 'cat-file', 'blob', commit + ':current') == target,
                f'{label} symlink blob')
        print(f'{label} {commit} current -> {target}, left={modes[0]:04o} right={modes[1]:04o}, '
              'tree, link and bytes verified', flush=True)

    state_a = ('left', 0o755, 0o644, b'before\r\n')
    state_b = ('right', 0o644, 0o755, b'after\n')
    set_state(*state_a)
    first = capture()
    check_state('capture A', first, *state_a)
    require(first == capture(), 'unchanged capture created a new commit')
    set_state(*state_b)
    second = capture()
    check_state('capture B', second, *state_b)
    require(first != second, 'expected a new commit')
    require(git('rev-list', '--max-count=50', branch, '--').splitlines() == [second, first],
            'unexpected history order')
    for commit in (first, second):
        git('merge-base', '--is-ancestor', commit, branch)
    diff = git('diff', '--no-ext-diff', '--no-textconv', '--no-color', first, second, '--')
    require('-before' in diff and '+after' in diff, 'unexpected diff')
    # Mirror RestoreAsync, which captures the current state before each two-tree checkout.
    for cycle in (1, 2):
        for direction, desired, state in [('rollback', first, state_a), ('forward', second, state_b)]:
            git('merge-base', '--is-ancestor', desired, branch)
            before = capture()
            require(before != desired, 'expected a different protection point')
            git('read-tree', '-m', '-u', before, desired)
            require(tip() == before, 'restore moved the protection branch')
            check_state(f'{direction} {cycle}', desired, *state)
    require(seen == COMMANDS, f'uncovered commands {COMMANDS - seen}')
    print(f'WSL Git {version}, argv[0]={binary.name}, {len(builtins)} builtins, '
          f'{len(seen)} ProjectHistory commands passed including byte-exact restore', flush=True)
