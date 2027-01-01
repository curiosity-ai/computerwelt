#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
"""Check the kernel's shadow-stack bounds through the x86 kwtest workload.

Instruments stack-pointer assignments in a named, lowered kernel with Binaryen.
Checks each task's actual stack allocation, including cold reference SIMD paths
whose frames can skip over the stack-end canary without touching it. Inside
kw_x64_run_on() (entry.S), which runs the x86 front end on its CPU's executor
stack (x86_cpu.c), the bound is that stack's instead: its top less
KW_X64_STACK_SIZE, without the guard below it. The kernel is lowered here
from vmlinux without -O2, which would inline those entry points.
"""
import argparse
import bisect
import os
from pathlib import Path
import re
import subprocess


# KW_X64_STACK_SIZE in arch/wasm/kernel/x86_cpu.c: the x86 executor stack.
X86_STACK_SIZE = 65536


def instrument(source, stack_offset):
    functions = list(re.finditer(r'^ \(func (\S+)', source, re.M))
    starts = [m.start() for m in functions]
    # These entry points switch tasks or establish their first shadow stack.
    switches = {'$wasm_arch_switch', '$ret_from_fork', '$kw_secondary_entry',
                '$kw_secondary_resume', '$kw_resume', '$_start'}
    # kw_x64_run_on() switches to its CPU's x86 executor stack and back:
    # $kw_stack_lo holds that stack's bound while it is in use.
    executor = '$kw_x64_run_on'
    positions, inserts, executor_sets = [], [], []
    for match in re.finditer(r'\(global.set \$__stack_pointer\b', source):
        owner = functions[bisect.bisect_right(starts, match.start()) - 1].group(1)
        if owner in switches:
            continue
        depth = 0
        for end in range(match.start(), len(source)):
            if source[end] == '(':
                depth += 1
            elif source[end] == ')':
                depth -= 1
                if depth == 0:
                    (executor_sets if owner == executor else positions).append(end + 1)
                    break
        else:
            raise RuntimeError('Unbalanced stack-pointer assignment')
    if not positions:
        raise RuntimeError('No named shadow-stack assignments found')
    if executor_sets:
        # The first switches to the executor stack, the last back to the task's.
        if len(executor_sets) != 2:
            raise RuntimeError(f'{executor}: {len(executor_sets)} stack-pointer assignments, expected 2')
        inserts += [(executor_sets[0], '\n(global.set $kw_stack_lo (i64.sub (global.get $__stack_pointer) '
                                       f'(i64.const {X86_STACK_SIZE})))'),
                    (executor_sets[1], '\n(global.set $kw_stack_lo (i64.const 0))')]
    elif f'(func {executor} ' in source or f'(func {executor}\n' in source:
        raise RuntimeError(f'{executor} sets no stack pointer')
    inserts += [(end, '\n(call $kw_stack_guard (global.get $__stack_pointer) (global.get $current))')
                for end in positions]
    pieces, start = [], 0
    for end, text in sorted(inserts):
        pieces += [source[start:end], text]
        start = end
    pieces.append(source[start:])
    source = ''.join(pieces)
    first_line = source.index('\n')
    source = (source[:first_line] + '\n(import "env" "kw_stack_fail" '
              '(func $kw_stack_fail (param i64 i64 i64)))' + source[first_line:])
    helper = f'''
(global $kw_stack_lo (mut i64) (i64.const 0))
(func $kw_stack_guard (param $sp i64) (param $task i64) (local $base i64)
 (if (i64.ne (global.get $kw_stack_lo) (i64.const 0))
  (then
   (if (i64.lt_u (local.get $sp) (global.get $kw_stack_lo))
    (then (call $kw_stack_fail (local.get $sp) (local.get $task) (global.get $kw_stack_lo)) (unreachable))))
  (else
   (if (i64.ne (local.get $task) (i64.const 0))
    (then
     (local.set $base (i64.load (i32.wrap_i64 (i64.add (local.get $task) (i64.const {stack_offset})))))
     (if (i64.lt_u (local.get $sp) (local.get $base))
      (then (call $kw_stack_fail (local.get $sp) (local.get $task) (local.get $base)) (unreachable))))))))
'''
    return source.rstrip()[:-1] + helper + ')\n', len(positions), bool(executor_sets)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--cpus', type=int, default=1)
    parser.add_argument('--no-jit', action='store_true')
    parser.add_argument('--kernel', type=Path, help='the memory64 vmlinux (default: the build\'s)')
    parser.add_argument('--initrd', type=Path)
    parser.add_argument('--out', type=Path)
    parser.add_argument('--program', action='append', choices=[
        'kwtest-x86_64', 'isa-audit', 'fp-audit', 'x87-audit', 'x87-fp-audit'])
    args = parser.parse_args()
    if args.cpus < 1:
        parser.error('--cpus must be positive')
    root = Path(__file__).resolve().parent.parent
    build = root / 'vendor/build'
    kernel_dir = build / ('kernel-smp' if args.cpus > 1 else 'kernel')
    kernel = (args.kernel or kernel_dir / 'vmlinux').resolve()
    initrd = (args.initrd or build / 'initramfs/base-test.cpio').resolve()
    out = (args.out or build / f'x64-stack/{args.cpus}cpu-{"nojit" if args.no_jit else "jit"}').resolve()
    out.mkdir(parents=True, exist_ok=True)
    programs = args.program or ['kwtest-x86_64', 'isa-audit', 'fp-audit', 'x87-audit', 'x87-fp-audit']
    references, extra = {}, []
    # As test/x64-test.mjs: these guests leave out, given "amd", what an
    # AMD CPU does differently from the emulated one.
    try:
        amd = re.search(r'^vendor_id\s*:\s*(AuthenticAMD|HygonGenuine)$',
                        Path('/proc/cpuinfo').read_text(), re.M) is not None
    except OSError:
        amd = False
    guest_args = {program: ['amd'] for program in ('edgetest', 'control-audit', 'x87-fp-audit')} if amd else {}

    def newc(name, data, mode, ino):
        name = (name + '\0').encode()
        fields = [ino, mode, 0, 0, 1, 0, len(data), 0, 0, 0, 0, len(name), 0]
        header = ('070701' + ''.join(f'{n:08x}' for n in fields)).encode() + name
        return header + bytes(-len(header) % 4) + data + bytes(-len(data) % 4)

    for program in programs:
        if program == 'kwtest-x86_64':
            continue
        elf = root / 'zig-out/guest/x64' / (program + '.elf')
        native = subprocess.run([str(elf)] + guest_args.get(program, []), capture_output=True, text=True, timeout=120, check=True)
        if not native.stdout:
            raise RuntimeError(f'Empty native reference for {program}')
        references[program] = native.stdout.rstrip()
        extra.append(newc('usr/bin/' + program, elf.read_bytes(), 0o100755, len(extra) + 1))
    if extra:
        archive = out / 'base-stack-test.cpio'
        archive.write_bytes(initrd.read_bytes() + b''.join(extra) + newc('TRAILER!!!', b'', 0, len(extra) + 1))
        initrd = archive
    offsets = (kernel_dir / 'include/generated/asm-offsets.h').read_text()
    stack_offset = int(re.search(r'#define TASK_STRUCT_STACK\s+(\d+)', offsets).group(1))
    binaryen = root / 'vendor/toolchain/binaryen/bin'
    original, checked = out / 'kernel.wat', out / 'checked.wat'
    lowered, wasm = out / 'lowered.wasm', out / 'checked.wasm'
    # As kernel/build.sh lowers it, but without -O2 (inlining).
    wasm_opt = os.environ.get('WASM_OPT') or str(binaryen / 'wasm-opt')
    subprocess.run([wasm_opt, str(kernel), '-g', '--strip-dwarf', '--memory64-lowering',
                    '--table64-lowering', '-o', str(lowered)], check=True)
    subprocess.run([str(binaryen / 'wasm-dis'), str(lowered), '-o', str(original)], check=True)
    source, count, executor = instrument(original.read_text(), stack_offset)
    checked.write_text(source)
    subprocess.run([str(binaryen / 'wasm-as'), str(checked), '--all-features',
                    '--disable-compact-imports', '-g', '-o', str(wasm)], check=True)
    preload = out / 'preload.mjs'
    preload.write_text('''// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
Error.stackTraceLimit = 45;
const instantiate = WebAssembly.instantiate.bind(WebAssembly);
WebAssembly.instantiate = async function(module, imports) {
  if (imports?.env) imports.env.kw_stack_fail = (sp, task, base) => {
    throw new Error(`STACK_OVERFLOW sp=${sp.toString(16)} task=${task.toString(16)} base=${base.toString(16)} below=${base-sp}`);
  };
  return instantiate(module, imports);
};
''')
    # The large text intermediates are reproducible; retain the checked module.
    original.unlink()
    checked.unlink()
    lowered.unlink()
    for program in programs:
        init_args = ''.join(' ' + arg for arg in guest_args.get(program, []))
        command = ['node', '--import', str(preload), 'js/cli.ts', '--kernel', str(wasm),
                   '--initrd', str(initrd), '--distro', 'none', '--cpus', str(args.cpus),
                   '--timeout', '180', '--append', f'console=hvc0 rdinit=/usr/bin/{program}' + (' --' + init_args if init_args else '')]
        if args.no_jit:
            command.append('--no-jit')
        run = subprocess.run(command, cwd=root, capture_output=True, text=True, timeout=240)
        (out / f'{program}.stdout.log').write_text(run.stdout)
        (out / f'{program}.stderr.log').write_text(run.stderr)
        if program in references:
            passed = (run.returncode == 253 and references[program] in run.stdout.replace('\r', '') and
                      re.search(r'Attempted to kill init! exitcode=0x0+(?:[^0-9a-fA-F]|$)', run.stdout))
        else:
            passed = run.returncode == 0 and 'kwtest: 0 failure(s)' in run.stdout
        if not passed or re.search(r'STACK_OVERFLOW|\bFAIL\b|BUG:|WARNING:', run.stdout + run.stderr):
            raise RuntimeError(f'Stack audit {program} failed (exit {run.returncode}); see {out}')
        print(f'ok x64 stack: {program}', flush=True)
    print(f'ok x64 stack: {count} assignments checked, cpus={args.cpus}, jit={not args.no_jit}, '
          f'executor stack {"bounded" if executor else "absent"}')


if __name__ == '__main__':
    main()
