// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The sockets of posix.h, from a WASI program with its processes, files and
// descriptors: one check per mode (argv[1]), run and judged by
// test/wasi-binfmt.ts in a directory that it may write to. "child" is the other
// end of `tcp`, and `peer` of `processes`. This host's, not the
// header's: what is marked so, as a host may do otherwise. With LINUX, one
// mode of its own: the same descriptors in the Linux module (linux.h).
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
#ifdef LINUX
#include "linux.h"
#endif

enum { UNIX = PS_AF_UNIX, INET = PS_AF_INET, STREAM = PS_SOCK_STREAM, DGRAM = PS_SOCK_DGRAM, SEQ = PS_SOCK_SEQPACKET, SOCKET = PS_SOL_SOCKET };
enum { ALRM = 14, PIPE = 13 };
#define MS 1000000ull
#define OUTSIDE ((void *)0xfffffff0u)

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

/* What a call gave, or minus its errno. */
static int64_t sock(int family, uint32_t type, uint32_t flags)
{
	int32_t fd = -1, e = ps_socket(family, type, 0, flags, &fd);
	return e ? -e : fd;
}
static void pair(uint32_t type, uint32_t flags, int32_t p[2]) { want("socketpair", ps_socketpair(UNIX, type, 0, flags, p), 0); }
static int64_t sends(int fd, const char *text, uint32_t flags)
{
	uint32_t n = 77;
	int32_t e = ps_sendto(fd, text, strlen(text), flags, 0, 0, &n);
	return e ? -(int64_t)e : n;
}
static char text[4096];
static int64_t recvs(int fd, uint32_t room, uint32_t flags)
{
	uint32_t n = 77;
	memset(text, 0, sizeof(text));
	int32_t e = ps_recvfrom(fd, text, room, flags, 0, 0, 0, &n);
	return e ? -(int64_t)e : n;
}
static void gets_(const char *what, int fd, uint32_t room, uint32_t flags, const char *expect)
{
	want(what, recvs(fd, room, flags), (int64_t)strlen(expect));
	if (strcmp(text, expect)) {
		fails++;
		printf("%s: \"%s\", want \"%s\"\n", what, text, expect);
	}
}
static int64_t option(int fd, int level, int name)
{
	int32_t v = -77;
	uint32_t n = 77;
	int32_t e = ps_getsockopt(fd, level, name, &v, 4, &n);
	if (!e && n != 4)
		want("an option's length", n, 4);
	return e ? -1000 - e : v;
}
static int32_t set(int fd, int level, int name, int32_t v) { return ps_setsockopt(fd, level, name, &v, 4); }
static int32_t set_time(int fd, int name, int64_t ns) { return ps_setsockopt(fd, SOCKET, name, &ns, 8); }

static struct ps_sockaddr_in loopback(uint16_t port) { return (struct ps_sockaddr_in){ .family = INET, .port = port, .addr = { 127, 0, 0, 1 } }; }
static uint16_t port_of(int fd)
{
	struct ps_sockaddr_in a = { 0 };
	uint32_t n = 0;

	want("getsockname", ps_getsockname(fd, &a, sizeof(a), &n), 0);
	want("its length", n, 16);
	return a.port;
}
/* A socket at a port of its own, of loopback. */
static int bound(uint32_t type, uint32_t flags)
{
	int fd = sock(INET, type, flags);
	struct ps_sockaddr_in a = loopback(0);

	want("bind", ps_bind(fd, &a, sizeof(a)), 0);
	if (type == STREAM)
		want("listen", ps_listen(fd, 5), 0);
	return fd;
}
/* Both ends of a TCP connection: [0] connected. */
static void tcp_pair(int32_t p[2])
{
	int l = bound(STREAM, 0);
	struct ps_sockaddr_in a = loopback(port_of(l));

	p[0] = sock(INET, STREAM, 0);
	want("connect", ps_connect(p[0], &a, sizeof(a)), 0);
	want("accept", ps_accept(l, 0, 0, 0, 0, &p[1]), 0);
	close(l);
}
/* A local address and its length. */
static struct ps_sockaddr_un un;
static uint32_t name(const char *path)
{
	un = (struct ps_sockaddr_un){ .family = UNIX };
	strncpy(un.path, path, sizeof(un.path));
	return 2 + strlen(path);
}
static uint32_t flags_of(int fd)
{
	uint32_t flags = 77;
	want("getfd", pd_getfd(fd, &flags), 0);
	return flags;
}
static int nonblocking(int fd) { return !!(fcntl(fd, F_GETFL) & O_NONBLOCK); }
/* SIGALRM, caught, `ms` from now. */
static void alarm_in(int ms)
{
	want("catch", pp_sigaction(ALRM, PP_SIG_CATCH, 0), 0);
	want("alarm", pp_alarm(ms * MS, 0, (uint64_t[2]){ 0 }), 0);
}
static int took(int sig)
{
	uint64_t got = 0;
	want("sigtake", pp_sigtake(PP_SIGBIT(sig), &got), 0);
	return got != 0;
}

static void make(void)
{
	int32_t p[2] = { -7, -7 }, fd = -7;
	uint64_t v = 0;

	for (uint32_t i = 0; i < 4; i++) {
		static const uint64_t least[] = { 128, 1024, 253, 4096 };
		want("limit", ps_limit(i, &v), 0);
		want("a limit's value", i ? v == least[i] : v >= least[i] && v < 1u << 31, 1);
	}
	want("no such limit", ps_limit(4, &v), EINVAL);
	want("a limit to nowhere", ps_limit(9, 0), EFAULT);

	fd = sock(INET, STREAM, 0);
	want("a socket is close-on-exec", flags_of(fd), PD_FD_CLOEXEC);
	want("and waits", nonblocking(fd), 0);
	close(fd);
	fd = sock(INET, DGRAM, PF_NONBLOCK);
	want("PF_NONBLOCK", nonblocking(fd), 1);
	want("... EAGAIN", recvs(fd, 4, 0), -EAGAIN);
	close(fd);
	for (uint32_t t = 0; t < 3; t++) {
		pair((const uint32_t[]){ STREAM, DGRAM, SEQ }[t], t == 1 ? PF_NONBLOCK : 0, p);
		for (int i = 0; i < 2; i++) {
			struct ps_sockaddr_un a;
			uint32_t n = 0;
			want("both close-on-exec", flags_of(p[i]), PD_FD_CLOEXEC);
			want("both non-blocking", nonblocking(p[i]), t == 1);
			memset(&a, 0xee, sizeof(a));
			want("no name", ps_getsockname(p[i], &a, sizeof(a), &n), 0);
			want("is a family alone", n == 2 && a.family == UNIX && (uint8_t)a.path[0] == 0xee, 1);
			want("nor the other", ps_getpeername(p[i], &a, sizeof(a), &n), 0);
			want("... alone", n, 2);
		}
		want("one way", sends(p[0], "ab", 0), 2);
		gets_("came", p[1], 9, 0, "ab");
		want("the other", sends(p[1], "cd", 0), 2);
		gets_("came back", p[0], 9, 0, "cd");
		close(p[0]), close(p[1]);
	}

	// What is wrong, in the errors' order.
	for (uint32_t t = 0; t < 20; t++) {
		if (t == STREAM || t == DGRAM || t == SEQ)
			continue;
		want("no such type", ps_socket(UNIX, t, 0, 0, &fd), EINVAL);
		want("nor of a pair", ps_socketpair(UNIX, t, 0, 0, p), EINVAL);
	}
	want("Linux's flags in the type", ps_socket(INET, STREAM | 04000, 0, 0, &fd), EINVAL);
	want("no such flag", ps_socket(INET, STREAM, 0, 1, &fd), EINVAL);
	want("... of a pair", ps_socketpair(UNIX, STREAM, 0, PF_NONBLOCK | 1, p), EINVAL);
	want("the pointer before that", ps_socket(INET, 99, 0, 1, 0), EFAULT);
	want("... of a pair", ps_socketpair(UNIX, 99, 0, 1, OUTSIDE), EFAULT);
	for (int f = -1; f < 48; f++)
		if (f != UNIX && f != INET && f != PS_AF_INET6)
			want("no such family", ps_socket(f, DGRAM, 0, 0, &fd), EAFNOSUPPORT);
	want("no IPv6 here", ps_socket(PS_AF_INET6, STREAM, 0, 0, &fd), EAFNOSUPPORT);
	want("packets over TCP", ps_socket(INET, SEQ, 0, 0, &fd), ENOTSUP);
	want("a pair over TCP", ps_socketpair(INET, STREAM, 0, 0, p), ENOTSUP);
	want("... and IPv6", ps_socketpair(PS_AF_INET6, STREAM, 0, 0, p), ENOTSUP);
	want("a pair of no family", ps_socketpair(77, STREAM, 0, 0, p), EAFNOSUPPORT);
	want("UDP for a stream", ps_socket(INET, STREAM, PS_IPPROTO_UDP, 0, &fd), EPROTONOSUPPORT);
	want("ICMP for datagrams", ps_socket(INET, DGRAM, 1, 0, &fd), EPROTONOSUPPORT);
	want("no protocol", ps_socket(INET, STREAM, -1, 0, &fd), EPROTONOSUPPORT);
	want("one for a local socket", ps_socket(UNIX, STREAM, 1, 0, &fd), EPROTONOSUPPORT);
	want("... pair", ps_socketpair(UNIX, STREAM, 6, 0, p), EPROTONOSUPPORT);
	want("TCP by its name", ps_socket(INET, STREAM, PS_IPPROTO_TCP, 0, &fd), 0);
	want("protocol", option(fd, SOCKET, PS_SO_PROTOCOL), PS_IPPROTO_TCP);
	close(fd);
	want("UDP by its name", ps_socket(INET, DGRAM, PS_IPPROTO_UDP, 0, &fd), 0);
	close(fd);

	// No socket, and no descriptor.
	int file = open("/etc/hostname", O_RDONLY);
	uint32_t n;
	struct ps_sockaddr_in a = loopback(1);
	want("a file: bind", ps_bind(file, &a, 16), ENOTSOCK);
	want("a file: connect", ps_connect(file, &a, 16), ENOTSOCK);
	want("a file: listen", ps_listen(file, 1), ENOTSOCK);
	want("a file: accept", ps_accept(file, 0, 0, 0, 0, &fd), ENOTSOCK);
	want("a file: shutdown", ps_shutdown(file, 1), ENOTSOCK);
	want("a file: getsockname", ps_getsockname(file, 0, 0, &n), ENOTSOCK);
	want("a file: getpeername", ps_getpeername(file, 0, 0, 0), ENOTSOCK);
	want("a file: send", sends(file, "x", 0), -ENOTSOCK);
	want("a file: send, urgent", sends(file, "x", PS_MSG_OOB), -ENOTSOCK);
	want("a file: recv", recvs(file, 4, 0), -ENOTSOCK);
	want("a file: recv, urgent", recvs(file, 4, PS_MSG_OOB), -ENOTSOCK);
	want("a file: getsockopt", option(file, SOCKET, PS_SO_TYPE), -1000 - ENOTSOCK);
	want("a file: no such option", option(file, SOCKET, 999), -1000 - ENOTSOCK);
	want("a file: setsockopt", set(file, SOCKET, PS_SO_KEEPALIVE, 1), ENOTSOCK);
	want("a file: sockatmark", ps_sockatmark(file, &n), ENOTTY);
	want("99: bind", ps_bind(99, &a, 16), EBADF);
	want("99: accept", ps_accept(99, 0, 0, 0, 0, &fd), EBADF);
	want("99: send", sends(99, "x", 0), -EBADF);
	want("99: recv", recvs(99, 4, 0), -EBADF);
	want("99: sockatmark", ps_sockatmark(99, &n), EBADF);
	want("the host's own", recvs(512, 4, 0), -EBADF);
	want("... bind", ps_bind(512, &a, 16), EBADF);
	want("... getsockname", ps_getsockname(512, 0, 0, 0), EBADF);
	want("... sockatmark", ps_sockatmark(512, &n), EBADF);
	close(file);
	fd = sock(INET, STREAM, 0);
	want("shutdown of nothing", ps_shutdown(fd, 0), EINVAL);
	want("... of what is none", ps_shutdown(fd, 4), EINVAL);
	want("... without a connection", ps_shutdown(fd, 3), ENOTCONN);
	close(fd);
}

