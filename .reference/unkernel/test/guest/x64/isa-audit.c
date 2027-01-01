// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>

/* The same executable is its own physical-CPU oracle. Keep the inline asm
 * explicit: compiler intrinsics can fold away exactly the forms under test.
 * Each named form has edge patterns and deterministic random operands. */
typedef uint64_t vec[4] __attribute__((aligned(32)));
static vec a, b, out;
static unsigned audit_seed;
static uint64_t rng = UINT64_C(0x723b846512cfade9);
static uint64_t random64(void) {
    rng ^= rng << 13; rng ^= rng >> 7; rng ^= rng << 17;
    return rng;
}
static void operands(unsigned seed) {
    static const uint64_t edges[] = {
        0, UINT64_MAX, UINT64_C(0x8000000080000000),
        UINT64_C(0x7fff800000ff0080), UINT64_C(0x0123456789abcdef),
        UINT64_C(0x8000000000000000), UINT64_C(0x7fffffffffffffff),
        UINT64_C(0xfffe00017f800080),
    };
    for (unsigned j = 0; j < 4; ++j) {
        a[j] = seed < 8 ? edges[(seed + j) % 8] : random64();
        b[j] = seed < 8 ? edges[(seed * 3 + j + 1) % 8] : random64();
    }
}
#define BODY(code) do { \
    __asm__ volatile("vmovdqa %1, %%ymm0; vmovdqa %2, %%ymm1; " code \
                     "; vmovdqa %%ymm0, %0; vzeroupper" \
                     : "=m"(out) : "m"(a), "m"(b) : "ymm0", "ymm1", "cc"); \
} while (0)
#define MM(code) do { \
    __asm__ volatile("movq %1, %%mm0; movq %2, %%mm1; " code \
                     "; movq %%mm0, %0; emms" \
                     : "=m"(out[0]) : "m"(a[0]), "m"(b[0]) : "mm0", "mm1", "cc"); \
    out[1] = out[2] = out[3] = 0; \
} while (0)
#define SSSE3_OPS(F) \
    F(pshufb) F(phaddw) F(phaddd) F(phaddsw) F(pmaddubsw) F(phsubw) \
    F(phsubd) F(phsubsw) F(psignb) F(psignw) F(psignd) F(pmulhrsw)
#define SSE4_OPS(F) \
    F(pmuldq) F(pcmpeqq) F(packusdw) F(pminsb) F(pminsd) F(pminuw) \
    F(pminud) F(pmaxsb) F(pmaxsd) F(pmaxuw) F(pmaxud) F(pmulld) F(pcmpgtq)
#define DEFINE_SIMD(op) \
static void op##_sse_r(void) { BODY(#op " %%xmm1, %%xmm0"); } \
static void op##_sse_m(void) { BODY(#op " %2, %%xmm0"); } \
static void op##_v128_r(void) { BODY("v" #op " %%xmm1, %%xmm0, %%xmm0"); } \
static void op##_v128_m(void) { BODY("v" #op " %2, %%xmm0, %%xmm0"); } \
static void op##_v256_r(void) { BODY("v" #op " %%ymm1, %%ymm0, %%ymm0"); } \
static void op##_v256_m(void) { BODY("v" #op " %2, %%ymm0, %%ymm0"); }
/* Packed shifts have an xmm/m128 count even for a ymm destination. */
#define INTEGER_OPS(F) \
    F(punpcklbw) F(punpcklwd) F(punpckldq) F(packsswb) F(pcmpgtb) \
    F(pcmpgtw) F(pcmpgtd) F(packuswb) F(punpckhbw) F(punpckhwd) \
    F(punpckhdq) F(packssdw) F(pcmpeqb) F(pcmpeqw) F(pcmpeqd) \
    F(paddq) F(pmullw) F(psubusb) F(psubusw) F(pminub) F(pand) \
    F(paddusb) F(paddusw) F(pmaxub) F(pandn) F(pavgb) F(pavgw) \
    F(pmulhuw) F(pmulhw) F(psubsb) F(psubsw) F(pminsw) F(por) \
    F(paddsb) F(paddsw) F(pmaxsw) F(pxor) F(pmuludq) F(pmaddwd) \
    F(psadbw) F(psubb) F(psubw) F(psubd) F(psubq) F(paddb) F(paddw) F(paddd)
