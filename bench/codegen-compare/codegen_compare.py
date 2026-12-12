#!/usr/bin/env python3
"""Compares the machine code this engine (RyuJIT over the IL compiler's output) and V8 generate
for the same WebAssembly, function by function and kwemu block by kwemu block, from perf
profiles of the same workload on both. See README.md.

  codegen_compare.py run    --workload harness|kernel [--bench NAME:N]... --out DIR
  codegen_compare.py record --side ours|v8 --workload harness|kernel --bench NAME:N --out DIR
  codegen_compare.py report DIR

`run` records both sides of each bench into DIR/NAME-N/{ours,v8} and writes DIR/NAME-N/report.md
(and units/*.md); `report` writes the report again from recordings already made.
"""
import argparse
import bisect
import collections
import glob
import hashlib
import json
import os
import re
import struct
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "..", ".."))
SMALL_MODULE = 64 * 1024  # what both module logs keep, and what counts as a kwemu block

# ---------------------------------------------------------------------------------------------
# recording


def default_paths():
    main = REPO
    # A git worktree under .claude/worktrees has no artifacts of its own: look in the main checkout too.
    m = re.match(r"(.*)/\.claude/worktrees/[^/]+$", REPO)
    roots = [REPO] + ([m.group(1)] if m else [])

    def find(rel):
        for r in roots:
            p = os.path.join(r, rel)
            if os.path.exists(p):
                return p
        return os.path.join(main, rel)

    return {
        "harness": find("artifacts/unkernel/zig-out/bin/kwemu-harness-jit.wasm"),
        "elf": find("artifacts/unkernel/zig-out/guest/a64/kbench.elf"),
        # The kernel Computerwelt.Unkernel embeds: artifacts/kernel/unkernel.wasm when there is one.
        "kernel": os.path.join(REPO, "artifacts/kernel/unkernel.wasm") if os.path.exists(os.path.join(REPO, "artifacts/kernel/unkernel.wasm")) else os.path.join(REPO, "kernel/unkernel.wasm"),
    }


def record(side, workload, bench, out, a):
    name, n = bench
    os.makedirs(out, exist_ok=True)
    for f in glob.glob(os.path.join(out, "jit-*.dump")) + glob.glob(os.path.join(out, "perf-*.map")):
        os.remove(f)
    for f in ("perf.data", "windows.tsv", "run.log"):
        if os.path.exists(os.path.join(out, f)):
            os.remove(os.path.join(out, f))
    mods = os.path.join(out, "modules")
    if os.path.isdir(mods):
        for f in os.listdir(mods):
            os.remove(os.path.join(mods, f))
    env = dict(os.environ)
    env["BENCH_WINDOW_LOG"] = os.path.join(out, "windows.tsv")
    meta = {"side": side, "workload": workload, "bench": [name, n], "period_ns": a.period}
    if workload == "kernel":
        wl = os.path.join(out, "workloads.json")
        with open(wl, "w") as f:
            json.dump([
                {"name": "stage kbench", "file": "/bin/sh", "args": ["-c", "cat > /tmp/kbench && chmod +x /tmp/kbench"], "inputFile": "$KWEMU_KBENCH"},
                {"name": f"kbench {name} {n}", "file": "/tmp/kbench", "args": [name, n]},
            ], f, indent=1)
        env["KWEMU_KBENCH"] = a.elf
        meta["kernel"] = a.kernel
    if side == "ours":
        env.update(DOTNET_PerfMapEnabled="1", DOTNET_EnableWriteXorExecute="0", DOTNET_PerfMapJitDumpPath=out,
                   COMPUTERWELT_WASM_MODULE_LOG=mods)
        if workload == "harness":
            dll = os.path.join(REPO, "bench/Computerwelt.Unkernel.KwemuBench/bin/Release/net11.0/Computerwelt.Unkernel.KwemuBench.dll")
            # --fma: kwemu caps bit 6, which V8's host offers where its probe finds fused multiply-adds;
            # --floor: the kernel's JitCodeCache's assumption about the memory's size (codegen only).
            cmd = ["dotnet", dll, a.harness, a.elf, "--fma", "--floor", "--rounds", "1", name, n]
        else:
            dll = os.path.join(REPO, "bench/Computerwelt.Unkernel.Benchmarks/bin/Release/net11.0/Computerwelt.Unkernel.Benchmarks.dll")
            # Node 24's V8 has no wide multiply: without it on both sides, kwemu emits the same modules.
            env.setdefault("KW_JIT_WIDE_MUL", "0")
            cmd = ["dotnet", dll, "--workloads", wl, "--rounds", "1"] + (["--kernel", a.kernel] if a.ours_kernel else []) + (["--no-jit"] if getattr(a, "no_jit", False) else [])
        if not os.path.exists(dll):
            sys.exit(f"{dll} is not built: dotnet build -c Release {os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(dll))))}")
    else:
        env["CODEGEN_COMPARE_V8_LOG"] = mods
        flags = ["--perf-prof", "--perf-prof-unwinding-info", "--import", os.path.join(HERE, "v8-names.mjs")] + a.node_flags.split()
        if workload == "harness":
            # Chained blocks, as the C# harness offers them (caps bit 9): the same modules on both.
            env.setdefault("KWEMU_JIT_CHAIN", "1")
            cmd = [a.node] + flags + [os.path.join(REPO, "bench/Computerwelt.Unkernel.KwemuBench/node/run.mjs"), a.harness, a.elf, "jit", name, n]
        else:
            if not os.environ.get("UNKERNEL_PKG"):
                sys.exit("set UNKERNEL_PKG to an unpacked unkernel npm package (the V8 side's host)")
            cmd = [a.node] + flags + [os.path.join(REPO, "bench/Computerwelt.Unkernel.Benchmarks/node/bench.mjs"), "--workloads", wl, "--rounds", "1", "--kernel", a.kernel] + (["--no-jit"] if getattr(a, "no_jit", False) else [])
    perf = ["perf", "record", "-q", "-k", "1", "-e", "cpu-clock", "-c", str(a.period), "-o", os.path.join(out, "perf.data"), "--"]
    meta["command"] = cmd
    print(f"[{side}] {' '.join(cmd)}", file=sys.stderr)
    with open(os.path.join(out, "run.log"), "w") as log:
        p = subprocess.run(perf + cmd, cwd=out, env=env, stdout=subprocess.PIPE, stderr=log, text=True)
        log.write(p.stdout)
    meta["stdout"] = p.stdout.strip().splitlines()
    for line in meta["stdout"]:
        print(f"[{side}] {line}", file=sys.stderr)
    with open(os.path.join(out, "meta.json"), "w") as f:
        json.dump(meta, f, indent=1)
    if p.returncode != 0:
        sys.exit(f"[{side}] exited with {p.returncode}; see {out}/run.log")