static void addresses(void)
{
	struct ps_sockaddr_in good = loopback(0), a;
	int fd = sock(INET, DGRAM, 0);
	uint32_t n = 77;
	char b[128];

	memset(&a, 0xee, sizeof(a));
	want("without an address", ps_getsockname(fd, &a, sizeof(a), &n), 0);
	want("it is the family and zeros", n == 16 && !memcmp(&a, &(struct ps_sockaddr_in){ .family = INET }, 16), 1);
	want("and no other end", ps_getpeername(fd, &a, sizeof(a), &n), ENOTCONN);
	for (int i = 0; i < 8; i++) {
		struct ps_sockaddr_in bad = good;
		struct ps_iovec v = { "x", 1 };
		bad.port = 1;
		bad.zero[i] = 1;
		struct ps_msg m = { .name = &bad, .namelen = 16, .iov = &v, .iovlen = 1 };
		// Before what is wrong with the descriptor, as any value.
		want("zero: bind", ps_bind(99, &bad, 16), EINVAL);
		want("zero: connect", ps_connect(99, &bad, 16), EINVAL);
		want("zero: sendto", ps_sendto(99, "x", 1, 0, &bad, 16, &n), EINVAL);
		want("zero: sendmsg", ps_sendmsg(99, &m, sizeof(m), 0, &n), EINVAL);
	}
	want("too short", ps_bind(fd, &good, 15), EINVAL);
	want("too short to have a family", ps_bind(fd, &good, 1), EINVAL);
	want("nothing", ps_bind(fd, 0, 0), EINVAL);
	want("NULL", ps_bind(fd, 0, 16), EFAULT);
	want("outside", ps_connect(fd, OUTSIDE, 17), EFAULT);
	for (uint32_t f = 0; f < 12; f++) {
		// All zeros but for that: Linux would take family 0 for its own.
		struct ps_sockaddr_in6 other = { .family = f };
		int t = sock(INET, STREAM, 0);
		if (f == INET || f == UNIX)
			continue;
		want("another family: bind", ps_bind(fd, &other, sizeof(other)), EAFNOSUPPORT);
		want("... of a stream", ps_bind(t, &other, sizeof(other)), EAFNOSUPPORT);
		want("another family: sendto", ps_sendto(fd, "x", 1, 0, &other, sizeof(other), &n), EAFNOSUPPORT);
		if (f)
			want("another family: connect", ps_connect(fd, &other, sizeof(other)), EAFNOSUPPORT);
		close(t);
	}
	want("a local address, as short as they may be", ps_bind(fd, &un, name("ab")), EAFNOSUPPORT);
	want("... to connect to", ps_connect(fd, &un, name("ab")), EAFNOSUPPORT);
	want("... to send to", ps_sendto(fd, "x", 1, 0, &un, name("ab"), &n), EAFNOSUPPORT);
	want("the port of a machine that is another", ps_bind(fd, &(struct ps_sockaddr_in){ .family = INET, .addr = { 192, 0, 2, 1 } }, 16), EADDRNOTAVAIL);
	// Linux gave it a port with the first connect().
	close(fd);
	fd = sock(INET, DGRAM, 0);
	want("bind", ps_bind(fd, &good, 16), 0);
	want("twice", ps_bind(fd, &good, 16), EINVAL);
	good.port = port_of(fd);
	want("a port", good.port != 0, 1);
	int fd2 = sock(INET, DGRAM, 0);
	want("another's", ps_bind(fd2, &good, 16), EADDRINUSE);

	// Cut to its place, and the length whole.
	memset(b, 0xee, sizeof(b));
	want("connect", ps_connect(fd2, &good, 16), 0);
	want("four bytes of one", ps_getpeername(fd2, b, 4, &n), 0);
	want("... of 16", n == 16 && b[0] == INET && !memcmp(b + 2, &good.port, 2) && (uint8_t)b[4] == 0xee, 1);
	want("no place", ps_getpeername(fd2, 0, 0, &n), 0);
	want("... and no length", ps_getpeername(fd2, 0, 0, 0), 0);
	want("a place without a length", ps_getpeername(fd2, b, 4, 0), EFAULT);
	want("one that is not there", ps_getpeername(fd2, 0, 4, &n), EFAULT);
	want("... and no socket", ps_getsockname(99, OUTSIDE, 128, &n), EFAULT);
	close(fd), close(fd2);

	// A local one is a file, from the working directory.
	struct pf_stat st;
	uint32_t old;
	pf_unlink(PF_CWD, "s1", 0);
	fd = sock(UNIX, DGRAM, 0);
	want("empty", ps_bind(fd, &un, 2), ENOENT);
	want("a NUL first", (un = (struct ps_sockaddr_un){ UNIX, "\0ab" }, ps_bind(fd, &un, 5)), ENOENT);
	want("... to connect to", ps_connect(fd, &un, 5), ENOENT);
	want("... to send to", ps_sendto(fd, "x", 1, 0, &un, 5, &n), ENOENT);
	memset(b, 'x', sizeof(b));
	b[0] = UNIX, b[1] = 0;
	want("too long", ps_bind(fd, b, 111), ENAMETOOLONG);
	want("a directory that is none", ps_bind(fd, &un, name("none/s1")), ENOENT);
	want("umask", pf_umask(027, &old), 0);
	want("bind to a file", ps_bind(fd, &un, name("s1")), 0);
	want("umask back", pf_umask(old, &old), 0);
	want("stat", pf_stat(PF_CWD, "s1", 0, &st, sizeof(st), &n), 0);
	want("a socket, its bits less the umask", st.mode, 0140750);
	want("its name, with a NUL", ps_getsockname(fd, b, sizeof(b), &n) || n != 5 || memcmp(b + 2, "s1", 3), 0);
	want("cut", ps_getsockname(fd, b, 3, &n) || n != 5, 0);
	fd2 = sock(UNIX, DGRAM, 0);
	want("a file that is there", ps_bind(fd2, &un, name("s1")), EADDRINUSE);
	un.path[2] = 0;
	want("a name that a NUL ends", ps_connect(fd2, &un, 5), 0);
	want("the other's name", ps_getpeername(fd2, b, sizeof(b), &n) || n != 5, 0);
	want("another's family, for a local one", ps_bind(fd2, &(struct ps_sockaddr_in){ .family = INET }, 16), EINVAL); // this host's
	close(fd);
	want("nobody there any more", sends(fd2, "x", 0), -ECONNREFUSED);
	want("the file stays", pf_stat(PF_CWD, "s1", 0, &st, sizeof(st), &n), 0);
	pf_unlink(PF_CWD, "s1", 0);
	close(fd2);
	// 108 bytes and no NUL: its length is told with one.
	fd = sock(UNIX, DGRAM, 0);
	memset(&un, 'y', sizeof(un));
	un.family = UNIX;
	want("the longest name", ps_bind(fd, &un, 110), 0);
	want("... is told", ps_getsockname(fd, b, sizeof(b), &n) || n != 111 || b[109] != 'y' || b[110], 0);
	close(fd);
	memcpy(b, un.path, 108), b[108] = 0;
	pf_unlink(PF_CWD, b, 0);
}

