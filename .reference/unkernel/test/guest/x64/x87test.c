// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>
#include <string.h>

static void print_f80(const char *name, long double v) {
    uint64_t sig = 0;
    uint16_t exp = 0;
    memcpy(&sig, &v, 8);
    memcpy(&exp, (const uint8_t *)&v + 8, 2);
    printf("%s=%04x:%016llx\n", name, exp, (unsigned long long)sig);
}

int main(void) {
    volatile long double one = 1.0L, three = 3.0L, seven = 7.0L, eleven = 11.0L;
    long double a = one / three;
    long double b = seven / eleven;
    long double s = a + b;
    long double p = a * b;
    long double q = b / a;
    long double sq;
    __asm__ volatile("fldt %1; fsqrt; fstpt %0" : "=m"(sq) : "m"(b));
    print_f80("a", a);
    print_f80("b", b);
    print_f80("s", s);
    print_f80("p", p);
    print_f80("q", q);
    print_f80("sq", sq);

    long double sinv, cosv;
    long double ang = 0.75L;
    __asm__ volatile("fldt %2; fsincos; fstpt %0; fstpt %1" : "=m"(cosv), "=m"(sinv) : "m"(ang));
    double sin_d = (double)sinv, cos_d = (double)cosv;
    uint64_t sb, cb;
    memcpy(&sb, &sin_d, 8);
    memcpy(&cb, &cos_d, 8);
    printf("sincos=%.12f,%.12f\n", sin_d, cos_d);

    long double x = 0.5L, y = 3.0L, l2;
    __asm__ volatile("fldt %1; fldt %2; fyl2x; fstpt %0" : "=m"(l2) : "m"(y), "m"(x));
    printf("fyl2x=%.12f\n", (double)l2);

    uint8_t bcd[10] = { 0x78, 0x56, 0x34, 0x12, 0, 0, 0, 0, 0, 0x80 };
    int64_t bcd_out = 0;
    __asm__ volatile("fbld %1; fistpq %0" : "=m"(bcd_out) : "m"(bcd));
    printf("fbld=%lld\n", (long long)bcd_out);

    uint64_t mm0 = 0x0102030405060708ULL, mm1 = 0x1020304050607080ULL, mm_out = 0;
    __asm__ volatile("movq %1, %%mm0; movq %2, %%mm1; paddusb %%mm1, %%mm0; movq %%mm0, %0; emms"
                     : "=m"(mm_out) : "m"(mm0), "m"(mm1));
    printf("mmx=%016llx\n", (unsigned long long)mm_out);
    return 0;
}
