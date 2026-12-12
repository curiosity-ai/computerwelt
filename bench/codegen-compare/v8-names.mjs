// Preloaded into node (node --import ./v8-names.mjs ...) by codegen_compare.py: every small
// wasm module (64 KiB or less: kwemu's compiled blocks) is compiled with a "name" section
// that names each of its functions kwblk_<first 16 hex digits of the SHA-256 of the module's
// bytes>_<function index>, so V8's perf jitdump names the code of each block by content
// (JS:kwblk_..._0-0-turbofan) rather than as one more JS:wasm-function[0]. The hash is of the
// bytes as the host was handed them, before the section is added, which is what this engine's
// COMPUTERWELT_WASM_MODULE_LOG hashes. A name section is a custom section: it changes no code.
// CODEGEN_COMPARE_V8_LOG=DIR also writes DIR/modules.tsv (sha256, bytes) and DIR/SHA256.wasm.
import { createHash } from "node:crypto";
import { appendFileSync, existsSync, mkdirSync, writeFileSync } from "node:fs";
import path from "node:path";

const LIMIT = 64 * 1024;
const logDir = process.env.CODEGEN_COMPARE_V8_LOG;
if (logDir) mkdirSync(logDir, { recursive: true });

function u8(src) {
  if (src instanceof Uint8Array) return src;
  if (ArrayBuffer.isView(src)) return new Uint8Array(src.buffer, src.byteOffset, src.byteLength);
  if (src instanceof ArrayBuffer || (typeof SharedArrayBuffer !== "undefined" && src instanceof SharedArrayBuffer)) return new Uint8Array(src);
  return null;
}

function leb(n) {
  const out = [];
  do {
    let b = n & 0x7f;
    n >>>= 7;
    if (n) b |= 0x80;
    out.push(b);
  } while (n);
  return out;
}

function readLeb(b, o) {
  let r = 0, s = 0, x;
  do { x = b[o++]; r += (x & 0x7f) * 2 ** s; s += 7; } while (x & 0x80);
  return [r, o];
}

function limits(b, p) {
  const [flags, q] = readLeb(b, p);
  [, p] = readLeb(b, q);
  if (flags & 1) [, p] = readLeb(b, p);
  return p;
}

/** [imported functions, defined functions, has a name section], or null for what this does not read. */
function shape(b) {
  let o = 8, imported = 0, defined = 0, named = false;
  while (o < b.length) {
    const id = b[o];
    let [size, p] = readLeb(b, o + 1);
    const end = p + size;
    if (id === 0) {
      const [n, q] = readLeb(b, p);
      if (n === 4 && String.fromCharCode(...b.subarray(q, q + 4)) === "name") named = true;
    } else if (id === 2) {
      let n;
      [n, p] = readLeb(b, p);
      for (let i = 0; i < n; i++) {
        let l;
        [l, p] = readLeb(b, p); p += l; // module
        [l, p] = readLeb(b, p); p += l; // field
        const kind = b[p++];
        if (kind === 0) { [, p] = readLeb(b, p); imported++; }
        else if (kind === 1) { p = limits(b, p + 1); } // table: reftype, limits
        else if (kind === 2) { p = limits(b, p); } // memory
        else if (kind === 3) { p += 2; } // global: valtype, mut
        else return null;
      }
    } else if (id === 3) {
      [defined] = readLeb(b, p);
    }
    o = end;
  }
  return [imported, defined, named];
}

function tag(src) {
  const b = u8(src);
  if (!b || b.length > LIMIT || b.length < 8) return src;
  let s;
  try { s = shape(b); } catch { return src; }
  if (!s || s[2] || s[1] === 0) return src;
  const bytes = b.slice();
  const sha = createHash("sha256").update(bytes).digest("hex");
  if (logDir) {
    appendFileSync(path.join(logDir, "modules.tsv"), `${sha}\t${bytes.length}\n`);
    const f = path.join(logDir, `${sha}.wasm`);
    if (!existsSync(f)) writeFileSync(f, bytes);
  }
  const [imported, defined] = s;
  const names = [...leb(defined)];
  for (let i = 0; i < defined; i++) {
    const name = Buffer.from(`kwblk_${sha.slice(0, 16)}_${i}`);
    names.push(...leb(imported + i), ...leb(name.length), ...name);
  }
  const body = [4, 0x6e, 0x61, 0x6d, 0x65, 1, ...leb(names.length), ...names]; // "name", subsection 1: function names
  const section = Uint8Array.from([0, ...leb(body.length), ...body]);
  const out = new Uint8Array(bytes.length + section.length);
  out.set(bytes);
  out.set(section, bytes.length);
  return out;
}

const OrigModule = WebAssembly.Module;
class Module extends OrigModule {
  constructor(bytes, ...rest) { super(tag(bytes), ...rest); }
  // A module WebAssembly.compile made is a WebAssembly.Module still (hosts test it).
  static [Symbol.hasInstance](x) { return x instanceof OrigModule; }
}
const origCompile = WebAssembly.compile, origInstantiate = WebAssembly.instantiate;
Object.defineProperty(WebAssembly, "Module", { value: Module, writable: true, configurable: true });
WebAssembly.compile = (bytes, ...rest) => origCompile.call(WebAssembly, tag(bytes), ...rest);
WebAssembly.instantiate = (src, ...rest) => origInstantiate.call(WebAssembly, src instanceof OrigModule ? src : tag(src), ...rest);
