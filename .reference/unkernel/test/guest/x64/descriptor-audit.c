// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <errno.h>
#include <unistd.h>
#include <sys/syscall.h>

int main(void) {
    uint32_t ldt=0xdeadbeef,tr=0xdeadbeef,msw=0xdeadbeef;
    uint32_t memldt=0xdeadbeef,memtr=0xdeadbeef,memmsw=0xdeadbeef;
    __asm__ volatile("sldt %0; str %1; smsw %2" : "=r"(ldt),"=r"(tr),"=r"(msw));
    __asm__ volatile("sldt %0; str %1; smsw %2" : "+m"(memldt),"+m"(memtr),"+m"(memmsw));
    printf("system-store: ldt=%08x/%08x tr=%08x/%08x msw=%04x/%08x\n",ldt,memldt,tr,memtr,msw & 0xffff,memmsw);
    unsigned char gdt[16],idt[16],gdt66[16],idt66[16];
    memset(gdt,0xa5,16); memset(idt,0xa5,16);memset(gdt66,0xa5,16);memset(idt66,0xa5,16);
    __asm__ volatile("sgdt %0; sidt %1; .byte 0x66; sgdt %2; .byte 0x66; sidt %3" : "=m"(gdt),"=m"(idt),"=m"(gdt66),"=m"(idt66));
    const unsigned width=sizeof(void*)==8?10:6;
    unsigned ok=!memcmp(gdt,gdt66,16) && !memcmp(idt,idt66,16);
    for(unsigned j=width;j<16;j++)ok &= gdt[j]==0xa5 && idt[j]==0xa5;
    printf("table-store: width=%u boundaries-and-prefix=%u\n",width,ok);
    uint32_t nop=0x12345678;
    __asm__ volatile(".byte 0x0f,0x19,0xc0,0x0f,0x1a,0xc0,0x0f,0x1b,0xc0" : "+a"(nop));
    printf("nop: %08x\n",nop);
    const uint16_t selectors[] = {0,1,2,3,0x10,0x18,0x20,0x23,0x28,0x2b,0x30,0x33,0xfffc,0xffff};
    for (unsigned i=0;i<sizeof(selectors)/sizeof(selectors[0]);i++) {
        uint32_t access=0x12345678,limit=0x12345678;
        unsigned char a,l,r,w;
        __asm__ volatile("lar %2,%0; setz %1" : "+r"(access),"=qm"(a) : "r"(selectors[i]) : "cc");
        __asm__ volatile("lsl %2,%0; setz %1" : "+r"(limit),"=qm"(l) : "r"(selectors[i]) : "cc");
        __asm__ volatile("verr %1; setz %0" : "=qm"(r) : "r"(selectors[i]) : "cc");
        __asm__ volatile("verw %1; setz %0" : "=qm"(w) : "r"(selectors[i]) : "cc");
        printf("descriptor: sel=%04x lar=%u:%08x lsl=%u:%08x verr=%u verw=%u\n",selectors[i],a,access,l,limit,r,w);
    }
#ifdef __i386__
    struct user_desc {uint32_t entry,base,limit,flags;};
    const uint32_t invalid_flags[]={0,5,0x21};
    for(unsigned i=0;i<sizeof(invalid_flags)/sizeof(invalid_flags[0]);i++) {
        struct user_desc trial={14,0,0,invalid_flags[i]};
        long ret=syscall(SYS_set_thread_area,&trial);
        printf("tls-validation: flags=%02x result=%ld\n",invalid_flags[i],ret<0?-(long)errno:ret);
        if(i==0){if(syscall(SYS_get_thread_area,&trial))return 4;printf("tls-empty: flags=%02x\n",trial.flags);}
    }
    uint32_t cell[8]={0x12345678};
    struct user_desc tls={UINT32_MAX,(uint32_t)(uintptr_t)cell,0xfffff,0x51};
    long installed=syscall(SYS_set_thread_area,&tls);
    if(installed)return 2;
    uint16_t selector=(uint16_t)((tls.entry<<3)|3);
    uint32_t access=0,limit=0;
    __asm__ volatile("lar %2,%0; lsl %2,%1" : "=r"(access),"=r"(limit) : "r"(selector) : "cc");
    printf("tls-descriptor: slot=%u rights=%08x limit=%08x\n",tls.entry,access & 0xfff0ffff,limit);
    uint32_t ds_value,es_value;
    __asm__ volatile("movw %%ds,%%cx; movw %1,%%ds; movl %%ds:0,%0; movw %%cx,%%ds" : "=&r"(ds_value) : "r"(selector) : "ecx","memory");
    __asm__ volatile("movw %%es,%%cx; movw %1,%%es; movl %%es:0,%0; movw %%cx,%%es" : "=&r"(es_value) : "r"(selector) : "ecx","memory");
    printf("tls-segment-bases: ds=%08x es=%08x\n",ds_value,es_value);
    uint32_t stack_value, xlat_value;
    __asm__ volatile("movw %%ss,%%dx; movl %%esp,%%esi; movl %%esp,%%ecx; subl %2,%%ecx; movw %1,%%ss; movl %%ecx,%%esp; pushl $0x76543210; popl %%eax; movw %%dx,%%ss; movl %%esi,%%esp"
        : "=&a"(stack_value) : "b"(selector), "r"((uintptr_t)cell) : "ecx","edx","esi","memory","cc");
    __asm__ volatile("movw %%ds,%%cx; movw %1,%%ds; xorl %%ebx,%%ebx; xorl %%eax,%%eax; xlatb; movw %%cx,%%ds"
        : "=&a"(xlat_value) : "r"(selector) : "ebx","ecx","memory","cc");
    __asm__ volatile("movw %%ds,%%ax; movw %%es,%%dx; movw %0,%%ds; movw %0,%%es; xorl %%esi,%%esi; movl $8,%%edi; movl $4,%%ecx; cld; rep movsb; movw %%ax,%%ds; movw %%dx,%%es"
        : : "r"(selector) : "eax","edx","esi","edi","ecx","memory","cc");
    printf("tls-stack-xlat-rep: stack=%08x xlat=%08x copy=%08x\n",stack_value,xlat_value,cell[2]);
    tls.base=tls.limit=0;tls.flags=0x28;
    if(syscall(SYS_set_thread_area,&tls))return 3;
#endif
    return 0;
}
