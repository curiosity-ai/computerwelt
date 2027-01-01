// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>

#define GENERATOR(name) \
static int name##_check(void) { \
    unsigned long first = 0; \
    unsigned samples = 0, different = 0; \
    for (unsigned attempt = 0; attempt < 10000 && samples < 32; ++attempt) { \
        unsigned long value, flags; \
        __asm__ volatile("mov $127, %%al; add $1, %%al; mov $0xd500, %%eax; sahf; " \
            #name " %0; pushf; pop %1" : "=r"(value), "=r"(flags) : : "eax", "cc"); \
        if ((flags & 0x8d4) != 0 || (!(flags & 1) && value != 0)) return 0; \
        if (!(flags & 1)) continue; \
        if (!samples) first = value; \
        different |= value != first; \
        ++samples; \
    } \
    int ok = samples == 32 && different; \
    printf("rng-audit: " #name " width=%u fresh=%u flags=valid ok=%d\n", \
        (unsigned)(sizeof(unsigned long) * 8), different, ok); \
    return ok; \
}
GENERATOR(rdrand) GENERATOR(rdseed)
int main(void) {
    int a = rdrand_check(), b = rdseed_check();
    return !(a && b);
}
