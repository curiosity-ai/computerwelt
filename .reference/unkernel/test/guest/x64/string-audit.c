// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// string-audit [passes]: MOVS and STOS with every element size, with and
// without REP, in both directions, over overlapping operands on either side,
// page ends and counts from 0 to over a page. Prints a hash of the memory,
// the registers and the flags after each form; the passes repeat the calls
// so that the emulator's JIT compiles them.
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static uint8_t buf[5 * 4096] __attribute__((aligned(4096)));
static uint64_t h;
static void hash(const void *p, size_t n)
{
	const uint8_t *b = p;
	for (; n >= 8; n -= 8, b += 8) {
		uint64_t v;
		memcpy(&v, b, 8);
		h = (h ^ v) * 0x100000001b3ull;
		h ^= h >> 29;
	}
	while (n--)
		h = (h ^ *b++) * 0x100000001b3ull;
}

struct regs { uintptr_t di, si, cx, fl; };

/* CMP leaves flags that the string instruction must keep. */
#define FORM(name, insn) \
__attribute__((noinline)) static void name(struct regs *r, uintptr_t a, int down) \
{ \
	uintptr_t di = r->di, si = r->si, cx = r->cx, fl; \
	if (down) \
		__asm__ volatile("cmp $77, %3; std; " insn "; cld; pushf; pop %3" \
			: "+D"(di), "+S"(si), "+c"(cx), "=&r"(fl) : "a"(a), "3"(cx) : "cc", "memory"); \
	else \
		__asm__ volatile("cmp $77, %3; " insn "; pushf; pop %3" \
			: "+D"(di), "+S"(si), "+c"(cx), "=&r"(fl) : "a"(a), "3"(cx) : "cc", "memory"); \
	r->di = di; r->si = si; r->cx = cx; r->fl = fl & 0x8d5; \
}
FORM(movs1, "movsb") FORM(movs2, "movsw") FORM(movs4, "movsl")
FORM(stos1, "stosb") FORM(stos2, "stosw") FORM(stos4, "stosl")
FORM(rmovs1, "rep movsb") FORM(rmovs2, "rep movsw") FORM(rmovs4, "rep movsl")
FORM(rstos1, "rep stosb") FORM(rstos2, "rep stosw") FORM(rstos4, "rep stosl")
FORM(nmovs1, ".byte 0xf2,0xa4") FORM(nstos4, ".byte 0xf2,0xab")
#ifdef __x86_64__
FORM(movs8, "movsq") FORM(stos8, "stosq") FORM(rmovs8, "rep movsq") FORM(rstos8, "rep stosq")
FORM(rmovs1a, "addr32 rep movsb") FORM(rstos8a, "addr32 rep stosq")
#endif

static const struct { const char *name; void (*fn)(struct regs *, uintptr_t, int); int step, rep, a32; } forms[] = {
	{"movsb", movs1, 1, 0, 0}, {"movsw", movs2, 2, 0, 0}, {"movsl", movs4, 4, 0, 0},
	{"stosb", stos1, 1, 0, 0}, {"stosw", stos2, 2, 0, 0}, {"stosl", stos4, 4, 0, 0},
	{"rep movsb", rmovs1, 1, 1, 0}, {"rep movsw", rmovs2, 2, 1, 0}, {"rep movsl", rmovs4, 4, 1, 0},
	{"rep stosb", rstos1, 1, 1, 0}, {"rep stosw", rstos2, 2, 1, 0}, {"rep stosl", rstos4, 4, 1, 0},
	{"repne movsb", nmovs1, 1, 1, 0}, {"repne stosl", nstos4, 4, 1, 0},
#ifdef __x86_64__
	{"movsq", movs8, 8, 0, 0}, {"stosq", stos8, 8, 0, 0}, {"rep movsq", rmovs8, 8, 1, 0}, {"rep stosq", rstos8, 8, 1, 0},
	{"addr32 rep movsb", rmovs1a, 1, 1, 1}, {"addr32 rep stosq", rstos8a, 8, 1, 1},
#endif
};

int main(int argc, char **argv)
{
	int passes = argc > 1 ? atoi(argv[1]) : 40;
	static const int dists[] = { 0, 1, 2, 3, 4, 7, 8, 9, 16, 31, 64, 4096, 4099 };
	static const int counts[] = { 0, 1, 2, 3, 5, 8, 17, 64, 200, 700 };
	static const uintptr_t values[] = { 0, (uintptr_t)0x5a5a5a5a5a5a5a5aull, (uintptr_t)0x0123456789abcdefull };

	/* The operands start in the second and third page; downwards at most
	 * 700 elements of 8 bytes lie below them. */
	for (unsigned f = 0; f < sizeof(forms) / sizeof(forms[0]); f++) for (int down = 0; down < 2; down++) {
		for (unsigned i = 0; i < sizeof(buf); i++)
			buf[i] = (uint8_t)(i * 31 + (i >> 8));
		h = 0xcbf29ce484222325ull;
		for (int pass = 0; pass < passes; pass++) {
			unsigned k = 0;
			for (unsigned d = 0; d < sizeof(dists) / sizeof(dists[0]); d++) for (int neg = 0; neg < 2; neg++, k++) {
				int count = forms[f].rep ? counts[(k + pass) % 10] : 5;
				uintptr_t at = (uintptr_t)buf + (down ? 2 * 4096 + 1800 : 4096 + 40) + (pass * 97 + k * 13) % 900;
				if (k % 3 == 0) /* near the page end */
					at = (at | 4095) - (pass + k) % 40;
				struct regs r = { .si = at, .di = neg ? at - dists[d] : at + dists[d], .cx = count };
#ifdef __x86_64__
				if (forms[f].a32 && ((uintptr_t)buf + sizeof(buf)) >> 32)
					return 1;
#endif
				forms[f].fn(&r, values[(pass + k) % 3], down);
				uintptr_t rel[4] = { r.di - (uintptr_t)buf, r.si - (uintptr_t)buf, r.cx, r.fl };
				for (int j = 0; j < 4; j++) {
					uint32_t v = (uint32_t)rel[j];
					hash(&v, 4);
				}
				/* undo what fills and replication made uniform */
				buf[(k * 577 + pass * 131) % sizeof(buf)] ^= (uint8_t)(k + pass);
			}
			hash(buf, sizeof(buf));
		}
		printf("%s%s: %016llx\n", down ? "std " : "", forms[f].name, (unsigned long long)h);
	}
	return 0;
}
