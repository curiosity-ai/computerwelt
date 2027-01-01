/* SPDX-License-Identifier: GPL-2.0-or-later */
/*
 * Contract between the wasm Linux kernel (arch side) and the guest CPU
 * emulator ("kwemu", Zig, src/a64 on top of the MMU in src/emu). The
 * emulator is a freestanding library with no allocator and no global
 * mutable state: everything lives in the kernel-owned struct kw_cpu, and
 * guest registers in a kernel-owned struct kw_regs (normally inside the
 * task's pt_regs).
 *
 * Guest ISAs: AArch64 (struct kw_regs, kw_run and the functions without
 * an x64 in their name) and, in a build with the x86 front end (src/x64),
 * x86-64 and i386 (struct kw_x64_regs, kw_x64_run; "x86 user mode",
 * below). One struct kw_cpu runs either: the kernel picks the entry point
 * per task, and blocks of the two ISAs never share a cache entry.
 *
 * AArch64: A64 instruction set, ARMv8.0-A user mode (EL0),
 * little-endian, with FP and AdvSIMD. No SVE, pointer authentication or
 * MTE; the PAC and BTI encodings in the hint space run as NOPs. The crypto
 * extensions, LSE atomics, SHA-512, SHA-3, JSCVT, the dot product, the
 * RCpc loads and stores with an immediate offset, half-precision
 * arithmetic and the flag manipulation instructions are optional features (KW_ISA_*, below), enabled only when
 * this build implements them.
 * .agents/a64.md lists which instructions are implemented; every other
 * encoding raises KW_EV_ILLEGAL.
 *
 * Memory model: kernel and emulator share one wasm64 linear memory. A
 * "physical address" is a linear-memory address minus cpu->phys_base.
 * The emulator walks the kernel's user page tables itself, like hardware:
 * the kernel writes PTEs and calls the flush hooks below.
 *
 * Page-table format (the RISC-V Sv48 layout, independent of the guest ISA:
 * 4 KiB pages, 4 levels, 512 entries per level, 8-byte little-endian PTEs;
 * user virtual addresses below 2^48, all four levels' index bits, with no
 * sign-extended upper half):
 *   bit 0 V, 1 R, 2 W, 3 X, 4 U, 5 G, 6 A, 7 D, bits 8-9 software,
 *   bits 10..53 PPN (physical address >> 12).
 * A valid PTE with R=W=X=0 points to the next level. Leaves are only
 * honoured at the last level (no huge pages). User access needs U=1.
 * The emulator never writes PTEs: an access with A=0, or a store with
 * D=0, raises KW_EV_FAULT so the kernel can set the bits.
 *
 * Decoded-code cache: kw_run decodes guest code into blocks of up
 * to 64 instructions inside one page (src/a64/tier.zig) and keeps them in
 * struct kw_cpu, keyed by virtual pc and trusted only under the exec-TLB
 * fill they were checked against. Every flush below (kw_flush_tlb_range()
 * of a page that maps the code, kw_flush_tlb_all(), kw_set_pgd()) makes
 * each block be checked again (same physical page, same instruction
 * words) before it runs; kw_set_isa() and kw_host_reset() drop them all.
 * So:
 *  - Stores by this CPU's guest code into decoded code are tracked exactly
 *    and take effect at the next instruction (self-modifying code needs no
 *    flush), including stores through another virtual alias of the page.
 *  - Code the kernel writes (or another CPU's guest writes) is seen after
 *    a flush of a page that maps it on this CPU, or after IC IVAU of the
 *    line by any guest on any CPU (+ ISB), as on hardware with
 *    CTR_EL0.DIC = IDC = 0. A kernel that rewrites code in place must
 *    therefore flush the page (it already must when it changes a mapping).
 *    x86 code needs no flush or invalidation from its guest: see
 *    kw_x64_code_written() and kw_x64_sync() (x86 user mode, below).
 *  - Several CPUs: IC IVAU on one CPU is seen by every other CPU at its
 *    next decoded-block boundary (at most 64 instructions later) or kw_run
 *    entry, through a code epoch in kwemu's static data; no kernel action
 *    is needed.
 * Decoded blocks hold no state the kernel must save: a task's registers
 * are in struct kw_regs whenever kw_run returns.
 *
 * Several CPUs: an SMP kernel gives each CPU its own struct
 * kw_cpu, used only by that CPU's thread, on one shared memory. kwemu
 * built with wasm atomics (zig build -Dkwemu-atomics) makes barriers (DMB,
 * DSB) full barriers, exclusives and LSE atomics atomic, and IC IVAU
 * visible to every CPU (above); without atomics everything assumes one CPU.
 *
 * jit_busy / flush_all: the window in which a CPU compiles JIT code and
 * another CPU may skip waiting for its TLB flush. kwemu sets jit_busy while
 * it compiles (with the JIT built in), a window in which it reads no guest
 * memory or page table; a CPU that finds it set may set flush_all instead
 * of waiting for this CPU's TLB flush, and kwemu then flushes its whole TLB
 * when the compile ends, before it runs guest code again.
 */
