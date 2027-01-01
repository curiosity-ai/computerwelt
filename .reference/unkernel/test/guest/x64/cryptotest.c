// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>

static void fe_add(uint32_t out[32], const uint32_t a[32], const uint32_t b[32]) {
    uint32_t u = 0;
    for (int j = 0; j < 31; j++) { u += a[j] + b[j]; out[j] = u & 255; u >>= 8; }
    out[31] = u + a[31] + b[31];
}

static void fe_sub(uint32_t out[32], const uint32_t a[32], const uint32_t b[32]) {
    uint32_t u = 218;
    for (int j = 0; j < 31; j++) { u += a[j] + 65280 - b[j]; out[j] = u & 255; u >>= 8; }
    out[31] = u + a[31] - b[31];
}

static void fe_squeeze(uint32_t a[32]) {
    uint32_t u = 0;
    for (int j = 0; j < 31; j++) { u += a[j]; a[j] = u & 255; u >>= 8; }
    u += a[31]; a[31] = u & 127; u = 19 * (u >> 7);
    for (int j = 0; j < 31; j++) { u += a[j]; a[j] = u & 255; u >>= 8; }
    a[31] = u + a[31];
}

static void fe_mul(uint32_t out[32], const uint32_t a[32], const uint32_t b[32]) {
    uint32_t tmp[32];
    for (int i = 0; i < 32; i++) {
        uint32_t u = 0;
        for (int j = 0; j <= i; j++) u += a[j] * b[i - j];
        for (int j = i + 1; j < 32; j++) u += 38 * a[j] * b[i + 32 - j];
        tmp[i] = u;
    }
    fe_squeeze(tmp);
    for (int i = 0; i < 32; i++) out[i] = tmp[i];
}

static void fe_mul121665(uint32_t out[32], const uint32_t a[32]) {
    uint32_t u = 0;
    for (int j = 0; j < 31; j++) { u += 121665u * a[j]; out[j] = u & 255; u >>= 8; }
    u += 121665u * a[31]; out[31] = u & 127; u = 19 * (u >> 7);
    for (int j = 0; j < 31; j++) { u += out[j]; out[j] = u & 255; u >>= 8; }
    out[31] = u + out[31];
}

static void fe_select(uint32_t p[64], uint32_t q[64], const uint32_t r[64], const uint32_t s[64], uint32_t b) {
    uint32_t bminus1 = b - 1;
    for (int j = 0; j < 64; j++) {
        uint32_t t = bminus1 & (r[j] ^ s[j]);
        p[j] = s[j] ^ t;
        q[j] = r[j] ^ t;
    }
}

