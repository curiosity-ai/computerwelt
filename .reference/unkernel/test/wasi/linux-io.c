// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The Linux module's messages with descriptors, epoll, eventfd, timerfd,
// file locks, urgent data, listeners and interfaces (linux.h), from a WASI program: one check per mode
// (argv[1]), run and judged by test/wasi-binfmt.ts, as linux.c.
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>
#include <wasi/api.h>
#include "posix.h"
#include "linux.h"

// arm64 system call numbers.
enum {
	NR_eventfd2 = 19, NR_epoll_create1 = 20, NR_epoll_ctl = 21, NR_epoll_pwait = 22, NR_fcntl = 25, NR_flock = 32, NR_close = 57, NR_pipe2 = 59, NR_ppoll = 73,
	NR_timerfd_create = 85, NR_timerfd_settime = 86, NR_timerfd_gettime = 87, NR_kill = 129, NR_getpid = 172, NR_getuid = 174, NR_socket = 198,
	NR_socketpair = 199, NR_bind = 200, NR_listen = 201, NR_connect = 203, NR_getsockname = 204, NR_setsockopt = 208, NR_sendmsg = 211, NR_recvmsg = 212, NR_accept4 = 242, NR_wait4 = 260,
};
// arm64 Linux errnos, flags and signals (wasi-libc's differ).
enum { L_ENOENT = 2, L_EINTR = 4, L_E2BIG = 7, L_EBADF = 9, L_EAGAIN = 11, L_EFAULT = 14, L_EEXIST = 17, L_EINVAL = 22, L_ENOSYS = 38, L_EMSGSIZE = 90, L_ENOBUFS = 105 };
enum { L_SIGUSR1 = 10 };
#define L_CLOEXEC 02000000
#define L_NONBLOCK 04000
enum { AF_UNIX_ = 1, AF_INET_ = 2, STREAM = 1, DGRAM = 2, SOL_SOCKET_ = 1, SCM_RIGHTS_ = 1, SCM_CREDENTIALS_ = 2, SCM_PIDFD_ = 4 };
enum { L_CTRUNC = 8, L_TRUNC = 0x20, L_DONTWAIT = 0x40, L_ZEROCOPY = 0x4000000, L_CMSG_CLOEXEC = 0x40000000 };
enum { EPIN = 1, EPOUT = 4, EPHUP = 0x10, EPONESHOT = 1 << 30 };
enum { ADD = 1, DEL = 2, MOD = 3 };
enum { SH = 1, EX = 2, NB = 4, UN = 8 };
enum { GETLK = 5, SETLK, SETLKW, OFD_GETLK = 36, OFD_SETLK, OFD_SETLKW };

static int fails;
static void want(const char *what, int64_t got, int64_t expect)
{
	if (got == expect)
		return;
	fails++;
	printf("%s: %lld, want %lld\n", what, (long long)got, (long long)expect);
}
static int done(const char *what)
{
	if (!fails)
		printf("%s ok\n", what);
	return fails != 0;
}
static int64_t now_ms(void)
{
	struct timespec t;
	clock_gettime(CLOCK_MONOTONIC, &t);
	return t.tv_sec * 1000ll + t.tv_nsec / 1000000;
}

static void sys_close(int fd) { want("close", lx_call(NR_close, lx_imm(fd)), 0); }
static void pair(int type, int p[2]) { want("socketpair", lx_call(NR_socketpair, lx_imm(AF_UNIX_), lx_imm(type | L_CLOEXEC), lx_imm(0), lx_out(p, 8)), 0); }

/* sendmsg() of `data` with `n` bytes of control. */
static int64_t send_raw(int fd, const char *data, void *control, uint32_t n, int flags)
{
	return lx_sendmsg(fd, &(struct lx_msghdr){ .iov = &(struct lx_iovec){ (void *)data, strlen(data) }, .iovlen = 1, .control = control, .controllen = n }, flags);
}
/* sendmsg() of `data` with one control message (none: type 0). */
static int64_t send_with(int fd, const char *data, int level, int type, const void *c, uint32_t n, int flags)
{
	_Alignas(8) uint8_t ctl[2048] = { 0 };
	struct lx_cmsg h = { sizeof(h) + n, level, type };

	memcpy(ctl, &h, sizeof(h));
	memcpy(ctl + sizeof(h), c, n);
	return send_raw(fd, data, type ? ctl : 0, type ? LX_CMSG_SPACE(n) : 0, flags);
}
static struct lx_msghdr msg;
static _Alignas(8) uint8_t control[8192];
/* recvmsg() into buf (its string) and control. */
static int64_t recv_with(int fd, char *buf, uint32_t size, uint32_t cn, int flags)
{
	msg = (struct lx_msghdr){ .iov = &(struct lx_iovec){ buf, size - 1 }, .iovlen = 1, .control = cn ? control : 0, .controllen = cn, .flags = ~0u };
	memset(control, 0xee, sizeof(control));
	int64_t n = lx_recvmsg(fd, &msg, flags);
	buf[n > 0 ? (n < size ? n : size - 1) : 0] = 0;
	return n;
}
static struct lx_cmsg head(void)
{
	struct lx_cmsg h;
	memcpy(&h, control, sizeof(h));
	return h;
}
static int fd_at(int i)
{
	int fd;
	memcpy(&fd, control + 16 + 4 * i, 4);
	return fd;
}

