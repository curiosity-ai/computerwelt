/* SPDX-License-Identifier: MIT */
/* Copyright (C) 2026 Pooya Parsa <pooya@pi0.io> */
/*
 * The Linux module of unkernel's WASI programs (import module
 * "linux_v0"): system calls, for a wasm32-wasi program whose host
 * is a Linux kernel. Numbers, flags, structs and errnos are those of Linux's
 * 64-bit generic ABI (arm64's), not wasi-libc's; errors are negative.
 * Which calls there are, and why not others, is in guest/src/kwwasi.c.
 *
 * Processes and signals are a module of their own, posix.h, and file
 * modes and owners are of the same one, which needs no Linux. A program may
 * import both, and they share one set of
 * descriptors (WASI's: the same numbers) and one state of signals: one that
 * is caught there ends a call that waits here with -EINTR (-4). WASI's paths
 * are from "/" with this module as with those, whatever the working
 * directory, which is AT_FDCWD (-100) in the calls here (posix.h's
 * pp_chdir() and the chdir system call set the same one).
 *
 * v0 may still change: build a program with the header of the unkernel
 * version that runs it.
 */
#ifndef LINUX_V0_H
#define LINUX_V0_H
#include <stdint.h>

#define LX_IMPORT(name) __attribute__((import_module("linux_v0"), import_name(name)))

/* An argument: a number, or a buffer the kernel reads, writes or both. A NULL buffer (whatever its size) is NULL to the call too. */
enum { LX_IMM, LX_IN, LX_OUT, LX_INOUT };
struct lx_arg {
	uint32_t kind, len;
	uint64_t value; /* the number, or the buffer's address */
};
#define lx_imm(v) ((struct lx_arg){ LX_IMM, 0, (uint64_t)(int64_t)(v) })
#define lx_in(p, n) ((struct lx_arg){ LX_IN, (uint32_t)(n), (uint32_t)(uintptr_t)(p) })
#define lx_out(p, n) ((struct lx_arg){ LX_OUT, (uint32_t)(n), (uint32_t)(uintptr_t)(p) })
#define lx_inout(p, n) ((struct lx_arg){ LX_INOUT, (uint32_t)(n), (uint32_t)(uintptr_t)(p) })
#define lx_str(s) lx_in(s, __builtin_strlen(s) + 1)

/* One system call: -ENOSYS when it is not one of those kwwasi does. */
LX_IMPORT("syscall") int64_t lx_syscall(uint32_t nr, uint32_t n, const struct lx_arg *args);
/* 1 if lx_syscall() does call `nr`, else 0. `cmd` is the command for ioctl and fcntl, which are done by command; other calls ignore it. */
LX_IMPORT("has_syscall") int32_t lx_has_syscall(uint32_t nr, uint32_t cmd);
#define lx_call(nr, ...) \
	lx_syscall(nr, sizeof((struct lx_arg[]){ __VA_ARGS__ }) / sizeof(struct lx_arg), (struct lx_arg[]){ __VA_ARGS__ })

/*
 * sendmsg() and recvmsg(), which are not in lx_syscall() (211 and 212 are
 * -ENOSYS there), as their msghdr has pointers. It is laid out as
 * wasi-libc's struct msghdr and iovec, but `flags` and what `control` holds
 * are arm64 Linux's. They return the bytes sent or received; recvmsg also
 * sets namelen (unless name is NULL), controllen and flags. All buffers of
 * a message are at most 1 MiB together (E2BIG), 12 bytes less for recvmsg,
 * and there are at most 1024 iovecs (EMSGSIZE).
 *
 * In `control`, each message is a struct lx_cmsg, its data and padding to a
 * multiple of 8. Those that cross are SCM_RIGHTS, SCM_CREDENTIALS,
 * IP_PKTINFO and IPV6_PKTINFO, and received SCM_PIDFD: another one is
 * -EINVAL to send, and left out, with MSG_CTRUNC (8) in flags, when
 * received. Received descriptors are WASI's too; MSG_CMSG_CLOEXEC
 * (0x40000000) keeps them from a child.
 */
