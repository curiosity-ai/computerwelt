// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>
#include <string.h>

int main(void) {
    uint64_t __attribute__((aligned(32))) y0[4] = { 0x1111111111111111ULL, 0x2222222222222222ULL, 0xdeadbeefcafebabeULL, 0x0123456789abcdefULL };
    uint64_t __attribute__((aligned(32))) y1[4] = { 0x0102030405060708ULL, 0x1112131415161718ULL, 0, 0 };
    uint64_t __attribute__((aligned(32))) out[4] = { 0 };
    __asm__ volatile("vmovdqa %1, %%ymm0; vmovdqa %2, %%ymm1; paddq %%xmm1, %%xmm0; vmovdqa %%ymm0, %0; vzeroupper"
                     : "=m"(out) : "m"(y0), "m"(y1) : "ymm0", "ymm1");
    printf("sse_preserves_hi=%016llx:%016llx:%016llx:%016llx\n",
           (unsigned long long)out[0], (unsigned long long)out[1], (unsigned long long)out[2], (unsigned long long)out[3]);

    uint8_t s1[16] = "hello world 123";
    uint8_t s2[16] = "world";
    int idx = 0;
    uint64_t cf = 0;
    __asm__ volatile("movdqu %2, %%xmm0; movdqu %3, %%xmm1; pcmpistri $0x0c, %%xmm1, %%xmm0; pushfq; popq %1"
                     : "=c"(idx), "=r"(cf) : "m"(s2), "m"(s1) : "xmm0", "xmm1", "cc");
    printf("pcmpistri=%d cf=%llu\n", idx, (unsigned long long)(cf & 1));

    uint8_t __attribute__((aligned(16))) pmask[16] = { 0 };
    __asm__ volatile("movdqu %1, %%xmm0; movdqu %2, %%xmm1; pcmpistrm $0x08, %%xmm1, %%xmm0; movdqa %%xmm0, %0"
                     : "=m"(pmask) : "m"(s2), "m"(s1) : "xmm0", "xmm1", "cc");
    printf("pcmpistrm=%02x%02x\n", pmask[0], pmask[1]);

    uint32_t old_mxcsr = 0, new_mxcsr = 0x1f80 | (2 << 13);
    float fa = 1.0f, fb = 3.0f, fc = 0.0f;
    __asm__ volatile("stmxcsr %0; ldmxcsr %1; divss %3, %2; movss %2, %4; ldmxcsr %0"
                     : "=&m"(old_mxcsr), "+m"(new_mxcsr), "+x"(fa), "+x"(fb), "=m"(fc) : : "memory");
    uint32_t fbits = 0;
    memcpy(&fbits, &fc, 4);
    printf("mxcsr_div=%08x\n", fbits);

    int16_t __attribute__((aligned(16))) pw_a[8] = { -200, -1, 0, 127, 128, 300, 42, -129 };
    int16_t __attribute__((aligned(16))) pw_b[8] = { 255, 256, -5, 17, 99, 1000, -32768, 32767 };
    uint64_t __attribute__((aligned(16))) p_out[2] = { 0 };
    __asm__ volatile("movdqa %1, %%xmm0; movdqa %2, %%xmm1; packuswb %%xmm1, %%xmm0; movdqa %%xmm0, %0"
                     : "=m"(p_out) : "m"(pw_a), "m"(pw_b) : "xmm0", "xmm1");
    printf("packuswb=%016llx:%016llx\n", (unsigned long long)p_out[0], (unsigned long long)p_out[1]);

    __asm__ volatile("movdqa %1, %%xmm0; movdqa %2, %%xmm1; packsswb %%xmm1, %%xmm0; movdqa %%xmm0, %0"
                     : "=m"(p_out) : "m"(pw_a), "m"(pw_b) : "xmm0", "xmm1");
    printf("packsswb=%016llx:%016llx\n", (unsigned long long)p_out[0], (unsigned long long)p_out[1]);

    int32_t __attribute__((aligned(16))) pd_a[4] = { -40000, -32768, 1234, 40000 };
    int32_t __attribute__((aligned(16))) pd_b[4] = { -1, 0, 70000, -100000 };
    __asm__ volatile("movdqa %1, %%xmm0; movdqa %2, %%xmm1; packssdw %%xmm1, %%xmm0; movdqa %%xmm0, %0"
                     : "=m"(p_out) : "m"(pd_a), "m"(pd_b) : "xmm0", "xmm1");
    printf("packssdw=%016llx:%016llx\n", (unsigned long long)p_out[0], (unsigned long long)p_out[1]);

    __asm__ volatile("movdqa %1, %%xmm0; movdqa %2, %%xmm1; packusdw %%xmm1, %%xmm0; movdqa %%xmm0, %0"
                     : "=m"(p_out) : "m"(pd_a), "m"(pd_b) : "xmm0", "xmm1");
    printf("packusdw=%016llx:%016llx\n", (unsigned long long)p_out[0], (unsigned long long)p_out[1]);

    uint64_t __attribute__((aligned(16))) sh_in[2] = { 0x8123456789abcdefULL, 0x7fedcba987654321ULL };
    uint64_t __attribute__((aligned(16))) sh_out[5][2] = { { 0 } };
    __asm__ volatile(
        "movdqa %5, %%xmm0; psrlw $64, %%xmm0; movdqa %%xmm0, %0;"
        "movdqa %5, %%xmm0; psrld $64, %%xmm0; movdqa %%xmm0, %1;"
        "movdqa %5, %%xmm0; psrlq $64, %%xmm0; movdqa %%xmm0, %2;"
        "movdqa %5, %%xmm0; psllq $64, %%xmm0; movdqa %%xmm0, %3;"
        "movdqa %5, %%xmm0; psrad $64, %%xmm0; movdqa %%xmm0, %4;"
        : "=m"(sh_out[0]), "=m"(sh_out[1]), "=m"(sh_out[2]), "=m"(sh_out[3]), "=m"(sh_out[4])
        : "m"(sh_in) : "xmm0");
    printf("sh64=%016llx:%016llx,%016llx:%016llx,%016llx:%016llx,%016llx:%016llx,%016llx:%016llx\n",
           (unsigned long long)sh_out[0][0], (unsigned long long)sh_out[0][1],
           (unsigned long long)sh_out[1][0], (unsigned long long)sh_out[1][1],
           (unsigned long long)sh_out[2][0], (unsigned long long)sh_out[2][1],
           (unsigned long long)sh_out[3][0], (unsigned long long)sh_out[3][1],
           (unsigned long long)sh_out[4][0], (unsigned long long)sh_out[4][1]);
    return 0;
}
