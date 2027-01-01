// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#define _GNU_SOURCE
#include <setjmp.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <ucontext.h>
#include <sys/mman.h>

static sigjmp_buf restart;
static volatile int caught, caught_code;
static volatile uintptr_t caught_addr, caught_pc;
static volatile uintptr_t caught_trap, caught_error;
static uintptr_t expected_sp, caught_sp, caught_flags;
static volatile uint32_t caught_csr, caught_xmm, caught_xmm_hi;
static uint32_t control, lhs, rhs;
static uint16_t x87_control;
static volatile uint16_t caught_x87_sw;
static volatile uint64_t caught_x87_ip;
static unsigned char live_fx[512] __attribute__((aligned(16)));
static unsigned failures;

static void handler(int sig, siginfo_t *info, void *context) {
    __asm__ volatile("pushfq; andq $-262145,(%%rsp); popfq" : : : "cc", "memory");
    __asm__ volatile("fxsave %0" : "=m"(live_fx) : : "memory");
    ucontext_t *uc = context;
    const uint32_t *fx = (const uint32_t *)(const void *)uc->uc_mcontext.fpregs;
    caught_x87_sw=((const uint16_t*)fx)[1];
    caught_x87_ip=((const uint64_t*)fx)[1];
    caught = sig;
    caught_code = info->si_code;
    caught_addr = (uintptr_t)info->si_addr;
    caught_pc = uc->uc_mcontext.gregs[REG_RIP];
    caught_sp = uc->uc_mcontext.gregs[REG_RSP];
    caught_flags = uc->uc_mcontext.gregs[REG_EFL];
    caught_trap = uc->uc_mcontext.gregs[REG_TRAPNO];
    caught_error = uc->uc_mcontext.gregs[REG_ERR];
    caught_csr = fx[6]; // Architectural FXSAVE offsets: MXCSR = 24, XMM0 = 160.
    caught_xmm = fx[40];
    caught_xmm_hi = fx[41];
    siglongjmp(restart, 1);
}

#define MEMORY(name, insn, clobber) \
__attribute__((noinline)) static void name(uintptr_t addr) { \
    __asm__ volatile(insn : : "D"(addr) : clobber, "memory"); \
}
MEMORY(load64, "mov (%%rdi), %%rax", "rax")
MEMORY(store64, "mov %%rax, (%%rdi)", "rax")
MEMORY(load128, "movdqu (%%rdi), %%xmm0", "xmm0")
MEMORY(store128, "movdqu %%xmm0, (%%rdi)", "xmm0")
MEMORY(load256, "vmovdqu (%%rdi), %%ymm0", "ymm0")
MEMORY(store256, "vmovdqu %%ymm0, (%%rdi)", "ymm0")

#define FP(name, insn) \
__attribute__((noinline)) static void name(uintptr_t ignored) { \
    (void)ignored; \
    __asm__ volatile("ldmxcsr %0; movd %1, %%xmm0; movd %2, %%xmm1; " insn " %%xmm1, %%xmm0" \
        : : "m"(control), "r"(lhs), "r"(rhs) : "xmm0", "xmm1", "memory"); \
}
FP(divide, "divss") FP(multiply, "mulss") FP(add, "addss")
static const uint32_t pre_a[4] = {0,0x3f800000,1,0x7f7fffff};
static const uint32_t pre_b[4] = {0,0,0x3f800000,0x00800000};
static const uint32_t post_a[4] = {0x7f7fffff,0x00800000,0x3f800000,0};
static const uint32_t post_b[4] = {0x00800000,0x40400000,0x40400000,0x3f800000};
#define PACKED(name, a, b) \
__attribute__((noinline)) static void name(uintptr_t ignored) { \
    (void)ignored; \
    __asm__ volatile("ldmxcsr %0; movdqu %1, %%xmm0; movdqu %2, %%xmm1; divps %%xmm1, %%xmm0" \
        : : "m"(control), "m"(a), "m"(b) : "xmm0", "xmm1", "memory"); \
}
PACKED(mixed_pre, pre_a, pre_b) PACKED(mixed_post, post_a, post_b)