static int do_msg(void)
{
	int s[2], p[2], one = 1;
	char buf[64], got[64];

	pair(STREAM, s);
	want("pipe2", lx_call(NR_pipe2, lx_out(p, 8), lx_imm(L_CLOEXEC)), 0);
	// Two descriptors, which are WASI's on arrival.
	want("send two descriptors", send_with(s[0], "two", SOL_SOCKET_, SCM_RIGHTS_, p, 8, 0), 3);
	want("receive them", recv_with(s[1], buf, sizeof(buf), 256, L_CMSG_CLOEXEC), 3);
	want("the data", strcmp(buf, "two"), 0);
	want("the rest of the msghdr", msg.controllen == 24 && !(msg.flags & (L_CTRUNC | L_TRUNC)), 1);
	want("SCM_RIGHTS", head().len == 24 && head().level == SOL_SOCKET_ && head().type == SCM_RIGHTS_, 1);
	want("bytes after it are not touched", control[24], 0xee);
	int r = fd_at(0), w = fd_at(1);
	want("new descriptors", r > 3 && w > 3 && r != p[0] && w != p[1], 1);
	want("close-on-exec as asked", lx_call(NR_fcntl, lx_imm(r), lx_imm(1), lx_imm(0)), 1);
	want("fd_write to a received one", write(w, "through", 7), 7);
	want("fd_read from the pipe", read(p[0], got, sizeof(got)), 7);
	want("fd_close", close(r) | close(w), 0);
	// Room for one of two: the other is dropped by the kernel, and said so.
	want("send two again", send_with(s[0], "x", SOL_SOCKET_, SCM_RIGHTS_, p, 8, 0), 1);
	want("receive with room for one", recv_with(s[1], buf, sizeof(buf), 20, 0), 1);
	want("MSG_CTRUNC", msg.flags & L_CTRUNC, L_CTRUNC);
	want("one came", msg.controllen == 20 && head().len == 20, 1);
	want("inherited by a child unless asked", lx_call(NR_fcntl, lx_imm(fd_at(0)), lx_imm(1), lx_imm(0)), 0);
	sys_close(fd_at(0));
	want("send one", send_with(s[0], "y", SOL_SOCKET_, SCM_RIGHTS_, p, 4, 0), 1);
	want("receive without room", recv_with(s[1], buf, sizeof(buf), 0, 0), 1);
	want("MSG_CTRUNC", msg.flags & L_CTRUNC, L_CTRUNC);
	want("no control", msg.controllen, 0);
	want("send without control", send_with(s[0], "plain", 0, 0, 0, 0, 0), 5);
	want("receive it", recv_with(s[1], buf, sizeof(buf), 256, 0), 5);
	want("no control", msg.controllen, 0);
	// The kernel checks the credentials that are sent, and gives the sender's.
	int32_t cred[3] = { (int32_t)lx_syscall(NR_getpid, 0, 0), (int32_t)lx_syscall(NR_getuid, 0, 0), 0 };
	want("SO_PASSCRED", lx_call(NR_setsockopt, lx_imm(s[1]), lx_imm(SOL_SOCKET_), lx_imm(16), lx_in(&one, 4), lx_imm(4)), 0);
	want("send credentials", send_with(s[0], "c", SOL_SOCKET_, SCM_CREDENTIALS_, cred, 12, 0), 1);
	want("receive them", recv_with(s[1], buf, sizeof(buf), 256, 0), 1);
	want("SCM_CREDENTIALS", head().type == SCM_CREDENTIALS_ && head().len == 28 && !memcmp(control + 16, cred, 12), 1);
	want("SO_PASSPIDFD", lx_call(NR_setsockopt, lx_imm(s[1]), lx_imm(SOL_SOCKET_), lx_imm(76), lx_in(&one, 4), lx_imm(4)), 0);
	want("send", send_with(s[0], "p", 0, 0, 0, 0, 0), 1);
	want("receive a pidfd too", recv_with(s[1], buf, sizeof(buf), 256, 0), 1);
	want("SCM_PIDFD", msg.controllen == 56 && control[32 + 12] == SCM_PIDFD_, 1);
	int pidfd;
	memcpy(&pidfd, control + 48, 4);
	want("a descriptor", close(pidfd), 0);
	sys_close(s[0]);
	want("the peer's end", recv_with(s[1], buf, sizeof(buf), 0, 0), 0);
	want("EPIPE, no SIGPIPE", send_with(s[1], "x", 0, 0, 0, 0, 0), -32);
	sys_close(s[1]);

	// UDP: the names, a cut datagram, IP_PKTINFO, and a control message that does not cross.
	struct { uint16_t family, port; uint8_t addr[4], zero[8]; } a = { AF_INET_, 0, { 127, 0, 0, 1 }, { 0 } }, from = { 0 };
	uint32_t alen = sizeof(a);
	int u = lx_call(NR_socket, lx_imm(AF_INET_), lx_imm(DGRAM), lx_imm(0));
	want("bind", lx_call(NR_bind, lx_imm(u), lx_in(&a, 16), lx_imm(16)), 0);
	want("getsockname", lx_call(NR_getsockname, lx_imm(u), lx_out(&a, 16), lx_inout(&alen, 4)), 0);
	want("IP_PKTINFO", lx_call(NR_setsockopt, lx_imm(u), lx_imm(0), lx_imm(8), lx_in(&one, 4), lx_imm(4)), 0);
	want("SO_TIMESTAMP", lx_call(NR_setsockopt, lx_imm(u), lx_imm(SOL_SOCKET_), lx_imm(29), lx_in(&one, 4), lx_imm(4)), 0);
	struct { struct lx_cmsg h; int32_t ifindex; uint8_t src[4], dst[4], pad[4]; } info = { { 28, 0, 8 }, 0, { 127, 0, 0, 1 }, { 0 }, { 0 } };
	want("sendmsg to a name with IP_PKTINFO", lx_sendmsg(u, &(struct lx_msghdr){ &a, 16, (struct lx_iovec[]){ { "data", 4 }, { 0, 0 }, { "gram", 4 } }, 3, &info, 32 }, 0), 8);
	memset(buf, '#', sizeof(buf));
	msg = (struct lx_msghdr){ &from, 16, &(struct lx_iovec){ buf, 4 }, 1, control, 256 };
	want("MSG_TRUNC: its whole length", lx_recvmsg(u, &msg, L_TRUNC), 8);
	want("cut to the buffer", memcmp(buf, "data#", 5), 0);
	want("msg_name", msg.namelen == 16 && from.port == a.port && !memcmp(from.addr, a.addr, 4), 1);
	want("a timestamp is left out, and said so", (msg.flags & (L_CTRUNC | L_TRUNC)) == (L_CTRUNC | L_TRUNC), 1);
	want("IP_PKTINFO alone", msg.controllen == 32 && head().len == 28 && head().level == 0 && head().type == 8 && control[16 + 8] == 127, 1);
	// A name longer than its buffer: cut to it, with its whole length.
	want("send to a name", lx_sendmsg(u, &(struct lx_msghdr){ .name = &a, .namelen = 16, .iov = &(struct lx_iovec){ "n", 1 }, .iovlen = 1 }, 0), 1);
	memset(&from, '#', sizeof(from));
	msg = (struct lx_msghdr){ .name = &from, .namelen = 4, .iov = &(struct lx_iovec){ buf, 4 }, .iovlen = 1 };
	want("receive with room for some of it", lx_recvmsg(u, &msg, 0), 1);
	want("its length", msg.namelen, 16);
	want("cut", from.port == a.port && from.addr[0] == '#', 1);
	sys_close(u);

	// TCP: MSG_TRUNC drops bytes and writes none; urgent data is not waited for.
	int l = lx_call(NR_socket, lx_imm(AF_INET_), lx_imm(STREAM), lx_imm(0)), t = lx_call(NR_socket, lx_imm(AF_INET_), lx_imm(STREAM), lx_imm(0));
	a.port = 0;
	alen = 16;
	want("bind", lx_call(NR_bind, lx_imm(l), lx_in(&a, 16), lx_imm(16)) | lx_call(NR_listen, lx_imm(l), lx_imm(1)), 0);
	want("getsockname", lx_call(NR_getsockname, lx_imm(l), lx_out(&a, 16), lx_inout(&alen, 4)), 0);
	want("connect", lx_call(NR_connect, lx_imm(t), lx_in(&a, 16), lx_imm(16)), 0);
	int c = lx_call(NR_accept4, lx_imm(l), lx_imm(0), lx_imm(0), lx_imm(0));
	want("no urgent data", recv_with(c, buf, sizeof(buf), 0, 1 /* MSG_OOB */), -L_EINVAL);
	want("send", send_with(t, "dropkept", 0, 0, 0, 0, 0), 8);
	memset(buf, '#', sizeof(buf));
	want("drop four", lx_recvmsg(c, &(struct lx_msghdr){ .iov = &(struct lx_iovec){ buf, 4 }, .iovlen = 1 }, L_TRUNC), 4);
	want("the buffer is not touched", memcmp(buf, "#####", 5), 0);
	want("the rest", recv_with(c, buf, sizeof(buf), 0, 0) == 4 && !strcmp(buf, "kept"), 1);
	sys_close(c);
	sys_close(t);
	sys_close(l);

	// Refused.
	pair(DGRAM, s);
	int own[3] = { p[0], 0, p[1] }, kept = 0;
	for (int fd = 512; fd < 640; fd++) {
		own[1] = fd;
		kept += send_with(s[0], "z", SOL_SOCKET_, SCM_RIGHTS_, own, 12, L_DONTWAIT) == -L_EBADF;
	}
	want("every fd from 512 on is EBADF, kwwasi's or none", kept, 128);
	want("nothing was sent", recv_with(s[1], buf, sizeof(buf), 256, L_DONTWAIT), -L_EAGAIN);
	want("a closed one", send_with(s[0], "z", SOL_SOCKET_, SCM_RIGHTS_, (int[]){ 99 }, 4, 0), -L_EBADF);
	want("another type (SO_MARK)", send_with(s[0], "z", SOL_SOCKET_, 36, &one, 4, 0), -L_EINVAL);
	want("half a descriptor", send_with(s[0], "z", SOL_SOCKET_, SCM_RIGHTS_, p, 6, 0), -L_EINVAL);
	int many[254];
	for (int i = 0; i < 254; i++)
		many[i] = p[0];
	want("254 descriptors", send_with(s[0], "z", SOL_SOCKET_, SCM_RIGHTS_, many, sizeof(many), 0), -L_EINVAL);
	want("too much control", send_raw(s[0], "z", control, 4097, 0), -L_ENOBUFS);
	struct lx_cmsg bad[2] = { { 40, 1, 1 }, { 0, 0, 0 } };
	want("a length beyond its end", send_raw(s[0], "z", bad, 32, 0), -L_EINVAL);
	bad[0].len = ~0ull;
	want("a length that wraps", send_raw(s[0], "z", bad, 32, 0), -L_EINVAL);
	bad[0].len = 8;
	want("a length below the header's", send_raw(s[0], "z", bad, 32, 0), -L_EINVAL);
	want("a header cut short", send_raw(s[0], "z", bad, 12, 0), -L_EINVAL);
	want("MSG_ZEROCOPY, ignored as without SO_ZEROCOPY", send_with(s[0], "z", 0, 0, 0, 0, L_ZEROCOPY), 1);
	want("its data", recv_with(s[1], buf, sizeof(buf), 0, 0) == 1 && buf[0] == 'z', 1);
	want("the error queue is not waited for", recv_with(s[1], buf, sizeof(buf), 0, 0x2000), -L_EAGAIN);
	// The msghdr and its iovecs: pieces in order, none, and what is not in memory, refused before a message is taken.
	char p1[4] = "###", p2[4] = "###", p3[4] = "###";
	struct lx_iovec out[] = { { "ab", 2 }, { "", 0 }, { "cdef", 4 } }, in[] = { { p1, 1 }, { 0, 0 }, { p2, 3 }, { p3, 3 } };
	want("send three pieces", lx_sendmsg(s[0], &(struct lx_msghdr){ .iov = out, .iovlen = 3 }, 0), 6);
	msg = (struct lx_msghdr){ .namelen = 77, .iov = in, .iovlen = 4 };
	in[3].base = (void *)0xfffffff0;
	want("receive into an address outside", lx_recvmsg(s[1], &msg, L_DONTWAIT), -L_EFAULT);
	in[3].base = 0;
	want("... into NULL", lx_recvmsg(s[1], &msg, L_DONTWAIT), -L_EFAULT);
	in[3].base = p3;
	want("receive into four", lx_recvmsg(s[1], &msg, L_DONTWAIT), 6);
	want("spread", !memcmp(p1, "a##", 4) && !memcmp(p2, "bcd", 4) && !memcmp(p3, "ef#", 4), 1);
	want("namelen is left without a name", msg.namelen, 77);
	want("send no pieces", lx_sendmsg(s[0], &(struct lx_msghdr){ 0 }, 0), 0);
	want("receive the empty datagram", recv_with(s[1], buf, sizeof(buf), 0, L_DONTWAIT), 0);
	static struct lx_iovec lots[1025];
	for (int i = 0; i < 1025; i++)
		lots[i] = (struct lx_iovec){ "i", i < 1024 };
	want("1025 pieces", lx_sendmsg(s[0], &(struct lx_msghdr){ .iov = lots, .iovlen = 1025 }, 0), -L_EMSGSIZE);
	want("1024 pieces", lx_sendmsg(s[0], &(struct lx_msghdr){ .iov = lots, .iovlen = 1024 }, 0), 1024);
	want("receive some of them", recv_with(s[1], buf, 5, 0, L_DONTWAIT) == 4 && !strcmp(buf, "iiii") && (msg.flags & L_TRUNC), 1);
	static char big[1 << 20];
	want("more than 1 MiB", lx_sendmsg(s[0], &(struct lx_msghdr){ .iov = (struct lx_iovec[]){ { big, sizeof(big) }, { "x", 1 } }, .iovlen = 2 }, 0), -L_E2BIG);
	want("pieces at NULL", lx_sendmsg(s[0], &(struct lx_msghdr){ .iovlen = 1 }, 0), -L_EFAULT);
	want("control at NULL", lx_sendmsg(s[0], &(struct lx_msghdr){ .controllen = 16 }, 0), -L_EFAULT);
	want("a negative namelen", lx_sendmsg(s[0], &(struct lx_msghdr){ .name = buf, .namelen = ~0u }, 0), -L_EINVAL);
	want("no msghdr", lx_sendmsg(s[0], 0, 0) == -L_EFAULT && lx_recvmsg(s[1], 0, 0) == -L_EFAULT, 1);
	want("sendmsg as a system call", lx_call(NR_sendmsg, lx_imm(s[0]), lx_imm(0x10000), lx_imm(0)), -L_ENOSYS);
	want("recvmsg as a system call", lx_call(NR_recvmsg, lx_imm(s[1]), lx_imm(0x10000), lx_imm(0)), -L_ENOSYS);
	want("nothing is left", recv_with(s[1], buf, sizeof(buf), 0, L_DONTWAIT), -L_EAGAIN);
	want("not a socket", send_with(p[1], "z", 0, 0, 0, 0, 0), -88 /* ENOTSOCK */);
	return done("msg");
}