INTEGER_OPS(DEFINE_SIMD)
#define UNPACK_QUAD_OPS(F) F(punpcklqdq) F(punpckhqdq)
UNPACK_QUAD_OPS(DEFINE_SIMD)
SSSE3_OPS(DEFINE_SIMD)
SSE4_OPS(DEFINE_SIMD)
#define DEFINE_MM(op) \
static void op##_mm_r(void) { MM(#op " %%mm1, %%mm0"); } \
static void op##_mm_m(void) { MM(#op " %2, %%mm0"); }
INTEGER_OPS(DEFINE_MM)
SSSE3_OPS(DEFINE_MM)
#define DEFINE_INSERT(id, imm) \
static void insert_##id##_sse_r(void) { BODY("insertps $" #imm ", %%xmm1, %%xmm0"); } \
static void insert_##id##_sse_m(void) { BODY("insertps $" #imm ", %2, %%xmm0"); } \
static void insert_##id##_vex_r(void) { BODY("vinsertps $" #imm ", %%xmm1, %%xmm0, %%xmm0"); }
DEFINE_INSERT(00, 0x00) DEFINE_INSERT(50, 0x50) DEFINE_INSERT(a3, 0xa3) DEFINE_INSERT(f0, 0xf0)
#define DEFINE_UNARY(op) \
static void op##_sse_r(void) { BODY(#op " %%xmm1, %%xmm0"); } \
static void op##_sse_m(void) { BODY(#op " %2, %%xmm0"); } \
static void op##_v128_r(void) { BODY("v" #op " %%xmm1, %%xmm0"); } \
static void op##_v128_m(void) { BODY("v" #op " %2, %%xmm0"); }
#define DEFINE_ABS(op) DEFINE_UNARY(op) DEFINE_MM(op) \
static void op##_v256_r(void) { BODY("v" #op " %%ymm1, %%ymm0"); } \
static void op##_v256_m(void) { BODY("v" #op " %2, %%ymm0"); }
DEFINE_ABS(pabsb) DEFINE_ABS(pabsw) DEFINE_ABS(pabsd)
DEFINE_UNARY(phminposuw)
#define DEFINE_IMM(op, id, imm) \
static void op##id##_sse_r(void) { BODY(#op " $" #imm ", %%xmm1, %%xmm0"); } \
static void op##id##_sse_m(void) { BODY(#op " $" #imm ", %2, %%xmm0"); } \
static void op##id##_v128_r(void) { BODY("v" #op " $" #imm ", %%xmm1, %%xmm0, %%xmm0"); } \
static void op##id##_v128_m(void) { BODY("v" #op " $" #imm ", %2, %%xmm0, %%xmm0"); } \
static void op##id##_v256_r(void) { BODY("v" #op " $" #imm ", %%ymm1, %%ymm0, %%ymm0"); } \
static void op##id##_v256_m(void) { BODY("v" #op " $" #imm ", %2, %%ymm0, %%ymm0"); }
#define IMM_VALUES(F, op) F(op, _00, 0) F(op, _07, 7) F(op, _38, 56) F(op, _ff, 255)
IMM_VALUES(DEFINE_IMM, mpsadbw)
#define WORD_SHUFFLE_VALUES(F, op) F(op, _00, 0) F(op, _1b, 27) F(op, _4e, 78) F(op, _55, 85) \
    F(op, _a5, 165) F(op, _aa, 170) F(op, _e4, 228) F(op, _ff, 255)
#define DEFINE_WORD_SHUFFLE(op, id, imm) \
static void op##id##_sse_r(void) { BODY(#op " $" #imm ", %%xmm1, %%xmm0"); } \
static void op##id##_sse_m(void) { BODY(#op " $" #imm ", %2, %%xmm0"); } \
static void op##id##_v128_r(void) { BODY("v" #op " $" #imm ", %%xmm1, %%xmm0"); } \
static void op##id##_v128_m(void) { BODY("v" #op " $" #imm ", %2, %%xmm0"); } \
static void op##id##_v256_r(void) { BODY("v" #op " $" #imm ", %%ymm1, %%ymm0"); } \
static void op##id##_v256_m(void) { BODY("v" #op " $" #imm ", %2, %%ymm0"); }
WORD_SHUFFLE_VALUES(DEFINE_WORD_SHUFFLE, pshuflw) WORD_SHUFFLE_VALUES(DEFINE_WORD_SHUFFLE, pshufhw)
#define DEFINE_ALIGN(op, id, imm) DEFINE_IMM(op, id, imm) \
static void op##id##_mm_r(void) { MM(#op " $" #imm ", %%mm1, %%mm0"); } \
static void op##id##_mm_m(void) { MM(#op " $" #imm ", %2, %%mm0"); }
IMM_VALUES(DEFINE_ALIGN, palignr)
#define ALIGN_BOUNDARIES(F, op) F(op, _01, 1) F(op, _08, 8) F(op, _0f, 15) F(op, _10, 16) \
    F(op, _11, 17) F(op, _1f, 31) F(op, _20, 32) F(op, _21, 33) F(op, _7f, 127)