#ifndef KW_EMU_H
#define KW_EMU_H

#ifdef __KERNEL__
#include <linux/types.h>
#else
#include <stdint.h>
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define KW_ABI_VERSION 10

/*
 * A64 register state of one task. Fixed layout (offsets in bytes): x[0..30]
 * at 0, sp 248, pc 256, nzcv 264, fpcr 268, fpsr 272, tpidr_el0 280, and
 * the 32 128-bit V registers at 288 (16-byte aligned; each is two
 * little-endian 64-bit halves, low half first, i.e. the memory image of a
 * little-endian __uint128_t). Register number 31 is SP or XZR depending on
 * the instruction, as in the architecture; there is no x[31].
 */
struct kw_regs {
	uint64_t x[31];
	uint64_t sp;       /* SP_EL0 */
	uint64_t pc;
	uint32_t nzcv;     /* PSTATE.{N,Z,C,V} in bits 31..28 (as MRS NZCV
			      reads them); the other bits are zero */
	uint32_t fpcr;     /* FPCR as MSR/MRS see it */
	uint32_t fpsr;     /* FPSR (cumulative exception flags, QC) */
	uint32_t _pad;
	uint64_t tpidr_el0;
	uint64_t v[32][2] __attribute__((aligned(16)));
} __attribute__((aligned(16)));

enum kw_event_kind {
	KW_EV_BUDGET = 0,      /* instruction budget used up (timer tick point) */
	KW_EV_SYSCALL = 1,     /* SVC #imm (any imm); pc already past it; the
				  number is in x8, the arguments in x0..x5 */
	KW_EV_FAULT = 2,       /* page fault; pc at the faulting instruction */
	KW_EV_ILLEGAL = 3,     /* unallocated or unimplemented encoding, UDF,
				  HLT, HVC, SMC, a system register EL0 may not
				  access; pc at it, ev.insn = the raw word */
	KW_EV_BREAKPOINT = 4,  /* BRK #imm; pc at it, ev.insn = the raw word */
	KW_EV_MISALIGNED = 5,  /* pc not 4-byte aligned (ev.addr = pc), an
				  exclusive or acquire/release access that is
				  not naturally aligned (ev.addr = the
				  address), or a load or store with SP as its
				  base while SP is not 16-byte aligned
				  (ev.addr = SP); pc at the instruction */
	KW_EV_INTERRUPT = 6,   /* *cpu->irq_pending became non-zero */
	KW_EV_FPE = 7,         /* x86 only: #DE, #MF or #XM (KW_FPE_*) */
	KW_EV_GPF = 8,         /* x86 only: #GP and the other protection
				  exceptions (x86 user mode, below) */
	KW_EV_ENTROPY = 9,     /* x86 only: RDRAND/RDSEED wants a random u64
				  (kw_x64_complete_entropy) */
};

enum kw_access {
	KW_ACCESS_READ = 0,
	KW_ACCESS_WRITE = 1,
	KW_ACCESS_EXEC = 2,
};

