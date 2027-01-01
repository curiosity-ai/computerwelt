/* SPDX-License-Identifier: GPL-2.0-or-later */
/* Copyright (C) 2026 Jeremy Su */
#define _GNU_SOURCE
#include <elf.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/seccomp.h>
#include <pthread.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/auxv.h>
#include <sys/mman.h>
#include <sys/personality.h>
#include <sys/prctl.h>
#include <sys/ptrace.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/uio.h>
#include <sys/utsname.h>
#include <sys/wait.h>
#include <unistd.h>
#ifndef __i386__
#error This probe must execute IA32 code
#endif
_Static_assert(sizeof(void *) == 4 && sizeof(long) == 4, "IA32 data model");
int inspect_ia32(void);
static __thread unsigned tls = 0x12345678;
static volatile sig_atomic_t signals;
static volatile sig_atomic_t fp_initial;
static int failures;
static uintptr_t alt_begin, alt_end;
static volatile sig_atomic_t legacy_signals;
static void legacy_handler(int sig)
{
    if (sig == SIGUSR2 && tls == 0x12345678)
        legacy_signals++;
}
#define CHECK(x)                                                                                   \
    do {                                                                                           \
        if (!(x)) {                                                                                \
            fprintf(stderr, "FAIL %s:%d: %s (errno=%d)\n", __FILE__, __LINE__, #x, errno);         \
            failures++;                                                                            \
        }                                                                                          \
    } while (0)
static void handler(int sig, siginfo_t *info, void *ctx)
{
    (void)ctx;
    uint16_t cw;
    uint32_t mxcsr;
    __asm__ volatile("fnstcw %0; stmxcsr %1" : "=m"(cw), "=m"(mxcsr));
    if (cw == 0x37f && mxcsr == 0x1f80)
        fp_initial++;
    cw = 0xb7f;
    mxcsr = 0x5f80;
    __asm__ volatile("fldcw %0; ldmxcsr %1" : : "m"(cw), "m"(mxcsr));
    char local;
    if ((uintptr_t)&local < alt_begin || (uintptr_t)&local >= alt_end)
        return;
    if (sig == SIGUSR1 && info->si_signo == SIGUSR1 && tls == 0x12345678)
        signals++;
}
static void *thread(void *arg)
{
    unsigned value = (unsigned)(uintptr_t)arg;
    if (tls != 0x12345678)
        return (void *)1;
    tls = value;
    for (int i = 0; i < 1000; ++i) {
        sched_yield();
        if (tls != value)
            return (void *)2;
    }
    return NULL;
}
int main(int argc, char **argv)
{
    if (argc == 2 && !strcmp(argv[1], "child"))
        return 37;
    struct utsname u;
    CHECK(uname(&u) == 0 && !strcmp(u.machine, "x86_64")); /* i686 only under linux32 */
    int pers = personality(0xffffffff);
    CHECK(pers >= 0 && personality(PER_LINUX32) >= 0 && uname(&u) == 0 && !strcmp(u.machine, "i686") &&
          personality(pers) >= 0);
    CHECK(getauxval(AT_PAGESZ) == 4096);
    CHECK(!strcmp((const char *)getauxval(AT_PLATFORM), "i686"));
    CHECK(syscall(20) == getpid()); /* IA32 getpid, not x86-64 writev */
    CHECK(tls == 0x12345678);
    errno = 0;
    CHECK(syscall(-1L) == -1 && errno == ENOSYS);
    uint16_t gs;
    uint32_t tp, desc[4];
    __asm__ volatile("mov %%gs,%0; movl %%gs:0,%1" : "=r"(gs), "=r"(tp));
    desc[0] = gs >> 3;
    CHECK(desc[0] >= 12 && desc[0] <= 14);
    CHECK(syscall(244, desc) == 0 && desc[1] == tp && (desc[3] & 0x21) == 1);
    desc[0] = 14;
    CHECK(syscall(244, desc) == 0 && desc[1] == 0 && desc[2] == 0 && desc[3] == 0x28);
    desc[0] = 14;
    desc[1] = 1234;
    desc[2] = 0;
    desc[3] = 0;
    CHECK(syscall(243, desc) == -1 && errno == EINVAL);
    pthread_t threads[3];
    unsigned created = 0;
    for (unsigned i = 0; i < 3; ++i) {
        int ret = pthread_create(&threads[i], NULL, thread, (void *)(uintptr_t)(i + 1));
        CHECK(ret == 0);
        if (ret)
            break;
        created++;
    }
    for (unsigned i = 0; i < created; ++i) {
        void *ret = (void *)3;
        CHECK(pthread_join(threads[i], &ret) == 0 && ret == NULL);
    }
    CHECK(tls == 0x12345678);
    stack_t alt = {.ss_sp = malloc(65536), .ss_size = 65536};
    CHECK(alt.ss_sp && sigaltstack(&alt, NULL) == 0);
    alt_begin = (uintptr_t)alt.ss_sp;
    alt_end = alt_begin + alt.ss_size;
    struct sigaction sa = {.sa_sigaction = handler,
                           .sa_flags = SA_SIGINFO | SA_RESTART | SA_ONSTACK};
    sigemptyset(&sa.sa_mask);
    CHECK(sigaction(SIGUSR1, &sa, NULL) == 0);
    uint16_t cw = 0x77f;
    uint32_t mxcsr = 0x3f80;
    __asm__ volatile("fldcw %0; ldmxcsr %1" : : "m"(cw), "m"(mxcsr));
    CHECK(raise(SIGUSR1) == 0 && signals == 1);
    __asm__ volatile("fnstcw %0; stmxcsr %1" : "=m"(cw), "=m"(mxcsr));
    CHECK(cw == 0x77f && mxcsr == 0x3f80 && fp_initial == 1);
    CHECK(raise(SIGUSR1) == 0 && signals == 2);
    CHECK(fp_initial == 2);
    cw = 0x37f;
    mxcsr = 0x1f80;
    __asm__ volatile("fldcw %0; ldmxcsr %1" : : "m"(cw), "m"(mxcsr));
    sa.sa_handler = legacy_handler;
    sa.sa_flags = SA_RESTART;
    CHECK(sigaction(SIGUSR2, &sa, NULL) == 0);
    CHECK(raise(SIGUSR2) == 0 && legacy_signals == 1);
    CHECK(mmap((void *)0xfffff000, 4096, PROT_READ | PROT_WRITE,
               MAP_FIXED | MAP_PRIVATE | MAP_ANONYMOUS, -1, 0) == MAP_FAILED);
    char name[] = "/tmp/i386-abi-XXXXXX";
    int fd = mkstemp(name);
    CHECK(fd >= 0);
    if (fd >= 0) {
        struct stat st;
        CHECK(write(fd, "IA32", 4) == 4);
        CHECK(fstat(fd, &st) == 0 && st.st_size == 4 && S_ISREG(st.st_mode));
        CHECK(fcntl(fd, F_GETFL) >= 0);
        CHECK(lseek(fd, 0, SEEK_SET) == 0);
        char bytes[4];
        CHECK(read(fd, bytes, 4) == 4 && !memcmp(bytes, "IA32", 4));
        close(fd);
        unlink(name);
    }
    void *p = mmap(NULL, 8192, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(p != MAP_FAILED && (uintptr_t)p < UINT32_MAX - 8192);
    if (p != MAP_FAILED) {
        memset(p, 0xa5, 8192);
        CHECK(munmap(p, 8192) == 0);
    }
    pid_t restricted = fork();
    CHECK(restricted >= 0);
    if (!restricted) {
        long rc = syscall(SYS_prctl, PR_SET_SECCOMP, SECCOMP_MODE_STRICT);
        if (!rc)
            syscall(SYS_getpid);
        __asm__ volatile("int $0x80" : : "a"(1), "b"(rc ? 111 : 0) : "memory");
        __builtin_unreachable();
    }
    if (restricted > 0) {
        int status;
        CHECK(waitpid(restricted, &status, 0) == restricted && WIFSIGNALED(status) &&
              WTERMSIG(status) == SIGKILL);
    }
    pid_t traced = fork();
    CHECK(traced >= 0);
    if (!traced) {
        if (ptrace(PTRACE_TRACEME, 0, 0, 0))
            _exit(112);
        raise(SIGSTOP);
        _exit(0);
    }
    if (traced > 0) {
        int status;
        uint32_t regs[17];
        struct iovec iov = {regs, sizeof(regs)};
        CHECK(waitpid(traced, &status, 0) == traced && WIFSTOPPED(status));
        CHECK(ptrace(PTRACE_GETREGSET, traced, (void *)NT_PRSTATUS, &iov) == 0 &&
              iov.iov_len == 68 && regs[13] == 0x23 && regs[16] == 0x2b);
        CHECK(ptrace(PTRACE_CONT, traced, 0, 0) == 0);
        CHECK(waitpid(traced, &status, 0) == traced && WIFEXITED(status) &&
              WEXITSTATUS(status) == 0);
    }
    pid_t child = fork();
    CHECK(child >= 0);
    if (!child) {
        execl(argv[0], argv[0], "child", NULL);
        _exit(111);
    }
    if (child > 0) {
        int status;
        CHECK(waitpid(child, &status, 0) == child && WIFEXITED(status) &&
              WEXITSTATUS(status) == 37);
    }
    failures += inspect_ia32();
    printf("i386-abi: pointer=%zu syscall=20 signals=%d failures=%d\n", sizeof(void *), signals,
           failures);
    return failures ? 1 : 0;
}