# ---------------------------------------------------------------------------------------------
# reading a recording


def parse_jitdump(path):
    """JIT_CODE_LOAD records: (timestamp ns, code address, size, name, code bytes)."""
    with open(path, "rb") as f:
        d = f.read()
    magic, version, header_size = struct.unpack_from("<III", d, 0)
    if magic != 0x4A695444:
        raise ValueError(f"{path}: not a jitdump")
    loads, off = [], header_size
    while off + 16 <= len(d):
        rid, size, ts = struct.unpack_from("<IIQ", d, off)
        if size < 16 or off + size > len(d):
            break
        if rid == 0:
            _pid, _tid, _vma, addr, code_size, _index = struct.unpack_from("<IIQQQQ", d, off + 16)
            end = d.index(b"\0", off + 56)
            name = d[off + 56:end].decode("utf-8", "replace")
            code = d[end + 1:end + 1 + code_size]
            loads.append((ts, addr, code_size, name, code))
        elif rid == 1:  # JIT_CODE_MOVE: the code at old_addr is now at new_addr
            _pid, _tid, _vma, old, new, code_size, _index = struct.unpack_from("<IIQQQQQ", d, off + 16)
            for i in range(len(loads) - 1, -1, -1):
                if loads[i][1] == old:
                    t, _, s, nm, c = loads[i]
                    loads.append((ts, new, s, nm, c))
                    break
        off += size
    return loads


SAMPLE = re.compile(r"^\s*(.*?)\s+(\d+)/(\d+)\s+(\d+)\.(\d+):\s+([0-9a-f]+)\s*(.*?)\s*(?:\((.*)\))?\s*$")


def perf_samples(data):
    p = subprocess.run(["perf", "script", "-i", data, "-F", "comm,pid,tid,time,ip,sym,dso", "--ns"],
                       stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, errors="replace")
    out = []
    for line in p.stdout.splitlines():
        m = SAMPLE.match(line)
        if m:
            comm, pid, tid, s, ns, ip, sym, dso = m.groups()
            out.append((int(pid), int(tid), int(s) * 1_000_000_000 + int(ns.ljust(9, "0")[:9]), int(ip, 16), sym or "", dso or "", comm))
    return out


def read_windows(path):
    """The measured workloads' [start, end) in CLOCK_MONOTONIC ns, staging and booting left out."""
    w = []
    if os.path.exists(path):
        for line in open(path):
            parts = line.rstrip("\n").split("\t")
            if len(parts) == 4 and not parts[0].startswith("stage"):
                w.append((int(parts[2]), int(parts[3])))
    return w


def read_modules(path):
    """sha256 -> (bytes, [function store addresses]) from a module log."""
    mods = {}
    if os.path.exists(path):
        for line in open(path):
            f = line.rstrip("\n").split("\t")
            addrs = []
            if len(f) >= 4 and f[3] and "-" not in f[3]:
                addrs = [int(x) for x in f[3].split(",")]
            mods.setdefault(f[0], (int(f[1]), addrs))
    return mods


OURS_FN = re.compile(r"::wasm-function\[(\d+)\](?:-region\[(\d+)\])?(?:@(\d+))?\(")
OURS_GLUE = re.compile(r"::(wasm-(?:entry|lazy|to-values|function\[\d+\]-warm-regions)[^(]*)\(")
V8_BLOCK = re.compile(r"^JS:kwblk_([0-9a-f]{16})_(\d+)-\d+-(\w+)$")
V8_FN = re.compile(r"^JS:(.*)-(\d+)-(liftoff|turbofan|turboshaft|maglev|none|\w+)$")


class Code:
    __slots__ = ("side", "addr", "size", "name", "bytes", "unit", "label", "samples", "insns")

    def __init__(self, side, addr, size, name, code):
        self.side, self.addr, self.size, self.name, self.bytes = side, addr, size, name, code
        self.unit, self.label, self.samples, self.insns = None, None, collections.Counter(), None

    @property
    def total(self):
        return sum(self.samples.values())