struct kw_event {
	uint32_t kind;    /* enum kw_event_kind */
	uint32_t access;  /* FAULT: enum kw_access; MISALIGNED: 1 if it is
			     SP that is misaligned, else 0 */
	uint64_t addr;    /* faulting guest virtual address (FAULT: any byte of
			     the faulting page; MISALIGNED: the address;
			     ILLEGAL/BREAKPOINT: the pc) */
	uint64_t insn;    /* raw instruction, for KW_EV_ILLEGAL and
			     KW_EV_BREAKPOINT */
};

/*
 * Bytes the kernel reserves for a struct kw_cpu (8-byte aligned): TLBs, the
 * decoded-block cache and its op arena, JIT bookkeeping. The kernel chooses
 * the size, a multiple of 1 MiB from KW_CPU_SIZE (the smallest) to
 * KW_CPU_SIZE_MAX: what is beyond KW_CPU_SIZE goes to the caches of
 * decoded and compiled code (the block table, the op arena and the JIT's
 * slots); the TLBs keep their size.
 */
#define KW_CPU_SIZE (9 * 1024 * 1024)
#define KW_CPU_SIZE_MAX (24 * 1024 * 1024)

/*
 * Only the leading fields are public. The rest of the bytes (TLBs,
 * exclusive monitor, caches) belong to the emulator.
 */
struct kw_cpu {
	uint64_t phys_base;            /* linear address of physical address 0 */
	uint64_t pgd;                  /* physical address of the root table */
	const volatile uint32_t *irq_pending; /* polled at least every 64
						 instructions; may be NULL */
	uint64_t budget;               /* instructions kw_run may execute */
	uint64_t icount;               /* total instructions executed (stats) */
	struct kw_event ev;            /* details of the last event */
	/* see "jit_busy / flush_all" above */
	uint32_t jit_busy;             /* written by kwemu only */
	uint32_t flush_all;            /* set by other CPUs, cleared by kwemu */
	uint64_t cache_size;           /* the size the caches have now:
					  KW_CPU_SIZE while they can grow,
					  then kw_cpu_init's */
	/* see "Lending the reserve" below */
	uint32_t cache_hold;           /* written by the caller only */
	uint32_t cache_ask;            /* set by kwemu, cleared by the caller */
};

/*
 * Initialise the block of `size` bytes (see KW_CPU_SIZE). The caches of
 * decoded and compiled code start with what KW_CPU_SIZE bytes hold and
 * take all of it, once, when the guest keeps compiling code they have just
 * dropped. Until then kwemu writes only the first KW_CPU_SIZE bytes and
 * the last 64 KiB; it takes all at once if that holds no more compiled
 * code (see cache_size).
 *
 * Lending the reserve: a caller may use the bytes kwemu does not write yet
 * for something else. It sets cache_hold after kw_cpu_init, while
 * cache_size is KW_CPU_SIZE; kwemu then sets cache_ask instead of taking
 * the rest, at every compile that would. The caller frees the bytes (their
 * content does not matter), clears cache_hold with a release store, from
 * any CPU (kwemu reads it with acquire, so nothing the caller did with the
 * bytes comes after kwemu's writes), and the next such compile takes them.
 * If it cannot, the caches stay as they are.
 */
void kw_cpu_init(struct kw_cpu *cpu, uint64_t size);

/*
 * Run guest code from regs until an event. Returns enum kw_event_kind and
 * fills cpu->ev. Never blocks, never re-enters the kernel.
 * cpu->budget is decremented per retired instruction (SVC retires;
 * faulting/illegal instructions do not) and cpu->icount advanced by the
 * same amount; KW_EV_BUDGET when it reaches exactly 0 (returns at once if
 * 0 on entry). *irq_pending is checked on entry and at the end of every
 * decoded block, which is at least every 64 instructions and at every
 * taken branch out of a block (a branch the decoder followed
 * inside a page is not a check point). Every event leaves regs (incl. pc)
 * exactly at an instruction boundary. Data accesses may be unaligned
 * (SCTLR_EL1.A = 0), but SP must be 16-byte aligned where it is the base
 * of a load or store (SCTLR_EL1.SA0 = 1; PRFM is exempt), or
 * KW_EV_MISALIGNED is raised and nothing accessed. Entry is an exception
 * return: like BR, BLR and RET it reads the top byte of regs->pc as zero
 * when bit 55 is clear (TCR_EL1.TBI0 = 1, TBI1 = 0), so regs->pc is never
 * tagged while guest code runs. Data addresses keep their top byte.
 */
