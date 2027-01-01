// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>
#include <string.h>

int main(void) {
    uint64_t __attribute__((aligned(32))) y0[4] = { 1, 2, 0xaaaaaaaaaaaaaaaaULL, 0xbbbbbbbbbbbbbbbbULL };
    uint64_t __attribute__((aligned(32))) y1[4] = { 3, 4, 0, 0 };
    uint64_t __attribute__((aligned(32))) out[4] = { 0 };
    __asm__ volatile("vmovdqa %1, %%ymm0; vmovdqa %2, %%ymm1; vpaddq %%xmm1, %%xmm0, %%xmm0; vmovdqa %%ymm0, %0; vzeroupper"
                     : "=m"(out) : "m"(y0), "m"(y1) : "ymm0", "ymm1");
    printf("vex128_zeros_hi=%016llx:%016llx:%016llx:%016llx\n",
           (unsigned long long)out[0], (unsigned long long)out[1], (unsigned long long)out[2], (unsigned long long)out[3]);

    double da = 1.0 + 0x1p-30;
    double db = da;
    double dc = -(da * db);
    double fma_r = 0.0;
    double __attribute__((aligned(32))) va[4] = { da, da, da, da };
    double __attribute__((aligned(32))) vb[4] = { db, db, db, db };
    double __attribute__((aligned(32))) vc[4] = { dc, dc, dc, dc };
    double __attribute__((aligned(32))) vo[4] = { 0 };
    __asm__ volatile("vmovapd %1, %%ymm0; vmovapd %2, %%ymm1; vmovapd %3, %%ymm2; vfmadd213pd %%ymm2, %%ymm1, %%ymm0; vmovapd %%ymm0, %0; vzeroupper"
                     : "=m"(vo) : "m"(va), "m"(vb), "m"(vc) : "ymm0", "ymm1", "ymm2");
    fma_r = vo[0];
    uint64_t fbits = 0;
    memcpy(&fbits, &fma_r, 8);
    printf("fma3_single_round=%016llx\n", (unsigned long long)fbits);

    uint16_t __attribute__((aligned(16))) ph[4] = { 0x3c00, 0x4000, 0xc200, 0x3555 };
    float __attribute__((aligned(16))) pf[4] = { 0 };
    uint16_t __attribute__((aligned(16))) ph2[4] = { 0 };
    __asm__ volatile("vmovq %1, %%xmm0; vcvtph2ps %%xmm0, %%xmm1; vmovaps %%xmm1, %0; vcvtps2ph $0, %%xmm1, %%xmm2; vmovq %%xmm2, %2; vzeroupper"
                     : "=m"(pf), "=m"(ph), "=m"(ph2) : : "xmm0", "xmm1", "xmm2");
    printf("f16c=%g,%g,%g:%04x,%04x,%04x,%04x\n", pf[0], pf[1], pf[2], ph2[0], ph2[1], ph2[2], ph2[3]);

    int32_t table[8] = { 10, 20, 30, 40, 50, 60, 70, 80 };
    int32_t __attribute__((aligned(32))) idx[8] = { 7, 0, 5, 2, 6, 1, 4, 3 };
    int32_t __attribute__((aligned(32))) mask[8] = { -1, 0, -1, -1, 0, -1, -1, -1 };
    int32_t __attribute__((aligned(32))) dst[8] = { -9, -9, -9, -9, -9, -9, -9, -9 };
    __asm__ volatile("vmovdqa %1, %%ymm0; vmovdqa %2, %%ymm1; vmovdqa %3, %%ymm2; vpgatherdd %%ymm2, (%4,%%ymm1,4), %%ymm0; vmovdqa %%ymm0, %0; vzeroupper"
                     : "=m"(dst) : "m"(dst), "m"(idx), "m"(mask), "r"(table) : "ymm0", "ymm1", "ymm2");
    printf("gather=%d,%d,%d,%d,%d,%d,%d,%d\n", dst[0], dst[1], dst[2], dst[3], dst[4], dst[5], dst[6], dst[7]);

    uint8_t __attribute__((aligned(64))) xbuf[1024];
    memset(xbuf, 0, sizeof(xbuf));
    uint64_t __attribute__((aligned(32))) test_y[4] = { 0x1122334455667788ULL, 0x99aabbccddeeff00ULL, 0x0102030405060708ULL, 0x1020304050607080ULL };
    uint64_t __attribute__((aligned(32))) rest_y[4] = { 0 };
    __asm__ volatile("vmovdqa %1, %%ymm3; movl $7, %%eax; xorl %%edx, %%edx; xsave (%0); vzeroall; movl $7, %%eax; xorl %%edx, %%edx; xrstor (%0); vmovdqa %%ymm3, %2; vzeroupper"
                     : : "r"(xbuf), "m"(test_y), "m"(rest_y) : "rax", "rdx", "ymm3", "memory");
    printf("xsave_ymm3=%016llx:%016llx:%016llx:%016llx\n",
           (unsigned long long)rest_y[0], (unsigned long long)rest_y[1], (unsigned long long)rest_y[2], (unsigned long long)rest_y[3]);

    int16_t __attribute__((aligned(32))) vpw_a[16] = { -10, 0, 127, 255, 256, -300, 1, 2, 300, -1, 42, 128, 99, -50, 255, 500 };
    int16_t __attribute__((aligned(32))) vpw_b[16] = { 10, 20, 300, -5, 127, 128, -129, 0, 254, 255, 256, -32768, 32767, 7, 8, 9 };
    uint64_t __attribute__((aligned(32))) vpk_out[4] = { 0 };
    __asm__ volatile("vmovdqa %1, %%ymm0; vmovdqa %2, %%ymm1; vpackuswb %%ymm1, %%ymm0, %%ymm2; vmovdqa %%ymm2, %0; vzeroupper"
                     : "=m"(vpk_out) : "m"(vpw_a), "m"(vpw_b) : "ymm0", "ymm1", "ymm2");
    printf("vpackuswb=%016llx:%016llx:%016llx:%016llx\n",
           (unsigned long long)vpk_out[0], (unsigned long long)vpk_out[1], (unsigned long long)vpk_out[2], (unsigned long long)vpk_out[3]);

    __asm__ volatile("vmovdqa %1, %%ymm0; vmovdqa %2, %%ymm1; vpacksswb %%ymm1, %%ymm0, %%ymm2; vmovdqa %%ymm2, %0; vzeroupper"
                     : "=m"(vpk_out) : "m"(vpw_a), "m"(vpw_b) : "ymm0", "ymm1", "ymm2");
    printf("vpacksswb=%016llx:%016llx:%016llx:%016llx\n",
           (unsigned long long)vpk_out[0], (unsigned long long)vpk_out[1], (unsigned long long)vpk_out[2], (unsigned long long)vpk_out[3]);

    int32_t __attribute__((aligned(32))) vpd_a[8] = { -40000, -32768, 0, 40000, 10, -20, 32767, 80000 };
    int32_t __attribute__((aligned(32))) vpd_b[8] = { 5, 65536, -1, 100000, -70000, 123, 456, 70000 };
    __asm__ volatile("vmovdqa %1, %%ymm0; vmovdqa %2, %%ymm1; vpackssdw %%ymm1, %%ymm0, %%ymm2; vmovdqa %%ymm2, %0; vzeroupper"
                     : "=m"(vpk_out) : "m"(vpd_a), "m"(vpd_b) : "ymm0", "ymm1", "ymm2");
    printf("vpackssdw=%016llx:%016llx:%016llx:%016llx\n",
           (unsigned long long)vpk_out[0], (unsigned long long)vpk_out[1], (unsigned long long)vpk_out[2], (unsigned long long)vpk_out[3]);

    __asm__ volatile("vmovdqa %1, %%ymm0; vmovdqa %2, %%ymm1; vpackusdw %%ymm1, %%ymm0, %%ymm2; vmovdqa %%ymm2, %0; vzeroupper"
                     : "=m"(vpk_out) : "m"(vpd_a), "m"(vpd_b) : "ymm0", "ymm1", "ymm2");
    printf("vpackusdw=%016llx:%016llx:%016llx:%016llx\n",
           (unsigned long long)vpk_out[0], (unsigned long long)vpk_out[1], (unsigned long long)vpk_out[2], (unsigned long long)vpk_out[3]);

    uint8_t br_buf[19] = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19 };
    uint64_t __attribute__((aligned(32))) br_i[4] = { 0 };
    uint64_t __attribute__((aligned(32))) br_f[4] = { 0 };
    __asm__ volatile("vbroadcasti128 3(%2), %%ymm0; vmovdqu %%ymm0, %0; vbroadcastf128 3(%2), %%ymm1; vmovdqu %%ymm1, %1; vzeroupper"
                     : "=m"(br_i), "=m"(br_f) : "r"(br_buf) : "ymm0", "ymm1");
    printf("vbroadcast128=%016llx:%016llx:%016llx:%016llx|%016llx:%016llx:%016llx:%016llx\n",
           (unsigned long long)br_i[0], (unsigned long long)br_i[1], (unsigned long long)br_i[2], (unsigned long long)br_i[3],
           (unsigned long long)br_f[0], (unsigned long long)br_f[1], (unsigned long long)br_f[2], (unsigned long long)br_f[3]);

    /* XSAVE must leave unrequested components and the other header bytes
       intact. XRSTOR(1) must not read MXCSR or overwrite vector registers. */
    memset(xbuf, 0x5a, sizeof(xbuf));
    uint64_t bv = 6;
    memcpy(xbuf + 512, &bv, 8);
    __asm__ volatile("movl $1, %%eax; xorl %%edx, %%edx; xsave (%0)"
                     : : "r"(xbuf) : "eax", "edx", "memory");
    unsigned isolation = 0;
    for (unsigned i = 24; i < 32; ++i) isolation += xbuf[i] != 0x5a;
    for (unsigned i = 160; i < 416; ++i) isolation += xbuf[i] != 0x5a;
    for (unsigned i = 520; i < 832; ++i) isolation += xbuf[i] != 0x5a;
    memcpy(&bv, xbuf + 512, 8);
    isolation += (bv & 6) != 6;
    memset(xbuf + 520, 0, 56);
    uint32_t saved_csr, wanted_csr = 0x3f80, restored_csr;
    __asm__ volatile("stmxcsr %3; ldmxcsr %4; vmovdqa %1, %%ymm3; "
                     "movl $1, %%eax; xorl %%edx, %%edx; xrstor (%0); "
                     "vmovdqa %%ymm3, %2; stmxcsr %5; ldmxcsr %3; vzeroupper"
                     : : "r"(xbuf), "m"(test_y), "m"(rest_y), "m"(saved_csr),
                         "m"(wanted_csr), "m"(restored_csr)
                     : "eax", "edx", "ymm3", "memory");
    printf("xsave_isolation=%u xrstor_x87_keeps_sse=%u,%u\n", isolation,
           restored_csr == wanted_csr, memcmp(test_y, rest_y, sizeof(test_y)) == 0);

    /* In standard format, an SSE initialization still loads MXCSR. */
    bv = 0;
    memcpy(xbuf + 512, &bv, 8);
    wanted_csr = 0x5f80;
    memcpy(xbuf + 24, &wanted_csr, 4);
    __asm__ volatile("movl $2, %%eax; xorl %%edx, %%edx; xrstor (%0); "
                     "vmovdqa %%ymm3, %1; stmxcsr %2; ldmxcsr %3; vzeroupper"
                     : : "r"(xbuf), "m"(rest_y), "m"(restored_csr), "m"(saved_csr)
                     : "eax", "edx", "ymm3", "memory");
    printf("xrstor_sse_init=%016llx:%016llx mxcsr=%04x\n",
           (unsigned long long)rest_y[0], (unsigned long long)rest_y[1], restored_csr);
    return 0;
}
