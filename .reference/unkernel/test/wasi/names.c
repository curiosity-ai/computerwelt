// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Functions that no host has, named as what every JavaScript object has: ENOSYS (52) from WASI, and
// with -DFROM="NAME" from that import module (posix_v0, or one of its kind).
// With -DMODULE="NAME", toString of that import module alone: exit 126, but where an embedder's has it.
#include <stdint.h>
#include <stdio.h>

#ifdef MODULE
__attribute__((import_module(MODULE), import_name("toString"))) int32_t to_string(void);

int main(void)
{
	printf("%d\n", to_string());
	return 0;
}
#else
#ifndef FROM
#define FROM "wasi_snapshot_preview1"
#endif
#define IMPORT(name) __attribute__((import_module(FROM), import_name(name)))
IMPORT("toString") int32_t to_string(void);
IMPORT("constructor") int32_t constructor(int32_t);
IMPORT("__proto__") int32_t proto(void);
IMPORT("no_such_call") int32_t no_such_call(void);

int main(void)
{
	printf("%d %d %d %d\n", to_string(), constructor(7), proto(), no_such_call());
	return 0;
}
#endif