uint32_t kw_run(struct kw_cpu *cpu, struct kw_regs *regs);

/* Switch address space: sets cpu->pgd, drops the TLB and the exclusive monitor. */
void kw_set_pgd(struct kw_cpu *cpu, uint64_t pgd);

void kw_flush_tlb_all(struct kw_cpu *cpu);
void kw_flush_tlb_range(struct kw_cpu *cpu, uint64_t start, uint64_t end);

/*
 * Clear the exclusive monitor (LDXR/STXR; call on every context switch /
 * trap return, as exception entry and return clear it on hardware).
 */
void kw_clear_reservation(struct kw_cpu *cpu);

uint32_t kw_abi_version(void);

/*
 * Optional ISA features beyond ARMv8.0-A with FP and AdvSIMD, one bit each
 * (they map to the AT_HWCAP bits the kernel reports). Bits 13..63 are
 * reserved. An instruction of a feature that is not implemented, or not
 * enabled, raises KW_EV_ILLEGAL like any other unknown encoding.
 * kw_isa_supported() says which ones this build implements.
 */
#define KW_ISA_AES	(1ULL << 0)	/* AESE, AESD, AESMC, AESIMC (HWCAP_AES) */
#define KW_ISA_PMULL	(1ULL << 1)	/* PMULL/PMULL2 with 64-bit elements (HWCAP_PMULL) */
#define KW_ISA_SHA1	(1ULL << 2)	/* SHA1C, SHA1P, SHA1M, SHA1H, SHA1SU0/1 (HWCAP_SHA1) */
#define KW_ISA_SHA2	(1ULL << 3)	/* SHA256H, SHA256H2, SHA256SU0/1 (HWCAP_SHA2) */
#define KW_ISA_CRC32	(1ULL << 4)	/* CRC32B/H/W/X, CRC32CB/H/W/X (HWCAP_CRC32) */
#define KW_ISA_LSE	(1ULL << 5)	/* LSE atomics: CAS, CASP, SWP, LDADD, LDCLR,
					   LDEOR, LDSET, LD{S,U}{MAX,MIN} (HWCAP_ATOMICS) */
#define KW_ISA_SHA512	(1ULL << 6)	/* SHA512H, SHA512H2, SHA512SU0/1 (HWCAP_SHA512);
					   needs KW_ISA_SHA2: kw_set_isa drops it without */
#define KW_ISA_SHA3	(1ULL << 7)	/* EOR3, BCAX, RAX1, XAR (HWCAP_SHA3) */
#define KW_ISA_JSCVT	(1ULL << 8)	/* FJCVTZS (HWCAP_JSCVT) */
#define KW_ISA_DOTPROD	(1ULL << 9)	/* SDOT, UDOT, vector and by element (HWCAP_ASIMDDP) */
#define KW_ISA_LRCPC	(1ULL << 10)	/* LDAPUR*, STLUR* (FEAT_LRCPC2; HWCAP_LRCPC and
					   HWCAP_ILRCPC). LDAPR (FEAT_LRCPC) runs without it */
#define KW_ISA_FP16	(1ULL << 11)	/* half-precision FP and AdvSIMD arithmetic, FPCR.FZ16
					   (HWCAP_FPHP, HWCAP_ASIMDHP) */
#define KW_ISA_FLAGM	(1ULL << 12)	/* CFINV, RMIF, SETF8, SETF16 (HWCAP_FLAGM) */

/* The KW_ISA_* features this kwemu build implements. */
uint64_t kw_isa_supported(void);

/*
 * Enable the features in `isa` that are implemented (isa &
 * kw_isa_supported()) and disable all others; returns the enabled set.
 * kw_cpu_init enables every implemented feature. Call it once at boot,
 * after kw_cpu_init and before the first kw_run. The kernel advertises
 * exactly the returned set to user space (AT_HWCAP).
 */
uint64_t kw_set_isa(struct kw_cpu *cpu, uint64_t isa);

