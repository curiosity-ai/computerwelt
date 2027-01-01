#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
"""Probe VEX constraints directly on physical x86 hardware.

The probe covers 139 forms, every vvvv value, both L/W/B values, register and
memory forms, and both guest modes. It is an encoding oracle, not a semantic
correctness percentage. The checked-in unit fixture retains native #UD masks.
"""
import argparse
from collections import OrderedDict
import hashlib
import json
from pathlib import Path
import platform
import re
import subprocess


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--zig', required=True, type=Path)
    parser.add_argument('--out', required=True, type=Path)
    parser.add_argument('--runner', type=Path, help='kwemu-x64-isa-audit binary')
    parser.add_argument('--update-fixture', action='store_true')
    args = parser.parse_args()
    if platform.machine() != 'x86_64':
        raise RuntimeError('This oracle must execute directly on an x86-64 CPU')
    flags = Path('/proc/cpuinfo').read_text().split('flags', 1)[1].split('\n', 1)[0].split()
    if not {'avx2', 'f16c', 'aes'}.issubset(flags):
        raise RuntimeError('The physical CPU must support AVX2, F16C, and AES')
    root = Path(__file__).resolve().parents[2]
    out = args.out.resolve()
    out.mkdir(parents=True, exist_ok=True)
    source = root / 'test/x64-tools/x64-vex-encoding-probe.c'
    forms = OrderedDict()
    records = []
    for mode, target in [(64, 'x86_64-linux-musl'), (32, 'x86-linux-musl')]:
        binary = out / f'probe{mode}'
        subprocess.run([str(args.zig.resolve()), 'cc', '-O2', '-mavx2', '-target', target,
                        '-static', str(source), '-o', str(binary)], check=True)
        native = subprocess.check_output([str(binary)], text=True)
        (out / f'native{mode}.tsv').write_text(native)
        records.append(native)
        for line in native.splitlines():
            width, length, encoded, name, form, _, _, _, _, signal = line.split('\t')
            assert int(width) == mode
            name = name.removeprefix('UD_').removeprefix('VALID_')
            code = list(bytes.fromhex(encoded))
            vvvv = 15-((code[2] >> 3) & 15)
            l, w = (code[2] >> 2) & 1, code[2] >> 7
            b = ((~code[1]) >> 5) & 1
            index = vvvv*16 + l*8 + w*4 + (form == 'mem')*2 + b
            base = code + [0]*(6-len(code))
            base[1] |= 0x20
            base[2] &= 3
            base[4] |= 0xc0
            entry = forms.setdefault(name, dict(code=base, length=int(length), masks={32:0, 64:0}, seen=set()))
            assert entry['code'] == base
            assert (mode,index) not in entry['seen']
            entry['seen'].add((mode,index))
            if int(signal) == 4:
                entry['masks'][mode] |= 1 << index
    native_tsv = out / 'native.tsv'
    native_tsv.write_text(''.join(records))
    lines = ['// SPDX-License-Identifier: GPL-2.0-or-later', '// Copyright (C) 2026 Jeremy Su',
             '// Physical Intel CPU oracle: test/x64-tools/x64-vex-encoding-probe.c, x86-64 and i386.',
             '// Bits enumerate vvvv=0..15, L/W=0..1, register/memory, VEX.B=0..1.',
             'pub const cases = [_]struct { name: []const u8, bytes: [6]u8, len: u8, ud32: u256, ud64: u256 }{']
    for name, entry in forms.items():
        assert len(entry['seen']) == 512
        lines.append('    .{ .name = "%s", .bytes = .{%s}, .len = %d, .ud32 = 0x%064x, .ud64 = 0x%064x },' % (
            name, ','.join(hex(v) for v in entry['code']), entry['length'], entry['masks'][32], entry['masks'][64]))
    lines += ['};', '']
    fixture = '\n'.join(lines)
    generated = out / 'vex_encoding_cases.zig'
    generated.write_text(fixture)
    committed = root / 'src/x64/jit/vex_encoding_cases.zig'
    if args.update_fixture:
        committed.write_text(fixture)
    elif re.sub(r'\s', '', committed.read_text()) != re.sub(r'\s', '', fixture):
        raise RuntimeError('Physical CPU #UD masks differ from the checked-in fixture')
    result = dict(forms=len(forms), cases=len(forms)*512,
                  native_ud=sum(e['masks'][mode].bit_count() for e in forms.values() for mode in (32,64)),
                  unmapped_multiply_ud=6*16*2*2*2*2,
                  unmapped_saturation_ud=24*16*2*2*2*2,
                  source_sha256=hashlib.sha256(source.read_bytes()).hexdigest(),
                  native_sha256=hashlib.sha256(native_tsv.read_bytes()).hexdigest())
    if args.runner:
        runner = subprocess.run([str(args.runner.resolve()), str(native_tsv)], text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        (out / 'dispatch.tsv').write_text(runner.stdout)
        (out / 'dispatch.stderr').write_text(runner.stderr)
        mismatches = []
        for line in runner.stdout.splitlines():
            if line.startswith('#'):
                continue
            fields = line.split('\t')
            if fields[4].startswith('UD_'):
                wrong = fields[0] != 'intentional_ud'
            else:
                wrong = fields[0] in ('ud_candidate', 'intentional_ud') or fields[0].startswith(('decode_error', 'length_error'))
            if wrong:
                mismatches.append(line)
        result['dispatch_mismatches'] = len(mismatches)
        (out / 'mismatches.tsv').write_text('\n'.join(mismatches))
        if runner.returncode or mismatches:
            raise RuntimeError(f'Encoding audit failed: exit={runner.returncode}, mismatches={len(mismatches)}')
    (out / 'summary.json').write_text(json.dumps(result, indent=2)+'\n')
    print(json.dumps(result))


if __name__ == '__main__':
    main()