class Side:
    def __init__(self, d, side):
        self.dir, self.side = d, side
        self.meta = json.load(open(os.path.join(d, "meta.json")))
        self.period_ns = self.meta["period_ns"]
        self.modules = read_modules(os.path.join(d, "modules", "modules.tsv"))
        samples = perf_samples(os.path.join(d, "perf.data"))
        dumps = {int(re.search(r"jit-(\d+)\.dump$", p).group(1)): p for p in glob.glob(os.path.join(d, "jit-*.dump"))}
        by_pid = collections.Counter(s[0] for s in samples if s[0] in dumps)
        if not by_pid:
            raise SystemExit(f"{d}: no jitdump of a sampled process")
        self.pid = by_pid.most_common(1)[0][0]
        self.windows = read_windows(os.path.join(d, "windows.tsv"))
        loads = parse_jitdump(dumps[self.pid])
        self.codes = [Code(side, addr, size, name, code) for (_, addr, size, name, code) in loads]
        self.attribute(loads, [s for s in samples if s[0] == self.pid and self.in_window(s[2])])

    def in_window(self, t):
        return not self.windows or any(a <= t < b for a, b in self.windows)

    def attribute(self, loads, samples):
        """Each sample to the code that was at its address at its time (addresses are reused)."""
        events = [(ts, 0, i) for i, (ts, *_rest) in enumerate(loads)] + [(s[2], 1, j) for j, s in enumerate(samples)]
        events.sort()
        starts, ends = [], {}
        self.total = len(samples)
        self.other = collections.Counter()  # (dso, symbol) of samples in no jitted code
        self.other_dso = collections.Counter()
        self.threads = collections.Counter(re.sub(r"[\s\d]+$", "", s[6]) or "?" for s in samples)
        for _, kind, i in events:
            if kind == 0:
                c = self.codes[i]
                lo, hi = c.addr, c.addr + max(c.size, 1)
                k = bisect.bisect_left(starts, lo)
                if k > 0 and ends[starts[k - 1]][0] > lo:
                    k -= 1
                while k < len(starts) and starts[k] < hi:
                    del ends[starts[k]]
                    del starts[k]
                bisect.insort(starts, lo)
                ends[lo] = (hi, c)
            else:
                pid, tid, t, ip, sym, dso, comm = samples[i]
                k = bisect.bisect_right(starts, ip) - 1
                if k >= 0 and ip < ends[starts[k]][0]:
                    ends[starts[k]][1].samples[ip] += 1
                else:
                    d = os.path.basename(dso) if dso else "?"
                    if d.startswith("perf-") or d.startswith("jit-") or d == "[unknown]":
                        d = "jitted, unnamed"
                    self.other[(d, sym or "?")] += 1
                    self.other_dso[d] += 1

    def ms(self, n):
        return n * self.period_ns / 1e6


# ---------------------------------------------------------------------------------------------
# units: what is paired across the two sides


def identify(ours, v8, func_names):
    """Sets each code's unit: ("block", sha16, index), ("func", index), or ("glue"/"other", name)."""
    block_of_addr = {}
    for sha, (size, addrs) in ours.modules.items():
        if size <= SMALL_MODULE:
            for i, a in enumerate(addrs):
                block_of_addr[a] = (sha[:16], i)
    for c in ours.codes:
        m = OURS_FN.search(c.name)
        if m:
            n, region, addr = int(m.group(1)), m.group(2), m.group(3)
            tier = ("image" if "Image.F" in c.name else "jit") + "".join(" " + t for t in re.findall(r"\[(\w+)\]\s*$", c.name))
            if addr is not None and int(addr) in block_of_addr and block_of_addr[int(addr)][1] == n:
                sha, i = block_of_addr[int(addr)]
                c.unit = ("block", sha, i)
            else:
                c.unit = ("func", n)
            c.label = (f"region[{region}]" if region else "function") + f" ({tier}" + (f", @{addr})" if addr else ")")
            continue
        m = OURS_GLUE.search(c.name)
        c.unit = ("glue", m.group(1) if m else short(c.name))
        c.label = c.unit[1]
    for c in v8.codes:
        m = V8_BLOCK.match(c.name)
        if m:
            c.unit, c.label = ("block", m.group(1), int(m.group(2))), m.group(3)
            continue
        m = V8_FN.match(c.name)
        if m and not m.group(1).startswith(("wasm-to-js", "js-to-wasm", "c-wasm-entry")) and not c.name.startswith("JS:^") and not c.name.startswith("JS:+") and not c.name.startswith("JS:*"):
            c.unit, c.label = ("func", int(m.group(2))), m.group(3)
            func_names.setdefault(int(m.group(2)), m.group(1))
            continue
        c.unit, c.label = ("glue", short(c.name)), short(c.name)


