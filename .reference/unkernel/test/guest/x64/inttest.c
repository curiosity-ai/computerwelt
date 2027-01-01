// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>
#include <string.h>

static uint64_t rflags_of_add64(uint64_t a, uint64_t b, uint64_t *res) {
    uint64_t f;
    __asm__ volatile("addq %2, %0; pushfq; popq %1" : "+r"(a), "=r"(f) : "r"(b) : "cc");
    *res = a;
    return f & 0x8d5;
}

static uint64_t rflags_of_sub64(uint64_t a, uint64_t b, uint64_t *res) {
    uint64_t f;
    __asm__ volatile("subq %2, %0; pushfq; popq %1" : "+r"(a), "=r"(f) : "r"(b) : "cc");
    *res = a;
    return f & 0x8d5;
}

int main(void) {
    uint64_t r = 0, f = 0;
    f = rflags_of_add64(0xffffffffffffffffULL, 1, &r);
    printf("add_wrap=%016llx f=%03llx\n", (unsigned long long)r, (unsigned long long)f);
    f = rflags_of_add64(0x7fffffffffffffffULL, 1, &r);
    printf("add_ovf=%016llx f=%03llx\n", (unsigned long long)r, (unsigned long long)f);
    f = rflags_of_sub64(0, 1, &r);
    printf("sub_borrow=%016llx f=%03llx\n", (unsigned long long)r, (unsigned long long)f);

    uint64_t a = 0x123456789abcdef0ULL, b = 0x0fedcba987654321ULL;
    uint64_t andn_r, bextr_r, blsi_r, blsmsk_r, blsr_r, tz_r, lz_r, pop_r;
    __asm__ volatile("andnq %2, %1, %0" : "=r"(andn_r) : "r"(a), "r"(b));
    __asm__ volatile("bextrq %2, %1, %0" : "=r"(bextr_r) : "r"(a), "r"((uint64_t)0x100c));
    __asm__ volatile("blsiq %1, %0" : "=r"(blsi_r) : "r"(a));
    __asm__ volatile("blsmskq %1, %0" : "=r"(blsmsk_r) : "r"(a));
    __asm__ volatile("blsrq %1, %0" : "=r"(blsr_r) : "r"(a));
    __asm__ volatile("tzcntq %1, %0" : "=r"(tz_r) : "r"((uint64_t)0));
    __asm__ volatile("lzcntq %1, %0" : "=r"(lz_r) : "r"((uint64_t)0x00010000));
    __asm__ volatile("popcntq %1, %0" : "=r"(pop_r) : "r"(a));
    printf("bmi1=%llx,%llx,%llx,%llx,%llx,%llu,%llu,%llu\n",
           (unsigned long long)andn_r, (unsigned long long)bextr_r, (unsigned long long)blsi_r,
           (unsigned long long)blsmsk_r, (unsigned long long)blsr_r,
           (unsigned long long)tz_r, (unsigned long long)lz_r, (unsigned long long)pop_r);

    uint64_t bzhi_r, pdep_r, pext_r, rorx_r, shlx_r, shrx_r, sarx_r, mulx_hi, mulx_lo;
    __asm__ volatile("bzhiq %2, %1, %0" : "=r"(bzhi_r) : "r"(a), "r"((uint64_t)19));
    __asm__ volatile("pdepq %2, %1, %0" : "=r"(pdep_r) : "r"(a), "r"(b));
    __asm__ volatile("pextq %2, %1, %0" : "=r"(pext_r) : "r"(a), "r"(b));
    __asm__ volatile("rorxq $17, %1, %0" : "=r"(rorx_r) : "r"(a));
    __asm__ volatile("shlxq %2, %1, %0" : "=r"(shlx_r) : "r"(a), "r"((uint64_t)13));
    __asm__ volatile("shrxq %2, %1, %0" : "=r"(shrx_r) : "r"(a), "r"((uint64_t)13));
    __asm__ volatile("sarxq %2, %1, %0" : "=r"(sarx_r) : "r"((int64_t)-0x123456789abcdef0LL), "r"((uint64_t)9));
    __asm__ volatile("movq %2, %%rdx; mulxq %3, %0, %1" : "=r"(mulx_lo), "=r"(mulx_hi) : "r"(a), "r"(b) : "rdx");
    printf("bmi2=%llx,%llx,%llx,%llx,%llx,%llx,%llx,%llx:%llx\n",
           (unsigned long long)bzhi_r, (unsigned long long)pdep_r, (unsigned long long)pext_r,
           (unsigned long long)rorx_r, (unsigned long long)shlx_r, (unsigned long long)shrx_r,
           (unsigned long long)sarx_r, (unsigned long long)mulx_hi, (unsigned long long)mulx_lo);

    uint64_t mv_val = 0x1122334455667788ULL, mv_out = 0;
    __asm__ volatile("movbeq %1, %0" : "=r"(mv_out) : "m"(mv_val));
    uint64_t crc = 0xffffffffU;
    __asm__ volatile("crc32q %1, %0" : "+r"(crc) : "r"(a));
    printf("movbe=%016llx crc32=%08x\n", (unsigned long long)mv_out, (uint32_t)crc);

    uint64_t d_hi = 1, d_lo = 0, div_d = 3, q = 0, rem = 0;
    __asm__ volatile("divq %4" : "=a"(q), "=d"(rem) : "0"(d_lo), "1"(d_hi), "r"(div_d));
    printf("div128=%016llx rem=%llu\n", (unsigned long long)q, (unsigned long long)rem);

    uint8_t src[64], dst[64];
    for (int i = 0; i < 64; i++) src[i] = (uint8_t)(i * 7 + 3);
    __asm__ volatile("cld; rep movsb" : : "S"(src), "D"(dst), "c"((uint64_t)64) : "memory");
    printf("repmov=%d\n", memcmp(src, dst, 64) == 0 ? 1 : 0);
    return 0;
}
