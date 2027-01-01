// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>

int main(void) {
    uint64_t v = 10;
    uint64_t old = 0;
    __asm__ volatile("lock xaddq %0, %1" : "=r"(old), "+m"(v) : "0"((uint64_t)5) : "cc", "memory");
    printf("xadd=%llu,%llu\n", (unsigned long long)old, (unsigned long long)v);

    uint64_t expected = 15, desired = 99;
    uint8_t ok = 0;
    __asm__ volatile("lock cmpxchgq %3, %1; sete %0" : "=q"(ok), "+m"(v), "+a"(expected) : "r"(desired) : "cc", "memory");
    printf("cmpxchg=%u,%llu\n", ok, (unsigned long long)v);

    uint64_t __attribute__((aligned(16))) pair[2] = { 0x1111222233334444ULL, 0x5555666677778888ULL };
    uint64_t rax = pair[0], rdx = pair[1], rbx = 0xaaaabbbbccccddddULL, rcx = 0x123456789abcdef0ULL;
    __asm__ volatile("lock cmpxchg16b %1; sete %0"
                     : "=q"(ok), "+m"(pair), "+a"(rax), "+d"(rdx)
                     : "b"(rbx), "c"(rcx) : "cc", "memory");
    __asm__ volatile("mfence; lfence; sfence" ::: "memory");
    printf("cx16=%u,%016llx:%016llx\n", ok, (unsigned long long)pair[0], (unsigned long long)pair[1]);
    return 0;
}