/* argv[0] (a path) with `fd` at `at`; its pid. */
static int start(const char *const *argv, int fd, int at)
{
	struct pp_action act = { .op = PP_DUP2, .fd = (uint32_t)at, .arg = (uint32_t)fd };
	int32_t pid = -1;

	fflush(stdout);
	want("spawn", pp_spawn(&(struct pp_spawn){ .path = argv[0], .argv = argv, .actions = &act, .n_actions = 1 }, sizeof(struct pp_spawn), &pid), 0);
	return pid;
}
static int reap(int pid)
{
	int status = -1;
	want("spawned", pid > 0, 1);
	want("wait4", lx_call(NR_wait4, lx_imm(pid), lx_out(&status, 4), lx_imm(0), lx_imm(0)), pid);
	return status;
}

/* A descriptor handed to another process (this module again) over a socket it inherited. */
static int do_pass(const char *me)
{
	int s[2];
	pair(STREAM, s);
	int pid = start((const char *[]){ me, "take", 0 }, s[1], 5), f = open("/etc/hostname", O_RDONLY);
	want("send", send_with(s[0], "f", SOL_SOCKET_, SCM_RIGHTS_, &f, 4, 0), 1);
	want("its status", reap(pid), 0);
	return done("pass");
}
static int do_take(void)
{
	char buf[64];
	want("receive", recv_with(5, buf, sizeof(buf), 64, 0), 1);
	ssize_t n = read(fd_at(0), buf, sizeof(buf));
	printf("%.*s", (int)(n > 0 ? n : 0), buf);
	return fails;
}