ALIGN_BOUNDARIES(DEFINE_ALIGN, palignr)
#define SHIFT_VALUES(F, op) F(op, _00, 0) F(op, _01, 1) F(op, _0f, 15) F(op, _10, 16) \
    F(op, _1f, 31) F(op, _20, 32) F(op, _3f, 63) F(op, _40, 64) F(op, _ff, 255)
#define SHIFT_OPS(F) F(psrlw) F(psraw) F(psllw) F(psrld) F(psrad) F(pslld) F(psrlq) F(psllq)
#define DEFINE_SHIFT(op, id, imm) \
static void op##id##_mm(void) { MM(#op " $" #imm ", %%mm0"); } \
static void op##id##_sse(void) { BODY(#op " $" #imm ", %%xmm0"); } \
static void op##id##_v128(void) { BODY("v" #op " $" #imm ", %%xmm0, %%xmm0"); } \
static void op##id##_v256(void) { BODY("v" #op " $" #imm ", %%ymm0, %%ymm0"); }
#define DEFINE_SHIFTS(op) SHIFT_VALUES(DEFINE_SHIFT, op)
SHIFT_OPS(DEFINE_SHIFTS)
static void pinsrw_mm(void) { MM("pinsrw $3, %2, %%mm0"); }
static void pextrw_mm(void) {
    uint32_t x;
    __asm__ volatile("movq %1, %%mm1; pextrw $3, %%mm1, %0; emms"
                     : "=r"(x) : "m"(b) : "mm1");
    out[0] = x; out[1] = out[2] = out[3] = 0;
}
static void pinsrw_mm_r(void) {
    __asm__ volatile("movq %1, %%mm0; pinsrw $2, %k2, %%mm0; movq %%mm0, %0; emms"
                     : "=m"(out[0]) : "m"(a[0]), "r"((uint32_t)b[0]) : "mm0");
    out[1] = out[2] = out[3] = 0;
}
static void pshufw_mm_r(void) { MM("pshufw $0x1b, %%mm1, %%mm0"); }
static void pshufw_mm_m(void) { MM("pshufw $0x9c, %2, %%mm0"); }
static void pmovmskb_mm(void) {
    uint32_t x;
    __asm__ volatile("movq %1, %%mm1; pmovmskb %%mm1, %0; emms"
                     : "=r"(x) : "m"(b) : "mm1");
    out[0] = x; out[1] = out[2] = out[3] = 0;
}
/* An SSSE3 MMX form is an MMX instruction: no tag empty, TOS 0; FNSTENV
   stores each register's tag from its contents. */
static void pshufb_mm_tags(void) {
    uint16_t env[14];
    __asm__ volatile("fninit; fld1; fld1; movq %1, %%mm0; movq %2, %%mm1; pshufb %%mm1, %%mm0; fnstenv %0; emms"
                     : "=m"(env) : "m"(a[0]), "m"(b[0]) : "mm0", "mm1", "st", "st(1)");
    out[0] = (uint64_t)env[4] << 16 | env[2]; out[1] = out[2] = out[3] = 0;
}
/* The tag words FNSTENV and FNSAVE store in both operand sizes after an
   MMX instruction, and FNSTENV's after FLDENV loaded tags that do not
   match the contents. */