static void x25519_kat(uint8_t out[32], const uint8_t n[32], const uint8_t p[32]) {
    static const uint32_t minusp[32] = { 19,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,128 };
    uint32_t work[96] = { 0 }, xzm1[64], xzm[64], xzmb[64], xzm1b[64], xznb[64], xzn1b[64];
    uint32_t a0[64], a1[64], b0[64], b1[64], c1[64], r[32], s[32], t[32], u[32];
    uint8_t e[32];
    for (int i = 0; i < 32; i++) { e[i] = n[i]; work[i] = p[i]; xzm1[i] = p[i]; xzm1[32 + i] = 0; xzm[i] = 0; xzm[32 + i] = 0; }
    e[0] &= 248; e[31] &= 127; e[31] |= 64;
    xzm1[32] = 1; xzm[0] = 1;
    for (int i = 254; i >= 0; i--) {
        uint32_t b = (e[i / 8] >> (i & 7)) & 1;
        fe_select(xzmb, xzm1b, xzm, xzm1, b);
        fe_add(a0, xzmb, xzmb + 32); fe_sub(a0 + 32, xzmb, xzmb + 32);
        fe_add(a1, xzm1b, xzm1b + 32); fe_sub(a1 + 32, xzm1b, xzm1b + 32);
        fe_mul(b0, a0, a0); fe_mul(b0 + 32, a0 + 32, a0 + 32);
        fe_mul(b1, a1, a0 + 32); fe_mul(b1 + 32, a1 + 32, a0);
        fe_add(c1, b1, b1 + 32); fe_sub(c1 + 32, b1, b1 + 32);
        fe_mul(r, c1 + 32, c1 + 32);
        fe_sub(s, b0, b0 + 32); fe_mul121665(t, s); fe_add(u, t, b0);
        fe_mul(xznb, b0, b0 + 32); fe_mul(xznb + 32, s, u);
        fe_mul(xzn1b, c1, c1); fe_mul(xzn1b + 32, r, work);
        fe_select(xzm, xzm1, xznb, xzn1b, b);
    }
    for (int j = 0; j < 64; j++) work[j] = xzm[j];
    uint32_t z2[32], z9[32], z11[32], z2_5[32], z2_10[32], z2_20[32], z2_50[32], z2_100[32], t0[32], t1[32];
    fe_mul(z2, work + 32, work + 32); fe_mul(t1, z2, z2); fe_mul(t0, t1, t1); fe_mul(z9, t0, work + 32); fe_mul(z11, z9, z2);
    fe_mul(t0, z11, z11); fe_mul(z2_5, t0, z9);
    fe_mul(t0, z2_5, z2_5); for (int i = 1; i < 5; i += 2) { fe_mul(t1, t0, t0); fe_mul(t0, t1, t1); }
    fe_mul(z2_10, t0, z2_5);
    fe_mul(t0, z2_10, z2_10); for (int i = 1; i < 10; i += 2) { fe_mul(t1, t0, t0); fe_mul(t0, t1, t1); }
    fe_mul(z2_20, t0, z2_10);
    fe_mul(t0, z2_20, z2_20); for (int i = 1; i < 20; i += 2) { fe_mul(t1, t0, t0); fe_mul(t0, t1, t1); }
    fe_mul(t0, t0, z2_20);
    fe_mul(t1, t0, t0); for (int i = 1; i < 10; i += 2) { fe_mul(t0, t1, t1); fe_mul(t1, t0, t0); }
    fe_mul(z2_50, t1, z2_10);
    fe_mul(t0, z2_50, z2_50); for (int i = 1; i < 50; i += 2) { fe_mul(t1, t0, t0); fe_mul(t0, t1, t1); }
    fe_mul(z2_100, t0, z2_50);
    fe_mul(t0, z2_100, z2_100); for (int i = 1; i < 100; i += 2) { fe_mul(t1, t0, t0); fe_mul(t0, t1, t1); }
    fe_mul(t0, t0, z2_100);
    fe_mul(t1, t0, t0); for (int i = 1; i < 50; i += 2) { fe_mul(t0, t1, t1); fe_mul(t1, t0, t0); }
    fe_mul(t0, t0, z2_50);
    fe_mul(t1, t0, t0); fe_mul(t0, t1, t1); fe_mul(t1, t0, t0); fe_mul(t0, t1, t1); fe_mul(t1, t0, t0);
    fe_mul(work + 32, t1, z11);
    fe_mul(work + 64, work, work + 32);
    uint32_t orig[32];
    for (int i = 0; i < 32; i++) orig[i] = work[64 + i];
    fe_add(work + 64, work + 64, minusp);
    uint32_t neg = -((work[95] >> 7) & 1);
    for (int i = 0; i < 32; i++) {
        uint32_t v = work[64 + i] ^ (neg & (orig[i] ^ work[64 + i]));
        out[i] = (uint8_t)v;
    }
}

