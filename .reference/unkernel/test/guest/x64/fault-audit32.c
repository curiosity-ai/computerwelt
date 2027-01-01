// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#define _GNU_SOURCE
#include <setjmp.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <ucontext.h>
#include <string.h>
#include <unistd.h>
#include <sys/mman.h>
#include <sys/syscall.h>
static sigjmp_buf restart;
static volatile int signo,code;
static volatile uint32_t pc,vector,error,addr,gprs[8];
static const int32_t bounds[2]={-2,2};
static uint16_t test_selector;
static uint8_t segment_data[512];
struct user_desc {uint32_t entry,base,limit,flags;};

static void handler(int sig,siginfo_t *si,void *ctx) {
    __asm__ volatile("xorl %%eax,%%eax; movw %%ax,%%fs" : : : "eax");
    const ucontext_t *uc=ctx;signo=sig;code=si->si_code;addr=(uintptr_t)si->si_addr;
    pc=uc->uc_mcontext.gregs[REG_EIP];vector=uc->uc_mcontext.gregs[REG_TRAPNO];error=uc->uc_mcontext.gregs[REG_ERR];
    for(int i=0;i<8;i++)gprs[i]=uc->uc_mcontext.gregs[REG_EDI+i];
    siglongjmp(restart,1);
}
#define OP(name,asmcode) __attribute__((noinline)) static void name(void){__asm__ volatile(asmcode : : "m"(bounds) : "eax","cc","memory");}
OP(bound_ok,"mov $2,%%eax; bound %%eax,%0")
OP(bound_bad,"mov $3,%%eax; bound %%eax,%0")
OP(into_ok,"xor %%eax,%%eax; into")
OP(into_bad,"mov $0x7fffffff,%%eax; add $1,%%eax; into")
OP(syscall32,".byte 0x0f,0x05") OP(sysret32,".byte 0x0f,0x07") OP(sysexit32,".byte 0x0f,0x35")
OP(int1,".byte 0x66,0xf1") OP(int3,".byte 0x66,0xcc") OP(ud2,"ud2") OP(halt,"hlt")
#define SEG(name,offset,instruction) __attribute__((noinline)) static void name(void){__asm__ volatile("movw %0,%%fs; movl $" #offset ",%%eax; " instruction : : "m"(test_selector) : "eax","memory");}
SEG(segment_ok,12,"movl %%fs:(%%eax),%%eax")
SEG(segment_cross,13,"movl %%fs:(%%eax),%%eax")
SEG(segment_simd,8,"movdqu %%fs:(%%eax),%%xmm0")
SEG(segment_readonly,0,"movl %%eax,%%fs:(%%eax)")
SEG(segment_expand_ok,256,"movl %%fs:(%%eax),%%eax")
SEG(segment_expand_bad,255,"movl %%fs:(%%eax),%%eax")
__attribute__((noinline)) static void segment_null(void){__asm__ volatile("xorl %%eax,%%eax; movw %%ax,%%fs; movl %%fs:(%%eax),%%eax" : : : "eax","memory");}
__attribute__((noinline)) static void segment_invalid(void){__asm__ volatile("movl $0xffff,%%eax; movw %%ax,%%fs" : : : "eax","memory");}
/* PUSHA and POPA with a frame across two pages, one of them bad. */
uint32_t frame_sp,saved_sp;
#define FRAME(name,instruction) __attribute__((noinline)) static void name(void){__asm__ volatile("pushal; movl %%esp,saved_sp; movl frame_sp,%%esp;" \
    "movl $0x11223344,%%eax; movl $0x21324354,%%ecx; movl $0x31425364,%%edx; movl $0x41526374,%%ebx; movl $0x51627384,%%ebp; movl $0x61728394,%%esi; movl $0x718293a4,%%edi;" \
    instruction "; movl saved_sp,%%esp; popal" : : : "memory");}
