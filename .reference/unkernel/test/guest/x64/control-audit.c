// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>

static void flags_audit(void) {
    const uintptr_t bits[]={0,0x4000,0x40000,0x200000,0x10000,0x3000,0x180000};
    for(unsigned i=0;i<sizeof(bits)/sizeof(bits[0]);i++) {
        uintptr_t old,observed,wanted=0x202|bits[i];
#ifdef __x86_64__
        __asm__ volatile("lea -128(%%rsp),%%rsp; pushfq; popq %0; pushq %2; popfq; pushfq; popq %1; pushq %0; popfq; lea 128(%%rsp),%%rsp"
            : "=&r"(old),"=&r"(observed) : "r"(wanted) : "cc","memory");
#else
        __asm__ volatile("pushfl; popl %0; pushl %2; popfl; pushfl; popl %1; pushl %0; popfl"
            : "=&r"(old),"=&r"(observed) : "r"(wanted) : "cc","memory");
#endif
        printf("popf-flags: requested=%lx observed=%lx\n",(unsigned long)bits[i],(unsigned long)(observed & 0x3d7000));
    }
}
// With an argument ("amd", x64-test.mjs on an AMD host), leaves out what AMD
// CPUs lack and kwemu does as Intel: m16:64 far pointers (REX.W FF /3) and
// VEX.W1 VPEXTRD outside long mode.
int main(int argc,char **argv) {
    (void)argv;
    uintptr_t before,inside,after;
#ifdef __x86_64__
    if(argc<2) {
#endif
#ifdef __x86_64__
    struct { uint64_t ip;uint16_t cs; } __attribute__((packed)) ptr;
    __asm__ volatile("mov %%cs,%0; lea 1f(%%rip),%%rax; mov %%rax,%1; mov %%rsp,%2; lcallq *%3; jmp 2f; "
        "1: mov %%rsp,%4; lretq; 2: mov %%rsp,%5"
        : "=m"(ptr.cs),"=m"(ptr.ip),"=&r"(before),"+m"(ptr),"=&r"(inside),"=&r"(after) : : "rax","memory");
#else
    struct { uint32_t ip;uint16_t cs; } __attribute__((packed)) ptr;
    __asm__ volatile("mov %%cs,%0; mov $1f,%%eax; mov %%eax,%1; mov %%esp,%2; lcall *%3; jmp 2f; "
        "1: mov %%esp,%4; lret; 2: mov %%esp,%5"
        : "=m"(ptr.cs),"=m"(ptr.ip),"=&r"(before),"+m"(ptr),"=&r"(inside),"=&r"(after) : : "eax","memory");
#endif
    printf("far-call: stack=%lu restored=%u\n",(unsigned long)(before-inside),before==after);
#ifdef __x86_64__
    }
    uint64_t syscall_rcx, syscall_r11, syscall_expected;
    __asm__ volatile("pushq $0x202; popfq; lea 6f(%%rip),%2; mov $39,%%eax; syscall; "
        "6: mov %%rcx,%0; mov %%r11,%1"
        : "=&r"(syscall_rcx),"=&r"(syscall_r11),"=&r"(syscall_expected) : : "rax","rcx","r11","cc","memory");
    printf("syscall: rcx-return=%u r11-flags=%lx\n",syscall_rcx==syscall_expected,(unsigned long)(syscall_r11 & 0x3fff));
    uint32_t pid;
    __asm__ volatile("int $0x80" : "=a"(pid) : "a"(20) : "memory");
    printf("int80-from-long-mode: pid-positive=%u\n",pid>0 && pid<0x80000000u);
    long err;
    __asm__ volatile("int $0x80" : "=a"(err) : "a"(243), "b"(0) : "memory", "cc"); // set_thread_area(NULL)
    printf("int80-from-long-mode: set_thread_area(NULL)=%ld\n",err);
    uint64_t flags;
    __asm__ volatile("mov %%rsp,%0; xor %%eax,%%eax; mov %%ss,%%ax; push %%rax; push %0; "
        "pushq $0x203; xor %%eax,%%eax; mov %%cs,%%ax; push %%rax; lea 3f(%%rip),%%rax; push %%rax; iretq; "
        "3: mov %%rsp,%1; pushfq; pop %2"
        : "=&r"(before),"=&r"(after),"=&r"(flags) : : "rax","cc","memory");
#else
    uint32_t flags;
    __asm__ volatile("mov %%esp,%0; pushl $0x203; push %%cs; pushl $3f; iret; "
        "3: mov %%esp,%1; pushfl; pop %2"
        : "=&r"(before),"=&r"(after),"=&r"(flags) : : "cc","memory");
#endif
    printf("iret: stack-restored=%u flags=%lx\n",before==after,(unsigned long)(flags & 0x3fd7));
#ifndef __x86_64__
    unsigned es,cs,ss,ds;
    __asm__ volatile("push %%es; pop %0; push %%cs; pop %1; push %%ss; pop %2; push %%ds; pop %3; "
        "push %%es; pop %%es; push %%ss; pop %%ss; push %%ds; pop %%ds"
        : "=&r"(es),"=&r"(cs),"=&r"(ss),"=&r"(ds) : : "memory");
    printf("segment-stack: es=%x cs=%x ss=%x ds=%x\n",es&0xffff,cs&0xffff,ss&0xffff,ds&0xffff);
    __asm__ volatile("mov %%esp,%0; .byte 0x9a; .long 4f; .word 0x23; jmp 5f; "
        "4: mov %%esp,%1; lret; 5: mov %%esp,%2" : "=&r"(before),"=&r"(inside),"=&r"(after) : : "memory");
    printf("far-call-immediate: stack=%lu restored=%u\n",(unsigned long)(before-inside),before==after);
#endif
 uint32_t source[4]={0x11223344,0x55667788,0x99aabbcc,0xddeeff00};uint64_t got;uint64_t dest=0xa5a5a5a5a5a5a5a5ull;
 __asm__ volatile(".byte 0xc4,0xe1,0xf9,0x6e,0x00; movq %%xmm0,%0" : "=m"(got) : "a"(source) : "xmm0","memory");
 printf("movd-w1-load=%016llx\n",(unsigned long long)got);
 __asm__ volatile("movdqu %1,%%xmm0; .byte 0xc4,0xe1,0xf9,0x7e,0x00" : "+m"(dest) : "m"(source),"a"(&dest) : "xmm0","memory");
 printf("movd-w1-store=%016llx\n",(unsigned long long)dest);
 if(sizeof(void*)==8||argc<2) {
 dest=0xa5a5a5a5a5a5a5a5ull;
 __asm__ volatile("movdqu %1,%%xmm0; .byte 0xc4,0xe3,0xf9,0x16,0x00,0x01" : "+m"(dest) : "m"(source),"a"(&dest) : "xmm0","memory");
 printf("pextrd-w1-store=%016llx\n",(unsigned long long)dest);
 }
    flags_audit();
    return 0;
}
