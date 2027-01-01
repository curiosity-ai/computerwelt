// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static __thread int tls32 = 123;

int main(int argc, char **argv) {
    printf("hello32: argc=%d\n", argc);
    for (int i = 0; i < argc; i++) printf("argv[%d]=%s\n", i, argv[i]);
    tls32 += 7;
    printf("tls32=%d ptr_sz=%zu\n", tls32, sizeof(void *));
    return 7;
}
