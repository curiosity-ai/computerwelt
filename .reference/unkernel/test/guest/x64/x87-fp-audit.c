// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stdio.h>
#include <string.h>
struct f80{uint64_t sig;uint16_t exp;}__attribute__((packed));
static const struct f80 values[]={
 {0,0},{0x8000000000000000ull,0x3fff},{0xc000000000000000ull,0x4000},
 {0xffffffffffffffffull,0x7ffe},{0x8000000000000000ull,1},{0xc000000000000000ull,0x7fff},{0xaaaaaaaaaaaaaaabull,0x3ffd},
 {0xc000000000001234ull,0x7fff},{0xc000000000005678ull,0xffff},
 {0x8000000000004321ull,0x7fff},{1,0},{0x4000000000000000ull,1},{0xe000000000000000ull,0x3fff},{0xe000000000000000ull,0xbfff},{0xfffffffffffffffeull,0x3f80},
 {0xffffffff80000000ull,0x401d},{0xde0b6b3a76400000ull,0x403a},{0xde0b6b3a76400000ull,0xc03a},
 {0xde0b6b3a763ffff0ull,0x403a},{0xde0b6b3a763ffff0ull,0xc03a},{0x8000000000000000ull,0x400e},{0x8000000000000000ull,0x400f}};
static unsigned char fx[512]__attribute__((aligned(16)));
static uint16_t cw;
static uint32_t dest;
static unsigned char bcd[10];
#define OP(name,code) static void name(unsigned a,unsigned b){__asm__ volatile("fninit; fldcw %3; fldt %1; fldt %2; " code "; fxsave %0; fninit" : "=m"(fx) : "m"(values[a]),"m"(values[b]),"m"(cw),"m"(dest),"m"(bcd) : "st","st(1)","memory");}
OP(divide,"fdiv %%st(1),%%st")
OP(add,"fadd %%st(1),%%st")
OP(subtract,"fsub %%st(1),%%st")
OP(multiply,"fmul %%st(1),%%st")
OP(store,"fstps %4")
OP(scale,"fscale") OP(store_bcd,"fbstp %5")
OP(integer32,"fistpl %4") OP(integer16,"fistps %4") OP(round_integer,"frndint")
OP(const_l2t,"fldl2t") OP(const_l2e,"fldl2e") OP(const_pi,"fldpi") OP(const_lg2,"fldlg2") OP(const_ln2,"fldln2")
static const float twice=2.0f, half=0.5f;
static void multiply_mem(unsigned a,unsigned b){(void)b;__asm__ volatile("fninit; fldcw %3; fldt %1; fmuls %2; fxsave %0; fninit" : "=m"(fx) : "m"(values[a]),"m"(twice),"m"(cw) : "st","memory");}
static void underflow_mem(unsigned a,unsigned b){(void)b;__asm__ volatile("fninit; fldcw %3; fldt %1; fmuls %2; fxsave %0; fninit" : "=m"(fx) : "m"(values[a]),"m"(half),"m"(cw) : "st","memory");}
static void stack_empty(unsigned a,unsigned b){(void)a;(void)b;__asm__ volatile("fninit; fldz; fldz; fldz; fldz; fldz; fldz; fldz; fldz; fninit; fldcw %1; fadd %%st(1),%%st; fxsave %0; fninit" : "=m"(fx) : "m"(cw) : "st","memory");}
static void stack_full(unsigned a,unsigned b){(void)a;(void)b;__asm__ volatile("fninit; fldcw %1; fld1; fld1; fld1; fld1; fld1; fld1; fld1; fld1; fld1; fxsave %0; fninit" : "=m"(fx) : "m"(cw) : "st","memory");}

static const uint32_t snan32=0x7f800001,denorm32=1;
#define LOAD32(name,source) static void name(unsigned a,unsigned b){(void)a;(void)b;__asm__ volatile("fninit; fldz; fldz; fldz; fldz; fldz; fldz; fldz; fldz; fninit; fldcw %2; flds %1; fxsave %0; fninit" : "=m"(fx) : "m"(source),"m"(cw) : "st","memory");}
LOAD32(load_snan32,snan32) LOAD32(load_denorm32,denorm32)

