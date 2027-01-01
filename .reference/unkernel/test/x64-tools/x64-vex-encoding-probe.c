// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#define _GNU_SOURCE
#include <stdint.h>
#include <stdio.h>
#include <signal.h>
#include <setjmp.h>
#include <sys/mman.h>
#include <string.h>
static sigjmp_buf jump;
static volatile int caught;
static unsigned char data[4096] __attribute__((aligned(64)));
static void handler(int sig){caught=sig;siglongjmp(jump,1);}
#define SAT_FORMS(name,op) \
 {#name,1,op,1,0},{#name "_PP0",1,op,0,0}, \
 {#name "_PP2",1,op,2,0},{#name "_PP3",1,op,3,0}
int main(void){
 struct sigaction sa={.sa_handler=handler};sigemptyset(&sa.sa_mask);sigaction(SIGILL,&sa,0);sigaction(SIGSEGV,&sa,0);sigaction(SIGBUS,&sa,0);sigaction(SIGFPE,&sa,0);
 unsigned char *code=mmap(0,4096,PROT_READ|PROT_WRITE|PROT_EXEC,MAP_PRIVATE|MAP_ANONYMOUS,-1,0);if(code==MAP_FAILED)return 2;
 const struct{const char *name;unsigned map,op,pp,imm;} rows[]={
 {"MOVUPS",1,0x10,0,0},{"MOVUPS_STORE",1,0x11,0,0},{"MOVUPD",1,0x10,1,0},{"MOVAPS",1,0x28,0,0},{"MOVAPD",1,0x28,1,0},
 {"MOVDQA",1,0x6f,1,0},{"MOVDQU",1,0x6f,2,0},{"MOVD",1,0x6e,1,0},{"MOVD_STORE",1,0x7e,1,0},{"MOVQ",1,0x7e,2,0},
 {"PSHUFD",1,0x70,1,1},{"PSHUFHW",1,0x70,2,1},{"PSHUFLW",1,0x70,3,1},{"PMOVMSKB",1,0xd7,1,0},
 {"CVTPS2PD",1,0x5a,0,0},{"CVTPD2PS",1,0x5a,1,0},{"CVTDQ2PD",1,0xe6,2,0},{"CVTPD2DQ",1,0xe6,3,0},
 {"BROADCASTSS",2,0x18,1,0},{"BROADCASTSD",2,0x19,1,0},{"BROADCASTF128",2,0x1a,1,0},
 {"PBROADCASTD",2,0x58,1,0},{"PBROADCASTQ",2,0x59,1,0},{"BROADCASTI128",2,0x5a,1,0},
 {"EXTRACTPS",3,0x17,1,1},{"PEXTRB",3,0x14,1,1},{"PEXTRW",3,0x15,1,1},{"PEXTRD",3,0x16,1,1},
 {"CVTPH2PS",2,0x13,1,0},{"CVTPS2PH",3,0x1d,1,1},
 {"PMOVSXBW",2,0x20,1,0},{"PMOVZXBW",2,0x30,1,0},{"AESIMC",2,0xdb,1,0},{"AESKEYGENASSIST",3,0xdf,1,1},
 {"MOVSS",1,0x10,2,0},{"MOVSD",1,0x10,3,0},{"MOVSS_STORE",1,0x11,2,0},{"MOVSD_STORE",1,0x11,3,0},
 {"ANDN",2,0xf2,0,0},{"BZHI",2,0xf5,0,0},{"PEXT",2,0xf5,2,0},{"PDEP",2,0xf5,3,0},
 {"BEXTR",2,0xf7,0,0},{"SHLX",2,0xf7,1,0},{"SARX",2,0xf7,2,0},{"SHRX",2,0xf7,3,0},{"RORX",3,0xf0,3,1},
 {"MOVMSKPS",1,0x50,0,0},{"MOVMSKPD",1,0x50,1,0},{"SQRTPS",1,0x51,0,0},{"SQRTPD",1,0x51,1,0},
 {"RSQRTPS",1,0x52,0,0},{"RCPPS",1,0x53,0,0},{"MOVDDUP",1,0x12,3,0},{"MOVSLDUP",1,0x12,2,0},{"MOVSHDUP",1,0x16,2,0},
 {"MOVLPS",1,0x12,0,0},{"MOVLPD",1,0x12,1,0},{"MOVHPS",1,0x16,0,0},{"MOVHPD",1,0x16,1,0},
 {"MOVLPS_STORE",1,0x13,0,0},{"MOVLPD_STORE",1,0x13,1,0},{"MOVHPS_STORE",1,0x17,0,0},{"MOVHPD_STORE",1,0x17,1,0},
 {"CVTSS2SI",1,0x2d,2,0},{"CVTSD2SI",1,0x2d,3,0},{"CVTTSS2SI",1,0x2c,2,0},{"CVTTSD2SI",1,0x2c,3,0},
 {"MOVNTPS",1,0x2b,0,0},{"MOVNTPD",1,0x2b,1,0},{"CVTDQ2PS",1,0x5b,0,0},{"CVTPS2DQ",1,0x5b,1,0},{"CVTTPS2DQ",1,0x5b,2,0},
 {"ROUNDPS",3,0x08,1,1},{"ROUNDPD",3,0x09,1,1},
 {"PCMPESTRM",3,0x60,1,1},{"PCMPESTRI",3,0x61,1,1},{"PCMPISTRM",3,0x62,1,1},{"PCMPISTRI",3,0x63,1,1},
 {"PTEST",2,0x17,1,0},{"MOVNTDQA",2,0x2a,1,0},{"BLENDVPS",3,0x4a,1,1},{"BLENDVPD",3,0x4b,1,1},{"PBLENDVB",3,0x4c,1,1},
 {"PERM2F128",3,0x06,1,1},{"INSERTF128",3,0x18,1,1},{"EXTRACTF128",3,0x19,1,1},
 {"INSERTI128",3,0x38,1,1},{"EXTRACTI128",3,0x39,1,1},{"PERMD",2,0x36,1,0},{"PERMPS",2,0x16,1,0},
 {"PERMQ",3,0x00,1,1},{"PERMPD",3,0x01,1,1},{"PEXTRW_OLD",1,0xc5,1,1},{"MOVQ_STORE",1,0xd6,1,0},
 {"PINSRB",3,0x20,1,1},{"INSERTPS",3,0x21,1,1},{"PINSRD",3,0x22,1,1},{"PSRLW",1,0x71,1,1},
 {"PMULUDQ",1,0xf4,1,0},{"PMADDWD",1,0xf5,1,0},
 {"PMULUDQ_PP0",1,0xf4,0,0},{"PMULUDQ_PP2",1,0xf4,2,0},{"PMULUDQ_PP3",1,0xf4,3,0},
 {"PMADDWD_PP0",1,0xf5,0,0},{"PMADDWD_PP2",1,0xf5,2,0},{"PMADDWD_PP3",1,0xf5,3,0},
 SAT_FORMS(PSUBUSB,0xd8),SAT_FORMS(PSUBUSW,0xd9),
 SAT_FORMS(PADDUSB,0xdc),SAT_FORMS(PADDUSW,0xdd),
 SAT_FORMS(PSUBSB,0xe8),SAT_FORMS(PSUBSW,0xe9),
 SAT_FORMS(PADDSB,0xec),SAT_FORMS(PADDSW,0xed)
 };
 for(unsigned i=0;i<sizeof(rows)/sizeof(rows[0]);i++)for(unsigned v=0;v<16;v++)for(unsigned l=0;l<2;l++)for(unsigned w=0;w<2;w++)for(unsigned memory=0;memory<2;memory++)for(unsigned b=0;b<2;b++){
  unsigned vvvv=v;code[0]=0xc4;code[1]=(0xe0|rows[i].map)^(b<<5);code[2]=(w<<7)|((15-vvvv)<<3)|(l<<2)|rows[i].pp;code[3]=rows[i].op;code[4]=memory?0:0xc0;
  if(rows[i].op==0x71)code[4]|=0x10;
  unsigned len=5;if(rows[i].imm)code[len++]=0;code[len]=0xc3;caught=0;
#ifdef __x86_64__
  const unsigned mode=64;
  if(!sigsetjmp(jump,1))__asm__ volatile("call *%0" : : "r"(code),"a"(data) : "rcx","rdx","rsi","rdi","r8","r9","r10","r11","xmm0","xmm1","xmm7","memory","cc");
#else
  const unsigned mode=32;
  if(!sigsetjmp(jump,1))__asm__ volatile("call *%0" : : "r"(code),"a"(data) : "ecx","edx","esi","edi","xmm0","xmm1","xmm7","memory","cc");
#endif
  /* Invalid packed-integer prefixes must raise UD before an unmapped
   * operand can raise PF. The register/mapped forms above remain in TSV. */
  const unsigned op=rows[i].op;
  if(rows[i].map==1 && (op==0xf4 || op==0xf5 || op==0xd8 || op==0xd9 || op==0xdc || op==0xdd || op==0xe8 || op==0xe9 || op==0xec || op==0xed) && rows[i].pp!=1 && memory){
   if(caught!=SIGILL)return 3;
   caught=0;
#ifdef __x86_64__
   if(!sigsetjmp(jump,1))__asm__ volatile("xor %%r8d,%%r8d; call *%0" : : "r"(code),"a"((uintptr_t)0) : "rcx","rdx","rsi","rdi","r8","r9","r10","r11","xmm0","xmm1","xmm7","memory","cc");
#else
   if(!sigsetjmp(jump,1))__asm__ volatile("call *%0" : : "r"(code),"a"((uintptr_t)0) : "ecx","edx","esi","edi","xmm0","xmm1","xmm7","memory","cc");
#endif
   if(caught!=SIGILL)return 4;
  }
  printf("%u\t%u\t",mode,len);for(unsigned j=0;j<len;j++)printf("%02x",code[j]);printf("\t%s%s\t%s\tAVX\t-\t%u\t0\t%d\n",caught==SIGILL?"UD_":"VALID_",rows[i].name,memory?"mem":"reg",mode,caught);
 }
}