static void local(void)
{
	int32_t l = sock(UNIX, STREAM, 0), c = sock(UNIX, STREAM, 0), s = -1;
	uint32_t n = 77;
	char b[128];

	pf_unlink(PF_CWD, "l1", 0);
	want("listen without a name", ps_listen(l, 1), EINVAL);
	want("recv without a connection", recvs(c, 4, 0) == -EINVAL || recvs(c, 4, 0) == -ENOTCONN, 1);
	want("send", sends(c, "x", 0), -ENOTCONN);
	want("bind", ps_bind(l, &un, name("l1")), 0);
	want("nobody listens", ps_connect(c, &un, name("l1")), ECONNREFUSED);
	want("listen", ps_listen(l, 0), 0);
	want("again", ps_listen(l, -5), 0);
	want("it listens", option(l, SOCKET, PS_SO_ACCEPTCONN), 1);
	want("another type", ps_connect(sock(UNIX, DGRAM, 0), &un, name("l1")), EPROTOTYPE);
	want("no such file", ps_connect(c, &un, name("l2")), ENOENT);
	want("accept of no connection", ps_accept(c, 0, 0, 0, 0, &s), EINVAL);
	want("... of datagrams", ps_accept(sock(UNIX, DGRAM, 0), 0, 0, 0, 0, &s), ENOTSUP);
	want("connect", ps_connect(c, &un, name("l1")), 0);
	want("twice", ps_connect(c, &un, name("l1")), EISCONN);
	want("an address with a stream", ps_sendto(c, "x", 1, 0, &un, name("l1"), &n), EISCONN);
	// The backlog is full of one (this host's: 0 is 1).
	int c2 = sock(UNIX, STREAM, PF_NONBLOCK);
	want("too many wait", ps_connect(c2, &un, name("l1")), EAGAIN);
	fcntl(c2, F_SETFL, 0);
	alarm_in(100);
	want("... and a signal ends the wait", ps_connect(c2, &un, name("l1")), EINTR);
	want("it was the alarm", took(ALRM), 1);
	want("no flags but that one", ps_accept(l, 2, 0, 0, 0, &s), EINVAL);
	want("pointers before", ps_accept(l, 2, 0, 4, &n, &s), EFAULT);
	want("... all of them", ps_accept(l, 2, 0, 0, 0, 0), EFAULT);
	want("accept", ps_accept(l, PF_NONBLOCK, b, sizeof(b), &n, &s), 0);
	want("nobody by name", n, 2);
	want("its flags", flags_of(s) == PD_FD_CLOEXEC && nonblocking(s), 1);
	want("connect once there is place", ps_connect(c2, &un, name("l1")), 0);
	want("it was not nobody that connected to", ps_getpeername(c, b, sizeof(b), &n) || n != 5 || strcmp(b + 2, "l1"), 0);
	want("send", sends(s, "hello", 0), 5);
	want("a stream names nobody", ps_recvfrom(c, b, 5, 0, text, sizeof(text), &n, &(uint32_t){ 0 }) || n, 0);
	want("urgent", sends(c, "x", PS_MSG_OOB), -ENOTSUP);
	want("... to receive", recvs(c, 4, PS_MSG_OOB), -ENOTSUP);
	want("... has no mark", ps_sockatmark(c, &n), ENOTTY);
	want("shutdown", ps_shutdown(s, PS_SHUT_WR), 0);
	gets_("its end", c, 9, 0, "");
	want("the other way", sends(c, "x", 0), 1);
	want("no more", sends(s, "x", PS_MSG_NOSIGNAL), -EPIPE);
	close(s);
	want("broken off with a byte unread", recvs(c, 4, 0), -ECONNRESET);
	gets_("told once", c, 9, 0, "");
	close(c), close(c2), close(l);
	pf_unlink(PF_CWD, "l1", 0);

	// Datagrams.
	int d = sock(UNIX, DGRAM, 0), e = sock(UNIX, DGRAM, 0);
	pf_unlink(PF_CWD, "d1", 0), pf_unlink(PF_CWD, "d2", 0);
	want("bind", ps_bind(d, &un, name("d1")), 0);
	want("listen", ps_listen(d, 1), ENOTSUP);
	want("to nobody", sends(e, "x", 0), -ENOTCONN);
	want("sendto", ps_sendto(e, "one", 3, 0, &un, name("d1"), &n) || n != 3, 0);
	uint32_t got = 0;
	n = 77;
	want("from nobody", ps_recvfrom(d, b, 9, 0, text, 128, &n, &got) || got != 3 || n, 0);
	want("bind", ps_bind(e, &un, name("d2")), 0);
	want("sendto", ps_sendto(e, "two+", 4, 0, &un, name("d1"), &n), 0);
	want("nothing", ps_sendto(e, 0, 0, 0, &un, name("d1"), &n) || n, 0);
	n = 77;
	want("what has no place is gone", ps_recvfrom(d, b, 3, 0, text, 128, &n, &got) || got != 3 || n != 5 || strcmp(text + 2, "d2"), 0);
	want("a message of none", recvs(d, 4, PS_MSG_DONTWAIT), 0);
	want("and no more", recvs(d, 4, PS_MSG_DONTWAIT), -EAGAIN);
	want("connect", ps_connect(e, &un, name("d1")), 0);
	want("send", sends(e, "three", PS_MSG_EOR), 5);
	gets_("came, looked at", d, 9, PS_MSG_PEEK, "three");
	gets_("came", d, 9, PS_MSG_WAITALL, "three");
	want("undone", ps_connect(e, &(uint16_t){ PS_AF_UNSPEC }, 2), 0);
	want("to nobody again", sends(e, "x", 0), -ENOTCONN);
	static char big[2 << 20];
	want("too long", ps_sendto(e, big, 600000, 0, &un, name("d1"), &n), EMSGSIZE);
	want("longer than one request", ps_sendto(e, big, sizeof(big), 0, &un, name("d1"), &n), EMSGSIZE);
	close(d), close(e);
	pf_unlink(PF_CWD, "d1", 0), pf_unlink(PF_CWD, "d2", 0);
}

/* The client of `tcp`: another program. */
static int child(const char *port)
{
	struct ps_sockaddr_in to = loopback(atoi(port));
	int fd = sock(INET, STREAM, 0);

	want("child: connect", ps_connect(fd, &to, sizeof(to)), 0);
	want("child: connected", ps_connect(fd, &to, sizeof(to)), EISCONN);
	want("child: send", sends(fd, "data!", PS_MSG_OOB), 5);
	gets_("child: recv", fd, 9, 0, "ok");
	return fails ? 4 : 3;
}

static char *self;
static void tcp(void)
{
	int32_t l = bound(STREAM, 0), pid = -1, s = -1, c;
	struct ps_sockaddr_in a = loopback(port_of(l)), from;
	uint32_t n = 77, mark = 77;
	char port[8];

	// Another process, and urgent data.
	snprintf(port, sizeof(port), "%u", a.port);
	const char *argv[] = { self, "child", port, 0 };
	fflush(stdout);
	want("spawn", pp_spawn(&(struct pp_spawn){ .path = self, .argv = argv }, sizeof(struct pp_spawn), &pid), 0);
	want("accept", ps_accept(l, 0, &from, sizeof(from), &n, &s), 0);
	want("from", n == 16 && from.family == INET && from.port && from.addr[0] == 127 && from.addr[3] == 1, 1);
	want("not non-blocking", nonblocking(s), 0);
	gets_("up to the mark", s, 16, PS_MSG_WAITALL, "data"); // this host's: Linux ends it there
	want("the mark", ps_sockatmark(s, &mark) || mark != 1, 0);
	gets_("the urgent byte", s, 16, PS_MSG_OOB, "!");
	want("once", recvs(s, 16, PS_MSG_OOB), -EINVAL);
	want("send", sends(s, "ok", 0), 2);
	struct pp_status st;
	want("wait", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &n) || st.value != 3, 0);
	gets_("its end", s, 9, 0, "");
	close(s);

	// Preview 1's calls on what is made here.
	c = sock(INET, STREAM, 0);
	want("connect", ps_connect(c, &a, sizeof(a)), 0);
	__wasi_fdstat_t fs;
	__wasi_fd_t got;
	__wasi_size_t len;
	want("sock_accept", __wasi_sock_accept(l, __WASI_FDFLAGS_NONBLOCK, &got), 0);
	s = got;
	want("fdstat", __wasi_fd_fdstat_get(s, &fs) || fs.fs_filetype != __WASI_FILETYPE_SOCKET_STREAM || fs.fs_flags != __WASI_FDFLAGS_NONBLOCK, 0);
	want("close-on-exec", flags_of(s), PD_FD_CLOEXEC);
	want("read", read(s, text, 9) < 0 ? errno : 0, EAGAIN);
	want("write", write(c, "abcdef", 6), 6);
	struct pollfd pf = { s, POLLIN, 0 };
	want("poll", poll(&pf, 1, 5000) != 1 || pf.revents != POLLIN, 0);
	__wasi_roflags_t ro;
	want("sock_recv", __wasi_sock_recv(s, &(__wasi_iovec_t){ (uint8_t *)text, 2 }, 1, __WASI_RIFLAGS_RECV_PEEK, &len, &ro) || len != 2, 0);
	want("read", read(s, text, 3), 3);
	gets_("the rest", s, 9, 0, "def");
	want("sock_send", __wasi_sock_send(s, &(__wasi_ciovec_t){ (const uint8_t *)"xy", 2 }, 1, 0, &len) || len != 2, 0);
	gets_("came", c, 2, 0, "xy");
	want("sock_shutdown", __wasi_sock_shutdown(s, __WASI_SDFLAGS_WR), 0);
	want("the end", read(c, text, 9), 0);
	close(s), close(c);

	// The name of both ends; a connection broken off.
	int32_t p[2];
	tcp_pair(p);
	want("one's name is the other's peer", (ps_getsockname(p[0], &a, 16, &n), ps_getpeername(p[1], &from, 16, &n)) || memcmp(&a, &from, 16), 0);
	want("an address is not needed", ps_sendto(p[0], "x", 1, 0, &a, 16, &n) || n != 1, 0); // this host's: not looked at
	gets_("came", p[1], 9, 0, "x");
	want("linger", ps_setsockopt(p[0], SOCKET, PS_SO_LINGER, (int32_t[2]){ 1, 0 }, 8), 0);
	close(p[0]);
	want("reset", recvs(p[1], 4, 0), -ECONNRESET);
	gets_("told once", p[1], 4, 0, "");
	close(p[1]);
	c = sock(INET, STREAM, 0);
	want("recv without a connection", recvs(c, 4, 0), -ENOTCONN);
	want("send", sends(c, "x", PS_MSG_NOSIGNAL), -EPIPE);
	want("listen without a port", ps_listen(c, 1), 0);
	want("gets one", port_of(c) != 0, 1);
	want("connect of a listener", ps_connect(c, &a, 16), EISCONN);
	want("listen of datagrams", ps_listen(sock(INET, DGRAM, 0), 1), ENOTSUP);
	want("accept of datagrams", ps_accept(sock(INET, DGRAM, 0), 0, 0, 0, 0, &s), ENOTSUP);
	want("a port that is taken", ps_bind(sock(INET, STREAM, 0), &(struct ps_sockaddr_in){ .family = INET, .port = port_of(c) }, 16), EADDRINUSE);
	close(c), close(l);
}

