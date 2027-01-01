// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// A module that only an embedder provides (serveWasiPrograms' `imports`):
// exit 126 without it.
#include <stdint.h>
#include <stdio.h>

__attribute__((import_module("test_host"), import_name("add"))) int32_t host_add(int32_t a, int32_t b);
__attribute__((import_module("test_host"), import_name("name"))) int32_t host_name(char *buf, int32_t len);

int main(void)
{
	char name[64];
	int32_t n = host_name(name, sizeof(name));

	printf("add %d, name %.*s\n", host_add(40, 2), (int)n, name);
	return 0;
}
