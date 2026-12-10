// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pawan Paudel
/*
 * A64 dot product (FEAT_DotProd) self-test: SDOT and UDOT, vector
 * (.2s/.8b, .4s/.16b) and by element (every index H:L, Vm in V0..V31),
 * over register states of random bytes, the byte extremes (-128 * -128,
 * 255 * 255, -128 * 127, 0, 1) and accumulators that wrap (0x7fffffff,
 * 0xffffffff, 0x80000000), with register triples in V0..V31 (V16..V31,
 * aliased operands). Each word is patched into a trampoline in an RWX page
 * that loads V0..V31, runs it and stores them back.
 *
 * Every run is checked against a C model of the Arm ARM pseudocode (exit
 * status = the number of wrong runs), and V0..V31 after each run are
 * folded into one hash per form, which test/a64-test.mjs compares with
 * qemu-aarch64 (its default cpu has FEAT_DotProd).
 *
 *   dottest           hashes per form, then "words N wrong M"
 *   dottest w HEX..   run the given words, print "<word> <hash>"
 *
 * Runs the instructions unconditionally (no HWCAP check).
 */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>

typedef uint64_t u64;
typedef uint32_t u32;
typedef uint8_t u8;

/* x0 = struct st: q0..q31. Saves d8..d15 (callee-saved). */
__asm__(".text\n.balign 4\n.global tramp_start\ntramp_start:\n"
        "  stp d8, d9, [sp, #-64]!\n  stp d10, d11, [sp, #16]\n"
        "  stp d12, d13, [sp, #32]\n  stp d14, d15, [sp, #48]\n"
        "  ldp q0, q1, [x0, #0]\n  ldp q2, q3, [x0, #32]\n  ldp q4, q5, [x0, #64]\n"
        "  ldp q6, q7, [x0, #96]\n  ldp q8, q9, [x0, #128]\n  ldp q10, q11, [x0, #160]\n"
        "  ldp q12, q13, [x0, #192]\n  ldp q14, q15, [x0, #224]\n  ldp q16, q17, [x0, #256]\n"
        "  ldp q18, q19, [x0, #288]\n  ldp q20, q21, [x0, #320]\n  ldp q22, q23, [x0, #352]\n"
        "  ldp q24, q25, [x0, #384]\n  ldp q26, q27, [x0, #416]\n  ldp q28, q29, [x0, #448]\n"
        "  ldp q30, q31, [x0, #480]\n"
        ".global tramp_slot\ntramp_slot:\n  nop\n"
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
    u8 b[32][16];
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

/* ---- register states --------------------------------------------------------- */

static u64 rng;
static u64 next(void) {
    rng ^= rng << 13;
    rng ^= rng >> 7;
    rng ^= rng << 17;
    return rng;
}
static const u8 edges[] = { 0x80, 0x7f, 0xff, 0x00, 0x01, 0x81, 0xfe };
static const u32 accs[] = { 0x7fffffff, 0xffffffff, 0x80000000, 0, 0xfffc0000, 0x7ffc0001 };
#define NSTATE 24
static struct st states[NSTATE];
static void make_states(void) {
    rng = 0x9e3779b97f4a7c15ull;
    for (int k = 0; k < NSTATE; k++) {
        struct st *s = &states[k];
        for (int r = 0; r < 32; r++)
            for (int i = 0; i < 16; i++) {
                u64 x = next();
                switch (k % 6) {
                case 0: case 1: s->b[r][i] = (u8)x; break;                     /* random */
                case 2: s->b[r][i] = edges[x % sizeof edges]; break;           /* extremes */
                case 3: s->b[r][i] = k & 8 ? 0xff : 0x80; break;               /* all 255 or all -128 */
                case 4: s->b[r][i] = (x & 1) ? edges[(x >> 1) % 3] : (u8)(x >> 8); break;
                default: s->b[r][i] = (u8)(x % 3) - 1; break;                  /* -1, 0, 1 */
                }
            }
        /* accumulators that wrap in half the states */
        if (k & 1)
            for (int r = 0; r < 32; r++)
                for (int e = 0; e < 4; e++) {
                    u32 a = accs[(r + e + k) % (sizeof accs / sizeof accs[0])];
                    memcpy(&s->b[r][4 * e], &a, 4);
                }
    }
}

/* ---- the model (Arm ARM: SDOT, UDOT) ------------------------------------------ */

static void model(struct st *s, u32 w) {
    int q = (w >> 30) & 1, u = (w >> 29) & 1, elem = (w >> 24) & 1;
    int rd = w & 31, rn = (w >> 5) & 31, rm = (w >> 16) & 31;
    int idx = ((w >> 11) & 1) << 1 | ((w >> 21) & 1);
    u8 n[16], m[16];
    u32 d[4];
    memcpy(n, s->b[rn], 16);
    memcpy(m, s->b[rm], 16);
    memcpy(d, s->b[rd], 16);
    for (int e = 0; e < 4; e++) {
        if (!q && e >= 2) {
            d[e] = 0;
            continue;
        }
        int64_t sum = d[e];
        for (int k = 0; k < 4; k++) {
            int a = n[4 * e + k], b = m[4 * (elem ? idx : e) + k];
            sum += u ? (int64_t)a * b : (int64_t)(int8_t)a * (int8_t)b;
        }
        d[e] = (u32)sum;
    }
    memcpy(s->b[rd], d, 16);
}

static u64 mix(u64 h, u64 v) { return (h ^ v) * 0x100000001b3ull; }

static int wrong;
/* run word w over every state, hash all of V; count runs the model disagrees with */
static u64 test_word(u32 w) {
    struct st s, want;
    u64 h = 0xcbf29ce484222325ull;
    patch(w);
    for (int k = 0; k < NSTATE; k++) {
        s = states[k];
        want = states[k];
        run(&s);
        model(&want, w);
        if (memcmp(&s, &want, sizeof s)) {
            if (wrong < 10) printf("WRONG %08x state %d\n", w, k);
            wrong++;
        }
        for (int r = 0; r < 32; r++) {
            u64 lo, hi;
            memcpy(&lo, s.b[r], 8);
            memcpy(&hi, s.b[r] + 8, 8);
            h = mix(mix(h, lo), hi);
        }
    }
    return h;
}

/* (d, n, m): low and high registers, V16..V31, aliased operands */
static const u8 regs[][3] = {
    { 0, 1, 2 }, { 16, 17, 18 }, { 31, 30, 29 }, { 5, 5, 5 }, { 20, 7, 31 }, { 3, 19, 3 }, { 24, 24, 9 }, { 15, 28, 16 },
};
#define NREGS (int)(sizeof regs / sizeof regs[0])

int main(int argc, char **argv) {
    int total = 0;
    setup();
    make_states();
    if (argc > 1 && argv[1][0] == 'w') {
        for (int i = 2; i < argc; i++) {
            u32 w = strtoul(argv[i], 0, 16);
            printf("%08x %016llx\n", w, (unsigned long long)test_word(w));
        }
        return wrong ? 1 : 0;
    }
    for (int elem = 0; elem < 2; elem++)
        for (int u = 0; u < 2; u++)
            for (int q = 0; q < 2; q++)
                for (int idx = 0; idx < (elem ? 4 : 1); idx++) {
                    u64 h = 0xcbf29ce484222325ull;
                    for (int r = 0; r < NREGS; r++) {
                        u32 rd = regs[r][0], rn = regs[r][1], rm = regs[r][2];
                        /* vector: 0 Q U 01110 10 0 Rm 1 0010 1 Rn Rd;
                           by element: 0 Q U 01111 10 L M Rm 1110 H 0 Rn Rd */
                        u32 w = elem ? 0x0f80e000u | (u32)(idx & 1) << 21 | (u32)(idx >> 1) << 11 : 0x0e809400u;
                        w |= (u32)q << 30 | (u32)u << 29 | rm << 16 | rn << 5 | rd;
                        h = mix(h, test_word(w));
                        total++;
                    }
                    if (elem)
                        printf("%s v.%s, v.%s, v.4b[%d] %016llx\n", u ? "udot" : "sdot", q ? "4s" : "2s", q ? "16b" : "8b", idx, (unsigned long long)h);
                    else
                        printf("%s v.%s, v.%s, v.%s %016llx\n", u ? "udot" : "sdot", q ? "4s" : "2s", q ? "16b" : "8b", q ? "16b" : "8b", (unsigned long long)h);
                }
    printf("words %d wrong %d\n", total, wrong);
    return wrong ? 1 : 0;
}
