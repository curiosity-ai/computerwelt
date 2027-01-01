/* SPDX-License-Identifier: GPL-2.0-or-later */
/* Copyright (C) 2026 Jeremy Su */
#define _GNU_SOURCE
#include <linux/seccomp.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/auxv.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>
#if defined(__i386__)
#define ISA "i386"
#define PEER "/usr/bin/mixed-a64"
#define PLATFORM "i686"
#elif defined(__aarch64__)
#define ISA "a64"
#define PEER "/usr/bin/mixed-x64"
#define PLATFORM "aarch64"
#else
#define ISA "x64"
#define PEER "/usr/bin/mixed-i386"
#define PLATFORM "x86_64"
#endif
static __thread int tls = 123;
int main(int argc, char **argv)
{
    unsigned left = argc > 1 ? strtoul(argv[1], NULL, 10) : 8;
    if (strcmp((const char *)getauxval(AT_PLATFORM), PLATFORM) || tls != 123)
        return 1;
    pid_t pid = fork();
    if (pid < 0)
        return 2;
    if (!pid) {
        tls = 456;
        _exit(37);
    }
    int status;
    if (waitpid(pid, &status, 0) != pid || !WIFEXITED(status) || WEXITSTATUS(status) != 37 ||
        tls != 123)
        return 3;
#ifdef __x86_64__
    /* Strict seccomp must select the entry ABI, including int80 from long
     * mode. IA32 chmod(15) must not inherit x86-64 rt_sigreturn's allowlist. */
    pid_t restricted = fork();
    if (restricted < 0)
        return 5;
    if (!restricted) {
        long rc = syscall(SYS_prctl, PR_SET_SECCOMP, SECCOMP_MODE_STRICT);
        if (!rc) {
            unsigned int nr = 15;
            __asm__ volatile("int $0x80" : "+a"(nr) : "b"(0), "c"(0) : "memory", "cc");
        }
        __asm__ volatile("syscall" : : "a"(60), "D"(rc ? 111 : 0) : "rcx", "r11", "memory");
        __builtin_unreachable();
    }
    if (waitpid(restricted, &status, 0) != restricted || !WIFSIGNALED(status) ||
        WTERMSIG(status) != SIGKILL)
        return 6;
#endif
    printf("mixed3: " ISA " pointer=%zu left=%u\n", sizeof(void *), left);
    fflush(stdout);
    if (!left)
        return 0;
    char count[16];
    snprintf(count, sizeof(count), "%u", left - 1);
    execl(PEER, PEER, count, NULL);
    perror("mixed exec");
    return 4;
}