static void x87_env_tags(void) {
    uint16_t e32[14], e16[7], s32[54], s16[47], l[14] = {0}, e2[14];
    __asm__ volatile("fninit; fld1; fldz; movq %6, %%mm2; "
                     "fnstenv %0; .byte 0x66; fnstenv %1; "
                     "fnsave %2; movq %6, %%mm3; .byte 0x66; fnsave %3; "
                     "fninit; fldz; fld1; fnstenv %4; movw $0, 8+%4; fldenv %4; fnstenv %5; fninit"
                     : "=m"(e32), "=m"(e16), "=m"(s32), "=m"(s16), "+m"(l), "=m"(e2)
                     : "m"(a[0]) : "mm2", "mm3", "st", "st(1)");
    out[0] = (uint64_t)e32[4] | (uint64_t)e16[2] << 16 | (uint64_t)s32[4] << 32 | (uint64_t)s16[2] << 48;
    out[1] = e2[4]; out[2] = out[3] = 0;
}
/* Bit 7 of the immediate that names the mask register counts in long mode
   only: XMM11 there, XMM3 in 32-bit code. */
static void vblendvps_is4(void) {
#ifdef __x86_64__
    __asm__ volatile("vmovdqa %1, %%xmm1; vmovdqa %2, %%xmm2; vmovdqa %1, %%xmm3; vmovdqa %2, %%xmm11; "
                     ".byte 0xc4, 0xe3, 0x71, 0x4a, 0xc2, 0xb0; vmovdqa %%ymm0, %0; vzeroupper"
                     : "=m"(out) : "m"(a), "m"(b) : "ymm0", "ymm1", "ymm2", "ymm3", "ymm11");
#else
    __asm__ volatile("vmovdqa %1, %%xmm1; vmovdqa %2, %%xmm2; vmovdqa %1, %%xmm3; "
                     ".byte 0xc4, 0xe3, 0x71, 0x4a, 0xc2, 0xb0; vmovdqa %%ymm0, %0; vzeroupper"
                     : "=m"(out) : "m"(a), "m"(b) : "ymm0", "ymm1", "ymm2", "ymm3");
#endif
}
static void movntq_mm(void) {
    __asm__ volatile("movq %1, %%mm0; movntq %%mm0, %0; sfence; emms"
                     : "=m"(out[0]) : "m"(a) : "mm0", "memory");
    out[1] = out[2] = out[3] = 0;
}
static void vmovss_store_reg(void) {
    __asm__ volatile("vmovdqa %1, %%ymm0; vmovdqa %2, %%ymm1; vmovdqa %1, %%ymm2; "
                     ".byte 0xc5, 0xf2, 0x11, 0xc2; vmovdqa %%ymm2, %0; vzeroupper"
                     : "=m"(out) : "m"(a), "m"(b) : "ymm0", "ymm1", "ymm2");
}
static void vmovsd_store_reg(void) {
    __asm__ volatile("vmovdqa %1, %%ymm0; vmovdqa %2, %%ymm1; vmovdqa %1, %%ymm2; "
                     ".byte 0xc5, 0xf3, 0x11, 0xc2; vmovdqa %%ymm2, %0; vzeroupper"
                     : "=m"(out) : "m"(a), "m"(b) : "ymm0", "ymm1", "ymm2");
}
#define DEFINE_VTEST(op, width) \
static void op##width##_r(void) { \
    unsigned long flags; \
    __asm__ volatile("vmovdqa %2, %%ymm0; vmovdqa %3, %%ymm1; " \
        "mov $0xd500, %%eax; sahf; " #op " %%" #width "1, %%" #width "0; " \
        "pushf; pop %0; vmovdqa %%ymm0, %1; vzeroupper" \
        : "=r"(flags), "=m"(out) : "m"(a), "m"(b) : "eax", "ymm0", "ymm1", "cc"); \
    out[0] ^= flags & 0x8d5; \
} \
static void op##width##_m(void) { \
    unsigned long flags; \
    __asm__ volatile("vmovdqa %2, %%ymm0; mov $0xd500, %%eax; sahf; " \
        #op " %3, %%" #width "0; pushf; pop %0; vmovdqa %%ymm0, %1; vzeroupper" \
        : "=r"(flags), "=m"(out) : "m"(a), "m"(b) : "eax", "ymm0", "cc"); \
    out[0] ^= flags & 0x8d5; \
}
DEFINE_VTEST(vtestps, xmm) DEFINE_VTEST(vtestps, ymm)
DEFINE_VTEST(vtestpd, xmm) DEFINE_VTEST(vtestpd, ymm)
static int32_t string_len_a, string_len_b;
static uint32_t string_index, string_flags;
static void string_operands(void) {
    static const int32_t lengths[24] = {
        0, 16, 16, 1, 2, 3, 7, 8, 9, 15, 17, -1,
        -2, -7, -8, -16, INT32_MIN, INT32_MAX, -17, 4, 5, 6, 10, 12,
    };
    uint8_t *x = (uint8_t *)a, *y = (uint8_t *)b;
    string_len_a = lengths[audit_seed];
    string_len_b = lengths[(audit_seed * 5 + 1) % 24];
    if (audit_seed == 2) string_len_b = 16;
    for (unsigned j = 0; j < 16; ++j) {
        x[j] = audit_seed ? 1 + j % 7 : 0;
        y[j] = audit_seed ? 1 + (j + audit_seed % 5) % 7 : 0;
    }
    if (audit_seed == 1) for (unsigned j = 0; j < 16; ++j) y[j] = x[j];
    if (audit_seed == 2) {
        /* A matching prefix at the end of a full vector is a partial match. */
        for (unsigned j = 0; j < 16; ++j) y[j] = 0x40 + j;
        y[14] = x[0]; y[15] = x[1];
    }
    if (audit_seed >= 3) {
        x[(audit_seed * 3) % 16] = 0;
        y[(audit_seed * 7) % 16] = 0;
        if (audit_seed & 1) x[(audit_seed + 1) % 16] = 0x80;
        if (audit_seed & 2) y[(audit_seed + 3) % 16] = 0xff;
    }
}
#define STR_BODY(code) do { \
    string_operands(); \
    __asm__ volatile("vmovdqa %[a], %%ymm0; vmovdqa %[b], %%ymm1; " \
        "mov %[la], %%eax; mov %[lb], %%edx; mov $0x12345678, %%ecx; " code \
        "; lahf; seto %%al; movzwl %%ax, %%eax; mov %%eax, %[flags]; " \
        "mov %%ecx, %[idx]; vmovdqa %%ymm0, %[out]; vzeroupper" \
        : [out] "=m"(out), [idx] "=m"(string_index), [flags] "=m"(string_flags) \
        : [a] "m"(a), [b] "m"(b), [la] "m"(string_len_a), [lb] "m"(string_len_b) \
        : "eax", "ecx", "edx", "ymm0", "ymm1", "cc"); \
    out[2] = string_index | (out[2] ? UINT64_C(1) << 32 : 0); \
    out[3] = ((string_flags >> 8) & 0xd5) | ((string_flags & 1) << 11) | (out[3] ? UINT64_C(1) << 32 : 0); \
} while (0)
#define STRING_OPS(F) F(pcmpistri) F(pcmpistrm) F(pcmpestri) F(pcmpestrm)
#define STRING_16(F, op, base) \
    F(op,base,0) F(op,base,1) F(op,base,2) F(op,base,3) \
    F(op,base,4) F(op,base,5) F(op,base,6) F(op,base,7) \
    F(op,base,8) F(op,base,9) F(op,base,10) F(op,base,11) \
    F(op,base,12) F(op,base,13) F(op,base,14) F(op,base,15)