/* TCP connections that do not wait, are refused, or are tried again. */
static void connects(void)
{
	int32_t l = bound(STREAM, 0), s = -1, c = sock(INET, STREAM, PF_NONBLOCK);
	struct ps_sockaddr_in a = loopback(port_of(l)), nobody;
	struct pollfd pf = { c, POLLOUT, 0 };

	want("connect", ps_connect(c, &a, 16), EINPROGRESS);
	want("writable", poll(&pf, 1, 5000) != 1 || !(pf.revents & POLLOUT), 0);
	want("SO_ERROR", option(c, SOCKET, PS_SO_ERROR), 0);
	want("accept", ps_accept(l, 0, 0, 0, 0, &s), 0);
	want("send", sends(c, "x", 0), 1);
	gets_("came", s, 4, 0, "x");
	close(c), close(s);

	int gone = bound(DGRAM, 0), t = sock(INET, STREAM, 0);
	close(gone);
	nobody = loopback(0);
	want("a port", ps_bind(t, &nobody, 16), 0);
	nobody.port = port_of(t); // nobody listens there
	c = sock(INET, STREAM, 0);
	want("refused", ps_connect(c, &nobody, 16), ECONNREFUSED);
	want("and again", ps_connect(c, &nobody, 16), ECONNREFUSED);
	want("then connected", ps_connect(c, &a, 16), 0);
	want("it is", ps_connect(c, &a, 16), EISCONN);
	close(c);
	c = sock(INET, STREAM, PF_NONBLOCK);
	want("not waited for", ps_connect(c, &nobody, 16), EINPROGRESS);
	pf = (struct pollfd){ c, POLLOUT, 0 };
	want("over", poll(&pf, 1, 5000), 1);
	want("refused, as SO_ERROR", option(c, SOCKET, PS_SO_ERROR), ECONNREFUSED);
	want("told once", option(c, SOCKET, PS_SO_ERROR), 0);
	want("the socket can connect again", ps_connect(c, &a, 16), EINPROGRESS);
	pf = (struct pollfd){ c, POLLOUT, 0 };
	want("over", poll(&pf, 1, 5000), 1);
	want("connected", ps_getpeername(c, 0, 0, 0), 0);
	close(c), close(t);
	want("no way there", ps_connect(sock(INET, STREAM, 0), &(struct ps_sockaddr_in){ .family = INET, .port = 1, .addr = { 255, 255, 255, 255 } }, 16), ENETUNREACH);

	// One that nobody answers: a backlog that is full drops what comes.
	int full = bound(STREAM, 0);
	want("listen", ps_listen(full, 0), 0);
	a = loopback(port_of(full));
	int more[8], waits = -1;
	for (int i = 0; i < 8; i++) {
		more[i] = sock(INET, STREAM, PF_NONBLOCK);
		want("connect", ps_connect(more[i], &a, 16), EINPROGRESS);
		if (poll(&(struct pollfd){ more[i], POLLOUT, 0 }, 1, 100) == 0 && waits < 0)
			waits = more[i];
	}
	want("one waits", waits >= 0, 1);
	want("still", ps_connect(waits, &a, 16), EALREADY);
	c = sock(INET, STREAM, 0);
	want("a time to send", set_time(c, PS_SO_SNDTIMEO, 200 * MS), 0);
	int64_t from = now_ms();
	want("is one to connect", ps_connect(c, &a, 16), EINPROGRESS);
	want("so long", now_ms() - from >= 190, 1);
	c = sock(INET, STREAM, 0);
	alarm_in(150);
	want("a signal ends the wait", ps_connect(c, &a, 16), EINTR);
	want("the alarm", took(ALRM), 1);
	// It goes on by itself: once there is place, it is connected (its next try is within seconds).
	for (int i = 0; i < 8; i++)
		close(more[i]);
	fcntl(full, F_SETFL, O_NONBLOCK);
	pf = (struct pollfd){ c, POLLOUT, 0 };
	int over = 0;
	// Those before it may take the place still, closed as they are.
	for (int i = 0; i < 150 && !over; i++) {
		while (!ps_accept(full, 0, 0, 0, 0, &s))
			close(s);
		over = poll(&pf, 1, 100);
	}
	want("it went on", over, 1);
	want("connected", ps_getpeername(c, 0, 0, 0), 0);
	close(c), close(full), close(l);
}

static void udp(void)
{
	int a = bound(DGRAM, 0), b = bound(DGRAM, 0), c = bound(DGRAM, 0);
	struct ps_sockaddr_in to_a = loopback(port_of(a)), to_b = loopback(port_of(b)), to_c = loopback(port_of(c)), from;
	uint32_t n, got;
	__wasi_fdstat_t fs;

	want("fdstat", __wasi_fd_fdstat_get(a, &fs) || fs.fs_filetype != __WASI_FILETYPE_SOCKET_DGRAM, 0);
	want("to nobody", sends(a, "x", 0), -EDESTADDRREQ);
	want("sendto", ps_sendto(a, "one", 3, 0, &to_b, 16, &n) || n != 3, 0);
	want("came", ps_recvfrom(b, text, 9, 0, &from, sizeof(from), &n, &got) || got != 3 || n != 16 || memcmp(&from, &to_a, 16), 0);
	want("an empty one", ps_sendto(a, 0, 0, 0, &to_b, 16, &n) || n, 0);
	want("came, cut address", ps_recvfrom(b, text, 9, PS_MSG_OOB, &from, 2, &n, &got) || got || n != 16, 0); // this host's: OOB not looked at
	want("urgent", ps_sendto(a, "xy", 2, PS_MSG_OOB, &to_b, 16, &n), ENOTSUP);
	want("no mark", ps_sockatmark(a, &n), ENOTTY);
	want("connect", ps_connect(a, &to_b, 16), 0);
	want("a stranger's", ps_sendto(c, "no", 2, 0, &to_a, 16, &n), 0);
	want("the friend's", ps_sendto(b, "yes", 3, 0, &to_a, 16, &n), 0);
	gets_("only one's", a, 9, 0, "yes");
	want("send", sends(a, "hi", 0), 2);
	gets_("came", b, 9, 0, "hi");
	want("one to another", ps_sendto(a, "c", 1, 0, &to_c, 16, &n), 0);
	gets_("came", c, 9, 0, "c");
	want("connect to another", ps_connect(a, &to_c, 16), 0);
	want("undo", ps_connect(a, &(struct ps_sockaddr_in){ .family = PS_AF_UNSPEC }, 16), 0);
	want("nobody", sends(a, "x", 0), -EDESTADDRREQ);
	want("no other end", ps_getpeername(a, 0, 0, 0), ENOTCONN);
	static char big[70000];
	want("too long", ps_sendto(a, big, sizeof(big), 0, &to_b, 16, &n), EMSGSIZE);
	want("to everybody", ps_sendto(a, "x", 1, 0, &(struct ps_sockaddr_in){ .family = INET, .port = 9, .addr = { 127, 255, 255, 255 } }, 16, &n), EACCES);
	want("... with leave", set(a, SOCKET, PS_SO_BROADCAST, 1), 0);
	want("done", ps_sendto(a, "x", 1, 0, &(struct ps_sockaddr_in){ .family = INET, .port = 9, .addr = { 127, 255, 255, 255 } }, 16, &n), 0);
	close(b);
	want("connect", ps_connect(c, &to_b, 16), 0);
	want("to who is gone", sends(c, "x", 0), 1);
	want("is told later", recvs(c, 4, 0), -ECONNREFUSED);
	close(a), close(c);
}