static int64_t ep_ctl(int ep, int op, int fd, uint32_t events, uint64_t data)
{
	struct lx_epoll_event e = { events, 0, data };
	return lx_call(NR_epoll_ctl, lx_imm(ep), lx_imm(op), lx_imm(fd), op == DEL ? lx_imm(0) : lx_in(&e, 16));
}
static int64_t ep_wait(int ep, struct lx_epoll_event *e, int max, int ms)
{
	return lx_call(NR_epoll_pwait, lx_imm(ep), lx_out(e, max * 16), lx_imm(max), lx_imm(ms), lx_imm(0), lx_imm(8));
}

static int do_epoll(void)
{
	struct lx_epoll_event e[8] = { 0 };
	int p[2], ep = lx_call(NR_epoll_create1, lx_imm(L_CLOEXEC));
	uint64_t one = 1;
	char c;

	want("epoll_create1", ep > 3, 1);
	want("pipe2", lx_call(NR_pipe2, lx_out(p, 8), lx_imm(L_CLOEXEC)), 0);
	want("add", ep_ctl(ep, ADD, p[0], EPIN, 0x1122334455667788), 0);
	want("nothing yet", ep_wait(ep, e, 8, 0), 0);
	int64_t t = now_ms();
	want("until the time is up", ep_wait(ep, e, 8, 100), 0);
	t = now_ms() - t;
	want("after its time", t >= 98 && t < 1000, 1);
	int ev = lx_call(NR_eventfd2, lx_imm(1), lx_imm(L_CLOEXEC | L_NONBLOCK));
	want("add an eventfd", ep_ctl(ep, ADD, ev, EPIN | EPOUT, 2), 0);
	want("write", write(p[1], "x", 1), 1);
	want("two are ready", ep_wait(ep, e, 8, -1), 2);
	int k = e[0].data == 2;
	want("events and data", e[k].events == EPIN && e[k].data == 0x1122334455667788 && e[!k].events == (EPIN | EPOUT) && e[!k].data == 2, 1);
	e[1].data = 77;
	want("one at a time", ep_wait(ep, e, 1, -1), 1);
	want("no more is written", e[1].data, 77);
	want("modify", ep_ctl(ep, MOD, ev, 0, 2) | ep_ctl(ep, MOD, p[0], EPIN | EPONESHOT, 5), 0);
	want("once", ep_wait(ep, e, 8, 1000), 1);
	want("its new data", e[0].data, 5);
	want("not again", ep_wait(ep, e, 8, 20), 0);
	want("re-armed", ep_ctl(ep, MOD, p[0], EPIN, 6), 0);
	struct pollfd pf = { .fd = ep, .events = POLLIN };
	want("the epoll descriptor in poll_oneoff", poll(&pf, 1, 1000), 1);
	want("read", read(p[0], &c, 1), 1);
	// A child's write ends the wait.
	const char *argv[] = { "/bin/sh", "-c", "sleep 0.3; echo", 0 };
	int pid = start(argv, p[1], 1);
	want("a child writes", ep_wait(ep, e, 8, -1), 1);
	want("it", reap(pid), 0);
	want("delete", ep_ctl(ep, DEL, p[0], 0, 0), 0);
	want("gone", ep_wait(ep, e, 8, 0), 0);
	// Refused.
	want("deleted twice", ep_ctl(ep, DEL, p[0], 0, 0), -L_ENOENT);
	want("added twice", ep_ctl(ep, ADD, ev, EPIN, 0), -L_EEXIST);
	want("itself", ep_ctl(ep, ADD, ep, EPIN, 0), -L_EINVAL);
	int own = 0;
	for (int fd = 512; fd < 640; fd++)
		own += ep_ctl(ep, ADD, fd, EPIN, 0) == -L_EBADF;
	want("every fd from 512 on is EBADF, kwwasi's or none", own, 128);
	want("on another descriptor", ep_wait(p[0], e, 8, 0), -L_EINVAL);
	want("no events", ep_wait(ep, e, 0, 0), -L_EINVAL);
	want("more events than room", lx_call(NR_epoll_pwait, lx_imm(ep), lx_out(e, 16), lx_imm(2), lx_imm(0), lx_imm(0), lx_imm(8)), -L_EFAULT);
	want("-1 events", lx_call(NR_epoll_pwait, lx_imm(ep), lx_out(e, 16), lx_imm(-1), lx_imm(0), lx_imm(0), lx_imm(8)), -L_EFAULT);
	want("a signal mask", lx_call(NR_epoll_pwait, lx_imm(ep), lx_out(e, 16), lx_imm(1), lx_imm(0), lx_in(&one, 8), lx_imm(8)), -L_EINVAL);
	want("a packed event", lx_call(NR_epoll_ctl, lx_imm(ep), lx_imm(MOD), lx_imm(ev), lx_in(e, 12)), -L_EFAULT);
	return done("epoll");
}