FRAME(pushad,"pushal") FRAME(pushaw,"pushaw") FRAME(popad,"popal") FRAME(popaw,"popaw")
static uint32_t hash(uint32_t h,const volatile void *p,unsigned n) {
    const volatile uint8_t *b=p;while(n--)h=(h^*b++)*16777619u;return h;
}
static int frames(void) {
    static uint8_t stack[65536];
    stack_t ss={.ss_sp=stack,.ss_size=sizeof(stack)};
    struct sigaction sa={.sa_sigaction=handler,.sa_flags=SA_SIGINFO|SA_ONSTACK};sigemptyset(&sa.sa_mask);
    /* A fixed address: the frames hold ESP. */
    uint8_t *pages=mmap((void *)0x20000000,8192,PROT_READ|PROT_WRITE,MAP_PRIVATE|MAP_ANONYMOUS|MAP_FIXED_NOREPLACE,-1,0),*mid=pages+4096;
    if(pages!=(void *)0x20000000||sigaltstack(&ss,0)||sigaction(SIGSEGV,&sa,0))return 1;
    static const struct{const char*name;void(*fn)(void);unsigned size,push;} ops[]={
        {"pushad",pushad,32,1},{"pushaw",pushaw,16,1},{"popad",popad,32,0},{"popaw",popaw,16,0},
    };
    for(volatile unsigned i=0;i<4;i++)for(volatile unsigned mode=0;mode<4;mode++) {
        const unsigned high=mode&1,readonly=mode>>1;
        if(readonly&&!ops[i].push)continue;
        for(volatile unsigned below=1;below<ops[i].size;below++) {
            memset(pages,0xa5,8192);
            frame_sp=(uintptr_t)mid-below+(ops[i].push?ops[i].size:0);
            if(mprotect(high?mid:pages,4096,readonly?PROT_READ:PROT_NONE))return 1;
            signo=code=pc=vector=error=addr=0;
            if(!sigsetjmp(restart,1))ops[i].fn();
            if(mprotect(pages,8192,PROT_READ|PROT_WRITE))return 1;
            printf("fault-audit: %s %s-%s below=%u sig=%d code=%d addr=%d err=%u sp=%d regs=%08x memory=%08x\n",ops[i].name,high?"high":"low",readonly?"readonly":"none",below,
                signo,code,(int)(addr-(uintptr_t)mid),error,(int)(gprs[3]-frame_sp),hash(2166136261u,gprs,sizeof(gprs)),hash(2166136261u,pages,8192));
        }
    }
    return munmap(pages,8192);
}
/* Hot loops that set EFLAGS.AC or load a segment that is not flat now and
 * then: the handler repairs the state and returns to the access. */
