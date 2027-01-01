// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
/*
 * Flag manipulation (FEAT_FlagM): CFINV, RMIF (every shift and mask), SETF8
 * and SETF16, over every NZCV and edge values, checked against C models
 * (exit status 1 if one differs) and hashed per form, compared with
 * qemu-aarch64 by test/a64-test.mjs. Then CFINV between the instructions
 * that make flags and each condition that reads them, in a loop, for the
 * JIT's lazy flags. It executes the instructions without looking at HWCAP.
 */
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>

typedef uint64_t u64;
typedef uint32_t u32;

static int fails;
static u64 hash;
static void mix(u64 v) {
    hash ^= v;
    hash *= 0x100000001b3ULL;
    hash ^= hash >> 29;
}

static u32 *page;
static u64 one(u32 w, u64 x, u64 nzcv) {
    if (page[2] != w) {
        page[0] = 0xd51b4201; /* msr nzcv, x1 */
        page[1] = 0xd503201f; /* nop */
        page[2] = w;
        page[3] = 0xd53b4200; /* mrs x0, nzcv */
        page[4] = 0xd65f03c0; /* ret */
        __builtin___clear_cache((char *)page, (char *)(page + 5));
    }
    return ((u64(*)(u64, u64))(void *)page)(x, nzcv << 28) >> 28;
}

static void check(const char *form, u64 got, u64 want, u64 x, int f) {
    mix(got);
    if (got != want && fails++ < 20)
        printf("FAIL %s x %#llx nzcv %d: %#llx, want %#llx\n", form, (unsigned long long)x, f,
               (unsigned long long)got, (unsigned long long)want);
}

static u64 setf(u64 x, int n, int f) {
    u64 v = x & ((2ULL << n) - 1);
    return (v >> n & 1) << 3 | (u64)(v == 0) << 2 | (f & 2) | ((x >> n ^ x >> (n + 1)) & 1);
}

static const u64 vals[] = {
    0, 1, 0x7f, 0x80, 0xff, 0x100, 0x17f, 0x180, 0x1ff, 0x7fff, 0x8000, 0xffff, 0x10000, 0x17fff,
    0x18000, 0x7fffffff, 0x80000000, 0xffffffff, 0x100000000, 0x123456789abcdef0, 0x7fffffffffffffff,
    0x8000000000000000, 0xa5a5a5a5a5a5a5a5, 0xffffffffffffff80, 0xffffffffffff8000, ~0ULL,
};
#define NV (sizeof(vals) / sizeof(vals[0]))

/* producer, CFINV (once or twice), then every condition and the flags */
#define COND(c) "cset %w[t], " c "\n\tadd %[r], %[t], %[r], lsl #1\n\t"
#define LAZY(name, producer, inv)                                                                       \
    __attribute__((noinline)) static u64 name(u64 a, u64 b) {                                           \
        u64 r = 0, t;                                                                                   \
        __asm__ volatile(producer "\n\t" inv COND("eq") COND("ne") COND("cs") COND("cc") COND("mi")     \
            COND("pl") COND("vs") COND("vc") COND("hi") COND("ls") COND("ge") COND("lt") COND("gt")     \
            COND("le") "adc %[r], %[r], xzr\n\tmrs %[t], nzcv\n\teor %[r], %[r], %[t]\n\t"              \
            : [r] "+&r"(r), [t] "=&r"(t) : [a] "r"(a), [b] "r"(b) : "cc");                              \
        return r;                                                                                       \
    }
#define CFINV ".inst 0xd500401f\n\t"
#define ALL(n, p) LAZY(n##0, p, "") LAZY(n##1, p, CFINV) LAZY(n##2, p, CFINV CFINV)
ALL(subs, "cmp %[a], %[b]")
ALL(subw, "cmp %w[a], %w[b]")
ALL(adds, "cmn %[a], %[b]")
ALL(ands, "tst %[a], %[b]")
ALL(subk, "cmp %[a], #0")
ALL(ccmp, "cmp %[a], #1\n\tccmp %[a], %[b], #2, ne")

/* what the conditions of `name##0` say, with C flipped, worked out from NZCV */
static u64 model(u32 f) {
    int n = f >> 3 & 1, z = f >> 2 & 1, c = f >> 1 & 1, v = f & 1;
    int k[7] = { z, c, n, v, c && !z, n == v, n == v && !z };
    u64 r = 0;
    for (int i = 0; i < 7; i++) r = ((r << 1 | (u64)k[i]) << 1) | (u64)!k[i];
    return (r + (u64)c) ^ (u64)f << 28;
}
static u32 flags_of(u64 r) {
    for (u32 f = 0; f < 16; f++)
        if (model(f) == r) return f;
    return 99;
}

int main(void) {
    page = mmap(0, 4096, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (page == MAP_FAILED) return 2;
    for (int f = 0; f < 16; f++) check("cfinv", one(0xd500401f, 0, f), f ^ 2, 0, f);
    printf("cfinv %016llx\n", (unsigned long long)hash);
    for (int h = 0; h < 2; h++) {
        hash = 0;
        for (unsigned i = 0; i < NV; i++)
            for (int f = 0; f < 16; f++)
                check(h ? "setf16" : "setf8", one(0x3a00080d | (u32)h << 14, vals[i], f), setf(vals[i], h ? 15 : 7, f), vals[i], f);
        printf("setf%d %016llx\n", h ? 16 : 8, (unsigned long long)hash);
    }
    for (u32 s = 0; s < 64; s++) {
        hash = 0;
        for (u32 m = 0; m < 16; m++)
            for (unsigned i = 13; i < NV; i += 3)
                for (int f = 0; f < 16; f += 5) {
                    u64 x = vals[i], v = (s ? x >> s | x << (64 - s) : x) & 15;
                    check("rmif", one(0xba000400 | s << 15 | m, x, f), (f & ~m) | (v & m), x, f);
                }
        printf("rmif %u %016llx\n", s, (unsigned long long)hash);
    }
    static const struct { const char *n; u64 (*f[3])(u64, u64); } lazy[] = {
        { "subs", { subs0, subs1, subs2 } }, { "subw", { subw0, subw1, subw2 } },
        { "adds", { adds0, adds1, adds2 } }, { "ands", { ands0, ands1, ands2 } },
        { "cmp #0", { subk0, subk1, subk2 } }, { "ccmp", { ccmp0, ccmp1, ccmp2 } },
    };
    for (unsigned k = 0; k < sizeof(lazy) / sizeof(lazy[0]); k++) {
        hash = 0;
        for (int pass = 0; pass < 40; pass++)
            for (unsigned i = 0; i < NV; i++)
                for (unsigned j = 0; j < NV; j++) {
                    u64 r = lazy[k].f[0](vals[i], vals[j]);
                    u32 f = flags_of(r);
                    if (f > 15) { check(lazy[k].n, r, 0, vals[i], (int)j); continue; }
                    check(lazy[k].n, lazy[k].f[1](vals[i], vals[j]), model(f ^ 2), vals[i], (int)j);
                    check(lazy[k].n, lazy[k].f[2](vals[i], vals[j]), r, vals[i], (int)j);
                }
        printf("%s, cfinv %016llx\n", lazy[k].n, (unsigned long long)hash);
    }
    printf("%s\n", fails ? "FAILED" : "ok");
    return fails != 0;
}