struct lx_iovec {
	void *base;
	uint32_t len;
};
struct lx_msghdr {
	void *name; /* a socket address, or NULL */
	uint32_t namelen;
	const struct lx_iovec *iov;
	uint32_t iovlen;
	void *control; /* or NULL */
	uint32_t controllen;
	uint32_t flags; /* recvmsg's result; sendmsg does not read it */
};
_Static_assert(sizeof(struct lx_iovec) == 8 && sizeof(struct lx_msghdr) == 28, "layout");
LX_IMPORT("sendmsg") int32_t lx_sendmsg(int32_t fd, const struct lx_msghdr *, uint32_t flags);
LX_IMPORT("recvmsg") int32_t lx_recvmsg(int32_t fd, struct lx_msghdr *, uint32_t flags);
struct lx_cmsg {
	uint64_t len; /* of this header and the data, without the padding */
	int32_t level, type;
};
#define LX_CMSG_SPACE(n) (sizeof(struct lx_cmsg) + (((n) + 7) & ~7u))

/*
 * Every address at which a program of this machine listens for TCP
 * connections, whoever's it is, each once, as "127.0.0.1:80\n" or
 * "[::1]:80\n", a wildcard as "0.0.0.0:80\n": those of /proc/net/tcp and
 * tcp6. There is no NUL. `size` gets the length of all of them, also with
 * -ERANGE (-34), for a `len` that is less: then nothing is written to `buf`,
 * which may be NULL with a `len` of 0. -ENOSYS on a machine without these files.
 */
LX_IMPORT("listeners") int32_t lx_listeners(char *buf, uint32_t len, uint32_t *size);

/*
 * Of urgent data (MSG_OOB, 1, which the calls that send and receive take on
 * TCP): fcntl has F_SETOWN_EX and F_GETOWN_EX (15, 16), with this struct, for
 * who gets SIGURG, and not F_SETOWN and F_GETOWN, which say the same with one
 * number; ioctl has SIOCATMARK (0x8905), with an int that it sets.
 */
struct lx_f_owner_ex {
	int32_t type, pid; /* type: 0 a thread, 1 a process, 2 a process group */
};
/*
 * ioctl's SIOCGIFINDEX and SIOCGIFNAME (0x8933, 0x8910): the interface's
 * number by its name, and its name by its number. Any socket will do.
 */
struct lx_ifreq {
	char name[16];
	int32_t index;
	uint8_t zero[20];
};

/* epoll_ctl's and epoll_pwait's struct: arm64's, 16 bytes with 4 of padding (x86-64's is packed, 12). */
struct lx_epoll_event {
	uint32_t events, pad;
	uint64_t data;
};
/* timerfd_settime's and timerfd_gettime's: every field 64 bits (wasi-libc's tv_nsec has 32). */
struct lx_itimerspec {
	int64_t interval_sec, interval_nsec, value_sec, value_nsec;
};
/* fcntl's F_GETLK, F_SETLK, F_SETLKW (5, 6, 7) and F_OFD_GETLK, F_OFD_SETLK, F_OFD_SETLKW (36, 37, 38). */
struct lx_flock {
	int16_t type, whence; /* type 0 read, 1 write, 2 unlock */
	int32_t pad;
	int64_t start, len;
	int32_t pid, pad2; /* pid: 0 for F_OFD_* */
};
_Static_assert(sizeof(struct lx_cmsg) == 16 && sizeof(struct lx_epoll_event) == 16 && sizeof(struct lx_itimerspec) == 32 && sizeof(struct lx_flock) == 32, "layout");
_Static_assert(sizeof(struct lx_f_owner_ex) == 8 && sizeof(struct lx_ifreq) == 40, "layout");
#endif