def near_matches(ours, v8):
    """Blocks whose bytes differ in a few places (the guest's addresses, which a kernel lays out
    differently from run to run): ours sha16 -> (v8 sha16, differing bytes)."""
    def blocks(side):
        out = {}
        for sha, (size, _) in side.modules.items():
            p = os.path.join(side.dir, "modules", sha + ".wasm")
            if size <= SMALL_MODULE and os.path.exists(p):
                out[sha[:16]] = p
        return out
    ob, vb = blocks(ours), blocks(v8)
    exact = set(ob) & set(vb)
    lo = {k: open(p, "rb").read() for k, p in ob.items() if k not in exact}
    lv = {k: open(p, "rb").read() for k, p in vb.items() if k not in exact}
    cands = []
    for ko, bo in lo.items():
        for kv, bv in lv.items():
            if len(bo) == len(bv):
                diff = sum(1 for x, y in zip(bo, bv) if x != y)
                if diff <= max(16, len(bo) // 100):
                    cands.append((diff, ko, kv))
    cands.sort()
    out, used = {}, set()
    for diff, ko, kv in cands:
        if ko not in out and kv not in used:
            out[ko] = (kv, diff)
            used.add(kv)
    return out


def short(name, n=90):
    name = re.sub(r"\s*/\* MT: 0x[0-9a-f]+ \*/", "", name)
    # A .NET method: Type::Method [tier], without the return type, the assembly and the parameters.
    m = re.search(r"([\w.`<>\[\],]+::[^(\s]+)\(.*?(\[\w+\])?$", name)
    if m and not name.startswith("JS:"):
        name = re.sub(r"^(\w+\.)+", "", m.group(1)) + (" " + m.group(2) if m.group(2) else "")
    return name if len(name) <= n else name[:n] + "..."


def wasm_function_names(path):
    """The name section's function names of a wasm file: index -> name."""
    names = {}
    try:
        d = open(path, "rb").read()
    except OSError:
        return names

    def leb(o):
        r = s = 0
        while True:
            b = d[o]
            o += 1
            r |= (b & 0x7F) << s
            s += 7
            if b < 0x80:
                return r, o
    o = 8
    while o < len(d):
        sid = d[o]
        size, p = leb(o + 1)
        end = p + size
        if sid == 0:
            ln, q = leb(p)
            if d[q:q + ln] == b"name":
                q += ln
                while q < end:
                    sub, q = leb(q)
                    sz, q = leb(q)
                    if sub == 1:
                        cnt, r = leb(q)
                        for _ in range(cnt):
                            idx, r = leb(r)
                            nl, r = leb(r)
                            names[idx] = d[r:r + nl].decode("utf-8", "replace")
                            r += nl
                    q += sz
        o = end
    return names


# ---------------------------------------------------------------------------------------------
# disassembly and instruction kinds

INSN = re.compile(r"^\s*([0-9a-f]+):\s+(.*)$")


def disassemble(code):
    if code.insns is not None:
        return code.insns
    with tempfile.NamedTemporaryFile(suffix=".bin") as f:
        f.write(code.bytes)
        f.flush()
        p = subprocess.run(["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", "--no-show-raw-insn",
                            f"--adjust-vma={code.addr:#x}", f.name], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
    insns = []
    for line in p.stdout.splitlines():
        m = INSN.match(line)
        if m:
            text = re.sub(r"\s+", " ", m.group(2).strip())
            if text:
                insns.append((int(m.group(1), 16), text))
    code.insns = insns
    return insns


PREFIXES = {"lock", "rep", "repz", "repnz", "repe", "repne", "notrack", "bnd", "data16", "cs", "ds", "ss", "es", "fs", "gs", "rex", "rex.w", "addr32"}
GPR = re.compile(r"^(r[a-z0-9]+|e[a-z]{2}|[a-d][lhx]|[sd]il|[sb]pl|[sd]i|[sb]p)$")
VEC = re.compile(r"^[xyz]mm\d+$")
STACK = re.compile(r"\[(rbp|rsp)\b")
JUMP_TARGET = re.compile(r"^(?:j\w+|call|jmp)\s+(0x[0-9a-f]+|[0-9a-f]+)\b")


def split_ops(ops):
    out, depth, cur = [], 0, ""
    for ch in ops:
        if ch == "[":
            depth += 1
        elif ch == "]":
            depth -= 1
        if ch == "," and depth == 0:
            out.append(cur.strip())
            cur = ""
        else:
            cur += ch
    if cur.strip():
        out.append(cur.strip())
    return out


def is_mem(op):
    return "[" in op


def is_imm(op):
    return re.match(r"^-?(0x[0-9a-f]+|\d+)$", op) is not None


def operand_reg(op):
    return op.split()[-1] if op else ""


def classify(text):
    """(kind, uses a stack slot, uses memory) of one instruction in objdump's Intel syntax."""
    words = text.split(" ", 1)
    while words and (words[0].lower() in PREFIXES or words[0].startswith("{")) and len(words) > 1:
        words = words[1].split(" ", 1)
    m = words[0]
    ops_text = words[1] if len(words) > 1 else ""
    ops_text = re.sub(r"\s*#.*$", "", ops_text)
    ops_text = re.sub(r"\s*<.*>$", "", ops_text)
    ops = split_ops(ops_text)
    mem = any(is_mem(o) for o in ops)
    stack = any(STACK.search(o) for o in ops)
    dst = ops[0] if ops else ""
    src = ops[1] if len(ops) > 1 else ""

    def ld_st(prefix=""):
        if is_mem(dst):
            return prefix + ("store-stack" if STACK.search(dst) else "store")
        if is_mem(src):
            return prefix + ("load-stack" if STACK.search(src) else "load")
        return None

    if m in ("jmp",):
        return ("jmp-indirect" if (mem or GPR.match(operand_reg(dst))) else "jmp"), stack, mem
    if m.startswith("j"):
        return "jcc", stack, mem
    if m == "call":
        return ("call-indirect" if (mem or GPR.match(operand_reg(dst))) else "call"), stack, mem
    if m.startswith("ret"):
        return "ret", stack, mem
    if m == "lea":
        return "lea", stack, mem
    if m in ("nop", "int3", "ud2", "hlt", "(bad)", "endbr64", "pause") or m.startswith("nop"):
        return "nop/trap", stack, mem
    if m in ("push", "pop", "pushf", "popf", "pushfq", "popfq"):
        return "push/pop", stack, mem
    if m in ("mov", "movzx", "movsx", "movsxd", "movabs", "movbe"):
        k = ld_st()
        if k:
            return k, stack, mem
        return ("mov-imm" if is_imm(src) else "mov-reg"), stack, mem
    if m in ("movq", "movd", "vmovq", "vmovd"):
        k = ld_st("vec-")
        if k:
            return k, stack, mem
        a, b = operand_reg(dst), operand_reg(src)
        if (VEC.match(a) and GPR.match(b)) or (GPR.match(a) and VEC.match(b)):
            return "vec<->gpr", stack, mem
        return "vec-mov", stack, mem
    if re.match(r"^v?(pextr|pinsr|movmsk|pmovmsk|extractps|insertps)", m) and any(GPR.match(operand_reg(o)) for o in ops):
        return "vec<->gpr", stack, mem
    if re.match(r"^v?mov(ss|sd|aps|apd|ups|upd|dqa|dqu|dqa64|dqu8|dqu64|lpd|hpd|lps|hps|ntdq|sldup|shdup|ddup)$", m) or m in ("vmovdqa32", "vmovdqu32", "vmovdqu16"):
        k = ld_st("vec-")
        if k:
            return k, stack, mem
        return "vec-mov", stack, mem
    if re.match(r"^v?(cvt|cvtt)", m):
        return "cvt", stack, mem
    if m in ("cmp", "test") or m.startswith("cmpxchg"):
        return ("cmp/test" if not m.startswith("cmpxchg") else "atomic"), stack, mem
    if m.startswith("set") or m.startswith("cmov"):
        return "setcc/cmov", stack, mem
    if m in ("add", "sub", "and", "or", "xor", "inc", "dec", "neg", "not", "adc", "sbb", "xadd", "andn"):
        return "alu", stack, mem
    if m in ("shl", "shr", "sar", "sal", "rol", "ror", "rcl", "rcr", "shld", "shrd", "shlx", "shrx", "sarx", "rorx"):
        return "shift", stack, mem
    if m in ("imul", "mul", "div", "idiv", "mulx"):
        return "mul/div", stack, mem
    if m in ("bt", "bts", "btr", "btc", "bsf", "bsr", "lzcnt", "tzcnt", "popcnt", "blsr", "blsi", "blsmsk", "bzhi", "pdep", "pext", "bswap"):
        return "bitops", stack, mem
    if m in ("cdq", "cqo", "cdqe", "cwde", "cwd", "cbw"):
        return "sign-ext", stack, mem
    if m in ("xchg",):
        return "atomic" if mem else "mov-reg", stack, mem
    if re.match(r"^v?(add|sub|mul|div|min|max|sqrt|round|ucomi|comi|and|andn|or|xor)s[sd]$", m) or re.match(r"^vf(n?m(add|sub)\d+s[sd])$", m):
        return "fp-scalar", stack, mem
    if m.startswith("v") or m.startswith("p") or re.search(r"p[sd]$", m) or m.startswith(("unpck", "shuf", "blend")):
        return "simd", stack, mem
    return "other", stack, mem


KIND_ORDER = ["load-stack", "store-stack", "vec-load-stack", "vec-store-stack", "load", "store", "vec-load", "vec-store",
              "mov-reg", "mov-imm", "vec-mov", "vec<->gpr", "lea", "alu", "shift", "mul/div", "bitops", "sign-ext", "cmp/test",
              "setcc/cmov", "jcc", "jmp", "jmp-indirect", "call", "call-indirect", "ret", "push/pop", "fp-scalar", "cvt", "simd",
              "atomic", "nop/trap", "other"]


def basic_blocks(insns):
    """Indices where a basic block starts: the first instruction, jump targets, after a jump or return."""
    if not insns:
        return []
    index = {a: i for i, (a, _) in enumerate(insns)}
    leaders = {0}
    for i, (a, t) in enumerate(insns):
        m = t.split(" ", 1)[0]
        if m.startswith("j") or m.startswith("ret"):
            if i + 1 < len(insns):
                leaders.add(i + 1)
            jm = JUMP_TARGET.match(t)
            if jm and m.startswith("j"):
                target = int(jm.group(1), 16)
                if target in index:
                    leaders.add(index[target])
    return sorted(leaders)


class Analysis:
    """One side of a unit: its codes, their disassembly, the hot (sampled) basic blocks."""

    def __init__(self, codes):
        self.codes = codes
        self.samples = sum(c.total for c in codes)
        self.static = 0
        self.hot = 0
        self.hot_kinds = collections.Counter()  # static count over hot blocks
        self.sample_kinds = collections.Counter()  # samples by the kind of the instruction they landed on
        self.hot_stack = self.hot_mem = 0
        self.blocks = {}  # code -> [(start index, end index, samples)]
        for c in codes:
            insns = disassemble(c)
            self.static += len(insns)
            leaders = basic_blocks(insns) + [len(insns)]
            blocks = []
            for b in range(len(leaders) - 1):
                s, e = leaders[b], leaders[b + 1]
                n = sum(c.samples.get(insns[i][0], 0) for i in range(s, e))
                blocks.append((s, e, n))
                if n:
                    self.hot += e - s
                    for i in range(s, e):
                        k, st, me = classify(insns[i][1])
                        self.hot_kinds[k] += 1
                        self.hot_stack += st
                        self.hot_mem += me
            for i, (a, t) in enumerate(insns):
                if c.samples.get(a):
                    self.sample_kinds[classify(t)[0]] += c.samples[a]
            self.blocks[c] = blocks


# ---------------------------------------------------------------------------------------------
# the report


def unit_title(u, func_names):
    if u[0] == "block":
        return f"block {u[1]}" + (f" f{u[2]}" if u[2] else "")
    if u[0] == "func":
        nm = func_names.get(u[1])
        return f"function {u[1]}" + (f" {nm}" if nm else "")
    return f"{u[0]} {u[1]}"


def unit_file(u):
    if u[0] == "block":
        return f"block-{u[1]}" + (f"-f{u[2]}" if u[2] else "") + ".md"
    return f"function-{u[1]}.md"


def lookup(codes_sorted, starts, addr):
    k = bisect.bisect_right(starts, addr) - 1
    if k >= 0:
        c = codes_sorted[k]
        if addr < c.addr + c.size:
            return c
    return None


def listing(side_name, an, side, codes_index, full, out):
    starts, codes_sorted = codes_index
    total = max(an.samples, 1)
    order = sorted(an.codes, key=lambda c: -c.total)
    for c in order:
        insns = disassemble(c)
        out.append(f"\n#### {side_name}: {c.label} — {c.total} samples ({side.ms(c.total):.1f} ms), {len(insns)} instructions, {c.size} bytes at {c.addr:#x}\n")
        out.append(f"`{short(c.name, 200)}`\n")
        out.append("```")
        out.append(f"{'%':>6} {'n':>5}  address       instruction")
        for (s, e, n) in an.blocks[c]:
            if not n and not full and e - s > 6:
                out.append(f"{'':>6} {'':>5}  {insns[s][0]:x}  ... {e - s} instructions not sampled ...")
                continue
            for i in range(s, e):
                a, t = insns[i]
                k = c.samples.get(a, 0)
                note = ""
                jm = JUMP_TARGET.match(t)
                if jm and t.startswith("call"):
                    tc = lookup(codes_sorted, starts, int(jm.group(1), 16))
                    if tc is not None and tc is not c:
                        note = "    ; " + short(tc.name, 70)
                pct = f"{100 * k / total:5.1f}%" if k else ""
                out.append(f"{pct:>6} {k if k else '':>5}  {a:x}  {t}{note}")
            out.append("")
        out.append("```")


def report(bench_dir, top, full):
    ours, v8 = Side(os.path.join(bench_dir, "ours"), "ours"), Side(os.path.join(bench_dir, "v8"), "v8")
    meta = ours.meta
    func_names = {}
    kernel_path = v8.meta.get("kernel") if meta["workload"] == "kernel" else None
    if kernel_path:
        func_names.update(wasm_function_names(kernel_path))
    identify(ours, v8, func_names)
    near = near_matches(ours, v8)
    for c in ours.codes:
        if c.unit[0] == "block" and c.unit[1] in near:
            c.unit = ("block", near[c.unit[1]][0], c.unit[2])
    units = collections.defaultdict(lambda: ([], []))
    for c in ours.codes:
        units[c.unit][0].append(c)
    for c in v8.codes:
        units[c.unit][1].append(c)
    near_by_v8 = {kv: (ko, d) for ko, (kv, d) in near.items()}
    rows = []
    for u, (oc, vc) in units.items():
        so, sv = sum(c.total for c in oc), sum(c.total for c in vc)
        if so == 0 and sv == 0:
            continue
        rows.append((u, oc, vc, so, sv))
    paired = [r for r in rows if r[0][0] in ("block", "func") and r[1] and r[2]]
    unpaired = [r for r in rows if r[0][0] in ("block", "func") and not (r[1] and r[2])]
    glue = [r for r in rows if r[0][0] not in ("block", "func")]
    excess = lambda r: ours.ms(r[3]) - v8.ms(r[4])
    paired.sort(key=lambda r: -excess(r))

    # Which units get a page: the ones furthest behind, and the hottest on our side.
    detail = []
    for r in paired[:top] + sorted(paired, key=lambda r: -r[3])[:top]:
        if r not in detail:
            detail.append(r)
    hottest = sorted(paired, key=lambda r: -(r[3] + r[4]))[:top]
    for r in hottest:
        if r not in detail:
            detail.append(r)
    analyses = {}
    for r in paired:
        if r in detail or r in paired[:top * 2]:
            analyses[r[0]] = (Analysis(r[1]), Analysis(r[2]))

    title = f"{meta['workload']} — kbench {' '.join(meta['bench'])}"
    L = [f"# Code generation, this engine against V8: {title}\n"]
    L.append(f"Sampling: cpu-clock every {ours.period_ns / 1000:.0f} µs (perf record -k 1), only inside the measured run "
             f"({len(ours.windows)} window(s) ours, {len(v8.windows)} V8). Times are samples × period: the CPU time a code "
             "object took, comparable across the two sides because both ran the same guest work.\n")
    for s, nm in ((ours, "ours"), (v8, "V8")):
        L.append(f"- **{nm}**: {' | '.join(s.meta['stdout'][-1:])}  ")
        jitted = s.total - sum(s.other_dso.values())
        L.append(f"  {s.total} samples = {s.ms(s.total):.0f} ms CPU (all threads); in compiled wasm code {jitted} ({100 * jitted / max(s.total, 1):.0f}%); "
                 "elsewhere: " + ", ".join(f"{d} {n}" for d, n in s.other_dso.most_common(6)) + "; by thread: " +
                 ", ".join(f"{t} {n}" for t, n in s.threads.most_common(6)))
    if kernel_path:
        big = [sha for sha, (size, _) in ours.modules.items() if size > SMALL_MODULE]
        kh = hashlib.sha256(open(kernel_path, "rb").read()).hexdigest()
        L.append(f"\nKernel given to V8: `{kernel_path}` ({'the same module ours ran' if kh in big else '**not the module ours ran**: function indices may not pair'}).")
    exact = len(set(k[1] for k in units if k[0] == "block" and units[k][0] and units[k][1])) - len(near)
    ob = len(set(c.unit[1] for c in ours.codes if c.unit[0] == "block"))
    vb = len(set(c.unit[1] for c in v8.codes if c.unit[0] == "block"))
    L.append(f"\nkwemu blocks: {ob} compiled here, {vb} on V8; paired {exact} by identical bytes, {len(near)} by bytes of the same length "
             "differing in a few places (guest addresses; `near` below).\n")

    po, pv = sum(r[3] for r in paired), sum(r[4] for r in paired)
    bo, bv = sum(r[3] for r in paired if r[0][0] == "block"), sum(r[4] for r in paired if r[0][0] == "block")
    L.append(f"Paired units in all: ours {ours.ms(po):.0f} ms, V8 {v8.ms(pv):.0f} ms ({po / max(pv, 1):.2f}x); of which kwemu blocks "
             f"ours {ours.ms(bo):.0f} ms, V8 {v8.ms(bv):.0f} ms, and the module's own functions ours {ours.ms(po - bo):.0f} ms, V8 {v8.ms(pv - bv):.0f} ms.\n")

    def row(i, r):
        u, oc, vc, so, sv = r
        ao, av = analyses[u]
        diff = collections.Counter(ao.hot_kinds)
        diff.subtract(av.hot_kinds)
        kinds = ", ".join(f"{k} {d:+d}" for k, d in sorted(diff.items(), key=lambda x: -abs(x[1]))[:4] if d)
        name = unit_title(u, func_names)
        if u[0] == "block" and u[1] in near_by_v8:
            name += f" (near, {near_by_v8[u[1]][1]} bytes differ)"
        link = f"[{name}](units/{unit_file(u)})" if r in detail else name
        ratio = f"{so / sv:.1f}x" if sv else "∞"
        return f"| {i} | {link} | {ours.ms(so):.1f} | {v8.ms(sv):.1f} | {excess(r):+.1f} | {ratio} | {ao.hot}/{av.hot} | {ao.static}/{av.static} | {kinds} |"

    header = ["| # | unit | ours ms | V8 ms | excess ms | ratio | hot ours/V8 | static ours/V8 | kinds (hot, ours − V8) |",
              "|---|---|---:|---:|---:|---:|---:|---:|---|"]
    L.append("## Where ours is furthest behind\n")
    L.append("Excess = ours ms − V8 ms. Hot = instructions in basic blocks that took at least one sample (the sampled path); "
             "static = every instruction of every code object of the unit (ours: the function and its outlined regions; "
             "V8: every tier it compiled). Kinds = the instruction kinds whose hot count differs most (ours − V8).\n")
    L.extend(header)
    agg_o, agg_v = collections.Counter(), collections.Counter()
    agg_so, agg_sv = collections.Counter(), collections.Counter()
    for i, r in enumerate(paired[:top * 2], 1):
        L.append(row(i, r))
    L.append("\n## Hottest units (both sides together)\n")
    L.extend(header)
    for i, r in enumerate(hottest, 1):
        L.append(row(i, r))
    for r in paired:
        if r[0] in analyses and r in paired[:top * 2]:
            ao, av = analyses[r[0]]
            agg_o.update(ao.hot_kinds)
            agg_v.update(av.hot_kinds)
            agg_so.update(ao.sample_kinds)
            agg_sv.update(av.sample_kinds)

    L.append("\n## Instruction kinds over those units' hot blocks\n")
    L.append("Static counts in the sampled basic blocks of the units above, summed, and the samples that landed on each kind "
             "(skid moves a sample to the instruction after the one that stalled: read the sample columns as where time "
             "piles up, not as cost per instruction). *-stack = an operand [rbp/rsp ± n]: a spill or a local the register "
             "allocator did not keep in a register.\n")
    L.append("| kind | hot ours | hot V8 | ours − V8 | samples ours | samples V8 |")
    L.append("|---|---:|---:|---:|---:|---:|")
    for k in sorted(set(agg_o) | set(agg_v), key=lambda k: -(abs(agg_o[k] - agg_v[k]))):
        L.append(f"| {k} | {agg_o[k]} | {agg_v[k]} | {agg_o[k] - agg_v[k]:+d} | {agg_so[k]} | {agg_sv[k]} |")
    L.append(f"| *(total)* | {sum(agg_o.values())} | {sum(agg_v.values())} | {sum(agg_o.values()) - sum(agg_v.values()):+d} | {sum(agg_so.values())} | {sum(agg_sv.values())} |")

    if unpaired:
        L.append("\n## Sampled on one side only\n")
        L.append("Blocks one engine compiled and the other did not (or compiled from other bytes), and functions only one side ran compiled.\n")
        L.append("| unit | ours ms | V8 ms |")
        L.append("|---|---:|---:|")
        for u, oc, vc, so, sv in sorted(unpaired, key=lambda r: -(r[3] + r[4]))[:top]:
            L.append(f"| {unit_title(u, func_names)} | {ours.ms(so):.1f} | {v8.ms(sv):.1f} |")
    for s, nm in ((ours, "ours"), (v8, "V8")):
        L.append(f"\n## Elsewhere on {nm} (not compiled wasm), top symbols\n")
        L.append("| ms | where |")
        L.append("|---:|---|")
        g = [r for r in glue if (r[1] if s is ours else r[2])]
        items = [(sum(c.total for c in (r[1] if s is ours else r[2])), f"jitted: {short(r[0][1], 80)}") for r in g]
        items += [(n, f"{d}: {short(sym, 80)}") for (d, sym), n in s.other.items()]
        for n, what in sorted(items, key=lambda x: -x[0])[:15]:
            L.append(f"| {s.ms(n):.1f} | {what.replace('|', '¦')} |")

    os.makedirs(os.path.join(bench_dir, "units"), exist_ok=True)
    for f in glob.glob(os.path.join(bench_dir, "units", "*.md")):
        os.remove(f)
    o_index = sorted(ours.codes, key=lambda c: c.addr)
    v_index = sorted(v8.codes, key=lambda c: c.addr)
    idx = {"ours": ([c.addr for c in o_index], o_index), "v8": ([c.addr for c in v_index], v_index)}
    for r in detail:
        u, oc, vc, so, sv = r
        ao, av = analyses[u]
        P = [f"# {unit_title(u, func_names)} — {title}\n"]
        if u[0] == "block":
            for s, nm in ((ours, "ours"), (v8, "V8")):
                key = u[1] if not (s is ours and u[1] in near_by_v8) else near_by_v8[u[1]][0]
                for sha in s.modules:
                    if sha.startswith(key):
                        P.append(f"- module ({nm}): `{os.path.relpath(os.path.join(s.dir, 'modules', sha + '.wasm'), bench_dir)}`")
        P.append(f"\n| | ours | V8 |\n|---|---:|---:|")
        P.append(f"| samples | {so} | {sv} |")
        P.append(f"| ms | {ours.ms(so):.1f} | {v8.ms(sv):.1f} |")
        P.append(f"| code objects | {len(oc)} | {len(vc)} |")
        P.append(f"| static instructions | {ao.static} | {av.static} |")
        P.append(f"| hot instructions | {ao.hot} | {av.hot} |")
        P.append(f"| hot, stack operand | {ao.hot_stack} | {av.hot_stack} |")
        P.append(f"| hot, memory operand | {ao.hot_mem} | {av.hot_mem} |")
        P.append("\n| kind | hot ours | hot V8 | ours − V8 | samples ours | samples V8 |\n|---|---:|---:|---:|---:|---:|")
        for k in sorted(set(ao.hot_kinds) | set(av.hot_kinds), key=lambda k: -abs(ao.hot_kinds[k] - av.hot_kinds[k])):
            P.append(f"| {k} | {ao.hot_kinds[k]} | {av.hot_kinds[k]} | {ao.hot_kinds[k] - av.hot_kinds[k]:+d} | {ao.sample_kinds[k]} | {av.sample_kinds[k]} |")
        P.append("\n## Ours\n")
        listing("ours", ao, ours, idx["ours"], full, P)
        P.append("\n## V8\n")
        listing("V8", av, v8, idx["v8"], full, P)
        with open(os.path.join(bench_dir, "units", unit_file(u)), "w") as f:
            f.write("\n".join(P) + "\n")
    with open(os.path.join(bench_dir, "report.md"), "w") as f:
        f.write("\n".join(L) + "\n")
    print(os.path.join(bench_dir, "report.md"))
    return L


def main():
    d = default_paths()
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)

    def common(p, recording=True):
        p.add_argument("--top", type=int, default=15, help="units in the ranking and pages written (default 15)")
        p.add_argument("--full", action="store_true", help="list cold basic blocks too, not only their size")
        if not recording:
            return
        p.add_argument("--workload", choices=["harness", "kernel"], required=True,
                       help="harness: kwemu's wasm harness alone (KwemuBench); kernel: inside the kernel (Unkernel.Benchmarks)")
        p.add_argument("--bench", action="append", default=[], help="kbench NAME:N (repeatable; default fp:30 and mem:15)")
        p.add_argument("--out", required=True)
        p.add_argument("--harness", default=d["harness"])
        p.add_argument("--elf", default=d["elf"])
        p.add_argument("--kernel", default=d["kernel"], help="the kernel V8 runs (default: the one Computerwelt.Unkernel embeds)")
        p.add_argument("--ours-kernel", action="store_true", help="give --kernel to our side too (default: its bundled kernel, which carries the code image)")
        p.add_argument("--node", default=os.environ.get("NODE", "/opt/node24/bin/node" if os.path.exists("/opt/node24/bin/node") else "node"))
        p.add_argument("--node-flags", default=os.environ.get("NODE_FLAGS", ""))
        p.add_argument("--period", type=int, default=250000, help="sampling period, ns of CPU time (default 250000)")
        p.add_argument("--no-jit", action="store_true", help="kernel workload: kwemu's JIT off on both sides (all guest code through its interpreter)")

    p = sub.add_parser("run", help="record both sides of each bench, then report")
    common(p)
    p = sub.add_parser("record", help="record one side of one bench")
    common(p)
    p.add_argument("--side", choices=["ours", "v8"], required=True)
    p = sub.add_parser("report", help="write the report of recordings already made")
    p.add_argument("dir", help="a bench directory (with ours/ and v8/), or a run directory holding several")
    common(p, recording=False)
    a = ap.parse_args()

    if a.cmd == "report":
        dirs = [a.dir] if os.path.isdir(os.path.join(a.dir, "ours")) else sorted(os.path.dirname(p) for p in glob.glob(os.path.join(a.dir, "*", "ours")))
        for b in dirs:
            report(b, a.top, a.full)
        return
    benches = [tuple(b.split(":", 1)) for b in (a.bench or ["fp:30", "mem:15"])]
    for name, n in benches:
        bdir = os.path.join(a.out, f"{a.workload}-{name}-{n}")
        sides = ["ours", "v8"] if a.cmd == "run" else [a.side]
        for s in sides:
            record(s, a.workload, (name, n), os.path.join(bdir, s), a)
        if a.cmd == "run":
            report(bdir, a.top, a.full)


if __name__ == "__main__":
    main()