static uint32_t loop_first, loop_last;
static const uint32_t loop_masked = 0x1f80;
static const uint64_t loop_one = UINT64_C(0x3ff0000000000000);
__attribute__((noinline)) static void loop_fp_flags(uintptr_t ignored) {
    (void)ignored;
    /* The first division is exact. Only the second pass has both an
     * unmasked exception and a zero divisor. LOOP preserves the last ADD's
     * flags, and bounds the test if the expected exception is missing. */
    __asm__ volatile(
        "ldmxcsr %[masked]; movq %[one], %%xmm2; movapd %%xmm2, %%xmm1; "
        "movl %[first], %%eax; movl %[last], %%edx; movl $2, %%ecx; "
        "1: movsd %%xmm2, %%xmm0; divsd %%xmm1, %%xmm0; addl $1, %%eax; "
        "ldmxcsr %[unmasked]; pxor %%xmm1, %%xmm1; addl $1, %%edx; loop 1b"
        : : [masked] "m"(loop_masked), [unmasked] "m"(control),
            [one] "m"(loop_one), [first] "m"(loop_first), [last] "m"(loop_last)
        : "eax", "ecx", "edx", "xmm0", "xmm1", "xmm2", "cc", "memory");
}
#define SYSTEM(name, code) \
__attribute__((noinline)) static void name(uintptr_t addr) { \
    __asm__ volatile(code : "+a"(addr) : : "cc", "memory"); \
}
SYSTEM(single_step,"pushq $0x302; popfq; nop; nop")
SYSTEM(step_movss,"mov %%ss,%%ax; pushq $0x302; popfq; mov %%ax,%%ss; nop; nop")
SYSTEM(wrgs_noncanon,"wrgsbase %%rax; xor %%eax,%%eax; wrgsbase %%eax")
SYSTEM(halt, "hlt") SYSTEM(clts, "clts") SYSTEM(invd, "invd") SYSTEM(wbinvd, "wbinvd")
SYSTEM(rdmsr, "rdmsr") SYSTEM(wrmsr, "wrmsr") SYSTEM(rdpmc, "rdpmc")
SYSTEM(read_cr0, ".byte 0x0f,0x20,0xc0") SYSTEM(read_cr1, ".byte 0x0f,0x20,0xc8")
SYSTEM(write_cr0, ".byte 0x0f,0x22,0x00") SYSTEM(read_dr0, ".byte 0x0f,0x21,0xc0")
SYSTEM(read_dr4, ".byte 0x0f,0x21,0xe0") SYSTEM(swapgs, "swapgs")
SYSTEM(sysexit, "sysexit") SYSTEM(sysret, "sysretq") SYSTEM(xsetbv, "xsetbv")
SYSTEM(lgdt, "lgdt (%%rax)") SYSTEM(lidt, "lidt (%%rax)")
SYSTEM(lldt, "lldt (%%rax)") SYSTEM(ltr, "ltr (%%rax)")
SYSTEM(lmsw, "lmsw (%%rax)") SYSTEM(invlpg, "invlpg (%%rax)")
SYSTEM(cli, "cli") SYSTEM(sti, "sti") SYSTEM(int1, ".byte 0xf1")
SYSTEM(int3, "int3") SYSTEM(int3_long, ".byte 0xcd,0x03") SYSTEM(ud2, "ud2")
SYSTEM(inport, "inb $0, %%al") SYSTEM(outport, "outb %%al, $0")
SYSTEM(insport, "insb") SYSTEM(outsport, "outsb")
SYSTEM(ss_base, "push %%rbp; mov %%rax,%%rbp; mov (%%rbp),%%rax; pop %%rbp")
SYSTEM(ss_override, ".byte 0x36; mov (%%rax),%%rax")
SYSTEM(overlong, ".rept 15; .byte 0x66; .endr; nop")
SYSTEM(prefix_int1, ".byte 0x66,0xf1") SYSTEM(prefix_int3, ".byte 0x66,0xcc")

__attribute__((noinline)) static void zero_ins(uintptr_t ignored) {
    (void)ignored;
    __asm__ volatile("xor %%ecx,%%ecx; rep insb" : : : "rcx","memory");
}

