/* SPDX-License-Identifier: GPL-2.0-or-later */
/* Copyright (C) 2026 Jeremy Su */
#define _GNU_SOURCE
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>
static uint32_t words[65536];
int main(int argc, char **argv)
{
    const char *mode = argc > 1 ? argv[1] : "start";
    uint32_t hash = 1;
    if (!strcmp(mode, "integer")) {
        for (unsigned i = 0; i < 20000000; ++i)
            hash = ((hash << 7) | (hash >> 25)) * 1664525u + i;
    } else if (!strcmp(mode, "memory")) {
        for (unsigned r = 0; r < 150; ++r)
            for (unsigned i = 0; i < 65536; ++i) {
                words[i] += hash;
                hash = (hash * 33) ^ words[(i + 17) & 65535];
            }
    } else if (!strcmp(mode, "syscall")) {
        for (unsigned i = 0; i < 100000; ++i)
            if (syscall(SYS_getpid) <= 0)
                return 1;
    } else if (!strcmp(mode, "fork")) {
        for (unsigned i = 0; i < 50; ++i) {
            pid_t p = fork();
            if (p < 0)
                return 2;
            if (!p) {
                execl(argv[0], argv[0], "start", NULL);
                _exit(111);
            }
            int status;
            if (waitpid(p, &status, 0) != p || status)
                return 3;
        }
    }
    if (!strcmp(mode, "integer") && hash != 0x2d7caa9b)
        return 5;
    if (!strcmp(mode, "memory") && hash != 0x7b679bbc)
        return 6;
    printf("%s %08x\n", mode, hash);
    return 0;
}
