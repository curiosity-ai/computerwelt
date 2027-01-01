// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Gabriel Pérez
// intmem [reps]: integer instructions with a memory operand, rotates and byte forms, on edge values, printing each
// result and the flags (CF PF AF ZF SF OF). The cases repeat in a loop long enough for the emulator's JIT to compile
// it, so the decoded tier's and the JIT's forms are checked against the CPU: op reg, [mem] (add or adc sbb and sub
// xor cmp), cmp [mem], reg, test [mem], reg (32 and 64 bits), rol and ror by a constant, and the incoming carry;
// cmp and test of bytes (registers, AH too, immediates, memory), their flags and every condition read after them;
// mov [mem], imm; mov r8, [mem]; cmovcc reg, [mem].
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static const uint64_t vals[] = { 0, 1, 2, 0x7f, 0x80, 0xff, 0x7fffffff, 0x80000000, 0xffffffff, 0x100000000,
  0x7fffffffffffffff, 0x8000000000000000, 0xffffffffffffffff, 0x123456789abcdef0, 0xf0f0f0f00f0f0f0f, 0x5555 };
#define N (sizeof vals / sizeof *vals)
#define FL 0x8d5

// r = a op [m] with the carry flag set to cin first; returns the flags
#define RM(name, ins, w, reg) \
  static uint64_t name(uint64_t a, uint64_t m, int cin, uint64_t *out) { \
    uint64_t f, r = a; __asm__ volatile("cmp %3, %4\n " ins " %2, %" reg "0\n pushfq\n pop %1" \
      : "+r"(r), "=r"(f) : "m"(*(w *)&m), "r"((uint64_t)cin), "r"((uint64_t)0) : "cc"); *out = r; return f & FL; }
RM(add32, "addl", uint32_t, "k") RM(or32, "orl", uint32_t, "k") RM(adc32, "adcl", uint32_t, "k")
RM(sbb32, "sbbl", uint32_t, "k") RM(and32, "andl", uint32_t, "k") RM(sub32, "subl", uint32_t, "k")
RM(xor32, "xorl", uint32_t, "k") RM(cmp32, "cmpl", uint32_t, "k")
RM(add64, "addq", uint64_t, "q") RM(or64, "orq", uint64_t, "q") RM(adc64, "adcq", uint64_t, "q")
RM(sbb64, "sbbq", uint64_t, "q") RM(and64, "andq", uint64_t, "q") RM(sub64, "subq", uint64_t, "q")
RM(xor64, "xorq", uint64_t, "q") RM(cmp64, "cmpq", uint64_t, "q")
typedef uint64_t (*rmf)(uint64_t, uint64_t, int, uint64_t *);
static const rmf rms[] = { add32, or32, adc32, sbb32, and32, sub32, xor32, cmp32, add64, or64, adc64, sbb64, and64,
  sub64, xor64, cmp64 };

// cmp [m], a and test [m], a
#define MR(name, ins, w, reg) \
  static uint64_t name(uint64_t a, uint64_t m) { \
    uint64_t f; __asm__ volatile(ins " %" reg "1, %2\n pushfq\n pop %0" : "=r"(f) : "r"(a), "m"(*(w *)&m) : "cc"); \
    return f & FL; }
MR(cmpm32, "cmpl", uint32_t, "k") MR(testm32, "testl", uint32_t, "k") MR(cmpm64, "cmpq", uint64_t, "q")
MR(testm64, "testq", uint64_t, "q")

// rol and ror by a constant, with the other flags set by a cmp first (they must stay); OF only for a count of 1
// (undefined otherwise; CPUs differ)
#define ROT(name, ins, n, reg) \
  static uint64_t name(uint64_t a, uint64_t b, uint64_t *out) { \
    uint64_t f, r = a; __asm__ volatile("cmp %2, %3\n " ins " $" #n ", %" reg "0\n pushfq\n pop %1" \
      : "+r"(r), "=r"(f) : "r"(a), "r"(b) : "cc"); *out = r; return f & (n == 1 ? FL : FL & ~0x800); }
ROT(rol32_1, "roll", 1, "k") ROT(rol32_7, "roll", 7, "k") ROT(rol32_31, "roll", 31, "k")
ROT(ror32_1, "rorl", 1, "k") ROT(ror32_13, "rorl", 13, "k") ROT(rol64_1, "rolq", 1, "q")
ROT(rol64_17, "rolq", 17, "q") ROT(rol64_63, "rolq", 63, "q") ROT(ror64_1, "rorq", 1, "q") ROT(ror64_41, "rorq", 41, "q")
typedef uint64_t (*rotf)(uint64_t, uint64_t, uint64_t *);
static const rotf rots[] = { rol32_1, rol32_7, rol32_31, ror32_1, ror32_13, rol64_1, rol64_17, rol64_63, ror64_1,
  ror64_41 };

// byte forms: the flags by pushf, and the 16 conditions by setcc (a separate path in a JIT: no flags made)
#define CC "seto %b1; shl $1, %1; setno %b1; shl $1, %1; setb %b1; shl $1, %1; setae %b1; shl $1, %1; " \
  "sete %b1; shl $1, %1; setne %b1; shl $1, %1; setbe %b1; shl $1, %1; seta %b1; shl $1, %1; " \
  "sets %b1; shl $1, %1; setns %b1; shl $1, %1; setp %b1; shl $1, %1; setnp %b1; shl $1, %1; " \
  "setl %b1; shl $1, %1; setge %b1; shl $1, %1; setle %b1; shl $1, %1; setg %b1"