/*
 * The host changed under a live struct kw_cpu: the kernel's memory was
 * restored into a new module instance (a snapshot). Drop everything that
 * belongs to the old instance (compiled code, if a JIT is built in) and
 * all decoded code. Call it before the first kw_run on the new instance.
 */
void kw_host_reset(struct kw_cpu *cpu);

/*
 * x86 user mode (x86-64 and i386 user mode on the same struct kw_cpu, the
 * same page tables and the same block cache; src/x64). A kwemu built
 * without it (zig build -Dkwemu-x86=false) has no kw_x64_* function, for a
 * kernel without x86 tasks; a kernel that finds kw_x64_isa_supported() 0
 * runs no x86 task.
 */
struct kw_x64_st {
	uint64_t sig;
	uint16_t exp;
	uint16_t _pad[3];
};

struct kw_x64_regs {
	uint64_t gpr[16];
	uint64_t rip;
	uint64_t rflags;
	uint64_t orig_rax;
	uint64_t fs_base;
	uint64_t gs_base;
	uint16_t cs;
	uint16_t ss;
	uint16_t ds;
	uint16_t es;
	uint16_t fs;
	uint16_t gs;
	uint32_t is_compat;
	uint32_t tls_base[3];
	uint32_t tls_limit[3];
	uint32_t tls_flags[3];
	/* Hidden segment caches: bases ES/CS/SS/DS; limits/rights ES..GS. */
	uint32_t seg_base[4];
	uint32_t seg_limit[6];
	uint32_t seg_attr[6];
	uint32_t mxcsr;
	uint64_t xcr0;
	uint16_t fpu_cw;
	uint16_t fpu_sw;
	uint16_t fpu_tw;
	uint16_t fpu_fop;
	uint64_t fpu_rip;
	uint64_t fpu_rdp;
	struct kw_x64_st st[8];
	uint64_t ymm[16][4] __attribute__((aligned(32)));
	/* MOV/POP SS and LSS inhibit interrupts/debug traps until the next instruction. */
	uint64_t interrupt_shadow;
	uint64_t _debug_pad[3];
} __attribute__((aligned(32)));

/* x86 KW_EV_SYSCALL: ev.insn is how it was entered. */
#define KW_SYSCALL_64       0
#define KW_SYSCALL_INT80    1
#define KW_SYSCALL_SYSENTER 2
#define KW_SYSCALL_COMPAT   3

#define KW_FPE_INTDIV 1
#define KW_FPE_INTOVF 2
#define KW_FPE_FLT    3
/* Floating-point event.insn[31:0] uses Linux FPE_FLT* codes 3 through 8.
 * Bits 39:32 select #MF=16 or #XM=19 (zero keeps the legacy #XM default). */

/* KW_EV_ENTROPY retires RDRAND/RDSEED and advances RIP. Before running the
 * CPU again, obtain a fresh cryptographic random u64 and complete the event.
 * On entropy-source failure pass success=0; the instruction returns CF=0 and
 * a zero destination. The emulator retains no pseudo-random generator state.
 */

/* GPF also carries other protection exceptions: insn[39:32] is the
 * vector (zero means #GP=13), insn[31:0] the error code. Bit 63 marks a
 * retired trap (e.g. INTO); otherwise RIP remains on the faulting instruction.
 * BREAKPOINT is a retired INT1/INT3: RIP points after all prefixes and
 * the instruction; insn is its opcode (F1, CC or CD). */

uint32_t kw_x64_run(struct kw_cpu *cpu, struct kw_x64_regs *regs);
void kw_x64_complete_entropy(struct kw_cpu *cpu, struct kw_x64_regs *regs,
			     uint64_t value, uint32_t success);
/* Load ES=0, CS=1, SS=2, DS=3, FS=4 or GS=5; return 0 or vector/error. */
uint64_t kw_x64_load_segment(struct kw_x64_regs *regs, uint32_t segment, uint32_t selector);