static struct ps_msg message(struct ps_iovec *v, uint32_t n, void *control, uint32_t len) { return (struct ps_msg){ .iov = v, .iovlen = n, .control = control, .controllen = len }; }
static int64_t send_fds(int s, const int32_t *fds, uint32_t n)
{
	_Alignas(4) char control[PS_CMSG_SPACE(300 * 4)];
	struct ps_cmsg h = { sizeof(h) + n * 4, SOCKET, PS_SCM_RIGHTS };
	struct ps_iovec v[3] = { { "x", 1 }, { 0, 0 }, { "yz", 2 } };
	struct ps_msg m = message(v, 3, control, PS_CMSG_SPACE(n * 4));
	uint32_t sent = 77;

	memcpy(control, &h, sizeof(h));
	memcpy(control + sizeof(h), fds, n * 4);
	m.flags = ~0u; // not read
	int32_t e = ps_sendmsg(s, &m, sizeof(m), 0, &sent);
	return e ? -(int64_t)e : sent;
}
static int open_fds(void)
{
	int n = 0;
	uint32_t f;
	for (int i = 0; i < 200; i++)
		n += !pd_getfd(i, &f);
	return n;
}
static void messages(void)
{
	int32_t p[2], q[2], fds[300], room[8], before;
	char a[2], b[9];
	uint32_t n;
	struct ps_iovec v[3] = { { a, 2 }, { 0, 0 }, { b, 8 } }, over = { OUTSIDE, 17 };
	struct ps_msg m;

	for (int t = 0; t < 3; t++) {
		pair((const uint32_t[]){ STREAM, DGRAM, SEQ }[t], 0, p);
		want("a pipe", pd_pipe(q, 0), 0);
		before = open_fds();
		want("two descriptors", send_fds(p[0], q, 2), 3);
		m = message(v, 3, room, sizeof(room));
		m.flags = 0xffff;
		want("recvmsg", ps_recvmsg(p[1], &m, sizeof(m), 0, &n) || n != 3 || memcmp(a, "xy", 2) || b[0] != 'z', 0);
		want("its struct", m.flags == 0 && m.controllen == 20 && m.namelen == 0, 1);
		want("its control data", room[0] == 20 && room[1] == SOCKET && room[2] == PS_SCM_RIGHTS, 1);
		want("close-on-exec", flags_of(room[3]) == 1 && flags_of(room[4]) == 1, 1);
		want("as good", write(room[4], "!", 1) != 1 || read(q[0], b, 9) != 1, 0);
		close(room[3]), close(room[4]);

		// Place for one of them, for none, and none given.
		for (uint32_t c = 0; c < 4; c++) {
			static const uint32_t size[] = { 16, 15, 12, 0 };
			want("send", send_fds(p[0], q, 2), 3);
			m = message(v, 3, c == 3 ? 0 : room, c == 3 ? 99 : size[c]);
			want("recvmsg", ps_recvmsg(p[1], &m, sizeof(m), 0, &n) || n != 3, 0);
			want("cut", m.flags, PS_MSG_CTRUNC);
			want("what there is", m.controllen, c ? 0 : 16);
			if (!c)
				close(room[3]);
			want("the others are closed", open_fds(), before);
		}
		want("send", send_fds(p[0], q, 2), 3);
		gets_("recvfrom closes them", p[1], 9, 0, "xyz");
		want("closed", open_fds(), before);

		// Not across from one message to another.
		want("send", sends(p[0], "ab", 0), 2);
		want("send", send_fds(p[0], q, 1), 3);
		want("send", sends(p[0], "cd", 0), 2);
		m = message(v, 3, room, sizeof(room));
		want("recvmsg", ps_recvmsg(p[1], &m, sizeof(m), PS_MSG_WAITALL, &n), 0);
		if (t) {
			want("a message", n == 2 && !m.controllen, 1);
			m = message(v, 3, room, sizeof(room));
			want("recvmsg", ps_recvmsg(p[1], &m, sizeof(m), PS_MSG_WAITALL, &n) || n != 3, 0);
		} else {
			want("the bytes up to those that they came with", n, 5);
		}
		want("with it", m.controllen, 16);
		close(room[3]);
		gets_("what was sent after", p[1], 9, 0, "cd");

		if (t) {
			m = message(v, 1, 0, 0);
			want("send", sends(p[0], "abc", 0), 3);
			want("recvmsg", ps_recvmsg(p[1], &m, sizeof(m), 0, &n) || n != 2 || m.flags != PS_MSG_TRUNC, 0);
		}
		close(p[0]), close(p[1]), close(q[0]), close(q[1]);
	}

	// What cannot be sent.
	pair(STREAM, 0, p);
	want("one that is not open", send_fds(p[0], (int32_t[]){ 99 }, 1), -EBADF);
	want("the host's own", send_fds(p[0], (int32_t[]){ 512 }, 1), -EBADF);
	int32_t dir;
	want("search", pf_open(PF_CWD, "/", PF_SEARCH, 0, &dir), 0);
	want("one that is only for paths", send_fds(p[0], &dir, 1), -EBADF);
	for (int i = 0; i < 300; i++)
		fds[i] = p[1];
	want("too many", send_fds(p[0], fds, 254), -EINVAL);
	int32_t t[2];
	tcp_pair(t);
	want("over TCP", send_fds(t[0], fds, 1), -EINVAL);
	int32_t c[1100] = { 16, SOCKET, 2, 1 };
	struct ps_iovec one = { "x", 1 };
	m = message(&one, 1, c, 16);
	want("another kind", ps_sendmsg(p[0], &m, sizeof(m), 0, &n), EINVAL);
	c[1] = 0, c[2] = PS_SCM_RIGHTS;
	want("another level", ps_sendmsg(p[0], &m, sizeof(m), 0, &n), EINVAL);
	c[1] = SOCKET;
	for (int l = 0; l < 12; l++) {
		c[0] = l;
		want("a length too short", ps_sendmsg(p[0], &m, sizeof(m), 0, &n), EINVAL);
	}
	c[0] = 17;
	want("... that goes beyond", ps_sendmsg(p[0], &m, sizeof(m), 0, &n), EINVAL);
	c[0] = 16, m.controllen = 4097;
	want("more than is looked at", ps_sendmsg(p[0], &m, sizeof(m), 0, &n), ENOBUFS);

	// The order: the size, each pointer, the values, its own.
	struct { struct ps_msg m; uint32_t more; } big = { .more = 1 };
	for (int r = 0; r < 2; r++) {
		int32_t (*call)(int32_t, struct ps_msg *, uint32_t, uint32_t, uint32_t *) = r ? ps_recvmsg : (void *)0;
#define CALL(m, size, flags, out) (r ? call(99, (void *)(m), size, flags, out) : ps_sendmsg(99, (const void *)(m), size, flags, out))
		const struct ps_msg bad[] = {
			{ .iov = OUTSIDE, .iovlen = 3 }, { .iovlen = 1 }, { .iov = v, .iovlen = 1u << 30 }, { .iov = &over, .iovlen = 1 }, { .name = OUTSIDE, .namelen = 17 },
			{ .name = v, .namelen = ~0u }, { .control = OUTSIDE, .controllen = 17 },
		};
		want("a short struct", CALL(&bad[0], 27, 0xffff, 0), EINVAL);
		for (unsigned i = 0; i < sizeof(bad) / sizeof(*bad); i++) {
			big.m = bad[i];
			want("a pointer", CALL(&big, sizeof(big), 0x8000, &n), EFAULT);
		}
		big.m = message(&one, 1, 0, 0);
		want("the result's", CALL(&big, sizeof(big), 0x8000, 0), EFAULT);
		want("a struct that is not there", CALL(0, 28, 0, &n), EFAULT);
		want("more than is known", CALL(&big, sizeof(big), 0, &n), EINVAL);
		want("no such flag", CALL(&big, 28, 0x8000, &n), EINVAL);
		want("the other's flag", CALL(&big, 28, r ? PS_MSG_NOSIGNAL : PS_MSG_PEEK, &n), EINVAL);
		static struct ps_iovec many[1025] = { { OUTSIDE, 99 } };
		big.m = message(many, 1025, 0, 0);
		want("too many buffers", CALL(&big, 28, 0, &n), EMSGSIZE);
		big.m = message(&one, 1, 0, 0);
		want("no descriptor", CALL(&big, 28, 0, &n), EBADF);
		big.m.controllen = 16;
		want("control that is not there", CALL(&big, 28, 0, &n), r ? EBADF : EFAULT);
	}
	for (uint32_t f = 1; f; f <<= 1) {
		if (!(f & (PS_MSG_OOB | PS_MSG_DONTROUTE | PS_MSG_DONTWAIT | PS_MSG_EOR | PS_MSG_NOSIGNAL)))
			want("not to send with", ps_sendto(99, "x", 1, f, 0, 0, &n), EINVAL);
		if (!(f & (PS_MSG_OOB | PS_MSG_PEEK | PS_MSG_DONTWAIT | PS_MSG_WAITALL)))
			want("not to receive with", ps_recvfrom(99, b, 1, f, 0, 0, 0, &n), EINVAL);
	}
	want("sendto: data", ps_sendto(99, OUTSIDE, 17, ~0u, 0, 0, &n), EFAULT);
	want("sendto: address", ps_sendto(99, "x", 1, ~0u, 0, 16, &n), EFAULT);
	want("sendto: result", ps_sendto(99, "x", 1, ~0u, 0, 0, 0), EFAULT);
	want("recvfrom: data", ps_recvfrom(99, 0, 1, ~0u, 0, 0, 0, &n), EFAULT);
	want("recvfrom: address", ps_recvfrom(99, b, 1, ~0u, b, 1, 0, &n), EFAULT);
	want("recvfrom: result", ps_recvfrom(99, b, 1, ~0u, 0, 0, 0, 0), EFAULT);

	// By name, and to the length of it.
	int d = bound(DGRAM, 0), e = bound(DGRAM, 0);
	struct ps_sockaddr_in to = loopback(port_of(d)), from;
	m = message(&one, 1, 0, 0);
	m.name = &to, m.namelen = 16;
	want("sendmsg", ps_sendmsg(e, &m, sizeof(m), 0, &n) || n != 1 || m.namelen != 16, 0);
	want("sendmsg", ps_sendmsg(e, &m, sizeof(m), 0, &n), 0);
	m = message(v, 1, 0, 0);
	m.name = &from, m.namelen = 4;
	want("recvmsg", ps_recvmsg(d, &m, sizeof(m), 0, &n) || n != 1 || m.namelen != 16 || from.family != INET, 0);
	m.name = 0, m.namelen = 55;
	want("recvmsg", ps_recvmsg(d, &m, sizeof(m), 0, &n) || m.namelen != 55, 0);
}