#define B2(name, body) \
  static uint64_t name(uint64_t a, uint64_t b) { \
    uint64_t f, c = 0, x = a, y = b; uint8_t m = (uint8_t)b; \
    __asm__ volatile(body "\n pushfq\n pop %0" : "=&r"(f), "+&r"(c), "+a"(x), "+b"(y) : "m"(m) : "cc", "rcx", "rdx"); \
    uint64_t f2, c2 = 0; x = a; y = b; \
    __asm__ volatile(body "\n movq $0, %1\n " CC : "=&r"(f2), "+&r"(c2), "+a"(x), "+b"(y) : "m"(m) : "cc", "rcx", "rdx"); \
    return (f & FL) << 16 | c2; }
B2(cmp8rr, "cmpb %%bl, %%al") B2(cmp8rh, "cmpb %%bh, %%ah") B2(cmp8mix, "cmpb %%bl, %%ah") B2(test8rr, "testb %%bl, %%al")
B2(test8hh, "testb %%bh, %%ah") B2(cmp8ai, "cmpb $0x80, %%al") B2(test8ai, "testb $0x81, %%al")
B2(cmp8ri, "cmpb $0x7f, %%bl") B2(test8ri, "testb $0x0c, %%bh") B2(cmp8mi, "cmpb $0x81, %4") B2(test8mi, "testb $0x90, %4")
B2(cmp8mr, "cmpb %%al, %4") B2(cmp8rm, "cmpb %4, %%al") B2(test8mr, "testb %%ah, %4") B2(cmp8rmh, "cmpb %4, %%ah")
typedef uint64_t (*b2f)(uint64_t, uint64_t);
static const b2f b2s[] = { cmp8rr, cmp8rh, cmp8mix, test8rr, test8hh, cmp8ai, test8ai, cmp8ri, test8ri, cmp8mi, test8mi,
  cmp8mr, cmp8rm, test8mr, cmp8rmh };

// mov [mem], imm: a byte, 32 bits, and 64 bits from a negative 32-bit immediate (sign-extended)
static uint64_t stores(uint64_t a) {
  uint64_t m[3] = { a, a, a };
  __asm__ volatile("movb $0xa5, %0\n movl $0x89abcdef, %1\n movq $-0x12345679, %2" : "+m"(m[0]), "+m"(m[1]), "+m"(m[2]));
  return m[0] ^ m[1] * 3 ^ m[2] * 5;
}

// mov r8, [mem]: into al, ah, sil and r9b, merged into the rest of the register
static uint64_t loads8(uint64_t a, uint64_t b) {
  uint8_t m = (uint8_t)(b ^ b >> 13); uint64_t x = a, y = a * 7, z = a ^ 0x5a5a;
  __asm__ volatile("movb %3, %%al\n movb %3, %%ah\n movb %3, %%sil\n mov %2, %%r9\n movb %3, %%r9b\n mov %%r9, %2"
    : "+a"(x), "+S"(y), "+r"(z) : "m"(m) : "r9");
  return x ^ y * 3 ^ z * 5;
}

// cmovcc reg, [mem] after a cmp: taken or not, 32 bits (the upper half cleared either way) and 64
static uint64_t cmovs(uint64_t a, uint64_t b) {
  uint64_t m = b * 0x9e3779b97f4a7c15ull, r1 = ~a, r2 = a * 3, r3 = a ^ b, r4 = ~b, r5 = a + 1;
  __asm__ volatile("cmp %6, %5\n cmovlq %7, %0\n cmovnel %7, %k1\n cmovbq %7, %2\n cmovpl %7, %k3\n cmovgl %7, %k4"
    : "+&r"(r1), "+&r"(r2), "+&r"(r3), "+&r"(r4), "+&r"(r5) : "r"(a), "r"(b), "m"(m) : "cc");
  return r1 ^ r2 * 3 ^ r3 * 5 ^ r4 * 7 ^ r5 * 11;
}

int main(int argc, char **argv) {
  int reps = argc > 1 ? atoi(argv[1]) : 300;
  uint64_t h = 1469598103934665603ull, r;
#define MIX(x) (h ^= (x), h *= 1099511628211ull)
  for (int rep = 0; rep < reps; rep++) {
    for (unsigned i = 0; i < N; i++) for (unsigned j = 0; j < N; j++) {
      uint64_t line[80]; int n = 0;
      for (unsigned k = 0; k < sizeof rms / sizeof *rms; k++) for (int cin = 0; cin < 2; cin++)
        line[n++] = rms[k](vals[i], vals[j], cin, &r) << 48 ^ r;
      line[n++] = cmpm32(vals[i], vals[j]) | testm32(vals[i], vals[j]) << 12 | cmpm64(vals[i], vals[j]) << 24 |
        testm64(vals[i], vals[j]) << 36;
      for (unsigned k = 0; k < sizeof rots / sizeof *rots; k++) line[n++] = rots[k](vals[i], vals[j], &r) << 48 ^ r;
      line[n++] = stores(vals[i] ^ vals[j]);
      line[n++] = loads8(vals[i], vals[j] + i);
      line[n++] = cmovs(vals[i], vals[j]);
      for (unsigned k = 0; k < sizeof b2s / sizeof *b2s; k++) line[n++] = b2s[k](vals[i] * 0x101, vals[j] * 0x101 + j);
      for (int k = 0; k < n; k++) MIX(line[k]);
      if (rep == 0) {
        printf("%2u %2u:", i, j);
        for (int k = 0; k < n; k++) printf(" %llx", (unsigned long long)line[k]);
        printf("\n");
      }
    }
    if (rep == 0 || rep == reps - 1) printf("rep %d hash %016llx\n", rep, (unsigned long long)h);
  }
  return 0;
}
