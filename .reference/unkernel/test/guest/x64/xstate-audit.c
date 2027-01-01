// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
// XSAVEC and XRSTOR as glibc's TLS descriptors and lazy binding use them:
// every pair of component masks, areas at every 64-byte offset across a page
// end, in loops hot enough to be compiled. What the area holds beside the
// header depends on the CPU's tracking of initial components, so only the
// registers after the restore are compared.
#include <stdint.h>
#include <stdio.h>
#include <string.h>

static uint8_t __attribute__((aligned(4096))) area[3 * 4096];
static uint64_t hash = 0xcbf29ce484222325ull;

static void mix(const void *p, unsigned n) {
	const uint8_t *b = p;
	for (unsigned i = 0; i < n; i++) hash = (hash ^ b[i]) * 0x100000001b3ull;
}

static __attribute__((noinline)) void round_trip(uint8_t *p, uint32_t save, uint32_t restore, uint32_t seed) {
	uint32_t __attribute__((aligned(32))) in[8], other[8], out[3][8];
	double x = seed * 0.75, y = seed + 0.125, st[2] = { 0 };
	uint32_t csr = 0x1f80 | (seed & 0x3f) | (seed & 3) << 13, csr2 = 0x3fa0, csr_out, csr_saved;
	for (unsigned i = 0; i < 8; i++) {
		in[i] = seed * 0x9e3779b9u + i * 0x01234567u;
		other[i] = ~in[i] * 5u;
	}
	memset(p + 512, 0, 64);
	__asm__ volatile("stmxcsr %[old]\n\t"
			 "fninit; fldl %[x]; fldl %[y]\n\t"
			 "vmovdqa %[in], %%ymm3; vpaddd %%ymm3, %%ymm3, %%ymm5; vmovdqa %%xmm3, %%xmm7\n\t"
			 "ldmxcsr %[csr]\n\t"
			 "movl %[save], %%eax; xorl %%edx, %%edx; xsavec (%[p])\n\t"
			 "vmovdqa %[other], %%ymm3; vpxor %%ymm5, %%ymm5, %%ymm5; vmovdqa %%ymm3, %%ymm7\n\t"
			 "fninit; fld1; fldpi\n\t"
			 "ldmxcsr %[csr2]\n\t"
			 "movl %[restore], %%eax; xorl %%edx, %%edx; xrstor (%[p])\n\t"
			 "stmxcsr %[out_csr]; ldmxcsr %[old]\n\t"
			 "vmovdqa %%ymm3, %[o0]; vmovdqa %%ymm5, %[o1]; vmovdqa %%ymm7, %[o2]; vzeroupper"
			 : [out_csr] "=m"(csr_out), [o0] "=m"(out[0]), [o1] "=m"(out[1]), [o2] "=m"(out[2]), [old] "=m"(csr_saved)
			 : [p] "r"(p), [x] "m"(x), [y] "m"(y), [in] "m"(in), [other] "m"(other), [csr] "m"(csr), [csr2] "m"(csr2),
			   [save] "m"(save), [restore] "m"(restore)
			 : "eax", "edx", "xmm3", "xmm5", "xmm7", "memory");
	uint16_t sw;
	__asm__ volatile("fnstsw %0" : "=m"(sw));
	// Restored from an initial state, the stack is empty.
	if ((restore & 1) == 0 || (save & 1) != 0) __asm__ volatile("fstpl %0; fstpl %1" : "=m"(st[0]), "=m"(st[1]));
	__asm__ volatile("fninit");
	sw &= 0x3800;
	mix(&sw, 2);
	mix(st, sizeof(st));
	mix(out, sizeof(out));
	mix(&csr_out, 4);
}

int main(void) {
	uint32_t a, b, c, d;
	__asm__ volatile("cpuid" : "=a"(a), "=b"(b), "=c"(c), "=d"(d) : "a"(13), "c"(1));
	if (!(a & 2)) {
		puts("no xsavec");
		return 0;
	}
	for (uint32_t save = 0; save < 8; save++) {
		for (uint32_t restore = 0; restore < 8; restore++)
			for (uint32_t i = 0; i < 128; i++) round_trip(area + i * 64, save, restore, (save * 8 + restore) * 128 + i);
		printf("save=%u %016llx\n", save, (unsigned long long)hash);
	}
	return 0;
}
