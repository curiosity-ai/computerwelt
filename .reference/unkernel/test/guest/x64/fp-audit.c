// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef uint64_t vec[4] __attribute__((aligned(32)));
static vec a, b, c, out;
static uint32_t input_csr, output_csr, old_csr;
#define FP(code) __asm__ volatile( \
    "stmxcsr %[old]; ldmxcsr %[in]; vmovdqa %[a], %%ymm0; vmovdqa %[b], %%ymm1; vmovdqa %[c], %%ymm2; " \
    code "; vmovdqa %%ymm0, %[out]; stmxcsr %[csr]; ldmxcsr %[old]; vzeroupper" \
    : [old] "=m"(old_csr), [out] "=m"(out), [csr] "=m"(output_csr) \
    : [in] "m"(input_csr), [a] "m"(a), [b] "m"(b), [c] "m"(c) : "eax", "ymm0", "ymm1", "ymm2", "cc")
#define PREDICATES(F, op) \
    F(op,0) F(op,1) F(op,2) F(op,3) F(op,4) F(op,5) F(op,6) F(op,7) \
    F(op,8) F(op,9) F(op,10) F(op,11) F(op,12) F(op,13) F(op,14) F(op,15) \
    F(op,16) F(op,17) F(op,18) F(op,19) F(op,20) F(op,21) F(op,22) F(op,23) \
    F(op,24) F(op,25) F(op,26) F(op,27) F(op,28) F(op,29) F(op,30) F(op,31)
#define DEFINE_CMP(op, pred) \
static void op##pred##_r(void) { FP(#op " $" #pred ", %%xmm1, %%xmm0, %%xmm0"); } \
static void op##pred##_m(void) { FP(#op " $" #pred ", %[b], %%xmm0, %%xmm0"); }
PREDICATES(DEFINE_CMP, vcmpps) PREDICATES(DEFINE_CMP, vcmppd)
PREDICATES(DEFINE_CMP, vcmpss) PREDICATES(DEFINE_CMP, vcmpsd)
#define ARITHMETIC(F) F(addps) F(addpd) F(addss) F(addsd) \
    F(subps) F(subpd) F(subss) F(subsd) F(mulps) F(mulpd) F(mulss) F(mulsd) \
    F(divps) F(divpd) F(divss) F(divsd) F(minps) F(minpd) F(minss) F(minsd) \
    F(maxps) F(maxpd) F(maxss) F(maxsd)
#define DEFINE_ARITH(op) \
static void op##_sse(void) { FP(#op " %%xmm1, %%xmm0"); } \
static void op##_vex(void) { FP("v" #op " %%xmm1, %%xmm0, %%xmm0"); }
ARITHMETIC(DEFINE_ARITH)
#define DEFINE_COMI(op) \
static void op##_r(void) { FP(#op " %%xmm1, %%xmm0; lahf; seto %%al; movzwl %%ax, %%eax; movd %%eax, %%xmm0"); } \
static void op##_m(void) { FP(#op " %[b], %%xmm0; lahf; seto %%al; movzwl %%ax, %%eax; movd %%eax, %%xmm0"); }
DEFINE_COMI(comiss) DEFINE_COMI(ucomiss) DEFINE_COMI(comisd) DEFINE_COMI(ucomisd)
DEFINE_COMI(vcomiss) DEFINE_COMI(vucomiss) DEFINE_COMI(vcomisd) DEFINE_COMI(vucomisd)
/* SDM DPPS/DPPD leave horizontal NaN payload selection dependent on
 * the implementation. Compare NaN class there; keep all finite bits and
 * MXCSR flags exact. Other instruction results are compared bit for bit. */
