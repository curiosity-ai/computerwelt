/* SPDX-License-Identifier: GPL-2.0-or-later */
/* Copyright (C) 2026 Jeremy Su */
#define _GNU_SOURCE
#include <elf.h>
#include <errno.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/auxv.h>
#include <sys/ptrace.h>
#include <sys/syscall.h>
#include <sys/uio.h>
#include <sys/wait.h>
#include <unistd.h>
static int errors;
#define VERIFY(x)                                                                                  \
    do {                                                                                           \
        if (!(x)) {                                                                                \
            fprintf(stderr, "FAIL inspect:%d: %s errno=%d\n", __LINE__, #x, errno);                \
            errors++;                                                                              \
        }                                                                                          \
    } while (0)
struct fp87 {
    uint32_t cw, sw, tw, ip, cs, dp, ds, st[20];
};
struct fx32 {
    uint16_t cw, sw, tw, op;
    uint32_t ip, cs, dp, ds, mxcsr, mask, st[32], xmm[32], pad[56];
};
_Static_assert(sizeof(struct fp87) == 108 && sizeof(struct fx32) == 512, "FP32 layouts");
static volatile sig_atomic_t returns;
static void returned(int sig)
{
    __asm__ volatile("pxor %%xmm7,%%xmm7" ::: "xmm7");
    if (sig == SIGUSR2)
        returns++;
}
static void *symbol(uintptr_t base, const char *name)
{
    Elf32_Ehdr *e = (void *)base;
    Elf32_Phdr *ph = (void *)(base + e->e_phoff);
    Elf32_Dyn *d = NULL;
    Elf32_Sym *sym = NULL;
    const char *str = NULL;
    uint32_t *hash = NULL;
    uint16_t *versions = NULL;
    for (unsigned i = 0; i < e->e_phnum; i++)
        if (ph[i].p_type == PT_DYNAMIC)
            d = (void *)(base + ph[i].p_vaddr);
    if (!d)
        return NULL;
    for (; d->d_tag; d++)
        switch (d->d_tag) {
        case DT_SYMTAB:
            sym = (void *)(base + d->d_un.d_ptr);
            break;
        case DT_STRTAB:
            str = (void *)(base + d->d_un.d_ptr);
            break;
        case DT_HASH:
            hash = (void *)(base + d->d_un.d_ptr);
            break;
        case DT_VERSYM:
            versions = (void *)(base + d->d_un.d_ptr);
            break;
        }
    if (!sym || !str || !hash || !versions)
        return NULL;
    for (unsigned i = 1; i < hash[1]; i++)
        if (!strcmp(str + sym[i].st_name, name)) {
            VERIFY((versions[i] & 0x7fff) >= 2);
            return (void *)(base + sym[i].st_value);
        }
    return NULL;
}
static void vdso(void)
{
    uintptr_t base = getauxval(AT_SYSINFO_EHDR), entry = getauxval(AT_SYSINFO);
    VERIFY(base && entry);
    if (!base || !entry)
        return;
    Elf32_Ehdr *e = (void *)base;
    VERIFY(e->e_ident[EI_CLASS] == ELFCLASS32 && e->e_machine == EM_386);
    VERIFY(symbol(base, "__kernel_vsyscall") == (void *)entry);
    VERIFY(symbol(base, "__kernel_sigreturn") && symbol(base, "__kernel_rt_sigreturn"));
    long pid = 20;
    __asm__ volatile("call *%1" : "+a"(pid) : "m"(entry) : "memory", "cc");
    VERIFY(pid == getpid());
    struct {
        int64_t sec, ns;
    } t64 = {0}, res64 = {0};
    struct {
        int32_t sec, ns;
    } t32 = {0}, res32 = {0}, tv = {0};
    int (*clock64)(int, void *) = symbol(base, "__vdso_clock_gettime64");
    int (*clock32)(int, void *) = symbol(base, "__vdso_clock_gettime");
    int (*res_64)(int, void *) = symbol(base, "__vdso_clock_getres_time64");
    int (*res_32)(int, void *) = symbol(base, "__vdso_clock_getres");
    int (*tod)(void *, void *) = symbol(base, "__vdso_gettimeofday");
    int32_t (*time32)(int32_t *) = symbol(base, "__vdso_time");
    int (*cpu)(unsigned *, unsigned *, void *) = symbol(base, "__vdso_getcpu");
    unsigned c = ~0U, n = ~0U;
    VERIFY(clock64 && clock32 && res_64 && res_32 && tod && time32 && cpu);
    if (clock64) {
        VERIFY(clock64(0, &t64) == 0 && t64.sec > 0 && t64.ns >= 0 && t64.ns < 1000000000);
        VERIFY(clock64(-123, &t64) == -EINVAL);
    }
    if (clock32)
        VERIFY(clock32(0, &t32) == 0 && t32.sec > 0 && t32.ns < 1000000000);
    if (res_64)
        VERIFY(res_64(0, &res64) == 0 && res64.ns > 0);
    if (res_32)
        VERIFY(res_32(0, &res32) == 0 && res32.ns > 0);
    if (tod)
        VERIFY(tod(&tv, NULL) == 0 && tv.sec > 0 && tv.ns < 1000000);
    if (time32) {
        int32_t sec = 0;
        VERIFY(time32(&sec) == sec && sec > 0);
    }
    if (cpu)
        VERIFY(cpu(&c, &n, NULL) == 0 && c < 4096 && n < 4096);
    /* No SA_RESTORER: force both vDSO trampolines, rather than libc's own. */
    struct {
        uint32_t handler, flags, restorer, mask[2];
    } rt = {.handler = (uintptr_t)returned, .flags = SA_SIGINFO};
    VERIFY(syscall(174, SIGUSR2, &rt, NULL, 8) == 0);
    uint32_t expected[4] = {0x12345678, 2, 3, 4}, actual[4];
    pid_t self = getpid();
    __asm__ volatile("movdqu %0,%%xmm7" : : "m"(expected) : "xmm7");
    VERIFY(syscall(SYS_kill, self, SIGUSR2) == 0 && returns == 1);
    __asm__ volatile("movdqu %%xmm7,%0" : "=m"(actual));
    VERIFY(!memcmp(expected, actual, sizeof(actual)));
    struct {
        uint32_t handler, mask, flags, restorer;
    } old = {.handler = (uintptr_t)returned};
    VERIFY(syscall(67, SIGUSR2, &old, NULL) == 0);
    __asm__ volatile("movdqu %0,%%xmm7" : : "m"(expected) : "xmm7");
    VERIFY(syscall(SYS_kill, self, SIGUSR2) == 0 && returns == 2);
    __asm__ volatile("movdqu %%xmm7,%0" : "=m"(actual));
    VERIFY(!memcmp(expected, actual, sizeof(actual)));
}
int inspect_ia32(void)
{
    vdso();
    int use_avx = 0;
    unsigned eax = 1, ebx, ecx, edx;
    __asm__ volatile("cpuid" : "+a"(eax), "=b"(ebx), "=c"(ecx), "=d"(edx));
    if ((ecx & (1U << 28)) && (ecx & (1U << 27))) {
        unsigned lo, hi;
        __asm__ volatile("xgetbv" : "=a"(lo), "=d"(hi) : "c"(0));
        use_avx = (lo & 7) == 7;
    }
    pid_t p = fork();
    VERIFY(p >= 0);
    if (!p) {
        if (ptrace(PTRACE_TRACEME, 0, 0, 0))
            _exit(101);
        syscall(SYS_kill, getpid(), SIGSTOP);
        uint16_t cw;
        uint32_t mxcsr, vector[8] = {0};
        long double st;
        __asm__ volatile("fnstcw %0; stmxcsr %1; fstpt %2" : "=m"(cw), "=m"(mxcsr), "=m"(st));
        if (use_avx)
            __asm__ volatile("vmovdqu %%ymm7,%0" : "=m"(vector));
        else
            __asm__ volatile("movdqu %%xmm7,%0" : "=m"(vector));
        int ok = cw == 0xb7f && mxcsr == 0x3f80 && st == 1.0L;
        for (unsigned i = 0; i < (use_avx ? 8u : 4u); i++)
            ok &= vector[i] == 0x12340000u + i;
        _exit(ok ? 37 : 102);
    }
    if (p > 0) {
        int status = 0;
        VERIFY(waitpid(p, &status, 0) == p && WIFSTOPPED(status));
        uint32_t regs[17], copy[17];
        struct iovec iov = {regs, sizeof(regs)};
        VERIFY(ptrace(PTRACE_GETREGSET, p, (void *)NT_PRSTATUS, &iov) == 0 && iov.iov_len == 68);
        VERIFY(ptrace(12, p, 0, copy) == 0 && !memcmp(regs, copy, sizeof(regs)));
        copy[6] = 0x12345678;
        VERIFY(ptrace(13, p, 0, copy) == 0);
        VERIFY(ptrace(12, p, 0, copy) == 0 && copy[6] == 0x12345678);
        VERIFY(ptrace(13, p, 0, regs) == 0);
        errno = 0;
        VERIFY(ptrace(PTRACE_PEEKUSER, p, (void *)0, 0) == (long)regs[0] && !errno);
        VERIFY(ptrace(PTRACE_POKEUSER, p, (void *)0, (void *)0x1234) == 0);
        VERIFY(ptrace(12, p, 0, copy) == 0 && copy[0] == 0x1234);
        VERIFY(ptrace(13, p, 0, regs) == 0);
        errno = 0;
        VERIFY(ptrace(12, p, 0, 0) == -1 && errno == EFAULT);
        struct {
            struct fp87 fp;
            uint32_t guard;
        } old = {.guard = 0xfeedface};
        VERIFY(ptrace(14, p, 0, &old.fp) == 0 && old.guard == 0xfeedface);
        old.fp.cw = 0x77f;
        old.fp.sw = 0;
        old.fp.tw = 0xfffc;
        memset(old.fp.st, 0, sizeof(old.fp.st));
        uint64_t sig = UINT64_C(0x8000000000000000);
        uint16_t exp = 0x3fff;
        memcpy(old.fp.st, &sig, 8);
        memcpy((char *)old.fp.st + 8, &exp, 2);
        VERIFY(ptrace(15, p, 0, &old.fp) == 0);
        struct fp87 fp;
        iov = (struct iovec){&fp, sizeof(fp)};
        VERIFY(ptrace(PTRACE_GETREGSET, p, (void *)NT_PRFPREG, &iov) == 0 && iov.iov_len == 108 &&
               (fp.cw & 0xffff) == 0x77f && !memcmp(fp.st, old.fp.st, 10));
        VERIFY(ptrace(PTRACE_SETREGSET, p, (void *)NT_PRFPREG, &iov) == 0);
        struct {
            struct fx32 fx;
            uint32_t guard;
        } ext = {.guard = 0xfeedface};
        VERIFY(ptrace(18, p, 0, &ext.fx) == 0 && ext.guard == 0xfeedface && ext.fx.cw == 0x77f);
        ext.fx.cw = 0xb7f;
        ext.fx.mxcsr = 0x3f80;
        for (unsigned i = 0; i < 4; i++)
            ext.fx.xmm[7 * 4 + i] = 0x12340000u + i;
        VERIFY(ptrace(19, p, 0, &ext.fx) == 0);
        iov = (struct iovec){&ext.fx, sizeof(ext.fx)};
        VERIFY(ptrace(PTRACE_GETREGSET, p, (void *)0x46e62b7f, &iov) == 0 && iov.iov_len == 512 &&
               ext.fx.cw == 0xb7f);
        VERIFY(ptrace(PTRACE_SETREGSET, p, (void *)0x46e62b7f, &iov) == 0);
        ext.fx.mxcsr = 0x10000;
        errno = 0;
        VERIFY(ptrace(19, p, 0, &ext.fx) == -1 && errno == EINVAL);
        uint8_t *x = calloc(1, 65536);
        VERIFY(x);
        if (x) {
            iov = (struct iovec){x, 65536};
            VERIFY(ptrace(PTRACE_GETREGSET, p, (void *)NT_X86_XSTATE, &iov) == 0 &&
                   iov.iov_len >= 832);
            uint64_t *hdr = (void *)(x + 512);
            uint32_t *ymmh = (void *)(x + 576);
            hdr[0] |= 3;
            if (use_avx) {
                hdr[0] |= 4;
                for (unsigned i = 0; i < 4; i++)
                    ymmh[7 * 4 + i] = 0x12340004u + i;
            }
            VERIFY(ptrace(PTRACE_SETREGSET, p, (void *)NT_X86_XSTATE, &iov) == 0);
            hdr[1] = 1;
            errno = 0;
            VERIFY(ptrace(PTRACE_SETREGSET, p, (void *)NT_X86_XSTATE, &iov) == -1 &&
                   errno == EINVAL);
            hdr[1] = 0;
            uint64_t features = hdr[0];
            hdr[0] = 0;
            VERIFY(ptrace(PTRACE_SETREGSET, p, (void *)NT_X86_XSTATE, &iov) == 0);
            struct fx32 initial;
            struct iovec check = {&initial, sizeof(initial)};
            VERIFY(ptrace(PTRACE_GETREGSET, p, (void *)0x46e62b7f, &check) == 0 &&
                   initial.cw == 0x37f && initial.tw == 0 && initial.mxcsr == 0x1f80);
            hdr[0] = features;
            VERIFY(ptrace(PTRACE_SETREGSET, p, (void *)NT_X86_XSTATE, &iov) == 0);
            free(x);
        }
        uint32_t desc[4];
        unsigned index = regs[10] >> 3;
        VERIFY(ptrace(25, p, (void *)index, desc) == 0 && desc[0] == index && desc[1]);
        uint32_t spare[4] = {14, 0x12345000, 0xfffff, 0x51};
        VERIFY(ptrace(26, p, (void *)14, spare) == 0);
        VERIFY(ptrace(25, p, (void *)14, desc) == 0 && desc[1] == 0x12345000 && desc[3] == 0x51);
        uint32_t tls[3][4];
        iov = (struct iovec){tls, sizeof(tls)};
        VERIFY(ptrace(PTRACE_GETREGSET, p, (void *)0x200, &iov) == 0 && iov.iov_len == 48 &&
               tls[2][1] == 0x12345000);
        VERIFY(ptrace(PTRACE_SETREGSET, p, (void *)0x200, &iov) == 0);
        spare[1] = spare[2] = 0;
        spare[3] = 0x28;
        VERIFY(ptrace(26, p, (void *)14, spare) == 0);
        VERIFY(ptrace(PTRACE_CONT, p, 0, 0) == 0);
        VERIFY(waitpid(p, &status, 0) == p && WIFEXITED(status) && WEXITSTATUS(status) == 37);
    }
    printf("i386-inspect: vdso=1 ptrace-fp=1 failures=%d\n", errors);
    return errors;
}
