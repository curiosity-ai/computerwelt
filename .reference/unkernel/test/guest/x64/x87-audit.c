// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>
#include <string.h>

struct f80 { uint64_t sig; uint16_t exp; } __attribute__((packed));
static struct f80 a={UINT64_C(0xc000000000000000),0x4000}, b={UINT64_C(0xa000000000000000),0x3fff};
static unsigned char fx[512] __attribute__((aligned(16)));
#define OP(name,bytes) \
static void name(void) { \
    __asm__ volatile("fninit; fldz; fldz; fldz; fldz; fldz; fldz; fldz; fldz; fninit; fldt %1; fldt %2; " bytes "; fxsave %0; fninit" \
        : "=m"(fx) : "m"(a),"m"(b) : "st","st(1)","memory"); \
}
OP(fcom,".byte 0xd8,0xd1") OP(fcom_alias,".byte 0xdc,0xd1")
OP(fcomp,".byte 0xd8,0xd9") OP(fcomp_alias1,".byte 0xdc,0xd9") OP(fcomp_alias2,".byte 0xde,0xd1")
OP(fstp,".byte 0xdd,0xd9") OP(fstp_alias1,".byte 0xdf,0xd1") OP(fstp_alias2,".byte 0xdf,0xd9") OP(fstp_alias3,".byte 0xd9,0xd9")
OP(fxch,".byte 0xd9,0xc9") OP(fxch_alias1,".byte 0xdd,0xc9") OP(fxch_alias2,".byte 0xdf,0xc9")

#include "x87-transcend-vectors.h"
static unsigned transcend_audit(unsigned trace) {
    const char *names[]={"sin","cos","tan","expm1","log2","log1p","atan","sincos-cos","sincos-sin"};
    unsigned counts[9]={0},failures[9]={0};
    uint64_t statuses[9]={0};
    const unsigned precisions[]={0,2,3};
    for(unsigned precision=0;precision<3;precision++)for(unsigned rounding=0;rounding<4;rounding++)
    for(unsigned i=0;i<sizeof(transcend_vectors)/sizeof(transcend_vectors[0]);i++) {
        const struct f80 *input=&transcend_vectors[i].input;
        struct f80 output;uint16_t status,word=0x7f|(precisions[precision]<<8)|(rounding<<10);
#define TRANSCEND(code) __asm__ volatile("fninit; fldcw %3; fld1; fldt %2; " code "; fnstsw %0; fstpt %1; fninit" : "=m"(status),"=m"(output) : "m"(*input),"m"(word) : "st","st(1)","st(2)","memory")
        switch(transcend_vectors[i].op) {
            case 0:TRANSCEND("fsin");break;case 1:TRANSCEND("fcos");break;
            case 2:TRANSCEND("fptan; fstp %%st(0)");break;
            case 3:TRANSCEND("f2xm1");break;case 4:TRANSCEND("fyl2x");break;
            case 5:TRANSCEND("fyl2xp1");break;
            case 6:TRANSCEND("fxch; fpatan");break;
            case 7:TRANSCEND("fsincos");break;
            default:TRANSCEND("fsincos; fstp %%st(0)");break;
        }
#undef TRANSCEND
        unsigned good=!memcmp(&output,&transcend_vectors[i].low,10) || !memcmp(&output,&transcend_vectors[i].high,10);
        if(rounding)good |= ((transcend_vectors[i].directed&1) && !memcmp(&output,&transcend_vectors[i].lower,10)) || ((transcend_vectors[i].directed&2) && !memcmp(&output,&transcend_vectors[i].upper,10));
        good &= !(status & 0x041f);
        if(trace)printf("transcend-status: %u %u %u %u %02x\n",precision,rounding,i,transcend_vectors[i].op,status & 0x3f);
        statuses[transcend_vectors[i].op]=(statuses[transcend_vectors[i].op]^(status & 0x3f))*UINT64_C(0x100000001b3);
        counts[transcend_vectors[i].op]++;failures[transcend_vectors[i].op]+=!good;
        if(!good && failures[transcend_vectors[i].op]<=3)fprintf(stderr,"transcend-bound: case=%u op=%u input=%04x:%016llx result=%04x:%016llx low=%04x:%016llx high=%04x:%016llx sw=%04x\n",i,transcend_vectors[i].op,input->exp,(unsigned long long)input->sig,output.exp,(unsigned long long)output.sig,transcend_vectors[i].low.exp,(unsigned long long)transcend_vectors[i].low.sig,transcend_vectors[i].high.exp,(unsigned long long)transcend_vectors[i].high.sig,status);
    }
    unsigned total=0;
    for(unsigned i=0;i<9;i++){printf("x87-transcend: %s cases=%u failures=%u status-digest=%016llx\n",names[i],counts[i],failures[i],(unsigned long long)statuses[i]);total+=failures[i];}
    return total;
}

