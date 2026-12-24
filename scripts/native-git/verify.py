"""Check the executable with the pinned NDK's ELF tools, without running target code."""

import hashlib
import re
import subprocess


def require(test, reason):
    if not test:
        raise ValueError(reason)


def inspect(binary, tool, *args):
    # Windows LLVM under WSL requires a relative input path and a Windows-backed cwd.
    proc = subprocess.run([tool, *args, binary.name], cwd=binary.parent, check=True,
                          capture_output=True, text=True)
    require(not proc.stderr, proc.stderr)
    return proc.stdout


def verify_builtins(linked, builtins):
    symbols = inspect(linked, 'llvm-nm.exe', '--defined-only', '--extern-only')
    actual = set(re.findall(r'^\w+ T (cmd_\w+)$', symbols, re.M))
    expected = {'cmd_' + name.replace('-', '_') for name in builtins if name != 'init'}
    expected.update(('cmd_init_db', 'cmd_main'))
    require(actual == expected, f'unexpected command symbols {actual ^ expected}')
    print('Linked builtins:', ', '.join(builtins))


def verify_elf(binary, api, version):
    data = binary.read_bytes()
    digest = hashlib.sha256(data).hexdigest()
    require(binary.with_name(binary.name + '.sha256').read_bytes() == digest.encode('ascii'),
            'invalid SHA256 or malformed checksum file')
    elf = inspect(binary, 'llvm-readelf.exe', '-hlndSW', '--dyn-syms')
    for pattern in (r'Class:\s+ELF64\b', r'Data:.*little endian', r'Type:\s+DYN\b',
                    r'Machine:\s+AArch64\b', r'\[Requesting program interpreter: /system/bin/linker64\]',
                    r'\(FLAGS_1\).*\bPIE\b', r'\(FLAGS\).*BIND_NOW', r'^\s*GNU_RELRO\s',
                    r'^\s*GNU_STACK\s+.*\sRW\s+0x', r'NT_ANDROID_TYPE_IDENT'):
        require(re.search(pattern, elf, re.M), f'missing ELF property {pattern}')
    require(not re.search(r'\((?:RPATH|RUNPATH|TEXTREL)\)|\.symtab\b|\.debug_', elf),
            'unexpected dynamic path, text relocation or unstripped section')
    note = re.search(r'NT_ANDROID_TYPE_IDENT\s+description data:\s*((?:[a-f0-9]{2} ){4})', elf)
    require(note and int.from_bytes(bytes.fromhex(note[1]), 'little') == api, 'wrong Android API note')
    require(version.encode() + b'\0' in data, 'Git version missing')
    entry = int(re.search(r'Entry point address:\s+(0x\w+)', elf)[1], 16)
    loads = re.findall(r'^\s*LOAD\s+(.+)$', elf, re.M)
    executable = False
    for row in loads:
        fields = row.split()
        offset, address, _, file_size, memory_size = (int(value, 16) for value in fields[:5])
        align = int(fields[-1], 16)
        flags = ''.join(fields[5:-1])
        require(align >= 16384 and align & (align - 1) == 0 and (address - offset) % align == 0,
                f'invalid LOAD alignment {row}')
        require(file_size <= memory_size and offset + file_size <= len(data), f'invalid LOAD bounds {row}')
        require(flags in ('R', 'RW', 'RE'), f'unsafe LOAD flags {row}')
        executable |= 'E' in flags and address <= entry < address + file_size
        print('LOAD', row)
    require(entry and executable, 'entry point outside executable LOAD')
    needed = sorted(re.findall(r'\(NEEDED\).*?\[([^\]]+)\]', elf))
    require(needed == ['libc.so', 'libdl.so', 'libz.so'], f'unexpected dependencies {needed}')
    imports = set(re.findall(r'\bUND[ \t]+(\w+)', elf))
    require({'__libc_init', 'symlink', 'readlink', 'chmod'} <= imports, 'missing required Android imports')
    forbidden = {s for s in imports if re.fullmatch(
        r'(?:exec\w*|posix_spawn\w*|system|popen|dlopen|dlsym|socket\w*|connect|bind|listen|accept\w*|'
        r'send(?:to|msg)?|recv(?:from|msg)?|getaddrinfo|getnameinfo|gethostby\w*|curl_\w*)', s)}
    require(not forbidden, f'forbidden network or external command imports {forbidden}')
    print(f'ELF64 AArch64 PIE, API {api}, entry {entry:#x}, {len(loads)} LOAD, {", ".join(needed)}')
    print(f'{binary.name}  {len(data)} bytes  SHA256 {digest}')
    return digest