static int do_timer(void)
{
	uint64_t n = 0;
	struct pollfd p = { .events = POLLIN };
	struct lx_itimerspec t = { 0, 50000000, 0, 100000000 }, old = { 1, 1, 1, 1 };

	// An eventfd's counter, and as a semaphore.
	int ev = lx_call(NR_eventfd2, lx_imm(3), lx_imm(L_CLOEXEC | L_NONBLOCK));
	want("write 4", write(ev, &(uint64_t){ 4 }, 8), 8);
	want("read", read(ev, &n, 8), 8);
	want("3 + 4", n, 7);
	want("empty", read(ev, &n, 8) < 0 && errno == EAGAIN, 1);
	close(ev);
	ev = lx_call(NR_eventfd2, lx_imm(2), lx_imm(1));
	want("a semaphore", read(ev, &n, 8) == 8 && n == 1 && read(ev, &n, 8) == 8 && n == 1, 1);
	want("empty", (p.fd = ev, poll(&p, 1, 0)), 0);
	want("unknown flags", lx_call(NR_eventfd2, lx_imm(0), lx_imm(2)), -L_EINVAL);
	close(ev);

	int fd = lx_call(NR_timerfd_create, lx_imm(1), lx_imm(L_CLOEXEC));
	int64_t t0 = now_ms();
	want("timerfd_settime", lx_call(NR_timerfd_settime, lx_imm(fd), lx_imm(0), lx_in(&t, 32), lx_out(&old, 32)), 0);
	want("it was off", old.interval_sec | old.interval_nsec | old.value_sec | old.value_nsec, 0);
	want("timerfd_gettime", lx_call(NR_timerfd_gettime, lx_imm(fd), lx_out(&old, 32)), 0);
	want("what is left", old.interval_nsec == 50000000 && !old.value_sec && old.value_nsec > 0 && old.value_nsec <= 100000000, 1);
	want("a blocking read", read(fd, &n, 8), 8);
	int64_t ms = now_ms() - t0;
	want("after its time", n >= 1 && ms >= 98 && ms < 1000, 1);
	p.fd = fd;
	want("poll_oneoff", poll(&p, 1, 1000), 1);
	// More than 32 bits of seconds, in and out.
	t = (struct lx_itimerspec){ 0, 0, 0x200000000, 0 };
	want("a far time", lx_call(NR_timerfd_settime, lx_imm(fd), lx_imm(0), lx_in(&t, 32), lx_imm(0)), 0);
	want("read back", lx_call(NR_timerfd_gettime, lx_imm(fd), lx_out(&old, 32)), 0);
	want("in 64 bits", old.value_sec >= 0x1ffffff00 && old.value_sec <= 0x200000000, 1);
	t.value_nsec = 1000000000;
	want("a second of nanoseconds", lx_call(NR_timerfd_settime, lx_imm(fd), lx_imm(0), lx_in(&t, 32), lx_imm(0)), -L_EINVAL);
	want("no time", lx_call(NR_timerfd_settime, lx_imm(fd), lx_imm(0), lx_imm(0), lx_imm(0)), -L_EFAULT);
	want("a short struct", lx_call(NR_timerfd_settime, lx_imm(fd), lx_imm(0), lx_in(&t, 16), lx_imm(0)), -L_EFAULT);
	want("an unknown clock", lx_call(NR_timerfd_create, lx_imm(99), lx_imm(0)), -L_EINVAL);
	want("not a timer", lx_call(NR_timerfd_gettime, lx_imm(0), lx_out(&old, 32)), -L_EINVAL);
	return done("timer");
}

static int64_t flock_(int fd, int op) { return lx_call(NR_flock, lx_imm(fd), lx_imm(op)); }
static int64_t lk(int fd, int cmd, int type, int64_t start, int64_t len)
{
	struct lx_flock l = { .type = type, .start = start, .len = len };
	return lx_call(NR_fcntl, lx_imm(fd), lx_imm(cmd), lx_in(&l, 32));
}
static int lock_file(const char *path) { return open(path, O_RDWR | O_CREAT, 0666); }

/* Holds the first 10 bytes of argv[2] with F_SETLK for 500 ms, once said on stdout. */
static int do_hold(const char *path)
{
	int fd = lock_file(path);
	want("F_SETLK", lk(fd, SETLK, 1, 0, 10), 0);
	want("said", write(1, "h", 1), 1);
	usleep(500000);
	return fails;
}

static int do_locks(const char *me)
{
	const char *path = "/tmp/w/lock";
	int a = lock_file(path), b = lock_file(path), p[2];
	char c;

	// flock, which belongs to the open file.
	want("LOCK_EX", flock_(a, EX), 0);
	want("held", flock_(b, EX | NB), -L_EAGAIN);
	want("shared, held", flock_(b, SH | NB), -L_EAGAIN);
	want("LOCK_SH", flock_(a, SH), 0);
	want("shared", flock_(b, SH | NB), 0);
	want("LOCK_UN", flock_(a, UN) | flock_(b, UN), 0);
	want("no operation", flock_(a, 0), -L_EINVAL);
	// One that waits for another process's.
	const char *argv[] = { "/usr/bin/flock", path, "-c", "echo; sleep 0.4", 0 };
	want("pipe2", lx_call(NR_pipe2, lx_out(p, 8), lx_imm(L_CLOEXEC)), 0);
	int pid = start(argv, p[1], 1);
	want("it has the lock", read(p[0], &c, 1), 1);
	want("held by it", flock_(a, EX | NB), -L_EAGAIN);
	want("wait for it", flock_(a, EX), 0);
	want("had", flock_(b, SH | NB), -L_EAGAIN);
	want("flock(1)", reap(pid), 0);
	want("LOCK_UN", flock_(a, UN), 0);
	// Open file description locks: ranges, and what is in the way.
	want("F_OFD_SETLK", lk(a, OFD_SETLK, 1, 0, 100), 0);
	want("held", lk(b, OFD_SETLK, 0, 50, 10), -L_EAGAIN);
	want("beside it", lk(b, OFD_SETLK, 1, 100, 0x100000000), 0);
	struct lx_flock l = { .type = 0, .start = 0, .len = 0 };
	want("F_OFD_GETLK", lx_call(NR_fcntl, lx_imm(b), lx_imm(OFD_GETLK), lx_inout(&l, 32)), 0);
	want("what holds it", l.type == 1 && l.start == 0 && l.len == 100 && l.pid == -1, 1);
	want("F_OFD_SETLKW, free", lk(a, OFD_SETLKW, 2, 0, 100) | lk(b, OFD_SETLKW, 1, 0, 100), 0);
	want("unlock", lk(b, OFD_SETLK, 2, 0, 0), 0);
	l = (struct lx_flock){ .type = 1, .pid = 1 };
	want("a pid in an OFD lock", lx_call(NR_fcntl, lx_imm(a), lx_imm(OFD_SETLK), lx_in(&l, 32)), -L_EINVAL);
	want("no such type", lk(a, OFD_SETLK, 9, 0, 0), -L_EINVAL);
	want("a short struct", lx_call(NR_fcntl, lx_imm(a), lx_imm(OFD_SETLK), lx_in(&l, 24)), -L_EFAULT);
	want("no struct", lx_call(NR_fcntl, lx_imm(a), lx_imm(SETLK), lx_imm(0)), -L_EFAULT);
	want("F_GETLK without its output", lx_call(NR_fcntl, lx_imm(a), lx_imm(GETLK), lx_in(&l, 32)), -L_EINVAL);
	// The process's: no conflict with itself; another process (this module again) has one.
	want("F_SETLK twice", lk(a, SETLK, 1, 0, 0) | lk(b, SETLK, 1, 0, 0), 0);
	want("unlock", lk(a, SETLK, 2, 0, 0), 0);
	pid = start((const char *[]){ me, "hold", path, 0 }, p[1], 1);
	want("it has the lock", read(p[0], &c, 1), 1);
	l = (struct lx_flock){ .type = 1 };
	want("F_GETLK", lx_call(NR_fcntl, lx_imm(a), lx_imm(GETLK), lx_inout(&l, 32)), 0);
	want("who holds it", l.type == 1 && l.len == 10 && l.pid == pid, 1);
	want("held", lk(a, SETLK, 1, 0, 0), -L_EAGAIN);
	want("beside it", lk(a, SETLK, 1, 10, 0), 0);
	want("F_SETLKW", lk(a, SETLKW, 1, 0, 0), 0);
	want("the holder", reap(pid), 0);
	for (int fd = 512; fd < 640; fd++)
		if (flock_(fd, SH | NB) != -L_EBADF || lk(fd, OFD_SETLK, 0, 0, 0) != -L_EBADF)
			want("a lock on an fd of kwwasi's", fd, -1);
	return done("locks");
}

