// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>

int main(void) {
    uint32_t inc_res = 0;
    __asm__ volatile(".byte 0x40; .byte 0x40; .byte 0x48" : "=a"(inc_res) : "0"(10));
    printf("incdec32=%u\n", inc_res);

    uint32_t pusha_out = 0;
    __asm__ volatile("pushal; movl $0, %%eax; popal; movl %%ebx, %0" : "=r"(pusha_out) : "b"(0x12345678U) : "eax");
    printf("pusha=%08x\n", pusha_out);

    uint32_t bcd_ax = 0x0508;
    __asm__ volatile("aaa" : "+a"(bcd_ax) : : "cc");
    uint32_t daa_ax = 0x19 + 0x28;
    __asm__ volatile("daa" : "+a"(daa_ax) : : "cc");
    printf("bcd=%04x,%02x\n", bcd_ax, daa_ax & 0xff);

    const char msg[] = "int80_ok\n";
    int32_t wr = 0;
    __asm__ volatile("int $0x80" : "=a"(wr) : "0"(4), "b"(1), "c"(msg), "d"(sizeof(msg) - 1) : "memory");
    printf("int80_ret=%d\n", wr);

    uint32_t gs0 = 0;
    __asm__ volatile("movl %%gs:0, %0" : "=r"(gs0));
    printf("gs0_nonzero=%d\n", gs0 != 0 ? 1 : 0);

    uint32_t wrap_res = 0;
    uint32_t base = 0xfffffff0U;
    uint32_t dummy = 0xdeadbeefU;
    __asm__ volatile("leal 0x10(%1), %0" : "=r"(wrap_res) : "r"(base));
    printf("wrap32=%08x ptr32=%d\n", wrap_res, ((uintptr_t)&dummy) < 0xffffffffULL ? 1 : 0);

    uint64_t __attribute__((aligned(8))) cx8_val = 0x1122334455667788ULL;
    uint32_t lo = 0x55667788U, hi = 0x11223344U, nlo = 0xaabbccddU, nhi = 0x99887766U;
    uint8_t ok = 0;
    __asm__ volatile("lock cmpxchg8b %1; sete %0" : "=q"(ok), "+m"(cx8_val), "+a"(lo), "+d"(hi) : "b"(nlo), "c"(nhi) : "cc", "memory");
    printf("cx8=%u,%016llx\n", ok, (unsigned long long)cx8_val);

    uint8_t *p = mmap(NULL, 8192, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (p == MAP_FAILED) return 1;
    printf("mmap32_under_4g=%d\n", ((uintptr_t)p) < 0xffffffffULL ? 1 : 0);
    uint8_t *cross = p + 4096 - 1;
    cross[0] = 0xb8;
    cross[1] = 0xef;
    cross[2] = 0xbe;
    cross[3] = 0xad;
    cross[4] = 0xde;
    cross[5] = 0xc3;
    uint32_t (*fn_cross)(void) = (uint32_t (*)(void))cross;
    printf("cross32=%08x\n", fn_cross());

    double __attribute__((aligned(32))) va[4] = { 1.5, 2.5, 3.5, 4.5 };
    double __attribute__((aligned(32))) vb[4] = { 2.0, 2.0, 2.0, 2.0 };
    double __attribute__((aligned(32))) vc[4] = { 0.25, 0.5, 0.75, 1.0 };
    double __attribute__((aligned(32))) vo[4] = { 0 };
    __asm__ volatile("vmovapd %1, %%ymm0; vmovapd %2, %%ymm1; vmovapd %3, %%ymm2; vfmadd213pd %%ymm2, %%ymm1, %%ymm0; vmovapd %%ymm0, %0; vzeroupper"
                     : "=m"(vo) : "m"(va), "m"(vb), "m"(vc) : "ymm0", "ymm1", "ymm2");
    printf("avx32=%g,%g,%g,%g\n", vo[0], vo[1], vo[2], vo[3]);
    return 0;
}