#define STRING_IMMS(F, op) \
    STRING_16(F,op,0) STRING_16(F,op,16) STRING_16(F,op,32) STRING_16(F,op,48) \
    STRING_16(F,op,64) STRING_16(F,op,80) STRING_16(F,op,96) STRING_16(F,op,112)
#define DEFINE_STRING(op, base, n) \
static void op##base##_##n##_sse_r(void) { STR_BODY(#op " $" #base "+" #n ", %%xmm1, %%xmm0"); } \
static void op##base##_##n##_sse_m(void) { STR_BODY(#op " $" #base "+" #n ", %[b], %%xmm0"); } \
static void op##base##_##n##_vex_r(void) { STR_BODY("v" #op " $" #base "+" #n ", %%xmm1, %%xmm0"); } \
static void op##base##_##n##_vex_m(void) { STR_BODY("v" #op " $" #base "+" #n ", %[b], %%xmm0"); }
#define DEFINE_STRINGS(op) STRING_IMMS(DEFINE_STRING, op)
STRING_OPS(DEFINE_STRINGS)
struct form { const char *name; void (*run)(void); };
#define ENTRY(id) { #id, id },
#define SIMD_ENTRIES(op) ENTRY(op##_sse_r) ENTRY(op##_sse_m) ENTRY(op##_v128_r) \
    ENTRY(op##_v128_m) ENTRY(op##_v256_r) ENTRY(op##_v256_m)
#define MM_ENTRIES(op) ENTRY(op##_mm_r) ENTRY(op##_mm_m)
#define INSERT_ENTRIES(id) ENTRY(insert_##id##_sse_r) ENTRY(insert_##id##_sse_m) ENTRY(insert_##id##_vex_r)
#define UNARY_ENTRIES(op) ENTRY(op##_sse_r) ENTRY(op##_sse_m) ENTRY(op##_v128_r) ENTRY(op##_v128_m)
#define IMM_ENTRIES(op, id, imm) SIMD_ENTRIES(op##id)
#define ALIGN_ENTRIES(op, id, imm) SIMD_ENTRIES(op##id) MM_ENTRIES(op##id)
#define SHIFT_ENTRY(op, id, imm) ENTRY(op##id##_mm) ENTRY(op##id##_sse) ENTRY(op##id##_v128) ENTRY(op##id##_v256)
#define SHIFT_ENTRIES(op) SHIFT_VALUES(SHIFT_ENTRY, op)
#define STRING_ENTRY(op, base, n) ENTRY(op##base##_##n##_sse_r) ENTRY(op##base##_##n##_sse_m) \
    ENTRY(op##base##_##n##_vex_r) ENTRY(op##base##_##n##_vex_m)
#define STRING_ENTRIES(op) STRING_IMMS(STRING_ENTRY, op)
static const struct form forms[] = {
    INTEGER_OPS(SIMD_ENTRIES) SSSE3_OPS(SIMD_ENTRIES) SSE4_OPS(SIMD_ENTRIES)
    INTEGER_OPS(MM_ENTRIES) SSSE3_OPS(MM_ENTRIES)
    INSERT_ENTRIES(00) INSERT_ENTRIES(50) INSERT_ENTRIES(a3) INSERT_ENTRIES(f0)
    ENTRY(vtestpsxmm_r) ENTRY(vtestpsxmm_m) ENTRY(vtestpsymm_r) ENTRY(vtestpsymm_m)
    ENTRY(vtestpdxmm_r) ENTRY(vtestpdxmm_m) ENTRY(vtestpdymm_r) ENTRY(vtestpdymm_m)
    SIMD_ENTRIES(pabsb) SIMD_ENTRIES(pabsw) SIMD_ENTRIES(pabsd)
    MM_ENTRIES(pabsb) MM_ENTRIES(pabsw) MM_ENTRIES(pabsd) UNARY_ENTRIES(phminposuw)
    IMM_VALUES(IMM_ENTRIES, mpsadbw) IMM_VALUES(ALIGN_ENTRIES, palignr)
    SHIFT_OPS(SHIFT_ENTRIES)
    ENTRY(pinsrw_mm) ENTRY(pextrw_mm) ENTRY(movntq_mm)
    ENTRY(pinsrw_mm_r) ENTRY(pshufw_mm_r) ENTRY(pshufw_mm_m) ENTRY(pmovmskb_mm)
    ENTRY(pshufb_mm_tags) ENTRY(x87_env_tags) ENTRY(vblendvps_is4)
    ENTRY(vmovss_store_reg) ENTRY(vmovsd_store_reg)
    STRING_OPS(STRING_ENTRIES)
    UNPACK_QUAD_OPS(SIMD_ENTRIES)
    WORD_SHUFFLE_VALUES(IMM_ENTRIES, pshuflw) WORD_SHUFFLE_VALUES(IMM_ENTRIES, pshufhw)
    ALIGN_BOUNDARIES(ALIGN_ENTRIES, palignr)
};
int main(int argc, char **argv) {
    const unsigned count = sizeof(forms) / sizeof(forms[0]);
    const unsigned first = argc > 1 ? strtoul(argv[1], 0, 0) : 0;
    const unsigned end = argc > 1 ? first + 1 : count;
    if (first >= count) return 2;
    for (unsigned i = first; i < end; ++i) {
        rng = UINT64_C(0x723b846512cfade9);
        for (unsigned seed = 0; seed < 24; ++seed) {
            audit_seed = seed;
            operands(seed);
            forms[i].run();
            printf("%u %s %u %016llx %016llx %016llx %016llx\n", i, forms[i].name, seed,
                (unsigned long long)out[0], (unsigned long long)out[1],
                (unsigned long long)out[2], (unsigned long long)out[3]);
        }
        fflush(stdout);
    }
    return 0;
}