/* The process module's sigfd among the kernel's: epoll, its flags. */
static int do_sigfd(void)
{
	struct lx_epoll_event e;
	uint64_t got = 0;
	int32_t fd = -1;
	int pid = lx_syscall(NR_getpid, 0, 0), ep = lx_call(NR_epoll_create1, lx_imm(0));

	want("catch", pp_sigaction(L_SIGUSR1, PP_SIG_CATCH, 0), 0);
	want("sigfd", pp_sigfd(&fd), 0);
	want("close-on-exec", lx_call(NR_fcntl, lx_imm(fd), lx_imm(1), lx_imm(0)), 1);
	want("add", ep_ctl(ep, ADD, fd, EPIN, 7), 0);
	want("epoll, none", ep_wait(ep, &e, 1, 0), 0);
	want("kill itself", lx_call(NR_kill, lx_imm(pid), lx_imm(L_SIGUSR1)), 0);
	want("epoll", ep_wait(ep, &e, 1, 10000) == 1 && e.data == 7, 1);
	want("take it", pp_sigtake(PP_SIG_ALL, &got), 0);
	want("the signal", got, PP_SIGBIT(L_SIGUSR1));
	want("epoll, none again", ep_wait(ep, &e, 1, 0), 0);
	// Made blocking by the program, taking does not wait on it.
	want("F_SETFL", lx_call(NR_fcntl, lx_imm(fd), lx_imm(4), lx_imm(0)), 0);
	want("nothing to take", pp_sigtake(PP_SIG_ALL, &got) || got, 0);
	return done("sigfd");
}

enum { NR_ioctl = 29, NR_sched_setaffinity = 122, NR_sched_getaffinity = 123, NR_sendto = 206, NR_recvfrom = 207, NR_getsockopt = 209 };
enum { L_ESRCH = 3, L_ENODEV = 19, L_ENOTTY = 25, L_ERANGE = 34, L_SIGURG = 23 };
enum { SETOWN_EX = 15, GETOWN_EX = 16, SIOCATMARK_ = 0x8905, SIOCGIFNAME_ = 0x8910, SIOCGIFINDEX_ = 0x8933, OOB = 1 };
struct sockaddr4 {
	uint16_t family, port;
	uint8_t addr[4], zero[8];
};

/* A TCP listener on a free port of 127.0.0.1 (`any`: of every address), and that port. With SO_REUSEPORT, and `port`, another one there. */
static int listener(int any, int *port)
{
	struct sockaddr4 a = { AF_INET_, (uint16_t)(*port >> 8 | *port << 8), { any ? 0 : 127, 0, 0, !any }, { 0 } };
	uint32_t n = sizeof(a);
	int s = lx_call(NR_socket, lx_imm(AF_INET_), lx_imm(STREAM | L_CLOEXEC), lx_imm(0)), one = 1;

	want("SO_REUSEPORT", lx_call(NR_setsockopt, lx_imm(s), lx_imm(SOL_SOCKET_), lx_imm(15), lx_in(&one, 4), lx_imm(4)), 0);
	want("bind", lx_call(NR_bind, lx_imm(s), lx_in(&a, sizeof(a)), lx_imm(sizeof(a))), 0);
	want("getsockname", lx_call(NR_getsockname, lx_imm(s), lx_out(&a, sizeof(a)), lx_inout(&n, 4)), 0);
	*port = (a.port >> 8 | a.port << 8) & 0xffff;
	return s;
}
/* Two ends of a TCP connection; the second by WASI's sock_accept. */
static void connected(int c[2])
{
	int port = 0, l = listener(0, &port), fd = -1;
	struct sockaddr4 a = { AF_INET_, (uint16_t)(port >> 8 | port << 8), { 127, 0, 0, 1 }, { 0 } };

	want("listen", lx_call(NR_listen, lx_imm(l), lx_imm(1)), 0);
	c[0] = lx_call(NR_socket, lx_imm(AF_INET_), lx_imm(STREAM | L_CLOEXEC), lx_imm(0));
	want("connect", lx_call(NR_connect, lx_imm(c[0]), lx_in(&a, sizeof(a)), lx_imm(sizeof(a))), 0);
	want("sock_accept", __wasi_sock_accept(l, 0, &fd), 0);
	c[1] = fd;
	sys_close(l);
}
static uint64_t taken(void)
{
	uint64_t got = ~0ull;

	want("sigtake", pp_sigtake(PP_SIG_ALL, &got), 0);
	return got;
}
static int64_t send_to(int fd, const char *data, int flags)
{
	return lx_call(NR_sendto, lx_imm(fd), lx_in(data, strlen(data)), lx_imm(strlen(data)), lx_imm(flags), lx_imm(0), lx_imm(0));
}
static int64_t recv_from(int fd, char *buf, int n, int flags)
{
	memset(buf, 0, n);
	return lx_call(NR_recvfrom, lx_imm(fd), lx_out(buf, n), lx_imm(n), lx_imm(flags), lx_imm(0), lx_imm(0));
}
static int at_mark(int fd)
{
	int mark = -1;
	int64_t e = lx_call(NR_ioctl, lx_imm(fd), lx_imm(SIOCATMARK_), lx_out(&mark, 4));

	return e ? (int)e : mark;
}