static void options(void)
{
	int32_t p[2], u[2], two[2] = { 77, 77 };
	int l = bound(STREAM, 0), d = sock(INET, DGRAM, 0);
	uint32_t n = 77;
	int64_t ns = -77;

	tcp_pair(p);
	pair(STREAM, 0, u);
	want("type", option(l, SOCKET, PS_SO_TYPE) == STREAM && option(d, SOCKET, PS_SO_TYPE) == DGRAM, 1);
	want("domain", option(l, SOCKET, PS_SO_DOMAIN) == INET && option(u[0], SOCKET, PS_SO_DOMAIN) == UNIX, 1);
	want("protocol", option(d, SOCKET, PS_SO_PROTOCOL) == 17 && option(u[0], SOCKET, PS_SO_PROTOCOL) == 0, 1);
	want("listens", option(l, SOCKET, PS_SO_ACCEPTCONN) == 1 && option(p[0], SOCKET, PS_SO_ACCEPTCONN) == 0, 1);
	want("error", option(p[0], SOCKET, PS_SO_ERROR), 0);
	want("least to send", option(p[0], SOCKET, PS_SO_SNDLOWAT) > 0, 1);
	static const int tells[] = { PS_SO_TYPE, PS_SO_ERROR, PS_SO_SNDLOWAT, PS_SO_ACCEPTCONN, PS_SO_PROTOCOL, PS_SO_DOMAIN };
	for (int i = 0; i < 6; i++)
		want("only tells", set(p[0], SOCKET, tells[i], 1), ENOPROTOOPT);
	static const int on_off[] = { PS_SO_REUSEADDR, PS_SO_DONTROUTE, PS_SO_BROADCAST, PS_SO_KEEPALIVE, PS_SO_OOBINLINE, PS_SO_REUSEPORT, PS_SO_DEBUG };
	for (int i = 0; i < 7; i++) {
		int fd = on_off[i] == PS_SO_BROADCAST ? d : p[0];
		want("off", option(fd, SOCKET, on_off[i]), 0);
		want("set on", set(fd, SOCKET, on_off[i], 5), 0);
		want("on", option(fd, SOCKET, on_off[i]), 1);
		want("set off", set(fd, SOCKET, on_off[i], 0), 0);
		want("off again", option(fd, SOCKET, on_off[i]), 0);
	}
	want("not of a local one", set(u[0], SOCKET, PS_SO_REUSEPORT, 1), ENOPROTOOPT); // this host's
	for (int o = PS_SO_SNDBUF; o <= PS_SO_RCVBUF; o++) {
		want("set a size", set(p[0], SOCKET, o, 20000), 0);
		want("told as it was set", option(p[0], SOCKET, o), 20000);
		want("the least", set(p[0], SOCKET, o, 1) || option(p[0], SOCKET, o) < 1, 0);
	}
	want("least to receive", option(p[0], SOCKET, PS_SO_RCVLOWAT), 1);
	want("set", set(p[0], SOCKET, PS_SO_RCVLOWAT, 3) || option(p[0], SOCKET, PS_SO_RCVLOWAT) != 3, 0);
	want("linger", ps_setsockopt(p[0], SOCKET, PS_SO_LINGER, (int32_t[2]){ 7, 9 }, 8), 0);
	want("told", ps_getsockopt(p[0], SOCKET, PS_SO_LINGER, two, 8, &n) || n != 8 || two[0] != 1 || two[1] != 9, 0);
	want("half of one", ps_setsockopt(p[0], SOCKET, PS_SO_LINGER, two, 4), EINVAL);
	want("off", ps_setsockopt(p[0], SOCKET, PS_SO_LINGER, (int32_t[2]){ 0, 0 }, 8), 0);
	for (int o = PS_SO_RCVTIMEO; o <= PS_SO_SNDTIMEO; o++) {
		want("for ever", ps_getsockopt(p[0], SOCKET, o, &ns, 8, &n) || n != 8 || ns, 0);
		want("a time", set_time(p[0], o, 2500 * MS) || ps_getsockopt(p[0], SOCKET, o, &ns, 8, &n) || ns != 2500 * (int64_t)MS, 0);
		// This host's: a step of the kernel's clock is the least.
		want("the shortest", set_time(p[0], o, 1) || ps_getsockopt(p[0], SOCKET, o, &ns, 8, &n) || ns <= 0 || ns > 20 * (int64_t)MS, 0);
		want("less than none", set_time(p[0], o, -1), EDOM);
		want("half of one", set(p[0], SOCKET, o, 5), EINVAL);
		want("for ever", set_time(p[0], o, 0), 0);
	}
	want("nodelay", set(p[0], PS_IPPROTO_TCP, PS_TCP_NODELAY, 3) || option(p[0], PS_IPPROTO_TCP, PS_TCP_NODELAY) != 1, 0);
	want("not of UDP", set(d, PS_IPPROTO_TCP, PS_TCP_NODELAY, 1), ENOPROTOOPT);
	want("... to tell", option(d, PS_IPPROTO_TCP, PS_TCP_NODELAY), -1000 - ENOPROTOOPT);
	want("nor of a local one", set(u[0], PS_IPPROTO_TCP, PS_TCP_NODELAY, 1), ENOPROTOOPT);
	want("... to tell", option(u[0], PS_IPPROTO_IP, PS_IP_TTL), -1000 - ENOPROTOOPT);

	want("ttl", set(p[0], PS_IPPROTO_IP, PS_IP_TTL, 9) || option(p[0], PS_IPPROTO_IP, PS_IP_TTL) != 9, 0);
	for (int i = 0; i < 3; i++)
		want("no ttl", set(d, PS_IPPROTO_IP, PS_IP_TTL, (int[]){ -1, 0, 256 }[i]), EINVAL);
	want("multicast ttl", set(d, PS_IPPROTO_IP, PS_IP_MULTICAST_TTL, 0) || option(d, PS_IPPROTO_IP, PS_IP_MULTICAST_TTL), 0);
	want("the host's", set(d, PS_IPPROTO_IP, PS_IP_MULTICAST_TTL, -1) || option(d, PS_IPPROTO_IP, PS_IP_MULTICAST_TTL) != 1, 0);
	want("too much", set(d, PS_IPPROTO_IP, PS_IP_MULTICAST_TTL, 256), EINVAL);
	want("loop", option(d, PS_IPPROTO_IP, PS_IP_MULTICAST_LOOP), 1);
	want("off", set(d, PS_IPPROTO_IP, PS_IP_MULTICAST_LOOP, 0) || option(d, PS_IPPROTO_IP, PS_IP_MULTICAST_LOOP), 0);
	want("neither", set(d, PS_IPPROTO_IP, PS_IP_MULTICAST_LOOP, 2), EINVAL);
	want("on", set(d, PS_IPPROTO_IP, PS_IP_MULTICAST_LOOP, 1), 0);
	const uint8_t lo[4] = { 127, 0, 0, 1 }, other[4] = { 192, 0, 2, 1 };
	uint8_t at[4] = { 9 };
	want("interface", ps_setsockopt(d, PS_IPPROTO_IP, PS_IP_MULTICAST_IF, lo, 4) || ps_getsockopt(d, PS_IPPROTO_IP, PS_IP_MULTICAST_IF, at, 4, &n) || n != 4 || memcmp(at, lo, 4), 0);
	want("none", ps_setsockopt(d, PS_IPPROTO_IP, PS_IP_MULTICAST_IF, other, 4), EADDRNOTAVAIL);
	uint8_t group[2][4] = { { 239, 1, 2, 3 }, { 127, 0, 0, 1 } };
	struct ps_sockaddr_in any = { .family = INET };
	want("bind", ps_bind(d, &any, 16), 0);
	want("join", ps_setsockopt(d, PS_IPPROTO_IP, PS_IP_ADD_MEMBERSHIP, group, 8), 0);
	want("twice", ps_setsockopt(d, PS_IPPROTO_IP, PS_IP_ADD_MEMBERSHIP, group, 8), EADDRINUSE);
	struct ps_sockaddr_in to = { .family = INET, .port = port_of(d), .addr = { 239, 1, 2, 3 } };
	want("send to it", ps_sendto(d, "all", 3, 0, &to, 16, &n), 0);
	gets_("comes back", d, 9, 0, "all");
	want("can only be set", option(d, PS_IPPROTO_IP, PS_IP_ADD_MEMBERSHIP), -1000 - ENOPROTOOPT);
	want("leave", ps_setsockopt(d, PS_IPPROTO_IP, PS_IP_DROP_MEMBERSHIP, group, 8), 0);
	want("twice", ps_setsockopt(d, PS_IPPROTO_IP, PS_IP_DROP_MEMBERSHIP, group, 8), EADDRNOTAVAIL);
	memcpy(group[1], other, 4);
	want("no interface", ps_setsockopt(d, PS_IPPROTO_IP, PS_IP_ADD_MEMBERSHIP, group, 8), ENODEV);
	group[0][0] = 10;
	want("no group", ps_setsockopt(d, PS_IPPROTO_IP, PS_IP_ADD_MEMBERSHIP, group, 8), EINVAL);
	want("... to leave", ps_setsockopt(d, PS_IPPROTO_IP, PS_IP_DROP_MEMBERSHIP, group, 8), EINVAL);
	want("not for a stream", ps_setsockopt(p[0], PS_IPPROTO_IP, PS_IP_ADD_MEMBERSHIP, group, 8), ENOPROTOOPT);
	want("... to tell", option(p[0], PS_IPPROTO_IP, PS_IP_MULTICAST_TTL), -1000 - ENOPROTOOPT);
	want("IPv6's", set(d, PS_IPPROTO_IPV6, PS_IPV6_V6ONLY, 1), ENOPROTOOPT);
	// Linux's: SO_PASSCRED, TCP_MAXSEG, IP_TOS.
	want("another's", option(u[0], SOCKET, 16) == -1000 - ENOPROTOOPT && option(p[0], 6, 2) == -1000 - ENOPROTOOPT && option(p[0], 0, 1) == -1000 - ENOPROTOOPT, 1);
	want("... to set", set(u[0], SOCKET, 16, 1), ENOPROTOOPT);

	// As much as there is place for.
	memset(two, 0xee, sizeof(two));
	want("two bytes of it", ps_getsockopt(l, SOCKET, PS_SO_TYPE, two, 2, &n) || n != 2 || two[0] != (int32_t)0xeeee0001, 0);
	want("no place", ps_getsockopt(l, SOCKET, PS_SO_TYPE, 0, 0, &n) || n, 0);
	want("more", ps_getsockopt(l, SOCKET, PS_SO_TYPE, two, 8, &n) || n != 4 || two[1] != (int32_t)0xeeeeeeee, 0);
	want("nowhere", ps_getsockopt(99, SOCKET, 999, 0, 4, &n), EFAULT);
	want("no length", ps_getsockopt(99, SOCKET, 999, two, 4, 0), EFAULT);
	want("nothing to set", ps_setsockopt(99, SOCKET, 999, 0, 4), EFAULT);
	want("too short", ps_setsockopt(l, SOCKET, PS_SO_KEEPALIVE, two, 3), EINVAL);

	// Several at one address.
	struct ps_sockaddr_in same = loopback(0);
	int a = sock(INET, DGRAM, 0), b = sock(INET, DGRAM, 0);
	want("reuse", set(a, SOCKET, PS_SO_REUSEPORT, 1) | set(b, SOCKET, PS_SO_REUSEPORT, 1), 0);
	want("one", ps_bind(a, &same, 16), 0);
	same.port = port_of(a);
	want("two", ps_bind(b, &same, 16), 0);
}