static const uint64_t snan64=UINT64_C(0x7ff0000000000001),denorm64=1;
#define LOAD64(name,source) static void name(unsigned a,unsigned b){(void)a;(void)b;__asm__ volatile("fninit; fldz; fldz; fldz; fldz; fldz; fldz; fldz; fldz; fninit; fldcw %2; fldl %1; fxsave %0; fninit" : "=m"(fx) : "m"(source),"m"(cw) : "st","memory");}
LOAD64(load_snan64,snan64) LOAD64(load_denorm64,denorm64)
static void load_snan_reg(unsigned a,unsigned b){(void)a;(void)b;__asm__ volatile("fninit; fldcw %2; fldt %1; fld %%st; fxsave %0; fninit" : "=m"(fx) : "m"(values[9]),"m"(cw) : "st","st(1)","memory");}

static void memory_denorm32(unsigned a,unsigned b){(void)b;__asm__ volatile("fninit; fldcw %3; fldt %1; fadds %2; fxsave %0; fninit" : "=m"(fx) : "m"(values[a]),"m"(denorm32),"m"(cw) : "st","memory");}

// AMD CPUs save FOP, FIP and FDP as 0 while no unmasked exception is pending,
// Intel CPUs and kwemu as they are. With an argument ("amd", x64-test.mjs on
// an AMD host) they are left out.
int main(int argc,char **argv){
 (void)argv;
 const struct{const char*name;void(*fn)(unsigned,unsigned);unsigned a,b,mask;}cases[]={
 {"invalid",divide,0,0,1},{"divzero",divide,0,1,4},{"overflow",multiply,3,3,8},
 {"underflow",multiply,4,4,16},{"precision",divide,2,1,32},{"store",store,0,6,32},{"overflow-mem",multiply_mem,3,0,8},{"underflow-mem",underflow_mem,4,0,16},
 {"add-zero",add,0,6,32},{"qnan-sub",subtract,7,1,1},{"qnan-order1",add,7,8,1},
 {"qnan-order2",add,8,7,1},{"snan-qnan",add,9,7,1},{"qnan-snan",add,7,9,1},
 {"denormal",add,10,1,2},{"unsupported",add,11,1,1},{"empty-stack",stack_empty,0,0,1},{"full-stack",stack_full,0,0,1},{"load-snan32",load_snan32,0,0,1},{"load-denorm32",load_denorm32,0,0,2},{"load-snan64",load_snan64,0,0,1},{"load-denorm64",load_denorm64,0,0,2},{"load-snan-reg",load_snan_reg,0,0,1},{"memory-denorm32",memory_denorm32,1,0,2},{"memory-denorm32-qnan",memory_denorm32,7,0,2},
 {"integer32",integer32,0,12,32},{"integer32-neg",integer32,0,13,32},{"integer16",integer16,0,12,32},
 {"integer-invalid",integer32,0,11,1},{"round-integer",round_integer,0,12,32},{"round-integer-neg",round_integer,0,13,32},
 {"store-overflow",store,0,3,8},{"store-underflow",store,0,4,16},{"store-unsupported",store,0,11,1},{"store-border",store,0,14,16},
 {"const-l2t",const_l2t,0,0,32},{"const-l2e",const_l2e,0,0,32},{"const-pi",const_pi,0,0,32},
 {"const-lg2",const_lg2,0,0,32},{"const-ln2",const_ln2,0,0,32},
 {"integer-border",integer32,0,15,1},{"scale-huge",scale,16,1,8},{"scale-huge-neg",scale,17,1,16},
 {"scale-32768",scale,20,1,8},{"scale-65536",scale,21,1,8},{"scale-overflow",scale,1,3,8},{"scale-normal",scale,1,6,32},{"scale-underflow",scale,13,4,16},
 {"bcd-pos",store_bcd,0,12,32},{"bcd-neg",store_bcd,0,13,32},{"bcd-overflow",store_bcd,0,16,1},
 {"bcd-max",store_bcd,0,18,1},{"bcd-min",store_bcd,0,19,1}};
 for(unsigned precision=0;precision<3;precision++)for(unsigned rounding=0;rounding<4;rounding++)
 for(unsigned i=0;i<sizeof(cases)/sizeof(cases[0]);i++)for(unsigned u=0;u<2;u++){
  const unsigned pc[3]={0,2,3};
  cw=(0x7f | (pc[precision]<<8) | (rounding<<10)) & ~(u?cases[i].mask:0);dest=0x12345678;memset(bcd,0xaa,10);memset(fx,0,512);cases[i].fn(cases[i].a,cases[i].b);
  uint16_t sw;memcpy(&sw,fx+2,2);struct f80 st;memcpy(&st,fx+32,10);
  printf("pc=%u rc=%u %s unmask=%u sw=%04x tags=%02x st=%04x:%016llx mem=%08x",pc[precision],rounding,cases[i].name,u,sw,fx[4],st.exp,(unsigned long long)st.sig,dest);
  if(cases[i].fn==store_bcd){printf(" bcd=");for(unsigned j=0;j<10;j++)printf("%02x",(sw&1)&&u==0&&j<7?0:bcd[j]);}
  puts("");
 }
 uint64_t hash=UINT64_C(0xcbf29ce484222325);
 for(unsigned value=0;value<65536;value++) {
  uint16_t input=value,output;
  __asm__ volatile("fninit; fldcw %1; fnstcw %0; fninit" : "=m"(output) : "m"(input) : "memory");
  hash=(hash^output)*UINT64_C(0x100000001b3);
 }
 printf("x87-control: 65536 words digest=%016llx\n",(unsigned long long)hash);
 uint32_t env[7]={0x37f,0x2a00,0xfff0,0x12345678,0x04560023,0x34567890,0x2b};
 __asm__ volatile("fninit; fldenv %1; fxsave %0; fninit" : "=m"(fx) : "m"(env) : "memory");
 if(argc>1)memset(fx+6,0,18);
 printf("env32 cw=%04x sw=%04x tag=%02x fop=%04x ip=%08x dp=%08x\n",*(uint16_t*)fx,*(uint16_t*)(fx+2),fx[4],*(uint16_t*)(fx+6),*(uint32_t*)(fx+8),*(uint32_t*)(fx+16));
 uint16_t e16[7]={0x37f,0x2a00,0xfff0,0x5678,0x23,0x7890,0x2b};
 __asm__ volatile("fninit; .byte 0x66; fldenv %1; fxsave %0; fninit" : "=m"(fx) : "m"(e16) : "memory");
 if(argc>1)memset(fx+6,0,18);
 printf("env16 cw=%04x sw=%04x tag=%02x fop=%04x ip=%08x dp=%08x\n",*(uint16_t*)fx,*(uint16_t*)(fx+2),fx[4],*(uint16_t*)(fx+6),*(uint32_t*)(fx+8),*(uint32_t*)(fx+16));
 uint16_t mask=0x37e,sw,word;
 __asm__ volatile("fninit; fldz; fldz; fdiv %%st(1),%%st; fldcw %2; fnstsw %0; fnstcw %1; fninit" : "=m"(sw),"=m"(word) : "m"(mask) : "st","st(1)","memory");
 printf("unmask-pending sw=%04x cw=%04x\n",sw,word);
 __asm__ volatile("fninit; fldcw %3; fldz; fldz; fdiv %%st(1),%%st; fnstenv %2; fnstsw %0; fnstcw %1; fninit" : "=m"(sw),"=m"(word),"=m"(env) : "m"(mask) : "st","st(1)","memory");
 printf("mask-pending sw=%04x cw=%04x saved=%04x/%04x\n",sw,word,*(uint16_t*)env,*(uint16_t*)((unsigned char*)env+4));
}