__attribute__((noinline)) static void zero_outs(uintptr_t ignored) {
    (void)ignored;
    __asm__ volatile("xor %%ecx,%%ecx; rep outsb" : : : "rcx","memory");
}

static const struct {uint64_t sig;uint16_t exp;} __attribute__((packed))
    x87_max={UINT64_C(0xffffffffffffffff),0x7ffe},x87_min={UINT64_C(0x8000000000000000),1};
#define X87(name,insn) \
__attribute__((noinline)) static void name(uintptr_t ignored) { \
    (void)ignored; \
    __asm__ volatile("fninit; fldcw %0; " insn "; fwait" : : "m"(x87_control),"m"(x87_max),"m"(x87_min) : "st","st(1)","memory"); \
}
X87(x87_invalid,"fldz; fldz; fdiv %%st(1),%%st")
X87(x87_divzero,"fldz; fld1; fdiv %%st(1),%%st")
X87(x87_overflow,"fldt %1; fmul %%st,%%st")
X87(x87_underflow,"fldt %2; fmul %%st,%%st")
X87(x87_precision,"fld1; fld1; fadd %%st,%%st(1); faddp; fld1; fdiv %%st(1),%%st")
X87(x87_empty,"fadd %%st(1),%%st")

__attribute__((noinline)) static void branch_bad_call(uintptr_t addr) {
    __asm__ volatile("mov %%rsp,%0; call *%%rax" : "=m"(expected_sp) : "a"(addr) : "memory");
}
__attribute__((noinline)) static void branch_bad_jump(uintptr_t addr) {
    __asm__ volatile("mov %%rsp,%0; jmp *%%rax" : "=m"(expected_sp) : "a"(addr) : "memory");
}
__attribute__((noinline)) static void branch_bad_return(uintptr_t addr) {
    __asm__ volatile("push %%rax; mov %%rsp,%0; ret" : "=m"(expected_sp) : "a"(addr) : "memory");
}
#define AC_MEMORY(name,instruction,clobber) \
__attribute__((noinline)) static void name(uintptr_t addr) { \
    __asm__ volatile("pushfq; orq $0x40000,(%%rsp); popfq; " instruction "; pushfq; andq $-262145,(%%rsp); popfq" : : "D"(addr) : clobber,"cc","memory"); \
}
AC_MEMORY(ac_word,"movw (%%rdi),%%ax","rax")
AC_MEMORY(ac_dword,"movl (%%rdi),%%eax","rax")
AC_MEMORY(ac_qword,"movq (%%rdi),%%rax","rax")
AC_MEMORY(ac_vector,"movdqu (%%rdi),%%xmm0","xmm0")
AC_MEMORY(ac_scalar,"movss (%%rdi),%%xmm0","xmm0")
AC_MEMORY(ac_vex,"vmovdqu (%%rdi),%%ymm0","ymm0")
AC_MEMORY(ac_half_load,"vcvtph2ps (%%rdi),%%xmm0","xmm0")
AC_MEMORY(ac_half_store,"vxorps %%xmm0,%%xmm0,%%xmm0; vcvtps2ph $0,%%xmm0,(%%rdi)","xmm0")
AC_MEMORY(ac_extended,"fldt (%%rdi); fstp %%st(0)","st")
AC_MEMORY(ac_bcd,"fbld (%%rdi); fstp %%st(0)","st")
AC_MEMORY(ac_env,"fnstenv (%%rdi)","st")
AC_MEMORY(ac_add_mem,"xorl %%eax,%%eax; addq $1,(%%rdi)","rax")
AC_MEMORY(ac_adc_mem,"xorl %%eax,%%eax; adcl %%eax,(%%rdi)","rax")
AC_MEMORY(ac_sub_mem,"xorl %%eax,%%eax; subw $1,(%%rdi)","rax")
AC_MEMORY(ac_cmp_mem,"xorl %%eax,%%eax; cmpq $1,(%%rdi)","rax")
AC_MEMORY(ac_test_mem,"xorl %%eax,%%eax; testl $1,(%%rdi)","rax")
__attribute__((noinline)) static void ac_gather(uintptr_t addr) {
    __asm__ volatile("vpcmpeqd %%ymm0,%%ymm0,%%ymm0; vpxor %%ymm1,%%ymm1,%%ymm1; pushfq; orq $0x40000,(%%rsp); popfq; vgatherdps %%ymm0,(%%rdi,%%ymm1,1),%%ymm2; pushfq; andq $-262145,(%%rsp); popfq"
        : : "D"(addr) : "ymm0","ymm1","ymm2","cc","memory");
}
__attribute__((noinline)) static void ac_masked(uintptr_t addr) {
    __asm__ volatile("vpcmpeqd %%ymm0,%%ymm0,%%ymm0; pushfq; orq $0x40000,(%%rsp); popfq; vpmaskmovd (%%rdi),%%ymm0,%%ymm1; pushfq; andq $-262145,(%%rsp); popfq"
        : : "D"(addr) : "ymm0","ymm1","cc","memory");
}
MEMORY(fault_add,"xorl %%eax,%%eax; addq $1,(%%rdi)","rax")
MEMORY(fault_shift_zero,"shlq $0,(%%rdi)","rax")
static void invoke(void (*fn)(uintptr_t), uintptr_t addr) {
    caught = caught_code = 0;
    caught_addr = caught_pc = caught_flags = caught_sp = 0;
    caught_trap = caught_error = 0;
    caught_csr = caught_xmm = caught_xmm_hi = 0;
    if (!sigsetjmp(restart, 1)) fn(addr);
    uint32_t masked = 0x1f80;
    __asm__ volatile("ldmxcsr %0" : : "m"(masked));
}