static void urgent(void)
{
	int32_t p[2];
	uint32_t at = 77;

	tcp_pair(p);
	want("no mark yet", ps_sockatmark(p[1], &at) || at, 0);
	want("nowhere to tell", ps_sockatmark(99, 0), EFAULT);
	want("none", recvs(p[1], 4, PS_MSG_OOB), -EINVAL);
	want("send", sends(p[0], "abc!", PS_MSG_OOB), 4);
	want("and more", sends(p[0], "def", 0), 3);
	want("poll", poll(&(struct pollfd){ p[1], POLLIN, 0 }, 1, 5000), 1);
	gets_("up to it, looked at", p[1], 9, PS_MSG_PEEK | PS_MSG_WAITALL, "abc");
	gets_("up to it", p[1], 9, 0, "abc");
	want("the mark", ps_sockatmark(p[1], &at) || at != 1, 0);
	gets_("past it", p[1], 9, 0, "def");
	want("no more", ps_sockatmark(p[1], &at) || at, 0);
	want("in line", set(p[1], SOCKET, PS_SO_OOBINLINE, 1), 0);
	want("send", sends(p[0], "gh!", PS_MSG_OOB), 3);
	gets_("up to it", p[1], 9, 0, "gh");
	want("the mark", ps_sockatmark(p[1], &at) || at != 1, 0);
	gets_("with the other", p[1], 9, 0, "!");
	want("not by itself", recvs(p[1], 4, PS_MSG_OOB), -EINVAL);
	struct ps_iovec v = { text, 9 };
	struct ps_msg m = message(&v, 1, 0, 0);
	want("by itself", set(p[1], SOCKET, PS_SO_OOBINLINE, 0) || sends(p[0], "?", PS_MSG_OOB) != 1, 0);
	want("recvmsg", ps_recvmsg(p[1], &m, sizeof(m), PS_MSG_OOB, &at) || at != 1 || m.flags != PS_MSG_OOB || text[0] != '?', 0);
}

/* Waits, what ends them, and what they answer then. */
static void waits(void)
{
	int32_t p[2], u[2], made = -77;
	uint32_t n = 77, len = 77;
	int l = bound(STREAM, 0), d = bound(DGRAM, 0);
	int64_t from;

	tcp_pair(p);
	pair(STREAM, 0, u);
	want("DONTWAIT", recvs(p[0], 4, PS_MSG_DONTWAIT), -EAGAIN);
	// With nothing it is EINTR, in each that waits.
	alarm_in(50);
	want("recvfrom", recvs(p[0], 4, 0), -EINTR);
	want("alarm", took(ALRM), 1);
	alarm_in(50);
	want("... all", recvs(u[0], 4, PS_MSG_WAITALL), -EINTR);
	want("alarm", took(ALRM), 1);
	alarm_in(50);
	want("... a datagram", recvs(d, 4, 0), -EINTR);
	want("alarm", took(ALRM), 1);
	alarm_in(50);
	want("accept", ps_accept(l, 0, 0, 0, 0, &made), EINTR);
	want("alarm", took(ALRM), 1);
	want("not written", made, -77);
	struct ps_iovec v = { text, 9 };
	struct ps_msg m = message(&v, 1, 0, 0);
	alarm_in(50);
	want("recvmsg", ps_recvmsg(u[0], &m, sizeof(m), 0, &n), EINTR);
	want("alarm", took(ALRM), 1);
	alarm_in(50);
	want("fd_read", read(p[0], text, 4) < 0 ? errno : 0, EINTR);
	want("alarm", took(ALRM), 1);
	// After some bytes, how many.
	want("send", sends(p[1], "ab", 0), 2);
	alarm_in(80);
	want("some", ps_recvfrom(p[0], text, 8, PS_MSG_WAITALL, un.path, 100, &len, &n) || n != 2 || len, 0);
	want("alarm", took(ALRM), 1);
	int32_t control[4];
	want("send", sends(u[1], "c", 0), 1);
	m = message(&v, 1, control, 16);
	m.name = &un, m.namelen = 100, m.flags = 99;
	alarm_in(80);
	want("... of a message", ps_recvmsg(u[0], &m, sizeof(m), PS_MSG_WAITALL, &n) || n != 1 || m.namelen || m.controllen || m.flags, 0);
	want("alarm", took(ALRM), 1);
	want("send", sends(p[1], "xy", 0), 2);
	alarm_in(80);
	gets_("... that a peek saw", p[0], 8, PS_MSG_WAITALL | PS_MSG_PEEK, "xy");
	want("alarm", took(ALRM), 1);
	gets_("and leaves", p[0], 8, 0, "xy");

	// Times.
	want("a time", set_time(p[0], PS_SO_RCVTIMEO, 100 * MS) | set_time(l, PS_SO_RCVTIMEO, 100 * MS), 0);
	from = now_ms();
	want("is over", recvs(p[0], 4, 0), -EAGAIN);
	want("after so long", now_ms() - from >= 95, 1);
	want("... of accept", ps_accept(l, 0, 0, 0, 0, &made), EAGAIN);
	want("... of fd_read", read(p[0], text, 4) < 0 ? errno : 0, EAGAIN);
	want("send", sends(p[1], "abc", 0), 3);
	gets_("after some bytes, how many", p[0], 8, PS_MSG_WAITALL, "abc");
	want("least", set(p[0], SOCKET, PS_SO_RCVLOWAT, 3), 0);
	want("send", sends(p[1], "ab", 0), 2);
	from = now_ms();
	gets_("fewer than the least, after that time", p[0], 8, 0, "ab");
	want("so long", now_ms() - from >= 95, 1);
	want("for ever", set_time(p[0], PS_SO_RCVTIMEO, 0), 0);
	want("send", sends(p[1], "abc", 0), 3);
	gets_("the least", p[0], 8, 0, "abc");
	want("send", sends(p[1], "a", 0), 1);
	gets_("all of a smaller place", p[0], 1, 0, "a");
	want("least", set(p[0], SOCKET, PS_SO_RCVLOWAT, 1), 0);

	// What sends: as much as there is place for, or all.
	static char big[3 << 20];
	uint32_t sent = 0;
	for (int i = 0; i < 2; i++) {
		int a = i ? u[1] : p[1], b = i ? u[0] : p[0];
		want("some of it", ps_sendto(a, big, sizeof(big), PS_MSG_DONTWAIT, 0, 0, &sent) || !sent || sent == sizeof(big), 0);
		want("a time to send", set_time(a, PS_SO_SNDTIMEO, 100 * MS), 0);
		for (int k = 0; k < 50 && !ps_sendto(a, big, sizeof(big), 0, 0, 0, &n); k++)
			sent += n;
		// TCP may find a place for single bytes yet.
		for (int k = 0; k < 100 && !ps_sendto(a, big, 1000, PS_MSG_DONTWAIT, 0, 0, &n); k++)
			sent += n;
		for (int k = 0; k < 10000 && sends(a, "x", PS_MSG_DONTWAIT) == 1; k++)
			sent++;
		want("full", sends(a, "x", 0), -EAGAIN);
		want("for ever", set_time(a, PS_SO_SNDTIMEO, 0), 0);
		alarm_in(50);
		want("a signal", sends(a, "x", 0), -EINTR);
		want("alarm", took(ALRM), 1);
		alarm_in(50);
		want("... in fd_write", write(a, "x", 1) < 0 ? errno : 0, EINTR);
		want("alarm", took(ALRM), 1);
		want("all of it", ps_recvfrom(b, big, sent, PS_MSG_WAITALL, 0, 0, 0, &n) || n != sent, 0);
		want("and no more", recvs(b, 4, PS_MSG_DONTWAIT), -EAGAIN);
	}
	// The end is one, too.
	want("send", sends(p[1], "ab", 0), 2);
	want("shutdown", ps_shutdown(p[1], PS_SHUT_WR), 0);
	gets_("up to the end, looked at", p[0], 9, PS_MSG_PEEK | PS_MSG_WAITALL, "ab");
	gets_("up to the end", p[0], 9, PS_MSG_WAITALL, "ab");
	// And an error, which the next call tells.
	tcp_pair(p);
	want("send", sends(p[1], "ab", 0), 2);
	gets_("a byte", p[0], 1, 0, "a");
	want("linger", ps_setsockopt(p[1], SOCKET, PS_SO_LINGER, (int32_t[2]){ 1, 0 }, 8), 0);
	close(p[1]);
	int64_t first = recvs(p[0], 9, PS_MSG_WAITALL);
	want("an error after what came", first == 1 ? recvs(p[0], 9, 0) : first, -ECONNRESET);
}

