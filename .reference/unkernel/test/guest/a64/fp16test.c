// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
/*
 * A64 half-precision (FEAT_FP16) self-test. It enumerates every FP16
 * encoding with all its non-register fields (Q, U, a, opcode, sf, rmode,
 * scale, cond, nzcv, imm8, immh:immb, H:L:M), from its own tables of the
 * Arm ARM: scalar FP with ftype 11 (1, 2 and 3 sources, FCMP, FCCMP,
 * FCSEL, FMOV immediate and general, conversions to and from integers and
 * fixed point) and the AdvSIMD FP16 classes and forms (three same and
 * two-register misc, vector and scalar, across lanes, scalar pairwise,
 * shift by immediate, by element, FMOV vector immediate). Each word is
 * patched into a trampoline in an RWX page and run over register states
 * full of half edge values (NaNs of both kinds, infinities, zeros,
 * denormals, the edges of the normal and integer ranges, products near
 * the smallest normal, FMLA cancellation), 16-bit and 64-bit integers,
 * under every FPCR rounding mode with FZ16, DN, and FZ and AHP (which half
 * arithmetic ignores), and NZCV. V0..V31, X8..X15, NZCV and FPSR after
 * each run are folded into one hash per class and opcode. A few known
 * answers come first (exit status = failures). test/a64-test.mjs requires
 * the same output as qemu-aarch64 (its default cpu has FEAT_FP16).
 *
 *   fp16test              known answers, then hashes per class/opcode
 *   fp16test v            one line per word (to find a differing word)
 *   fp16test w SEED HEX.. run the given words over register states made
 *                         from SEED, print "<word> <hash>" (the
 *                         differential fuzz, test/a64-simd-fuzz.mjs --fp16)
 *   fp16test W SEED HEX.. the same, "<word> ILL" for SIGILL (qemu only)
 *   fp16test d SEED HEX   dump every state's FPCR, V0, V1, V2 before and
 *                         V0, FPSR, NZCV after (to find a differing lane)
 *
 * Runs the instructions unconditionally (no HWCAP check).
 */
#include <setjmp.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>

typedef uint64_t u64;
typedef uint32_t u32;
typedef uint16_t u16;

/* x0 = struct st: q0..q31, fpsr, fpcr, nzcv, x8..x15 (caller-saved: the
 * words under test take their general registers from there). Saves d8..d15
 * (callee-saved), leaves FPCR = 0 for the C code. */
__asm__(".text\n.balign 4\n.global tramp_start\ntramp_start:\n"
        "  stp d8, d9, [sp, #-64]!\n  stp d10, d11, [sp, #16]\n"
        "  stp d12, d13, [sp, #32]\n  stp d14, d15, [sp, #48]\n"
        "  ldp q0, q1, [x0, #0]\n  ldp q2, q3, [x0, #32]\n  ldp q4, q5, [x0, #64]\n"
        "  ldp q6, q7, [x0, #96]\n  ldp q8, q9, [x0, #128]\n  ldp q10, q11, [x0, #160]\n"
        "  ldp q12, q13, [x0, #192]\n  ldp q14, q15, [x0, #224]\n  ldp q16, q17, [x0, #256]\n"
        "  ldp q18, q19, [x0, #288]\n  ldp q20, q21, [x0, #320]\n  ldp q22, q23, [x0, #352]\n"
        "  ldp q24, q25, [x0, #384]\n  ldp q26, q27, [x0, #416]\n  ldp q28, q29, [x0, #448]\n"
        "  ldp q30, q31, [x0, #480]\n"
        "  ldr x1, [x0, #512]\n  msr fpsr, x1\n  ldr x1, [x0, #528]\n  msr nzcv, x1\n"
        "  add x1, x0, #512\n  ldp x8, x9, [x1, #24]\n  ldp x10, x11, [x1, #40]\n"
        "  ldp x12, x13, [x1, #56]\n  ldp x14, x15, [x1, #72]\n"
        "  ldr x1, [x0, #520]\n  msr fpcr, x1\n"
        ".global tramp_slot\ntramp_slot:\n  nop\n"
        "  mrs x1, fpsr\n  msr fpcr, xzr\n  str x1, [x0, #512]\n"
        "  mrs x1, nzcv\n  str x1, [x0, #528]\n"
        "  add x1, x0, #512\n  stp x8, x9, [x1, #24]\n  stp x10, x11, [x1, #40]\n"
        "  stp x12, x13, [x1, #56]\n  stp x14, x15, [x1, #72]\n"
        "  stp q0, q1, [x0, #0]\n  stp q2, q3, [x0, #32]\n  stp q4, q5, [x0, #64]\n"
        "  stp q6, q7, [x0, #96]\n  stp q8, q9, [x0, #128]\n  stp q10, q11, [x0, #160]\n"
        "  stp q12, q13, [x0, #192]\n  stp q14, q15, [x0, #224]\n  stp q16, q17, [x0, #256]\n"
        "  stp q18, q19, [x0, #288]\n  stp q20, q21, [x0, #320]\n  stp q22, q23, [x0, #352]\n"
        "  stp q24, q25, [x0, #384]\n  stp q26, q27, [x0, #416]\n  stp q28, q29, [x0, #448]\n"
        "  stp q30, q31, [x0, #480]\n"
        "  ldp d10, d11, [sp, #16]\n  ldp d12, d13, [sp, #32]\n  ldp d14, d15, [sp, #48]\n"
        "  ldp d8, d9, [sp], #64\n  ret\n"
        ".global tramp_end\ntramp_end:\n");