static volatile unsigned hot_faults,hot_vectors;
static uint16_t flat_selector;
static void hot_handler(int sig,siginfo_t *si,void *ctx) {
    __asm__ volatile("pushfl; andl $-262145,(%%esp); popfl" : : : "cc","memory");
    ucontext_t *uc=ctx;(void)sig;(void)si;
    hot_faults++;hot_vectors|=1u<<uc->uc_mcontext.gregs[REG_TRAPNO];
    uc->uc_mcontext.gregs[REG_EFL]&=~0x40000;
    uc->uc_mcontext.gregs[REG_DS]=uc->uc_mcontext.gregs[REG_ES]=flat_selector;
}
static uint32_t hot_data[64];
#define HOT(name,before,insn,after) __attribute__((noinline)) static uint32_t name(uintptr_t at) { \
    uint32_t sum=0,odd,v; \
    for(uint32_t i=0;i<150000;i++) { \
        odd=i%5000==777; \
        const uint32_t sel=odd?test_selector:flat_selector,fl=odd?0x40202:0x202; \
        __asm__ volatile(before insn after : "=&r"(v) : "r"(at),"r"(sel),"r"((uint32_t)flat_selector),"r"(fl) : "cc","memory"); \
        sum=(sum^v)*16777619u+1;hot_data[8]+=v; \
    } \
    return sum; \
}
HOT(hot_ac,"pushl %4; popfl; ","movl (%1),%0","; pushl $0x202; popfl")
HOT(hot_ds,"movl %2,%%ds; ","movl (%1),%0","; movl %3,%%ds")
HOT(hot_es,"movl %2,%%es; ","movl %%es:(%1),%0","; movl %3,%%es")
static int hot(void) {
    struct sigaction sa={.sa_sigaction=hot_handler,.sa_flags=SA_SIGINFO};sigemptyset(&sa.sa_mask);
    if(sigaction(SIGSEGV,&sa,0)||sigaction(SIGBUS,&sa,0))return 1;
    __asm__("movw %%ds,%0" : "=m"(flat_selector));
    /* Pages from the address space's start to below hot_data, a base, and a
     * limit that covers everything. */
    const struct{const char*name;uint32_t base,limit,flags;} descs[]={
        {"limited",0,((uintptr_t)hot_data>>12)-1,0x51},{"base",16,0xfffff,0x51},{"flat",0,0xfffff,0x51},{"readonly",0,0xfffff,0x59},
    };
    for(unsigned i=0;i<4;i++) {
        struct user_desc d={test_selector>>3,descs[i].base,descs[i].limit,descs[i].flags};
        if(syscall(SYS_set_thread_area,&d))return 1;
        for(unsigned off=0;off<2;off++)for(unsigned k=0;k<3;k++) {
            for(unsigned j=0;j<64;j++)hot_data[j]=j*0x01020305u+7;
            hot_faults=hot_vectors=0;
            const uint32_t sum=(k==0?hot_ac:k==1?hot_ds:hot_es)((uintptr_t)hot_data+off);
            printf("fault-audit: hot-%s %s+%u sum=%08x faults=%u vectors=%08x\n",k==0?"ac":k==1?"ds":"es",descs[i].name,off,sum,hot_faults,hot_vectors);
        }
    }
    return 0;
}
int main(int argc,char **argv) {
    const int amd=argc>1&&!strcmp(argv[1],"amd");
    struct sigaction sa={.sa_sigaction=handler,.sa_flags=SA_SIGINFO};sigemptyset(&sa.sa_mask);
    sigaction(SIGSEGV,&sa,0);sigaction(SIGILL,&sa,0);sigaction(SIGTRAP,&sa,0);sigaction(SIGFPE,&sa,0);sigaction(SIGBUS,&sa,0);
    const struct{const char*name;void(*fn)(void);} cases[]={
        {"bound-ok",bound_ok},{"bound-bad",bound_bad},{"into-ok",into_ok},{"into-bad",into_bad},
        {"syscall",syscall32},{"sysret",sysret32},{"sysexit",sysexit32},{"int1",int1},{"int3",int3},{"ud2",ud2},{"hlt",halt},
    };
    for(unsigned i=0;i<sizeof(cases)/sizeof(cases[0]);i++) {
        /* SYSCALL, SYSRET and SYSEXIT exist in other modes on AMD CPUs. */
        if(amd&&i>=4&&i<=6)continue;
        signo=code=pc=vector=error=addr=0;
        if(!sigsetjmp(restart,1))cases[i].fn();
        unsigned kind=addr==0?0:addr==pc?1:2;
        printf("fault-audit: %s sig=%d code=%d addr-kind=%u pc-offset=%u vector=%u err=%u\n",cases[i].name,signo,code,kind,signo?pc-(uintptr_t)cases[i].fn:0,vector,error);
    }
    struct user_desc tls={UINT32_MAX,(uintptr_t)segment_data,15,0x41};
    if(syscall(SYS_set_thread_area,&tls))return 2;
    test_selector=(tls.entry<<3)|3;
    const struct{const char*name;void(*fn)(void);uint32_t limit,flags;} segments[]={
        {"segment-ok",segment_ok,15,0x41},{"segment-cross",segment_cross,15,0x41},
        {"segment-simd",segment_simd,15,0x41},{"segment-readonly",segment_readonly,15,0x49},
        {"segment-expand-ok",segment_expand_ok,255,0x43},{"segment-expand-bad",segment_expand_bad,255,0x43},
        {"segment-null",segment_null,15,0x41},{"segment-invalid",segment_invalid,15,0x41},
    };
    for(unsigned i=0;i<sizeof(segments)/sizeof(segments[0]);i++) {
        tls.limit=segments[i].limit;tls.flags=segments[i].flags;
        if(syscall(SYS_set_thread_area,&tls))return 3;
        signo=code=pc=vector=error=addr=0;
        if(!sigsetjmp(restart,1))segments[i].fn();
        __asm__ volatile("xorl %%eax,%%eax; movw %%ax,%%fs" : : : "eax");
        unsigned kind=addr==0?0:addr==pc?1:2;
        printf("fault-audit: %s sig=%d code=%d addr-kind=%u pc-offset=%u vector=%u err=%u\n",segments[i].name,signo,code,kind,signo?pc-(uintptr_t)segments[i].fn:0,vector,error);
    }
    if(frames())return 4;
    if(hot())return 5;
    puts("fault-audit: 0 failure(s)");return 0;
}
