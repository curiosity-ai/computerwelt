/* SPDX-License-Identifier: GPL-2.0-or-later */
/* Copyright (C) 2026 Jeremy Su */
#define _GNU_SOURCE
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>
static uint64_t ns(void)
{
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (uint64_t)t.tv_sec * 1000000000 + t.tv_nsec;
}
int main(void)
{
    const char *isas[] = {"a64", "x64", "i386", "musl", "glibc"};
    const char *modes[] = {"start", "integer", "memory", "syscall", "fork"};
    int fd = open("/tmp/bench-data", O_WRONLY | O_CREAT | O_TRUNC, 0600);
    if (fd < 0)
        return 1;
    unsigned char data[4096];
    for (unsigned i = 0; i < sizeof(data); ++i)
        data[i] = i;
    for (unsigned i = 0; i < 1024; ++i)
        if (write(fd, data, sizeof(data)) != sizeof(data))
            return 2;
    close(fd);
    /* Complete a first-execution pass before collecting warm samples. This
     * lets the host engine settle while retaining every first-use result. */
    for (unsigned run = 0; run < 7; ++run)
        for (unsigned mode = 0; mode < 6; ++mode) {
            for (unsigned isa = 0; isa < (mode == 5 ? 1u : mode == 0 ? 5u : 3u); ++isa) {
                char program[128];
                snprintf(program, sizeof(program), "/usr/bin/bench-%s", isas[isa]);
                uint64_t begin = ns();
                pid_t child = fork();
                if (child < 0)
                    return 3;
                if (!child) {
                    int null = open("/dev/null", O_WRONLY);
                    dup2(null, 1);
                    close(null);
                    if (mode == 5)
                        execl("/usr/bin/busybox-i386", "busybox", "sha256sum", "/tmp/bench-data",
                              NULL);
                    else
                        execl(program, program, modes[mode], NULL);
                    _exit(111);
                }
                int status;
                if (waitpid(child, &status, 0) != child || status)
                    return 4;
                printf("BENCH %s %s %u %.3f\n", mode == 5 ? "i386" : isas[isa],
                       mode == 5 ? "sha256sum" : modes[mode], run, (ns() - begin) / 1e6);
                fflush(stdout);
            }
        }
    return 0;
}