extern const char tramp_start[], tramp_slot[], tramp_end[];

struct st {
    u64 v[64];
    u64 fpsr, fpcr, nzcv;
    u64 x[8]; /* x8..x15 */
} __attribute__((aligned(16)));

static char *code;
static u32 *slot;

static void setup(void) {
    code = mmap(0, 4096, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (code == MAP_FAILED) {
        puts("mmap failed");
        exit(1);
    }
    memcpy(code, tramp_start, tramp_end - tramp_start);
    slot = (u32 *)(code + (tramp_slot - tramp_start));
}
static void patch(u32 w) {
    *slot = w;
    __builtin___clear_cache((char *)slot, (char *)(slot + 1));
}
static void run(struct st *s) { ((void (*)(struct st *))code)(s); }

/* ---- operands ------------------------------------------------------------------ */

static u64 rng;
static u64 next(void) {
    rng ^= rng << 13;
    rng ^= rng >> 7;
    rng ^= rng << 17;
    return rng;
}

/* A random half biased towards the cases where rounding, flags and NaN
 * rules differ. */
static u16 rnd_half(void) {
    u64 r = next(), m = next() & 0x3ff, e;
    switch (next() % 8) {
    case 0: m &= ~0x1full; break;
    case 1: m |= 0x3ff & ~((1ull << (next() % 10)) - 1); break;
    case 2: m &= 0x303; break;
    case 3: m = next() % 4; break;
    case 4: m = 0x3ff - next() % 4; break;
    }
    switch (r % 18) {
    case 0: e = 0; m = 0; break;
    case 1: e = 31; m = 0; break;
    case 2: e = 31; m |= 0x200; break;
    case 3: e = 31; m &= ~0x200ull; if (!m) m = 1; break;
    case 4: case 5: e = 0; if (!m) m = 1; break;
    case 6: e = 1 + next() % 2; break;
    case 7: e = 29 + next() % 2; break;
    case 8: case 9: e = 12 + next() % 7; break;
    case 10: e = 15 + next() % 13; break; /* integers up to 2^12 */
    case 11: e = 26 + next() % 4; break; /* integer limits, FRECPE edges */
    case 12: e = 13 + next() % 3; break; /* FRINT halves */
    default: e = next() % 32; break;
    }
    return (u16)(((r >> 40) & 1) << 15 | e << 10 | m);
}

static u64 rnd_int(void) {
    u64 r = next(), v;
    int k = next() % 64;
    switch (r % 8) {
    case 0: v = next() % 8; break;
    case 1: v = (1ull << k) + (next() % 7) - 3; break;
    case 2: v = -((1ull << k) + (next() % 7) - 3); break;
    case 3: v = (next() >> (next() % 64)); break;
    case 4: v = (1ull << (k % 17)) + (next() % 7) - 3; break; /* around 16-bit limits */
    case 5: v = -((1ull << (k % 17)) + (next() % 7) - 3); break;
    default: v = next(); break;
    }
    return v;
}

static const u16 edge16[] = {
    0, 0x8000, 0x3c00, 0xbc00, 0x7c00, 0xfc00, 0x7e00, 0xfe01, 0x7d00, 0xfd55, 0x7fff,
    0x0001, 0x8001, 0x03ff, 0x0400, 0x8400, 0x0401, 0x7bff, 0xfbff, 0x3800, 0x3e00,
    0x4000, 0x4200, 0xc100, 0x7800, 0xf800, 0x77ff, 0x3bff, 0x3c01, 0x0200, 0x01ff,
    0x7400, 0x3555, 0x4248, 0x5bff, 0x6400, 0xe400, 0x6000, 0x7a00, 0x3c00 | 0x200,
};
#define N16 (sizeof edge16 / sizeof edge16[0])

/* half <-> float, exact for normal and denormal halves; rounding to half
 * truncates (the relations below add jitter anyway) */
static float h2f(u16 h) {
    u32 s = (u32)(h >> 15) << 31, e = (h >> 10) & 31, m = h & 0x3ff, x;
    if (e == 31) x = s | 0x7f800000 | m << 13;
    else if (e) x = s | (e + 112) << 23 | m << 13;
    else {
        float f = (float)m * 0x1p-24f;
        return s ? -f : f;
    }
    float f;
    memcpy(&f, &x, 4);
    return f;
}
static u16 f2h(float f) {
    u32 x;
    memcpy(&x, &f, 4);
    u32 s = (x >> 16) & 0x8000, e = (x >> 23) & 0xff;
    float a = f < 0 ? -f : f;
    if (e == 0xff) return (u16)(s | 0x7c00 | ((x & 0x7fffff) ? 0x200 : 0));
    if (a >= 65536.0f) return (u16)(s | 0x7c00);
    if (a < 0x1p-14f) return (u16)(s | (u32)(a * 0x1p24f));
    return (u16)(s | ((e - 112) << 10 | (x & 0x7fffff) >> 13));
}

/* Lane i (16 bits) of register r in state s. */
static u16 get(struct st *s, int r, int i) { return (u16)(s->v[2 * r + i / 4] >> (16 * (i % 4))); }
static void put(struct st *s, int r, int i, u16 x) {
    u64 *p = &s->v[2 * r + i / 4];
    int sh = 16 * (i % 4);
    *p = (*p & ~(0xffffull << sh)) | (u64)x << sh;
}

/* Operand relations between lanes of V1 (n), V2 (m) and V0/V3 (d, a):
 * products and quotients next to the smallest normal (tininess, FZ16), n*m
 * next to 2 (FRECPS) and 3 (FRSQRTS), d next to -(n*m) and n*m (FMLA,
 * FMADD cancellation). */
static void relate(struct st *s) {
    for (int i = 0; i < 8; i++) {
        int kind = next() % 8;
        if (kind >= 5) continue;
        int jit = (int)(next() % 7) - 3;
        float n = h2f(get(s, 1, i)), m = h2f(get(s, 2, i));
        int d = next() & 1 ? 0 : 3;
        switch (kind) {
        case 0: put(s, 2, i, (u16)(f2h(next() & 1 ? n / 0x1p-14f : 0x1p-14f / n) + jit)); break;
        case 1: put(s, 2, i, (u16)(f2h(2.0f / n) + jit)); break;
        case 2: put(s, 2, i, (u16)(f2h(3.0f / n) + jit)); break;
        case 3: put(s, d, i, (u16)((f2h(n * m) ^ 0x8000) + jit)); break;
        case 4: put(s, d, i, (u16)(f2h(n * m) + jit)); break;
        }
    }
}

#define NSTATE 48
static struct st states[NSTATE];

/* State k: half lanes, except 16-bit integer lanes for k % 4 == 3; FPCR
 * RMode = k % 4, FZ16 = k / 4 % 2, DN = k / 8 % 2, FZ = k / 16 % 2, AHP
 * for k % 3 == 0; FPSR preset (IXC, QC) for k % 7 == 6; NZCV k % 16. */
static void make_states(u64 seed) {
    rng = seed ? seed : 1;
    for (int k = 0; k < NSTATE; k++) {
        struct st *s = &states[k];
        int ints = k % 4 == 3;
        for (int r = 0; r < 32; r++)
            for (int i = 0; i < 8; i++)
                put(s, r, i, ints ? (u16)rnd_int() : next() % 3 == 0 ? edge16[next() % N16] : rnd_half());
        if (!ints) relate(s);
        for (int i = 0; i < 8; i++) {
            u64 x = rnd_int();
            if (next() % 4 == 0) x = (x & ~0xffffull) | edge16[next() % N16];
            s->x[i] = x;
        }
        s->fpcr = (u64)(k & 3) << 22 | (u64)(k >> 2 & 1) << 19 | (u64)(k >> 3 & 1) << 25 |
                  (u64)(k >> 4 & 1) << 24 | (u64)(k % 3 == 0) << 26;
        s->fpsr = k % 7 == 6 ? (1u << 27 | 1u << 4) : 0;
        s->nzcv = (u64)(k % 16) << 28;
    }
}

static u64 mix(u64 h, u64 v) { return (h ^ v) * 0x100000001b3ull; }

/* run word w over the first n states, hash V, FPSR, NZCV and X8..X15 */
static u64 test_word(u32 w, int n) {
    struct st s;
    u64 h = 0xcbf29ce484222325ull;
    patch(w);
    for (int k = 0; k < n; k++) {
        s = states[k];
        run(&s);
        for (int i = 0; i < 64; i++) h = mix(h, s.v[i]);
        h = mix(h, s.fpsr);
        h = mix(h, s.nzcv);
        for (int i = 0; i < 8; i++) h = mix(h, s.x[i]);
    }
    return h;
}

/* ---- the FP16 encodings (Arm ARM) ----------------------------------------------- */

/* three same (FP16), opcode<2:0>: bit 0 vector, bit 1 scalar, by U, a */
static const unsigned char same_h[2][2][8] = {
    /* U=0 a=0: FMAXNM FMLA FADD FMULX FCMEQ - FMAX FRECPS */
    {{1, 1, 1, 3, 3, 0, 1, 3},
     /* U=0 a=1: FMINNM FMLS FSUB - - - FMIN FRSQRTS */
     {1, 1, 1, 0, 0, 0, 1, 3}},
    /* U=1 a=0: FMAXNMP - FADDP FMUL FCMGE FACGE FMAXP FDIV */
    {{1, 0, 1, 1, 3, 3, 1, 1},
     /* U=1 a=1: FMINNMP - FABD - FCMGT FACGT FMINP - */
     {1, 0, 3, 0, 3, 3, 1, 0}},
};

/* two-register misc (FP16): bit 0 vector, bit 1 scalar, by U, a, opcode
 * (0x0c..0x0f -> 0..3, 0x18..0x1f -> 4..11) */
static const unsigned char misc_h[2][2][12] = {
    /* U=0 a=0: - - - - FRINTN FRINTM FCVTNS FCVTMS FCVTAS SCVTF - - */
    {{0, 0, 0, 0, 1, 1, 3, 3, 3, 3, 0, 0},
     /* U=0 a=1: FCMGT0 FCMEQ0 FCMLT0 FABS FRINTP FRINTZ FCVTPS FCVTZS - FRECPE - FRECPX */
     {3, 3, 3, 1, 1, 1, 3, 3, 0, 3, 0, 2}},
    /* U=1 a=0: - - - - FRINTA FRINTX FCVTNU FCVTMU FCVTAU UCVTF - - */
    {{0, 0, 0, 0, 1, 1, 3, 3, 3, 3, 0, 0},
     /* U=1 a=1: FCMGE0 FCMLE0 - FNEG - FRINTI FCVTPU FCVTZU - FRSQRTE - FSQRT */
     {3, 3, 0, 1, 0, 1, 3, 3, 0, 3, 0, 1}},
};

/* ---- enumeration --------------------------------------------------------------- */

static int verbose;
static int total;

struct group {
    const char *cls;
    int op, n;
    u64 h;
};
static struct group cur;
static void flush(void) {
    if (cur.n) printf("%-7s op%02x n=%-4d %016llx\n", cur.cls, cur.op, cur.n, (unsigned long long)cur.h);
    cur.n = 0;
    cur.h = 0xcbf29ce484222325ull;
}
static void group(const char *cls, int op) {
    flush();
    cur.cls = cls;
    cur.op = op;
}
static void word(u32 w) {
    u64 h = test_word(w, NSTATE);
    if (verbose) printf("%08x %016llx\n", w, (unsigned long long)h);
    cur.h = mix(cur.h, h);
    cur.n++;
    total++;
}

/* V registers: Rd 0, Rn 1, Rm 2, Ra 3; X registers: Rd x8, Rn x9 */
#define RD 0
#define RN 1
#define RM 2
#define RA 3
#define XD 8
#define XN 9

static void enumerate(void) {
    /* scalar FP, ftype 11 */
    group("dp1", 0);
    for (u32 op = 0; op < 16; op++)
        if (op < 4 || (op >= 8 && op != 13)) word(0x1ee04000u | op << 15 | RN << 5 | RD);
    group("dp2", 0);
    for (u32 op = 0; op <= 8; op++) word(0x1ee00800u | RM << 16 | op << 12 | RN << 5 | RD);
    group("dp3", 0);
    for (u32 o = 0; o < 4; o++) word(0x1fc00000u | (o >> 1) << 21 | RM << 16 | (o & 1) << 15 | RA << 10 | RN << 5 | RD);
    group("fcmp", 0);
    for (u32 opc = 0; opc < 4; opc++) word(0x1ee02000u | RM << 16 | RN << 5 | opc << 3);
    group("fccmp", 0);
    for (u32 cond = 0; cond < 16; cond++)
        for (u32 op = 0; op < 2; op++) {
            word(0x1ee00400u | RM << 16 | cond << 12 | RN << 5 | op << 4 | (cond * 7 + op) % 16);
        }
    group("fcsel", 0);
    for (u32 cond = 0; cond < 16; cond++) word(0x1ee00c00u | RM << 16 | cond << 12 | RN << 5 | RD);
    group("fimm", 0);
    for (u32 imm = 0; imm < 256; imm++) word(0x1ee01000u | imm << 13 | RD);
    /* conversion (integer): sf 0 0 11110 11 1 rmode opcode 000000 Rn Rd */
    for (u32 sf = 0; sf < 2; sf++) {
        group("cvtint", sf);
        for (u32 rm = 0; rm < 4; rm++)
            for (u32 opc = 0; opc < 8; opc++) {
                if (rm && opc > 1) continue;
                u32 w = sf << 31 | 0x1ee00000u | rm << 19 | opc << 16;
                int from = opc == 2 || opc == 3 || opc == 7;
                word(w | (from ? XN << 5 | RD : RN << 5 | XD));
            }
    }
    /* conversion (fixed point): sf 0 0 11110 11 0 rmode opcode scale Rn Rd */
    for (u32 sf = 0; sf < 2; sf++) {
        group("cvtfix", sf);
        for (u32 scale = sf ? 0 : 32; scale < 64; scale++) {
            word(sf << 31 | 0x1ec20000u | scale << 10 | XN << 5 | RD); /* scvtf */
            word(sf << 31 | 0x1ec30000u | scale << 10 | XN << 5 | RD); /* ucvtf */
            word(sf << 31 | 0x1ed80000u | scale << 10 | RN << 5 | XD); /* fcvtzs */
            word(sf << 31 | 0x1ed90000u | scale << 10 | RN << 5 | XD); /* fcvtzu */
        }
    }
    /* AdvSIMD three same (FP16): 0 Q U 01110 a 10 Rm 00 opcode 1 Rn Rd; scalar 01 U 11110 ... */
    for (int sc = 0; sc < 2; sc++)
        for (u32 op = 0; op < 8; op++) {
            group(sc ? "s3same" : "3same", op);
            for (u32 u = 0; u < 2; u++)
                for (u32 a = 0; a < 2; a++)
                    for (u32 q = 0; q < 2; q++) {
                        if (sc && !q) continue;
                        if (!(same_h[u][a][op] & (sc ? 2 : 1))) continue;
                        word((sc ? 0x5e400400u : 0x0e400400u) | q << 30 | u << 29 | a << 23 | RM << 16 | op << 11 | RN << 5 | RD);
                    }
        }
    /* two-register misc (FP16): 0 Q U 01110 a 1111 00 opcode 10 Rn Rd */
    for (int sc = 0; sc < 2; sc++)
        for (u32 op = 0x0c; op < 0x20; op++) {
            int i = op <= 0x0f ? (int)op - 0x0c : op >= 0x18 ? (int)op - 0x18 + 4 : -1;
            if (i < 0) continue;
            group(sc ? "s2misc" : "2misc", op);
            for (u32 u = 0; u < 2; u++)
                for (u32 a = 0; a < 2; a++)
                    for (u32 q = 0; q < 2; q++) {
                        if (sc && !q) continue;
                        if (!(misc_h[u][a][i] & (sc ? 2 : 1))) continue;
                        word((sc ? 0x5e780800u : 0x0e780800u) | q << 30 | u << 29 | a << 23 | op << 12 | RN << 5 | RD);
                    }
        }
    /* across lanes: 0 Q 0 01110 a 0 11000 opcode 10 Rn Rd */
    group("across", 0);
    for (u32 op = 0x0c; op < 0x10; op += 3)
        for (u32 a = 0; a < 2; a++)
            for (u32 q = 0; q < 2; q++) word(0x0e300800u | q << 30 | a << 23 | op << 12 | RN << 5 | RD);
    /* scalar pairwise: 01 0 11110 a 0 11000 opcode 10 Rn Rd */
    group("spair", 0);
    for (u32 op = 0x0c; op < 0x10; op++)
        for (u32 a = 0; a < 2; a++)
            if (op != 0x0e && !(op == 0x0d && a)) word(0x5e300800u | a << 23 | op << 12 | RN << 5 | RD);
    /* shift by immediate, immh 001x: 0 Q U 011110 immh immb opcode 1 Rn Rd */
    for (int sc = 0; sc < 2; sc++) {
        group(sc ? "sshift" : "shift", 0);
        for (u32 op = 0x1c; op < 0x20; op += 3)
            for (u32 u = 0; u < 2; u++)
                for (u32 hb = 16; hb < 32; hb++)
                    for (u32 q = 0; q < 2; q++) {
                        if (sc && !q) continue;
                        word((sc ? 0x5f000400u : 0x0f000400u) | q << 30 | u << 29 | hb << 16 | op << 11 | RN << 5 | RD);
                    }
    }
    /* by element, size 00: 0 Q U 01111 00 L M Rm opcode H 0 Rn Rd (Rm = V2) */
    for (int sc = 0; sc < 2; sc++) {
        group(sc ? "selem" : "elem", 0);
        for (u32 op = 1; op <= 9; op += 4)
            for (u32 u = 0; u < 2; u++) {
                if (u && op != 9) continue;
                for (u32 hlm = 0; hlm < 8; hlm++)
                    for (u32 q = 0; q < 2; q++) {
                        if (sc && !q) continue;
                        u32 h = hlm >> 2, l = (hlm >> 1) & 1, m = hlm & 1;
                        word((sc ? 0x5f000000u : 0x0f000000u) | q << 30 | u << 29 | l << 21 | m << 20 | RM << 16 | op << 12 | h << 11 | RN << 5 | RD);
                    }
            }
    }
    /* FMOV (vector, immediate), half: 0 Q 0 0111100000 abc 1111 1 1 defgh Rd */
    group("fmovv", 0);
    for (u32 imm = 0; imm < 256; imm++)
        for (u32 q = 0; q < 2; q++) word(0x0f00fc00u | q << 30 | (imm >> 5) << 16 | (imm & 31) << 5 | RD);
    flush();
}

/* ---- known answers ------------------------------------------------------------- */

static int failures;
/* run w with V1 = n, V2 = m, V0 = d, X9 = x (the rest zero) and FPCR fc;
 * compare V0 (or X8 with `gpr`), and FPSR */
static void check(const char *what, u32 w, u64 n_lo, u64 n_hi, u64 m_lo, u64 d_lo, u64 x, u64 fc, int gpr,
                  u64 want_lo, u64 want_hi, u64 want_f) {
    struct st s;
    memset(&s, 0, sizeof s);
    s.v[2] = n_lo;
    s.v[3] = n_hi;
    s.v[4] = m_lo;
    s.v[0] = d_lo;
    s.x[1] = x;
    s.fpcr = fc;
    patch(w);
    run(&s);
    u64 lo = gpr ? s.x[0] : s.v[0], hi = gpr ? 0 : s.v[1];
    if (lo != want_lo || hi != want_hi || s.fpsr != want_f) {
        printf("FAIL %s: %08x = %016llx:%016llx fpsr %llx, want %016llx:%016llx fpsr %llx\n", what, w,
               (unsigned long long)hi, (unsigned long long)lo, (unsigned long long)s.fpsr,
               (unsigned long long)want_hi, (unsigned long long)want_lo, (unsigned long long)want_f);
        failures++;
    }
}

enum { IOC = 1, DZC = 2, OFC = 4, UFC = 8, IXC = 16, IDC = 128 };
enum { FZ16 = 1 << 19, FZ = 1 << 24, DN = 1 << 25, AHP = 1 << 26, RP = 1 << 22 };

static void known(void) {
    /* fadd h0, h1, h2: 1 + 2^-24 is inexact; FZ16 flushes the denormal without IDC */
    check("fadd inexact", 0x1ee22820, 0x3c00, 0, 0x0001, 0, 0, FZ, 0, 0x3c00, 0, IXC);
    check("fadd fz16", 0x1ee22820, 0x3c00, 0, 0x0001, 0, 0, FZ16, 0, 0x3c00, 0, 0);
    /* fmul h0, h1, h2: 2^-14 * 2^-10 = 2^-24 exactly; flushed under FZ16 with UFC */
    check("fmul denormal", 0x1ee20820, 0x0400, 0, 0x1400, 0, 0, 0, 0, 0x0001, 0, 0);
    check("fmul fz16", 0x1ee20820, 0x0400, 0, 0x1400, 0, 0, FZ16, 0, 0, 0, UFC);
    /* fadd overflow, AHP ignored */
    check("fadd overflow", 0x1ee22820, 0x7bff, 0, 0x7bff, 0, 0, AHP, 0, 0x7c00, 0, OFC | IXC);
    /* fsqrt h0, h1: sqrt(2), rounded up under RP */
    check("fsqrt", 0x1ee1c020, 0x4000, 0, 0, 0, 0, 0, 0, 0x3da8, 0, IXC);
    check("fsqrt rp", 0x1ee1c020, 0x4000, 0, 0, 0, 0, RP, 0, 0x3da9, 0, IXC);
    /* fcvtzs w8, h1: -65504 */
    check("fcvtzs w", 0x1ef80028, 0xfbff, 0, 0, 0, 0, 0, 1, 0xffff0020, 0, 0);
    /* scvtf h0, x9: 65520 rounds to infinity */
    check("scvtf overflow", 0x9ee20120, 0, 0, 0, 0, 65520, 0, 0, 0x7c00, 0, OFC | IXC);
    /* fmov h0, #-0.125; fmov w8, h1 (zero-extended) */
    check("fmov imm", 0x1ef81000, 0, 0, 0, 0, 0, 0, 0, 0xb000, 0, 0);
    check("fmov to w", 0x1ee60028, 0xffffffffffff8001ull, 0, 0, 0, 0, 0, 1, 0x8001, 0, 0);
    /* faddp v0.8h, v1.8h, v2.8h */
    check("faddp", 0x6e421420, 0x4400400040003c00ull, 0x3c00bc0000000000ull, 0x3c00, 0, 0, 0, 0,
          0x0000000046004200ull, 0x0000000000003c00ull, 0);
    /* fmaxnmv h0, v1.8h: a quiet NaN loses, the signalling one raises IOC */
    check("fmaxnmv", 0x4e30c820, 0x7e003c004000bc00ull, 0x7d0042004400c000ull, 0, 0, 0, 0, 0, 0x4400, 0, IOC);
    /* fmul v0.8h, v1.8h, v2.h[3] (index H:L:M = 011) */
    check("fmul elem", 0x4f329020, 0x4000400040004000ull, 0x4000400040004000ull, 0x4200000000000000ull, 0, 0, 0, 0,
          0x4600460046004600ull, 0x4600460046004600ull, 0);
    /* frecpe h0, h1: 1.0 -> 255/256 */
    check("frecpe", 0x5ef9d820, 0x3c00, 0, 0, 0, 0, 0, 0, 0x3bfc, 0, 0);
    /* fcvtzs v0.4h, v1.4h: saturates to 16 bits */
    check("fcvtzs 4h", 0x0ef9b820, 0xfc007c00bc007bffull, 0, 0, 0, 0, 0, 0, 0x80007fffffff7fffull, 0, IOC);
    /* scvtf v0.4h, v1.4h, #16: 32767 / 2^16 rounds to 0.5, 2^-16 is a denormal */
    check("scvtf fixed", 0x0f10e420, 0x8000000000017fffull, 0, 0, 0, 0, 0, 0, 0xb800000001003800ull, 0, IXC);
}

/* ---- words mode (differential fuzz) --------------------------------------------- */

static sigjmp_buf jb;
static void on_ill(int sig) {
    (void)sig;
    siglongjmp(jb, 1);
}

static void dump(u32 w) {
    patch(w);
    for (int k = 0; k < NSTATE; k++) {
        struct st s = states[k];
        printf("%2d fpcr %08llx fpsr %08llx nzcv %llx d %016llx:%016llx n %016llx:%016llx m %016llx:%016llx x9 %016llx",
               k, (unsigned long long)s.fpcr, (unsigned long long)s.fpsr, (unsigned long long)s.nzcv >> 28,
               (unsigned long long)s.v[1], (unsigned long long)s.v[0], (unsigned long long)s.v[3],
               (unsigned long long)s.v[2], (unsigned long long)s.v[5], (unsigned long long)s.v[4],
               (unsigned long long)s.x[1]);
        run(&s);
        printf(" -> %016llx:%016llx x8 %016llx fpsr %08llx nzcv %llx\n", (unsigned long long)s.v[1],
               (unsigned long long)s.v[0], (unsigned long long)s.x[0], (unsigned long long)s.fpsr,
               (unsigned long long)s.nzcv >> 28);
    }
}

int main(int argc, char **argv) {
    setup();
    if (argc > 3 && (argv[1][0] == 'w' || argv[1][0] == 'W' || argv[1][0] == 'd')) {
        make_states(strtoull(argv[2], 0, 0));
        if (argv[1][0] == 'd') {
            dump(strtoul(argv[3], 0, 16));
            return 0;
        }
        int catch = argv[1][0] == 'W';
        if (catch) {
            struct sigaction sa;
            memset(&sa, 0, sizeof sa);
            sa.sa_handler = on_ill;
            sigaction(SIGILL, &sa, 0);
        }
        for (int i = 3; i < argc; i++) {
            u32 w = strtoul(argv[i], 0, 16);
            if (catch && sigsetjmp(jb, 1)) {
                printf("%08x ILL\n", w);
                continue;
            }
            u64 h = test_word(w, NSTATE);
            printf("%08x %016llx\n", w, (unsigned long long)h);
        }
        return 0;
    }
    verbose = argc > 1 && argv[1][0] == 'v';
    known();
    make_states(0x2545f4914f6cdd1dull);
    cur.h = 0xcbf29ce484222325ull;
    enumerate();
    printf("words %d, %d known-answer failure(s)\n", total, failures);
    return failures;
}