/* Urgent data on TCP: its mark, a poll for it, and its signal to who owns the socket, by either module. */
static int do_urgent(void)
{
	const uint64_t urg = PP_SIGBIT(L_SIGURG);
	struct pd_pollfd p;
	struct lx_f_owner_ex who = { 7, 7 };
	uint32_t ready = 0, kind = 0;
	int32_t id = 0, group = 0;
	int c[2], s[2], pid = lx_syscall(NR_getpid, 0, 0);
	char buf[16];

	want("has them", lx_has_syscall(NR_fcntl, SETOWN_EX) + lx_has_syscall(NR_fcntl, GETOWN_EX) + lx_has_syscall(NR_ioctl, SIOCATMARK_), 3);
	want("catch", pp_sigaction(L_SIGURG, PP_SIG_CATCH, 0), 0);
	connected(c);
	want("one that sock_accept made is close-on-exec", lx_call(NR_fcntl, lx_imm(c[1]), lx_imm(1), lx_imm(0)), 1);
	p = (struct pd_pollfd){ c[1], PD_POLLPRI, 0 };
	want("nobody", lx_call(NR_fcntl, lx_imm(c[1]), lx_imm(GETOWN_EX), lx_out(&who, 8)) || who.pid, 0);
	want("no urgent data", recv_from(c[1], buf, 8, OOB), -L_EINVAL);
	want("send", send_to(c[0], "abc!", OOB), 4);
	want("poll", pd_poll(&p, 1, POSIX_FOREVER, 0, &ready) || ready != 1 || p.revents != PD_POLLPRI, 0);
	want("no signal, as it is nobody's", taken(), 0);
	want("before the mark", at_mark(c[1]), 0);
	want("up to it", recv_from(c[1], buf, 16, 0) == 3 && !strcmp(buf, "abc"), 1);
	want("at the mark", at_mark(c[1]), 1);
	want("what is urgent", recv_from(c[1], buf, 16, OOB) == 1 && buf[0] == '!', 1);
	want("once", recv_from(c[1], buf, 16, OOB), -L_EINVAL);
	want("no data", recv_from(c[1], buf, 16, L_DONTWAIT), -L_EAGAIN);

	want("this process", pd_setown(c[1], PD_OWNER_PID, pid), 0);
	want("it", lx_call(NR_fcntl, lx_imm(c[1]), lx_imm(GETOWN_EX), lx_out(&who, 8)) || who.type != 1 || who.pid != pid, 0);
	want("send, by a message", send_with(c[0], "?", 0, 0, 0, 0, OOB), 1);
	want("the signal ends a wait", pd_poll(&p, 0, 10000000000, 0, &ready), EINTR);
	want("it", taken(), urg);
	want("receive, by a message", recv_with(c[1], buf, 16, 0, OOB) == 1 && buf[0] == '?', 1);
	who = (struct lx_f_owner_ex){ 2, pp_getpgid(0, &group) ? 0 : group };
	want("its group", lx_call(NR_fcntl, lx_imm(c[1]), lx_imm(SETOWN_EX), lx_in(&who, 8)), 0);
	want("it", pd_getown(c[1], &kind, &id) || kind != PD_OWNER_PGRP || id != group, 0);
	want("a thread, to another module", lx_call(NR_fcntl, lx_imm(c[1]), lx_imm(SETOWN_EX), lx_in((&(struct lx_f_owner_ex){ 0, pid }), 8)), 0);
	want("is neither", pd_getown(c[1], &kind, &id) || kind == PD_OWNER_PID || kind == PD_OWNER_PGRP || id != pid, 0);
	want("send", send_to(c[0], "?", OOB), 1);
	want("the signal ends a wait", pd_poll(&p, 0, 10000000000, 0, &ready), EINTR);
	want("it", taken(), urg);
	want("another type", lx_call(NR_fcntl, lx_imm(c[1]), lx_imm(SETOWN_EX), lx_in((&(struct lx_f_owner_ex){ 3, pid }), 8)), -L_EINVAL);
	want("no such process", lx_call(NR_fcntl, lx_imm(c[1]), lx_imm(SETOWN_EX), lx_in((&(struct lx_f_owner_ex){ 1, 0x3fffffff }), 8)), -L_ESRCH);
	want("half of a struct", lx_call(NR_fcntl, lx_imm(c[1]), lx_imm(SETOWN_EX), lx_in(&who, 4)), -L_EFAULT);
	want("a mark of a pipe", (pd_pipe(s, 0), at_mark(s[0])), -L_ENOTTY);
	want("a mark of the host's own", at_mark(512), -L_EBADF);

	// WASI's writes to a socket that nobody reads, and SIGPIPE has its default, which would end this program.
	sys_close(c[1]);
	pair(STREAM, s);
	sys_close(s[1]);
	want("fd_write", write(s[0], "x", 1) < 0 && errno == EPIPE, 1);
	want("sock_send", __wasi_sock_send(s[0], &(__wasi_ciovec_t){ (const uint8_t *)"x", 1 }, 1, 0, &(__wasi_size_t){ 0 }), EPIPE);
	want("no right to seek", __wasi_fd_seek(s[0], 0, __WASI_WHENCE_CUR, &(__wasi_filesize_t){ 0 }), ESPIPE);
	return done("urgent");
}

/* How many of the machine's listeners are `line`. */
static int listens(const char *line)
{
	static char all[65536];
	uint32_t n = 0;
	int count = 0;

	want("listeners", lx_listeners(all, sizeof(all) - 1, &n), 0);
	all[n] = 0;
	want("whole lines", !n || all[n - 1] == '\n', 1);
	for (char *at = all; (at = strstr(at, line)); at++)
		count += at == all || at[-1] == '\n';
	return count;
}
static int do_listeners(void)
{
	int port = 0, wild = 0, l = listener(0, &port), any = listener(1, &wild), again;
	uint32_t size = 7, n = 7;
	char line[64], every[64], buf[64];

	snprintf(line, sizeof(line), "127.0.0.1:%d\n", port);
	snprintf(every, sizeof(every), "0.0.0.0:%d\n", wild);
	want("bound is not listening", listens(line) + listens(every), 0);
	want("listen", lx_call(NR_listen, lx_imm(l), lx_imm(1)) | lx_call(NR_listen, lx_imm(any), lx_imm(1)), 0);
	want("both", listens(line) == 1 && listens(every) == 1, 1);
	again = listener(0, &port);
	want("listen", lx_call(NR_listen, lx_imm(again), lx_imm(1)), 0);
	want("two at one address, once", listens(line), 1);
	want("the size", lx_listeners(0, 0, &size) == -L_ERANGE && size >= strlen(line) + strlen(every), 1);
	memset(buf, '.', sizeof(buf));
	want("too little", lx_listeners(buf, 5, &n) == -L_ERANGE && n == size && buf[0] == '.', 1);
	want("no size", lx_listeners(buf, 5, 0), -L_EFAULT);
	want("no buffer", lx_listeners(0, 5, &n), -L_EFAULT);
	want("a buffer that is not in the memory", lx_listeners((char *)0xfffffff0u, 64, &n), -L_EFAULT);
	sys_close(l);
	sys_close(again);
	want("closed", listens(line) == 0 && listens(every) == 1, 1);
	return done("listeners");
}

/* An interface's name by its number, the processors a program may use, and a socket's timeouts by their newer numbers. */
static int do_net(void)
{
	int s = lx_call(NR_socket, lx_imm(AF_INET_), lx_imm(DGRAM), lx_imm(0));
	struct lx_ifreq r = { .name = "lo" };
	uint64_t cpus[16] = { 0 }, none[16] = { 0 }, now[16] = { 0 };
	int64_t tv[2] = { 0, 150000 }, got[2] = { 7, 7 }, t;
	uint32_t n = sizeof(got);
	char buf[8];

	want("has them", lx_has_syscall(NR_ioctl, SIOCGIFNAME_) + lx_has_syscall(NR_sched_setaffinity, 0), 2);
	want("lo's number", lx_call(NR_ioctl, lx_imm(s), lx_imm(SIOCGIFINDEX_), lx_inout(&r, 40)) || r.index < 1, 0);
	memset(r.name, 'x', sizeof(r.name));
	want("its name", lx_call(NR_ioctl, lx_imm(s), lx_imm(SIOCGIFNAME_), lx_inout(&r, 40)) || strcmp(r.name, "lo"), 0);
	r.index = 9999;
	want("no such one", lx_call(NR_ioctl, lx_imm(s), lx_imm(SIOCGIFNAME_), lx_inout(&r, 40)), -L_ENODEV);

	want("where it runs", lx_call(NR_sched_getaffinity, lx_imm(0), lx_imm(128), lx_out(cpus, 128)) > 0 && (cpus[0] & 1), 1);
	want("processor 0", lx_call(NR_sched_setaffinity, lx_imm(0), lx_imm(8), lx_in((&(uint64_t){ 1 }), 8)), 0);
	want("it", lx_call(NR_sched_getaffinity, lx_imm(0), lx_imm(128), lx_out(now, 128)) > 0 && now[0] == 1, 1);
	want("none", lx_call(NR_sched_setaffinity, lx_imm(0), lx_imm(128), lx_in(none, 128)), -L_EINVAL);
	want("a mask that is shorter than it says", lx_call(NR_sched_setaffinity, lx_imm(0), lx_imm(128), lx_in(cpus, 8)), -L_EFAULT);
	want("no such process", lx_call(NR_sched_setaffinity, lx_imm(0x3fffffff), lx_imm(8), lx_in(cpus, 8)), -L_ESRCH);
	want("as it was", lx_call(NR_sched_setaffinity, lx_imm(0), lx_imm(128), lx_in(cpus, 128)), 0);

	want("SO_RCVTIMEO_NEW", lx_call(NR_setsockopt, lx_imm(s), lx_imm(SOL_SOCKET_), lx_imm(66), lx_in(tv, 16), lx_imm(16)), 0);
	want("... is", lx_call(NR_getsockopt, lx_imm(s), lx_imm(SOL_SOCKET_), lx_imm(66), lx_out(got, 16), lx_inout(&n, 4)) || n != 16 || got[0] || got[1] < 150000, 0);
	t = now_ms();
	want("in force", recv_from(s, buf, 8, 0), -L_EAGAIN);
	t = now_ms() - t;
	want("after its time", t >= 149 && t < 2000, 1);
	want("SO_SNDTIMEO_NEW", lx_call(NR_setsockopt, lx_imm(s), lx_imm(SOL_SOCKET_), lx_imm(67), lx_in(tv, 16), lx_imm(16)), 0);
	n = 16;
	want("... is", lx_call(NR_getsockopt, lx_imm(s), lx_imm(SOL_SOCKET_), lx_imm(67), lx_out(got, 16), lx_inout(&n, 4)) || got[1] < 150000, 0);
	return done("net");
}