// With an argument ("amd", x64-kernel-audit.mjs on an AMD host), leaves out
// what AMD CPUs do otherwise than Intel's, which kwemu follows: #AC for
// misaligned unaligned-form SSE and AVX accesses, #UD for SYSEXIT in long
// mode, and UD0 without a ModRM byte.
/* A hot loop that sets EFLAGS.AC now and then; the handler clears it and
 * returns to the access. */
static volatile unsigned hot_faults;
static void hot_handler(int sig, siginfo_t *info, void *context) {
    __asm__ volatile("pushfq; andq $-262145,(%%rsp); popfq" : : : "cc", "memory");
    (void)info;
    hot_faults += sig == SIGBUS;
    ((ucontext_t *)context)->uc_mcontext.gregs[REG_EFL] &= ~0x40000;
}
__attribute__((noinline)) static uint64_t hot(uintptr_t at) {
    uint64_t sum = 0, v;
    for (uint64_t i = 0; i < 150000; i++) {
        const uint64_t flags = i % 5000 == 777 ? 0x40202 : 0x202;
        __asm__ volatile("lea -128(%%rsp),%%rsp; push %2; popfq; mov (%1),%0; push $0x202; popfq; lea 128(%%rsp),%%rsp"
            : "=&r"(v) : "r"(at), "r"(flags) : "cc", "memory");
        sum = (sum ^ v) * 0x100000001b3 + 1;
    }
    return sum;
}
int main(int argc, char **argv) {
    (void)argv;
    const int amd = argc > 1;
    struct sigaction sa = { .sa_sigaction = handler, .sa_flags = SA_SIGINFO };
    sigemptyset(&sa.sa_mask);
    if (sigaction(SIGSEGV, &sa, 0) || sigaction(SIGFPE, &sa, 0) ||
        sigaction(SIGILL, &sa, 0) || sigaction(SIGTRAP, &sa, 0) || sigaction(SIGBUS, &sa, 0)) return 2;
    static unsigned char data[64] __attribute__((aligned(32)));
    const struct { const char *name; void (*fn)(uintptr_t); unsigned width; } memory[] = {
        {"load64",load64,8}, {"store64",store64,8},
        {"load128",load128,16}, {"store128",store128,16},
        {"load256",load256,32}, {"store256",store256,32},
    };
    for (unsigned i = 0; i < sizeof(memory)/sizeof(memory[0]); ++i) {
        for (unsigned warm = 0; warm < 200000; ++warm) memory[i].fn((uintptr_t)data);
        uintptr_t addresses[] = {UINT64_C(0x0000800000000000), UINT64_C(0xffff7fffffffffff),
            UINT64_C(0x0000800000000000) - memory[i].width / 2};
        for (unsigned j = 0; j < 3; ++j) {
            invoke(memory[i].fn, addresses[j]);
            int ok = caught == SIGSEGV && caught_code == SI_KERNEL && caught_addr == 0;
            failures += !ok;
            printf("fault-audit: %s/%u sig=%d code=%d addr=%llx vector=%lu err=%lu ok=%d\n", memory[i].name, j,
                caught, caught_code, (unsigned long long)caught_addr, (unsigned long)caught_trap, (unsigned long)caught_error, ok);
        }
    }
    const struct{const char*name;void(*fn)(uintptr_t);} alignment[]={
        {"word",ac_word},{"dword",ac_dword},{"qword",ac_qword},{"vector",ac_vector},{"scalar",ac_scalar},{"vex",ac_vex},
        {"half-load",ac_half_load},{"half-store",ac_half_store},{"extended",ac_extended},{"bcd",ac_bcd},{"env",ac_env},{"gather",ac_gather},{"masked",ac_masked},
    };
    for(unsigned i=0;i<sizeof(alignment)/sizeof(alignment[0]);i++) {
        if(amd&&(alignment[i].fn==ac_vector||alignment[i].fn==ac_vex||alignment[i].fn==ac_half_load||alignment[i].fn==ac_half_store)) continue;
        invoke(alignment[i].fn,(uintptr_t)data+1);
        printf("fault-audit: ac/%s sig=%d code=%d vector=%lu err=%lu rf=%u ac=%u\n",alignment[i].name,caught,caught_code,(unsigned long)caught_trap,(unsigned long)caught_error,(unsigned)(caught_flags>>16)&1,(unsigned)(caught_flags>>18)&1);
    }
    for(unsigned offset=2;offset<=8;offset*=2) {
        invoke(ac_extended,(uintptr_t)data+offset);
        printf("fault-audit: ac/extended-%u sig=%d code=%d vector=%lu\n",offset,caught,caught_code,(unsigned long)caught_trap);
    }
    const struct { const char *name; void (*fn)(uintptr_t); } memory_alu[] = {
        {"add",ac_add_mem},{"adc",ac_adc_mem},{"sub",ac_sub_mem},
        {"cmp",ac_cmp_mem},{"test",ac_test_mem},
    };
    unsigned char *alu_pages = mmap(0,8192,PROT_READ|PROT_WRITE,MAP_PRIVATE|MAP_ANONYMOUS,-1,0);
    if (alu_pages == MAP_FAILED) return 2;
    for (unsigned j=0;j<8192;j++) alu_pages[j]=0x81;
    for (unsigned mode=0;mode<4;mode++) {
        for (unsigned i=0;i<sizeof(memory_alu)/sizeof(memory_alu[0]);i++) {
            if (mprotect(alu_pages,4096,mode==1 ? PROT_READ : mode==2 ? PROT_NONE : PROT_READ|PROT_WRITE) ||
                mprotect(alu_pages+4096,4096,mode==3 ? PROT_NONE : PROT_READ|PROT_WRITE)) return 2;
            invoke(memory_alu[i].fn,(uintptr_t)alu_pages+(mode==3 ? 4095 : 1));
            if (mprotect(alu_pages,8192,PROT_READ|PROT_WRITE)) return 2;
            unsigned unchanged=1;
            for (unsigned j=0;j<8192;j++) unchanged &= alu_pages[j]==0x81;
            if (mode>=2 || (mode==1 && i<3)) {
                /* Intel SDM vol. 3A, section 6.9: exceptions in one priority
                 * class can be ordered differently by different processors.
                 * Preserve raw coincident #PF/#AC observations on stderr;
                 * compare the architectural invariants here. JIT unit tests
                 * separately require the reference executor's exact choice.
                 * https://www.intel.it/content/dam/www/public/us/en/documents/manuals/64-ia-32-architectures-software-developer-vol-3a-part-1-manual.pdf */
                int allowed=(caught==SIGBUS && caught_code==BUS_ADRALN && caught_trap==17 && caught_error==0) ||
                    (caught==SIGSEGV && caught_trap==14 && (caught_code==SEGV_ACCERR || caught_code==SEGV_MAPERR));
                int valid=allowed && (caught_flags&0x8d5)==0x44 && unchanged;
                failures += !valid;
                fprintf(stderr,"fault-audit raw: ac/alu-%s/%u sig=%d code=%d vector=%lu err=%lu\n",
                    memory_alu[i].name,mode,caught,caught_code,(unsigned long)caught_trap,(unsigned long)caught_error);
                printf("fault-audit: ac/alu-%s/%u overlapping-fault ok=%d flags=%03lx pc=%lu unchanged=%u\n",
                    memory_alu[i].name,mode,valid,(unsigned long)caught_flags&0x8d5,
                    (unsigned long)(caught_pc-(uintptr_t)memory_alu[i].fn),unchanged);
            } else {
                printf("fault-audit: ac/alu-%s/%u sig=%d code=%d vector=%lu err=%lu flags=%03lx pc=%lu unchanged=%u\n",
                    memory_alu[i].name,mode,caught,caught_code,(unsigned long)caught_trap,
                    (unsigned long)caught_error,(unsigned long)caught_flags&0x8d5,
                    (unsigned long)(caught_pc-(uintptr_t)memory_alu[i].fn),unchanged);
            }
        }
        if (mode) {
            if (mprotect(alu_pages,4096,mode==1 ? PROT_READ : mode==2 ? PROT_NONE : PROT_READ|PROT_WRITE) ||
                mprotect(alu_pages+4096,4096,mode==3 ? PROT_NONE : PROT_READ|PROT_WRITE)) return 2;
            invoke(fault_add,(uintptr_t)alu_pages+(mode==3 ? 4095 : 0));
            printf("fault-audit: alu-write-fault/%u sig=%d code=%d vector=%lu err=%lu flags=%03lx pc=%lu\n",
                mode,caught,caught_code,(unsigned long)caught_trap,(unsigned long)caught_error,
                (unsigned long)caught_flags&0x8d5,(unsigned long)(caught_pc-(uintptr_t)fault_add));
            if (mprotect(alu_pages,8192,PROT_READ|PROT_WRITE)) return 2;
        }
    }
    munmap(alu_pages,8192);
    invoke(load64, 0xdead000);
    int ok = caught == SIGSEGV && caught_code == SEGV_MAPERR && caught_addr == 0xdead000;
    failures += !ok;
    printf("fault-audit: unmapped sig=%d code=%d addr=%llx vector=%lu err=%lu ok=%d\n", caught, caught_code,
        (unsigned long long)caught_addr, (unsigned long)caught_trap, (unsigned long)caught_error, ok);
    const struct { const char *name; void (*fn)(uintptr_t); uint32_t a,b; int code; uint32_t csr; } fp[] = {
        {"invalid",divide,0,0,FPE_FLTINV},
        {"divide",divide,0x3f800000,0,FPE_FLTDIV},
        {"overflow",multiply,0x7f7fffff,0x40000000,FPE_FLTOVF},
        {"underflow",divide,0x00800000,0x40400000,FPE_FLTUND},
        {"precision",divide,0x3f800000,0x40400000,FPE_FLTRES},
        {"denormal",add,1,0,FPE_FLTUND},
        {"packed-pre",mixed_pre,0,0,FPE_FLTINV},
        {"packed-post",mixed_post,0x7f7fffff,0,FPE_FLTOVF},
        {"overflow-masked",multiply,0x7f7fffff,0x40000000,FPE_FLTRES,1u<<10},
    };
    for (unsigned i = 0; i < sizeof(fp)/sizeof(fp[0]); ++i) {
        control = fp[i].csr; lhs = fp[i].a; rhs = fp[i].b;
        invoke(fp[i].fn, 0);
        ok = caught == SIGFPE && caught_code == fp[i].code && caught_addr == caught_pc && caught_xmm == lhs;
        failures += !ok;
        printf("fault-audit: %s sig=%d code=%d flags=%02x dst=%08x vector=%lu err=%lu ok=%d\n", fp[i].name,
            caught, caught_code, caught_csr & 0x3f, caught_xmm, (unsigned long)caught_trap, (unsigned long)caught_error, ok);
    }
    for (unsigned overflow = 0; overflow < 2; ++overflow) {
        control = 0x1d80;
        loop_first = overflow ? 0 : 0x7fffffff;
        loop_last = overflow ? 0x7fffffff : 0;
        invoke(loop_fp_flags, 0);
        unsigned long flags = caught_flags & 0x8d5;
        ok = caught == SIGFPE && caught_code == FPE_FLTDIV && caught_addr == caught_pc &&
            caught_trap == 19 && caught_error == 0 && caught_csr == 0x1d84 &&
            caught_xmm == 0 && caught_xmm_hi == 0x3ff00000 && flags == (overflow ? 0x894 : 0);
        failures += !ok;
        printf("fault-audit: loop-fp-flags/%u sig=%d code=%d flags=%03lx mxcsr=%04x dst=%08x%08x ok=%d\n",
            overflow, caught, caught_code, flags, caught_csr, caught_xmm_hi, caught_xmm, ok);
    }
    const struct { const char *name; void (*fn)(uintptr_t); } system[] = {
        {"in",inport},{"out",outport},{"ins",insport},{"outs",outsport},
        {"zero-rep-ins",zero_ins},{"zero-rep-outs",zero_outs},{"hlt",halt},{"clts",clts},{"invd",invd},{"wbinvd",wbinvd},
        {"rdmsr",rdmsr},{"wrmsr",wrmsr},{"rdpmc",rdpmc},
        {"cr0",read_cr0},{"cr1",read_cr1},{"write-cr0-mod00",write_cr0},
        {"dr0",read_dr0},{"dr4",read_dr4},{"swapgs",swapgs},
        {"sysexit",sysexit},{"sysret",sysret},{"xsetbv",xsetbv},
        {"lgdt",lgdt},{"lidt",lidt},{"lldt",lldt},{"ltr",ltr},
        {"lmsw",lmsw},{"invlpg",invlpg},{"cli",cli},{"sti",sti},{"int1",int1},
        {"int3",int3},{"int3-long",int3_long},{"ud2",ud2},
        {"single-step",single_step},{"step-movss",step_movss},{"overlong",overlong},{"prefixed-int1",prefix_int1},{"prefixed-int3",prefix_int3},
    };
    for (unsigned i = 0; i < sizeof(system)/sizeof(system[0]); ++i) {
        if (amd && system[i].fn == sysexit) continue;
        invoke(system[i].fn, (uintptr_t)data);
        ok = caught != 0;
        failures += !ok;
        unsigned kind = caught_addr == 0 ? 0 : caught_addr == caught_pc ? 1 : 2;
        printf("fault-audit: system/%s sig=%d code=%d addr-kind=%u pc-offset=%lu vector=%lu err=%lu ok=%d\n",
            system[i].name, caught, caught_code, kind, (unsigned long)(caught_pc - (uintptr_t)system[i].fn),
            (unsigned long)caught_trap, (unsigned long)caught_error, ok);
    }
    const struct{const char*name;void(*fn)(uintptr_t);} branches[]={
        {"call",branch_bad_call},{"jump",branch_bad_jump},{"return",branch_bad_return},
    };
    for(unsigned i=0;i<sizeof(branches)/sizeof(branches[0]);i++) {
        invoke(branches[i].fn,UINT64_C(0x0000800000000000));
        printf("fault-audit: branch/%s sig=%d code=%d vector=%lu err=%lu pc-in-function=%u sp-preserved=%u\n",branches[i].name,caught,caught_code,(unsigned long)caught_trap,(unsigned long)caught_error,caught_pc>=(uintptr_t)branches[i].fn && caught_pc<(uintptr_t)branches[i].fn+64,caught_sp==expected_sp);
    }
    invoke(wrgs_noncanon,UINT64_C(0x0000800000000000));
    printf("fault-audit: wrgs-noncanonical sig=%d code=%d vector=%lu err=%lu\n",caught,caught_code,(unsigned long)caught_trap,(unsigned long)caught_error);
    invoke(ss_base,UINT64_C(0x0000800000000000));
    printf("fault-audit: ss-base sig=%d code=%d vector=%lu err=%lu\n",caught,caught_code,(unsigned long)caught_trap,(unsigned long)caught_error);
    invoke(ss_override,UINT64_C(0x0000800000000000));
    printf("fault-audit: ss-override sig=%d code=%d vector=%lu err=%lu\n",caught,caught_code,(unsigned long)caught_trap,(unsigned long)caught_error);
    unsigned char *pages=mmap(0,8192,PROT_READ|PROT_WRITE|PROT_EXEC,MAP_PRIVATE|MAP_ANONYMOUS,-1,0);
    if(pages==MAP_FAILED)return 2;
    pages[4094]=0x0f;pages[4095]=0xff;pages[4096]=0xc3;
    if(mprotect(pages+4096,4096,PROT_NONE))return 2;
    if(!amd) {
    invoke((void(*)(uintptr_t))(pages+4094),0);
    printf("fault-audit: ud0-boundary sig=%d code=%d vector=%lu err=%lu\n",caught,caught_code,(unsigned long)caught_trap,(unsigned long)caught_error);
    }
    for(unsigned kind=0;kind<3;kind++) {
        invoke(kind==0?load64:kind==1?store64:(void(*)(uintptr_t))(pages+4096),(uintptr_t)(pages+4096));
        printf("fault-audit: protnone/%u sig=%d code=%d addr-match=%u vector=%lu err=%lu\n",kind,caught,caught_code,caught_addr==(uintptr_t)(pages+4096),(unsigned long)caught_trap,(unsigned long)caught_error);
    }
    if(mprotect(pages+4096,4096,PROT_READ))return 2;
    for(unsigned kind=0;kind<2;kind++) {
        invoke(kind==0?store64:(void(*)(uintptr_t))(pages+4096),(uintptr_t)(pages+4096));
        printf("fault-audit: readonly/%u sig=%d code=%d addr-match=%u vector=%lu err=%lu\n",kind,caught,caught_code,caught_addr==(uintptr_t)(pages+4096),(unsigned long)caught_trap,(unsigned long)caught_error);
    }
    invoke(fault_shift_zero,(uintptr_t)(pages+4096));
    printf("fault-audit: zero-shift-readonly sig=%d vector=%lu err=%lu\n",caught,(unsigned long)caught_trap,(unsigned long)caught_error);
    invoke(fault_add,(uintptr_t)(pages+4096));
    printf("fault-audit: precise-add sig=%d vector=%lu arithmetic-flags=%03lx rf=%u\n",caught,(unsigned long)caught_trap,(unsigned long)caught_flags & 0x8d5,(unsigned)(caught_flags>>16)&1);
    munmap(pages,8192);
    const struct{const char*name;void(*fn)(uintptr_t);uint16_t mask;} x87[]={
        {"invalid",x87_invalid,1},{"divzero",x87_divzero,4},{"overflow",x87_overflow,8},
        {"underflow",x87_underflow,16},{"precision",x87_precision,32},{"stack",x87_empty,1},
    };
    for(unsigned i=0;i<sizeof(x87)/sizeof(x87[0]);i++) {
        x87_control=0x37f & ~x87[i].mask;
        invoke(x87[i].fn,0);
        __asm__ volatile("fninit");
        printf("fault-audit: x87/%s sig=%d code=%d vector=%lu err=%lu sw=%04x ip-distance=%lu live-cw=%04x live-mxcsr=%04x live-tag=%02x\n",
            x87[i].name,caught,caught_code,(unsigned long)caught_trap,(unsigned long)caught_error,
            caught_x87_sw,(unsigned long)(caught_pc-caught_x87_ip),((uint16_t*)live_fx)[0],((uint32_t*)live_fx)[6],live_fx[4]);
    }
    struct sigaction hot_sa={.sa_sigaction=hot_handler,.sa_flags=SA_SIGINFO};
    static uint64_t hot_data[3]={UINT64_C(0x123456789abcdef),UINT64_C(0xfedcba987654321),7};
    if(sigaction(SIGBUS,&hot_sa,0))return 2;
    for(unsigned off=0;off<2;off++) {
        hot_faults=0;
        const uint64_t sum=hot((uintptr_t)hot_data+off);
        printf("fault-audit: hot-ac+%u sum=%016lx faults=%u\n",off,(unsigned long)sum,hot_faults);
    }
    printf("fault-audit: %u failure(s)\n", failures);
    return failures != 0;
}