static void dot_nan32(void) {
    for (unsigned i = 0; i < 4; ++i) {
        uint32_t lo = out[i], hi = out[i] >> 32;
        if ((lo & 0x7fffffff) > 0x7f800000) lo = 0x7fc00000;
        if ((hi & 0x7fffffff) > 0x7f800000) hi = 0x7fc00000;
        out[i] = lo | ((uint64_t)hi << 32);
    }
}
#define DEFINE_DPPS(id, imm) \
static void dpps##id##_sse_r(void) { FP("dpps $" #imm ", %%xmm1, %%xmm0"); dot_nan32(); } \
static void dpps##id##_sse_m(void) { FP("dpps $" #imm ", %[b], %%xmm0"); dot_nan32(); } \
static void dpps##id##_v128_r(void) { FP("vdpps $" #imm ", %%xmm1, %%xmm0, %%xmm0"); dot_nan32(); } \
static void dpps##id##_v128_m(void) { FP("vdpps $" #imm ", %[b], %%xmm0, %%xmm0"); dot_nan32(); } \
static void dpps##id##_v256_r(void) { FP("vdpps $" #imm ", %%ymm1, %%ymm0, %%ymm0"); dot_nan32(); } \
static void dpps##id##_v256_m(void) { FP("vdpps $" #imm ", %[b], %%ymm0, %%ymm0"); dot_nan32(); }
DEFINE_DPPS(_ff, 255) DEFINE_DPPS(_5f, 95)
static void dot_nan64(void) {
    for (unsigned i = 0; i < 4; ++i)
        if ((out[i] & UINT64_C(0x7fffffffffffffff)) > UINT64_C(0x7ff0000000000000))
            out[i] = UINT64_C(0x7ff8000000000000);
}
static void dppd_sse_r(void) { FP("dppd $255, %%xmm1, %%xmm0"); dot_nan64(); }
static void dppd_sse_m(void) { FP("dppd $255, %[b], %%xmm0"); dot_nan64(); }
static void dppd_v128_r(void) { FP("vdppd $255, %%xmm1, %%xmm0, %%xmm0"); dot_nan64(); }
static void dppd_v128_m(void) { FP("vdppd $255, %[b], %%xmm0, %%xmm0"); dot_nan64(); }
static void check_approx(unsigned reciprocal) {
    uint32_t input = b[0], bits = out[0], mag = input & 0x7fffffff, sign = input & 0x80000000;
    unsigned ok;
    if (mag > 0x7f800000 || (!reciprocal && sign && mag >= 0x00800000)) {
        ok = (bits & 0x7fffffff) > 0x7f800000 && (bits & 0x00400000);
    } else if (mag < 0x00800000) {
        ok = bits == (sign | 0x7f800000);
    } else if (mag == 0x7f800000) {
        ok = bits == sign;
    } else {
        float x, y;
        memcpy(&x, &input, 4); memcpy(&y, &bits, 4);
        double ref = reciprocal ? 1.0 / (double)x : 1.0 / __builtin_sqrt((double)x);
        double abs_ref = ref < 0 ? -ref : ref;
        double error = (double)y / ref - 1.0;
        if (error < 0) error = -error;
        /* SDM bound: relative error <= 1.5 * 2^-12. Tiny RCP results flush. */
        ok = abs_ref < 0x1p-126 ? bits == sign : error <= 0x1.8p-12;
    }
    if (!ok) {
        fprintf(stderr, "reciprocal bound/special-value failure: input=%08x result=%08x\n", input, bits);
        exit(1);
    }
    out[0] = (out[0] & UINT64_C(0xffffffff00000000)) | 1;
}
static void rcpss_sse(void) { FP("rcpss %%xmm1, %%xmm0"); check_approx(1); }
static void rcpss_vex(void) { FP("vrcpss %%xmm1, %%xmm0, %%xmm0"); check_approx(1); }
static void rsqrtss_sse(void) { FP("rsqrtss %%xmm1, %%xmm0"); check_approx(0); }
static void rsqrtss_vex(void) { FP("vrsqrtss %%xmm1, %%xmm0, %%xmm0"); check_approx(0); }
#define DEFINE_CONVERT(op) \
static void op##_sse(void) { FP(#op " %%xmm1, %%xmm0"); } \
static void op##_v128(void) { FP("v" #op " %%xmm1, %%xmm0"); } \
static void op##_v256(void) { FP("v" #op " %%ymm1, %%xmm0"); }
DEFINE_CONVERT(cvtpd2dq) DEFINE_CONVERT(cvttpd2dq)
static void cvtdq2pd_sse(void) { FP("cvtdq2pd %%xmm1, %%xmm0"); }
static void cvtdq2pd_v128(void) { FP("vcvtdq2pd %%xmm1, %%xmm0"); }
static void cvtdq2pd_v256(void) { FP("vcvtdq2pd %%xmm1, %%ymm0"); }
#define FMA_OPS(F) \
    F(vfmadd132) F(vfmadd213) F(vfmadd231) \
    F(vfmsub132) F(vfmsub213) F(vfmsub231) \
    F(vfnmadd132) F(vfnmadd213) F(vfnmadd231) \
    F(vfnmsub132) F(vfnmsub213) F(vfnmsub231)
#define FMA_ALT_OPS(F) \
    F(vfmaddsub132) F(vfmaddsub213) F(vfmaddsub231) \
    F(vfmsubadd132) F(vfmsubadd213) F(vfmsubadd231)
