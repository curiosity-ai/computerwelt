// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
#include "spirv.h"

#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>

static int check(const char *path, const uint32_t *want, int nwant)
{
	FILE *f = fopen(path, "rb");
	if (!f) {
		perror(path);
		return 1;
	}
	fseek(f, 0, SEEK_END);
	long n = ftell(f);
	rewind(f);
	uint32_t *w = malloc((size_t)n);
	if (!w || fread(w, 1, (size_t)n, f) != (size_t)n) {
		fprintf(stderr, "%s: cannot read\n", path);
		fclose(f);
		free(w);
		return 1;
	}
	fclose(f);
	uint32_t got[16];
	int ngot = kw_spirv_writable(w, (size_t)n / 4, got, 16);
	free(w);
	if (ngot != nwant) {
		fprintf(stderr, "%s: got %d writable bindings, want %d\n", path, ngot, nwant);
		return 1;
	}
	for (int i = 0; i < nwant; i++) {
		int found = 0;
		for (int k = 0; k < ngot; k++)
			found |= got[k] == want[i];
		if (!found) {
			fprintf(stderr, "%s: missing writable binding %u.%u\n", path,
				want[i] >> 16, want[i] & 0xffff);
			return 1;
		}
	}
	return 0;
}

int main(void)
{
	static const uint32_t declared[] = {1};
	static const uint32_t compute[] = {1, 2, 3};
	static const uint32_t malformed[] = {0x07230203, 0x00010000, 0, 2, 0, 0};
	int fail = 0;
	fail += check("vk/naga/test/shaders/buffer.comp.spv", declared, 1);
	fail += check("vk/naga/test/shaders/buffer.comp.opt.spv", declared, 1);
	fail += check("vk/naga/test/shaders/unwritten.comp.spv", compute, 3);
	fail += check("vk/naga/test/shaders/unwritten.comp.opt.spv", compute, 3);
	fail += check("vk/naga/test/shaders/unwritten.vert.spv", NULL, 0);
	fail += check("vk/naga/test/shaders/unwritten.vert.opt.spv", NULL, 0);
	uint32_t out;
	if (kw_spirv_writable(malformed, sizeof malformed / sizeof malformed[0], &out, 1) != -1) {
		fputs("malformed SPIR-V did not take the conservative fallback\n", stderr);
		fail++;
	}
	if (!fail)
		puts("kwvk SPIR-V writable analysis: ok");
	return !!fail;
}