int main(void) {
    uint64_t __attribute__((aligned(16))) state[2] = { 0x0011223344556677ULL, 0x8899aabbccddeeffULL };
    uint64_t __attribute__((aligned(16))) key[2] = { 0x0f0e0d0c0b0a0908ULL, 0x0706050403020100ULL };
    uint64_t __attribute__((aligned(16))) out[2] = { 0 };
    __asm__ volatile("movdqa %1, %%xmm0; movdqa %2, %%xmm1; aesenc %%xmm1, %%xmm0; aesenclast %%xmm1, %%xmm0; aesdec %%xmm1, %%xmm0; aesdeclast %%xmm1, %%xmm0; aesimc %%xmm0, %%xmm0; aeskeygenassist $1, %%xmm0, %%xmm0; movdqa %%xmm0, %0"
                     : "=m"(out) : "m"(state), "m"(key) : "xmm0", "xmm1");
    printf("aes=%016llx:%016llx\n", (unsigned long long)out[0], (unsigned long long)out[1]);

    uint64_t __attribute__((aligned(16))) pcl[2] = { 0 };
    __asm__ volatile("movdqa %1, %%xmm0; movdqa %2, %%xmm1; pclmulqdq $0x11, %%xmm1, %%xmm0; movdqa %%xmm0, %0"
                     : "=m"(pcl) : "m"(state), "m"(key) : "xmm0", "xmm1");
    printf("pclmul=%016llx:%016llx\n", (unsigned long long)pcl[0], (unsigned long long)pcl[1]);

    uint64_t __attribute__((aligned(16))) sha1_a[2] = { 0x0123456789abcdefULL, 0xfedcba9876543210ULL };
    uint64_t __attribute__((aligned(16))) sha1_b[2] = { 0x1111222233334444ULL, 0x5555666677778888ULL };
    uint64_t __attribute__((aligned(16))) sha1_o[2] = { 0 };
    __asm__ volatile("movdqa %1, %%xmm0; movdqa %2, %%xmm1; sha1rnds4 $1, %%xmm1, %%xmm0; sha1nexte %%xmm1, %%xmm0; sha1msg1 %%xmm1, %%xmm0; sha1msg2 %%xmm1, %%xmm0; movdqa %%xmm0, %0"
                     : "=m"(sha1_o) : "m"(sha1_a), "m"(sha1_b) : "xmm0", "xmm1");
    printf("sha1=%016llx:%016llx\n", (unsigned long long)sha1_o[0], (unsigned long long)sha1_o[1]);

    uint64_t __attribute__((aligned(16))) sha2_o[2] = { 0 };
    __asm__ volatile("movdqa %1, %%xmm0; movdqa %2, %%xmm1; movdqa %2, %%xmm2; sha256rnds2 %%xmm2, %%xmm1; sha256msg1 %%xmm1, %%xmm2; sha256msg2 %%xmm1, %%xmm2; movdqa %%xmm2, %0"
                     : "=m"(sha2_o) : "m"(sha1_a), "m"(sha1_b) : "xmm0", "xmm1", "xmm2");
    printf("sha256=%016llx:%016llx\n", (unsigned long long)sha2_o[0], (unsigned long long)sha2_o[1]);

    const uint8_t alice[32] = { 0x77,0x07,0x6d,0x0a,0x73,0x18,0xa5,0x7d,0x3c,0x16,0xc1,0x72,0x51,0xb2,0x66,0x45,0xdf,0x4c,0x2f,0x87,0xeb,0xc0,0x99,0x2a,0xb1,0x77,0xfb,0xa5,0x1d,0xb9,0x2c,0x2a };
    const uint8_t bob[32] = { 0xde,0x9e,0xdb,0x7d,0x7b,0x7d,0xc1,0xb4,0xd3,0x5b,0x61,0xc2,0xec,0xe4,0x35,0x37,0x3f,0x83,0x43,0xc8,0x5b,0x78,0x67,0x4d,0xad,0xfc,0x7e,0x14,0x6f,0x88,0x2b,0x4f };
    uint8_t shared[32];
    x25519_kat(shared, alice, bob);
    printf("x25519=");
    for (int i = 0; i < 32; i++) printf("%02x", shared[i]);
    printf("\n");
    return 0;
}