/* SIGPIPE: for a stream alone, and if it is asked for. */
static void pipes(void)
{
	int32_t s[2], q[2], t = sock(INET, STREAM, 0);
	uint32_t n;
	struct ps_iovec v = { "x", 1 };
	struct ps_msg m = message(&v, 1, 0, 0);

	want("catch", pp_sigaction(PIPE, PP_SIG_CATCH, 0), 0);
	pair(STREAM, 0, s);
	pair(SEQ, 0, q);
	close(s[1]), close(q[1]);
	want("told not to", sends(s[0], "x", PS_MSG_NOSIGNAL), -EPIPE);
	want("none", took(PIPE), 0);
	want("sendto", sends(s[0], "x", 0), -EPIPE);
	want("one", took(PIPE), 1);
	want("sendmsg", ps_sendmsg(s[0], &m, sizeof(m), 0, &n), EPIPE);
	want("one", took(PIPE), 1);
	want("of TCP without a connection", sends(t, "x", 0), -EPIPE);
	want("one", took(PIPE), 1);
	want("packets", sends(q[0], "x", 0), -EPIPE);
	want("none", took(PIPE), 0);
	want("fd_write", write(s[0], "x", 1) < 0 ? errno : 0, EPIPE);
	__wasi_size_t len;
	want("sock_send", __wasi_sock_send(s[0], &(__wasi_ciovec_t){ (const uint8_t *)"x", 1 }, 1, 0, &len), EPIPE);
	want("none", took(PIPE), 0);
	want("sendto", sends(s[0], "x", 0), -EPIPE);
	struct pp_siginfo si;
	want("sigwait", pp_sigwait(PP_SIGBIT(PIPE), 0, &si, sizeof(si), &n), 0);
	want("from no process", si.signal == PIPE && si.code == PP_SI_OTHER, 1);
}

/* A listener that children have, and a message between processes. */
static void processes(void)
{
	int32_t p[2], pid[2], l = bound(STREAM, 0), made = -1;
	uint32_t n;
	struct pp_status st;

	pair(STREAM, 0, p);
	struct pp_action acts[] = { { .op = PP_DUP2, .fd = 5, .arg = (uint32_t)p[1] }, { .op = PP_DUP2, .fd = 6, .arg = (uint32_t)l } };
	const char *argv[] = { self, "peer", 0 };
	fflush(stdout);
	for (int i = 0; i < 2; i++)
		want("spawn", pp_spawn(&(struct pp_spawn){ .path = self, .argv = argv, .actions = acts, .n_actions = 2 }, sizeof(struct pp_spawn), &pid[i]), 0);
	struct ps_sockaddr_in a = loopback(port_of(l));
	// Each takes one connection, and sends it here.
	for (int i = 0; i < 2; i++) {
		int32_t room[4], c = sock(INET, STREAM, 0);
		want("connect", ps_connect(c, &a, 16), 0);
		struct ps_iovec v = { text, 9 };
		struct ps_msg m = message(&v, 1, room, 16);
		want("recvmsg", ps_recvmsg(p[0], &m, sizeof(m), 0, &n) || n != 3 || m.controllen != 16, 0);
		made = room[3];
		want("send", sends(c, "through", 0), 7);
		gets_("came", made, 99, 0, "through");
		want("back", sends(made, "back", 0), 4);
		gets_("came back", c, 99, 0, "back");
		close(made), close(c);
	}
	for (int i = 0; i < 2; i++)
		want("a child's end", pp_wait(PP_P_PID, pid[i], PP_WAIT_EXITED, &st, sizeof(st), &n) || st.value, 0);
	// Without those actions it has none of them: they are close-on-exec.
	const char *none[] = { self, "none", 0 };
	want("spawn", pp_spawn(&(struct pp_spawn){ .path = self, .argv = none }, sizeof(struct pp_spawn), pid), 0);
	want("a child has none", pp_wait(PP_P_PID, pid[0], PP_WAIT_EXITED, &st, sizeof(st), &n) || st.value, 0);
}
static int peer(void)
{
	int32_t made = -1;

	want("peer: accept", ps_accept(6, 0, 0, 0, 0, &made), 0);
	want("peer: send", send_fds(5, &made, 1), 3);
	return fails;
}
static int none(void)
{
	uint32_t v;
	int found = 0;

	// 3 is "/".
	for (int fd = 4; fd < 40; fd++)
		found += ps_getsockopt(fd, SOCKET, PS_SO_TYPE, &v, 4, &v) != EBADF;
	return found;
}

static void interfaces(void)
{
	struct ps_interface all[32];
	uint32_t n = 77, lo = 0;

	want("no place", ps_interfaces(0, 0, &n), ERANGE);
	want("so many", n >= 1 && n <= 32, 1);
	uint32_t count = n;
	memset(all, 0xee, sizeof(all));
	want("too few", ps_interfaces(all, count - 1, &n), ERANGE);
	want("not written", all[0].index, 0xeeeeeeee);
	want("all", ps_interfaces(all, 32, &n) || n != count, 0);
	for (uint32_t i = 0; i < n; i++) {
		want("a number and a name", all[i].index > 0 && all[i].name[0] && !all[i].name[15], 1);
		lo |= !strcmp(all[i].name, "lo");
	}
	want("loopback", lo, 1);
	want("nowhere to count", ps_interfaces(all, 32, 0), EFAULT);
	want("no place that is one", ps_interfaces(0, 1, &n), EFAULT);
	want("more than there can be", ps_interfaces(all, ~0u, &n), EFAULT);
}

/* As nobody, of a socket that root has bound (argv[2]). */
static const char *other = "";
static void denied(void)
{
	want("connect", ps_connect(sock(UNIX, STREAM, 0), &un, name(other)), EACCES);
	want("bind", ps_bind(sock(UNIX, STREAM, 0), &un, name("/root/x")), EACCES);
	want("debug", set(sock(INET, STREAM, 0), SOCKET, PS_SO_DEBUG, 1), EACCES);
}
static void root(void)
{
	want("bind", ps_bind(sock(UNIX, STREAM, 0), &un, name("root")), 0);
}

#ifdef LINUX
/* One set of descriptors, with what the Linux module can turn on. */
static void both(void)
{
	enum { NR_close = 57, NR_sendto = 206, NR_setsockopt = 208, NR_getsockopt = 209, PASSCRED = 16 };
	int32_t p[2], q[2], room[8];
	char b[9];
	uint32_t n;

	pair(DGRAM, 0, p);
	want("sendto", lx_call(NR_sendto, lx_imm(p[0]), lx_in("ab", 2), lx_imm(2), lx_imm(0), lx_imm(0), lx_imm(0)), 2);
	gets_("came", p[1], 9, 0, "ab");
	int32_t type = 0, size = 4;
	want("getsockopt", lx_call(NR_getsockopt, lx_imm(p[1]), lx_imm(1), lx_imm(3), lx_out(&type, 4), lx_inout(&size, 4)) || type != DGRAM, 0);
	// Credentials come with each message then, which are nothing here.
	want("SO_PASSCRED", lx_call(NR_setsockopt, lx_imm(p[1]), lx_imm(1), lx_imm(PASSCRED), lx_in(&(int32_t){ 1 }, 4), lx_imm(4)), 0);
	want("a pipe", pd_pipe(q, 0), 0);
	for (int i = 0; i < 2; i++) {
		struct ps_iovec v = { b, 9 };
		struct ps_msg m = message(&v, 1, room, 16);
		want("send", i ? sends(p[0], "x", 0) : send_fds(p[0], q, 1), i ? 1 : 3);
		want("recvmsg", ps_recvmsg(p[1], &m, sizeof(m), 0, &n) || m.controllen != (i ? 0 : 16) || m.flags, 0);
	}
	// One of its names, that is no file's.
	int d = sock(UNIX, DGRAM, 0);
	want("bind", lx_call(200, lx_imm(d), lx_in("\1\0\0abc", 6), lx_imm(6)), 0);
	want("told as it is", ps_getsockname(d, b, 9, &n) || n != 6 || b[2] || b[3] != 'a', 0);
	want("close", lx_call(NR_close, lx_imm(d)), 0);
	want("closed", ps_getsockname(d, b, 9, &n), EBADF);
}
#endif

int main(int argc, char **argv)
{
	static const struct { const char *name; void (*f)(void); } modes[] = {
		{ "make", make }, { "addresses", addresses }, { "local", local }, { "tcp", tcp }, { "connects", connects }, { "udp", udp }, { "messages", messages },
		{ "options", options }, { "urgent", urgent }, { "waits", waits }, { "pipes", pipes }, { "processes", processes }, { "interfaces", interfaces },
		{ "denied", denied }, { "root", root },
#ifdef LINUX
		{ "both", both },
#endif
	};
	const char *mode = argc > 1 ? argv[1] : "";

	self = argv[0];
	if (argc > 2)
		other = argv[2];
	setvbuf(stdout, 0, _IOLBF, 0);
	if (!strcmp(mode, "child"))
		return child(argv[2]);
	if (!strcmp(mode, "peer"))
		return peer();
	if (!strcmp(mode, "none"))
		return none();
	for (unsigned i = 0; i < sizeof(modes) / sizeof(*modes); i++)
		if (!strcmp(mode, modes[i].name)) {
			modes[i].f();
			return done(mode);
		}
	return 2;
}