static unsigned remainder_audit(void) {
    for(int value=-11;value<=11;value++)for(unsigned nearest=0;nearest<2;nearest++) {
        double numerator=value,denominator=2,result;uint16_t status;
        if(nearest)__asm__ volatile("fninit; fldl %3; fldl %2; fprem1; fnstsw %0; fstpl %1; fninit"
            : "=m"(status),"=m"(result) : "m"(numerator),"m"(denominator) : "st","st(1)","memory");
        else __asm__ volatile("fninit; fldl %3; fldl %2; fprem; fnstsw %0; fstpl %1; fninit"
            : "=m"(status),"=m"(result) : "m"(numerator),"m"(denominator) : "st","st(1)","memory");
        printf("x87-remainder: value=%d nearest=%u result=%g conditions=%04x\n",value,nearest,result,status & 0x4700);
    }
    for(unsigned nearest=0;nearest<2;nearest++) {
        double numerator=0x1p200,denominator=3,result;uint16_t status=0;
        __asm__ volatile("fninit; fldl %1; fldl %0" : : "m"(numerator),"m"(denominator) : "st","st(1)","memory");
        unsigned iteration=0;
        do {
            if(nearest)__asm__ volatile("fprem1; fnstsw %0" : "=m"(status) : : "st","cc","memory");
            else __asm__ volatile("fprem; fnstsw %0" : "=m"(status) : : "st","cc","memory");
        }while((status & 0x400) && ++iteration<16);
        __asm__ volatile("fstpl %0; fninit" : "=m"(result) : : "st","memory");
        printf("x87-remainder: large nearest=%u result=%g conditions=%04x completed=%u\n",nearest,result,status & 0x4700,!(status & 0x400));
        if(status & 0x400)return 1;
    }
    return 0;
}

int main(int argc,char **argv) {
    (void)argv;
    const struct {const char *name;void(*fn)(void);} cases[]={
        {"fcom",fcom},{"fcom-dc",fcom_alias},{"fcomp",fcomp},{"fcomp-dc",fcomp_alias1},{"fcomp-de",fcomp_alias2},
        {"fstp",fstp},{"fstp-df2",fstp_alias1},{"fstp-df3",fstp_alias2},{"fstp-d9",fstp_alias3},
        {"fxch",fxch},{"fxch-dd",fxch_alias1},{"fxch-df",fxch_alias2},
    };
    for(unsigned i=0;i<sizeof(cases)/sizeof(cases[0]);i++) {
        memset(fx,0,sizeof(fx)); cases[i].fn();
        uint16_t sw;memcpy(&sw,fx+2,2);
        printf("x87-alias: %s sw=%04x tags=%02x",cases[i].name,sw & 0x7f7f,fx[4]);
        for(unsigned j=0;j<2;j++){struct f80 value;memcpy(&value,fx+32+16*j,10);printf(" st%u=%04x:%016llx",j,value.exp,(unsigned long long)value.sig);}
        puts("");
    }
    const unsigned tiny_exponents[]={80,200,1000};
    for(unsigned i=0;i<3;i++)for(unsigned negative=0;negative<2;negative++) {
        struct f80 input={UINT64_C(0x8000000000000000),(16383-tiny_exponents[i])|(negative?0x8000:0)},output;
        uint16_t status;
        __asm__ volatile("fninit; fld1; fldt %2; fyl2xp1; fnstsw %0; fstpt %1; fninit" : "=m"(status),"=m"(output) : "m"(input) : "st","st(1)","memory");
        unsigned good=output.exp==input.exp && output.sig>=UINT64_C(0xb8aa3b295c17f0bb) && output.sig<=UINT64_C(0xb8aa3b295c17f0bc);
        printf("x87-tiny-log1p: power=-%u sign=%u within-one-ulp=%u flags=%02x\n",tiny_exponents[i],negative,good,status & 0x3f);
    }
    return (transcend_audit(argc>1)|remainder_audit())!=0;
}