#define KW_X64_ISA_SSE3      (1ULL << 0)
#define KW_X64_ISA_PCLMULQDQ (1ULL << 1)
#define KW_X64_ISA_SSSE3     (1ULL << 2)
#define KW_X64_ISA_FMA       (1ULL << 3)
#define KW_X64_ISA_CX16      (1ULL << 4)
#define KW_X64_ISA_SSE4_1    (1ULL << 5)
#define KW_X64_ISA_SSE4_2    (1ULL << 6)
#define KW_X64_ISA_MOVBE     (1ULL << 7)
#define KW_X64_ISA_POPCNT    (1ULL << 8)
#define KW_X64_ISA_AES       (1ULL << 9)
#define KW_X64_ISA_XSAVE     (1ULL << 10)
#define KW_X64_ISA_AVX       (1ULL << 11)
#define KW_X64_ISA_F16C      (1ULL << 12)
#define KW_X64_ISA_RDRAND    (1ULL << 13)
#define KW_X64_ISA_BMI1      (1ULL << 14)
#define KW_X64_ISA_AVX2      (1ULL << 15)
#define KW_X64_ISA_BMI2      (1ULL << 16)
#define KW_X64_ISA_RDSEED    (1ULL << 17)
#define KW_X64_ISA_SHA       (1ULL << 18)
#define KW_X64_ISA_LZCNT     (1ULL << 19)
#define KW_X64_ISA_LAHF_LM   (1ULL << 20)
#define KW_X64_ISA_XSAVEOPT  (1ULL << 21)
#define KW_X64_ISA_XSAVEC    (1ULL << 22)
#define KW_X64_ISA_FSGSBASE  (1ULL << 23)
#define KW_X64_ISA_IA32      (1ULL << 24)

/* The KW_X64_ISA_* features this build implements (never 0 today),
 * and their enabled set, as kw_isa_supported() and kw_set_isa() for A64. */
uint64_t kw_x64_isa_supported(void);
uint64_t kw_x64_set_isa(struct kw_cpu *cpu, uint64_t isa);

/*
 * IA32_TSC_AUX of this CPU: what RDTSCP returns in ECX (Linux sets it to
 * cpu | node << 12, as its vDSO's getcpu reads it). 0 after kw_cpu_init; set
 * it once per CPU at boot. kw_host_reset keeps it.
 */
void kw_x64_set_tsc_aux(struct kw_cpu *cpu, uint32_t tsc_aux);

/*
 * x86 has no instruction that announces new code (A64: IC IVAU), and on
 * x86 hardware a write by any agent is seen by the next instruction fetch.
 * kwemu tracks its guests' stores (Decoded-code cache, above), but not the
 * kernel's: after the kernel wrote [host, host + len) of linear memory
 * other than through a flush (copy_to_user and the like, a page-cache
 * write, process_vm_writev), kw_x64_code_written() makes x86 code decoded
 * from those bytes be checked against memory again before it runs: on this
 * CPU at once, on the others at their next decoded-block boundary (or
 * compiled poll). Call it after the write. Cheap when the bytes hold no
 * decoded code; harmless for A64 code (which this CPU then checks again
 * too).
 */
void kw_x64_code_written(struct kw_cpu *cpu, uint64_t host, uint64_t len);

/*
 * Several CPUs (atomics build): call after kw_run returns, before the
 * kernel acts on its event, while x86 code may be live on another CPU. A
 * store this CPU's A64 code made into a page with x86 code another CPU
 * decoded, through a write-TLB entry filled before that CPU decoded it
 * (memory shared between an arm64 and an x86 task), is then seen by the x86
 * code (kw_x64_run does this itself on return). One load while no x86 code
 * is valid anywhere; nothing in a build without atomics.
 */
void kw_x64_sync(struct kw_cpu *cpu);

/*
 * Optional JIT tier (-Dkwemu-jit; not part of the ABI version): hot decoded
 * blocks are compiled to wasm (src/a64/jit on the ISA-neutral core in
 * src/emu/jitcore.zig). A library built with it imports these from wasm
 * module "unkernel" (see src/emu/jitcore.zig for their contract):
 *   uint32_t kw_host_jit_caps(void);
 *   int32_t kw_host_jit_compile(const uint8_t *module, size_t len, uint32_t slot,
 *                               uint32_t flags);
 *   void kw_host_jit_free(uint32_t slot);
 */

#ifdef __cplusplus
}
#endif

#endif /* KW_EMU_H */