#define DEFINE_FMA_PACKED(op) \
static void op##ps_r128(void) { FP(#op "ps %%xmm1, %%xmm2, %%xmm0"); } \
static void op##ps_m128(void) { FP(#op "ps %[b], %%xmm2, %%xmm0"); } \
static void op##ps_r256(void) { FP(#op "ps %%ymm1, %%ymm2, %%ymm0"); } \
static void op##ps_m256(void) { FP(#op "ps %[b], %%ymm2, %%ymm0"); } \
static void op##pd_r128(void) { FP(#op "pd %%xmm1, %%xmm2, %%xmm0"); } \
static void op##pd_m128(void) { FP(#op "pd %[b], %%xmm2, %%xmm0"); } \
static void op##pd_r256(void) { FP(#op "pd %%ymm1, %%ymm2, %%ymm0"); } \
static void op##pd_m256(void) { FP(#op "pd %[b], %%ymm2, %%ymm0"); }
#define DEFINE_FMA(op) DEFINE_FMA_PACKED(op) \
static void op##ss_r(void) { FP(#op "ss %%xmm1, %%xmm2, %%xmm0"); } \
static void op##ss_m(void) { FP(#op "ss %[b], %%xmm2, %%xmm0"); } \
static void op##sd_r(void) { FP(#op "sd %%xmm1, %%xmm2, %%xmm0"); } \
static void op##sd_m(void) { FP(#op "sd %[b], %%xmm2, %%xmm0"); }
FMA_OPS(DEFINE_FMA) FMA_ALT_OPS(DEFINE_FMA_PACKED)
#define ROUND_IMMEDIATES(F, op) F(op,0) F(op,1) F(op,2) F(op,3) F(op,4) F(op,8) F(op,12)
#define DEFINE_ROUND_PACKED(op, imm) \
static void op##imm##_sse(void) { FP(#op " $" #imm ", %%xmm1, %%xmm0"); } \
static void op##imm##_v128(void) { FP("v" #op " $" #imm ", %%xmm1, %%xmm0"); } \
static void op##imm##_v256(void) { FP("v" #op " $" #imm ", %%ymm1, %%ymm0"); }
#define DEFINE_ROUND_SCALAR(op, imm) \
static void op##imm##_sse(void) { FP(#op " $" #imm ", %%xmm1, %%xmm0"); } \
static void op##imm##_v128(void) { FP("v" #op " $" #imm ", %%xmm1, %%xmm0, %%xmm0"); }
ROUND_IMMEDIATES(DEFINE_ROUND_PACKED, roundps) ROUND_IMMEDIATES(DEFINE_ROUND_PACKED, roundpd)
ROUND_IMMEDIATES(DEFINE_ROUND_SCALAR, roundss) ROUND_IMMEDIATES(DEFINE_ROUND_SCALAR, roundsd)
static void cvtph2ps_r128(void) { FP("vcvtph2ps %%xmm1, %%xmm0"); }
static void cvtph2ps_m128(void) { FP("vcvtph2ps %[b], %%xmm0"); }
static void cvtph2ps_r256(void) { FP("vcvtph2ps %%xmm1, %%ymm0"); }
static void cvtph2ps_m256(void) { FP("vcvtph2ps %[b], %%ymm0"); }
#define DEFINE_HALF(op, imm) \
static void op##imm##_v128(void) { FP("vcvtps2ph $" #imm ", %%xmm1, %%xmm0"); } \
static void op##imm##_v256(void) { FP("vcvtps2ph $" #imm ", %%ymm1, %%xmm0"); }
ROUND_IMMEDIATES(DEFINE_HALF, cvtps2ph)
struct form { const char *name; void (*run)(void); };
#define ENTRY(id) { #id, id },
#define CMP_ENTRY(op, pred) ENTRY(op##pred##_r) ENTRY(op##pred##_m)
#define ARITH_ENTRY(op) ENTRY(op##_sse) ENTRY(op##_vex)
#define CVT_ENTRY(op) ENTRY(op##_sse) ENTRY(op##_v128) ENTRY(op##_v256)
#define COMI_ENTRY(op) ENTRY(op##_r) ENTRY(op##_m)
#define DPPS_ENTRY(id) ENTRY(dpps##id##_sse_r) ENTRY(dpps##id##_sse_m) ENTRY(dpps##id##_v128_r) \
    ENTRY(dpps##id##_v128_m) ENTRY(dpps##id##_v256_r) ENTRY(dpps##id##_v256_m)
#define FMA_PACKED_ENTRY(op) \
    ENTRY(op##ps_r128) ENTRY(op##ps_m128) ENTRY(op##ps_r256) ENTRY(op##ps_m256) \
    ENTRY(op##pd_r128) ENTRY(op##pd_m128) ENTRY(op##pd_r256) ENTRY(op##pd_m256)
#define FMA_ENTRY(op) FMA_PACKED_ENTRY(op) ENTRY(op##ss_r) ENTRY(op##ss_m) ENTRY(op##sd_r) ENTRY(op##sd_m)
#define ROUND_PACKED_ENTRY(op, imm) ENTRY(op##imm##_sse) ENTRY(op##imm##_v128) ENTRY(op##imm##_v256)
#define ROUND_SCALAR_ENTRY(op, imm) ENTRY(op##imm##_sse) ENTRY(op##imm##_v128)
#define HALF_ENTRY(op, imm) ENTRY(op##imm##_v128) ENTRY(op##imm##_v256)
static const struct form forms[] = {
    PREDICATES(CMP_ENTRY, vcmpps) PREDICATES(CMP_ENTRY, vcmppd)
    PREDICATES(CMP_ENTRY, vcmpss) PREDICATES(CMP_ENTRY, vcmpsd)
    ARITHMETIC(ARITH_ENTRY)
    CVT_ENTRY(cvtpd2dq) CVT_ENTRY(cvttpd2dq) CVT_ENTRY(cvtdq2pd)
    COMI_ENTRY(comiss) COMI_ENTRY(ucomiss) COMI_ENTRY(comisd) COMI_ENTRY(ucomisd)
    COMI_ENTRY(vcomiss) COMI_ENTRY(vucomiss) COMI_ENTRY(vcomisd) COMI_ENTRY(vucomisd)
    DPPS_ENTRY(_ff) DPPS_ENTRY(_5f)
    ENTRY(dppd_sse_r) ENTRY(dppd_sse_m) ENTRY(dppd_v128_r) ENTRY(dppd_v128_m)
    ENTRY(rcpss_sse) ENTRY(rcpss_vex) ENTRY(rsqrtss_sse) ENTRY(rsqrtss_vex)
    FMA_OPS(FMA_ENTRY) FMA_ALT_OPS(FMA_PACKED_ENTRY)
    ROUND_IMMEDIATES(ROUND_PACKED_ENTRY, roundps) ROUND_IMMEDIATES(ROUND_PACKED_ENTRY, roundpd)
    ROUND_IMMEDIATES(ROUND_SCALAR_ENTRY, roundss) ROUND_IMMEDIATES(ROUND_SCALAR_ENTRY, roundsd)
    ENTRY(cvtph2ps_r128) ENTRY(cvtph2ps_m128) ENTRY(cvtph2ps_r256) ENTRY(cvtph2ps_m256)
    ROUND_IMMEDIATES(HALF_ENTRY, cvtps2ph)
};
int main(void) {
    static const uint64_t patterns[] = {
        0, UINT64_C(0x8000000080000000), UINT64_C(0x3ff000003f800000),
        UINT64_C(0xbff00000bf800000), UINT64_C(0x7ff800007fc12345),
        UINT64_C(0x7ff000017f812345), UINT64_C(0x7ff000007f800000),
        UINT64_C(0xfff00000ff800000), UINT64_C(0x0000000100000001),
        UINT64_C(0x7fefffff7f7fffff), UINT64_C(0x3fd555553eaaaaab),
        UINT64_C(0x0010000000800000),
    };
    for (unsigned i = 0; i < sizeof(forms) / sizeof(forms[0]); ++i) {
        for (unsigned mode = 0; mode < 16; ++mode) {
            input_csr = 0x1f80 | ((mode & 3) << 13) | ((mode & 4) ? 0x40 : 0) | ((mode & 8) ? 0x8000 : 0);
            for (unsigned seed = 0; seed < 12; ++seed) {
                for (unsigned j = 0; j < 4; ++j) {
                    a[j] = patterns[(seed + j) % 12];
                    b[j] = patterns[(seed * 5 + j + 1) % 12];
                    c[j] = patterns[(seed * 7 + j + 3) % 12];
                }
                forms[i].run();
                printf("%s %u %u %04x %016llx %016llx %016llx %016llx\n", forms[i].name,
                    mode, seed, output_csr, (unsigned long long)out[0], (unsigned long long)out[1],
                    (unsigned long long)out[2], (unsigned long long)out[3]);
            }
        }
        fflush(stdout);
    }
    return 0;
}