/* A call that blocks until the signal another process sends (as linux.c's do_signal()). */
static int do_blocked(const char *mode)
{
	int s[2], a = lock_file("/tmp/w/lock2"), b = lock_file("/tmp/w/lock2");
	char buf[64];
	int64_t r = 0;

	want("catch SIGUSR1", pp_sigaction(L_SIGUSR1, PP_SIG_CATCH, 0), 0);
	pair(!strcmp(mode, "sendmsg-dgram") ? DGRAM : STREAM, s);
	want("LOCK_EX", flock_(a, EX), 0);
	want("F_OFD_SETLK", lk(a, OFD_SETLK, 1, 0, 0), 0);
	printf("ready\n");
	fflush(stdout);
	if (!strcmp(mode, "ppoll")) {
		r = lx_call(NR_ppoll, lx_inout((&(struct pollfd){ 0 }), 0), lx_imm(0), lx_imm(0), lx_imm(0), lx_imm(8));
	} else if (!strcmp(mode, "recvmsg")) {
		r = recv_with(s[1], buf, sizeof(buf), 64, 0);
	} else if (!strcmp(mode, "sendmsg")) {
		while ((r = send_with(s[0], "0123456789abcdef", 0, 0, 0, 0, 0)) > 0)
			;
	} else if (!strcmp(mode, "sendmsg-dgram")) {
		// To a name, from a socket that is not connected: poll() calls it writable though the queue is full.
		struct { uint16_t family; char path[12]; } n = { AF_UNIX_, "\0kw-dgram" };
		int to = lx_call(NR_socket, lx_imm(AF_UNIX_), lx_imm(DGRAM), lx_imm(0)), from = lx_call(NR_socket, lx_imm(AF_UNIX_), lx_imm(DGRAM), lx_imm(0));
		want("bind", lx_call(NR_bind, lx_imm(to), lx_in(&n, sizeof(n)), lx_imm(sizeof(n))), 0);
		while ((r = lx_sendmsg(from, &(struct lx_msghdr){ .name = &n, .namelen = sizeof(n), .iov = &(struct lx_iovec){ "x", 1 }, .iovlen = 1 }, 0)) > 0)
			;
	} else if (!strcmp(mode, "epoll")) {
		struct lx_epoll_event e;
		int ep = lx_call(NR_epoll_create1, lx_imm(0));
		want("add", ep_ctl(ep, ADD, s[0], EPIN, 0), 0);
		r = ep_wait(ep, &e, 1, -1);
	} else if (!strcmp(mode, "timerfd")) {
		uint64_t n;
		int fd = lx_call(NR_timerfd_create, lx_imm(1), lx_imm(0));
		r = read(fd, &n, 8) < 0 && errno == EINTR ? -L_EINTR : 0;
	} else if (!strcmp(mode, "flock")) {
		r = flock_(b, EX);
	} else if (!strcmp(mode, "sock_accept")) {
		// By WASI's calls, whose EINTR is wasi-libc's.
		int port = 0, l = listener(0, &port), fd;
		want("listen", lx_call(NR_listen, lx_imm(l), lx_imm(1)), 0);
		r = __wasi_sock_accept(l, 0, &fd) == EINTR ? -L_EINTR : 0;
	} else if (!strcmp(mode, "sock_recv")) {
		r = __wasi_sock_recv(s[1], &(__wasi_iovec_t){ (uint8_t *)buf, 8 }, 1, 0, &(__wasi_size_t){ 0 }, &(__wasi_roflags_t){ 0 }) == EINTR ? -L_EINTR : 0;
	} else if (!strcmp(mode, "sock_send") || !strcmp(mode, "fd_write")) {
		__wasi_ciovec_t v = { (const uint8_t *)buf, sizeof(buf) };
		__wasi_size_t n;
		int e;
		while (!(e = mode[0] == 's' ? __wasi_sock_send(s[0], &v, 1, 0, &n) : __wasi_fd_write(s[0], &v, 1, &n)))
			;
		r = e == EINTR ? -L_EINTR : 0;
	} else if (!strcmp(mode, "ofd")) {
		r = lk(b, OFD_SETLKW, 0, 0, 1);
	}
	want("the blocked call", r, -L_EINTR);
	uint64_t got = 0;
	want("sigtake", pp_sigtake(PP_SIG_ALL, &got), 0);
	want("the signal", got, PP_SIGBIT(L_SIGUSR1));
	return done(mode);
}

int main(int argc, char **argv)
{
	const char *mode = argc > 1 ? argv[1] : "";

	if (!strcmp(mode, "msg"))
		return do_msg();
	if (!strcmp(mode, "sigfd"))
		return do_sigfd();
	if (!strcmp(mode, "pass"))
		return do_pass(argv[0]);
	if (!strcmp(mode, "take"))
		return do_take();
	if (!strcmp(mode, "epoll-calls"))
		return do_epoll();
	if (!strcmp(mode, "timer"))
		return do_timer();
	if (!strcmp(mode, "locks"))
		return do_locks(argv[0]);
	if (!strcmp(mode, "hold"))
		return do_hold(argv[2]);
	if (!strcmp(mode, "urgent"))
		return do_urgent();
	if (!strcmp(mode, "listeners"))
		return do_listeners();
	if (!strcmp(mode, "listening")) {
		// Another program's, of every address.
		char line[32];
		snprintf(line, sizeof(line), "0.0.0.0:%s\n", argv[2]);
		printf("%d\n", listens(line));
		return fails;
	}
	if (!strcmp(mode, "net"))
		return do_net();
	return do_blocked(mode);
}
