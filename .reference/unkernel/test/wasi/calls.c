// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// A call-heavy wasm32-wasi test program for kwwasi (test/wasi-binfmt.ts):
// N small requests to kwwasi, to measure the cost of one.
//   calls.wasm write N        N one-byte write()s to stdout
//   calls.wasm pread N FILE   N 16-byte pread()s of FILE at offset 0
//   calls.wasm stat N PATH    N stat()s of PATH
//   calls.wasm copy N         stdin to stdout with one N-byte buffer (large
//                             reads and writes)
//   calls.wasm reread N FILE  N 16-byte read()s of FILE, each after a seek to 0
//   calls.wasm nbread         one read() of a nonblocking stdin: prints
//                             "EAGAIN" or "read N"
//   calls.wasm own            every call that takes a descriptor, on those from
//                             512 to 639, where kwwasi has its own: EBADF
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>
#include <wasi/api.h>

static int bad(const char *what, int fd, int e)
{
	if (e == __WASI_ERRNO_BADF)
		return 0;
	printf("%s of %d: %d\n", what, fd, e);
	return 1;
}

static int own(void)
{
	static uint8_t b[256];
	__wasi_iovec_t in = { b, 16 };
	__wasi_ciovec_t out = { b, 16 };
	__wasi_size_t n;
	__wasi_roflags_t ro;
	__wasi_filesize_t pos;
	__wasi_filestat_t st;
	__wasi_fdstat_t fs;
	__wasi_fd_t nfd;
	int f = 0, tmp = open("/tmp/w/own", O_CREAT | O_RDWR, 0600);

	if (tmp < 0)
		return 1;
	for (int fd = 512; fd < 640 && !f; fd++) {
		for (int tag = __WASI_EVENTTYPE_FD_READ; tag <= __WASI_EVENTTYPE_FD_WRITE; tag++) {
			__wasi_subscription_t sub[2] = { { .u = { .tag = tag } }, { .u = { .tag = __WASI_EVENTTYPE_CLOCK } } };
			__wasi_event_t ev[2] = { 0 };

			sub[0].u.u.fd_read.file_descriptor = fd;
			sub[1].u.u.clock.id = __WASI_CLOCKID_MONOTONIC;
			sub[1].u.u.clock.timeout = 1000000;
			f += __wasi_poll_oneoff(sub, ev, 2, &n) || bad("poll_oneoff", fd, ev[0].type == tag ? ev[0].error : -1);
		}
		f += bad("fd_fdstat_get", fd, __wasi_fd_fdstat_get(fd, &fs));
		f += bad("fd_filestat_get", fd, __wasi_fd_filestat_get(fd, &st));
		f += bad("fd_fdstat_set_flags", fd, __wasi_fd_fdstat_set_flags(fd, 0));
		f += bad("fd_seek", fd, __wasi_fd_seek(fd, 0, __WASI_WHENCE_CUR, &pos));
		f += bad("fd_pread", fd, __wasi_fd_pread(fd, &in, 1, 0, &n));
		f += bad("fd_pwrite", fd, __wasi_fd_pwrite(fd, &out, 1, 0, &n));
		f += bad("fd_readdir", fd, __wasi_fd_readdir(fd, b, sizeof(b), 0, &n));
		f += bad("fd_filestat_set_size", fd, __wasi_fd_filestat_set_size(fd, 0));
		f += bad("fd_filestat_set_times", fd, __wasi_fd_filestat_set_times(fd, 0, 0, __WASI_FSTFLAGS_ATIM_NOW));
		f += bad("fd_allocate", fd, __wasi_fd_allocate(fd, 0, 1));
		f += bad("fd_sync", fd, __wasi_fd_sync(fd));
		f += bad("fd_datasync", fd, __wasi_fd_datasync(fd));
		f += bad("path_open", fd, __wasi_path_open(fd, 0, "tmp", 0, 0, 0, 0, &nfd));
		f += bad("path_filestat_get", fd, __wasi_path_filestat_get(fd, 0, "tmp", &st));
		f += bad("path_filestat_set_times", fd, __wasi_path_filestat_set_times(fd, 0, "tmp/w/own", 0, 0, __WASI_FSTFLAGS_ATIM_NOW));
		f += bad("path_create_directory", fd, __wasi_path_create_directory(fd, "tmp"));
		f += bad("path_remove_directory", fd, __wasi_path_remove_directory(fd, "tmp"));
		f += bad("path_unlink_file", fd, __wasi_path_unlink_file(fd, "tmp/w/none"));
		f += bad("path_readlink", fd, __wasi_path_readlink(fd, "tmp", b, sizeof(b), &n));
		f += bad("path_symlink", fd, __wasi_path_symlink("x", fd, "tmp/w/own"));
		f += bad("path_rename from", fd, __wasi_path_rename(fd, "tmp/w/none", 3, "tmp/w/none"));
		f += bad("path_rename to", fd, __wasi_path_rename(3, "tmp/w/own", fd, "tmp/w/own"));
		f += bad("path_link from", fd, __wasi_path_link(fd, 0, "tmp/w/own", 3, "tmp/w/own"));
		f += bad("path_link to", fd, __wasi_path_link(3, 0, "tmp/w/own", fd, "tmp/w/own"));
		f += bad("sock_accept", fd, __wasi_sock_accept(fd, 0, &nfd));
		f += bad("sock_send", fd, __wasi_sock_send(fd, &out, 1, 0, &n));
		f += bad("fd_write", fd, __wasi_fd_write(fd, &out, 1, &n));
		f += bad("sock_shutdown", fd, __wasi_sock_shutdown(fd, __WASI_SDFLAGS_WR));
		f += bad("fd_renumber from", fd, __wasi_fd_renumber(fd, 20));
		f += bad("sock_recv", fd, __wasi_sock_recv(fd, &in, 1, 0, &n, &ro));
		f += bad("fd_read", fd, __wasi_fd_read(fd, &in, 1, &n));
		f += bad("fd_close", fd, __wasi_fd_close(fd));
	}
	close(tmp);
	if (!f)
		printf("own ok\n");
	return f != 0;
}

int main(int argc, char **argv)
{
	if (argc == 2 && !strcmp(argv[1], "own"))
		return own();
	if (argc < 3) {
		if (argc == 2 && !strcmp(argv[1], "nbread")) {
			char b[64];
			ssize_t got;

			if (fcntl(0, F_SETFL, fcntl(0, F_GETFL) | O_NONBLOCK))
				return 1;
			got = read(0, b, sizeof(b));
			if (got < 0 && errno == EAGAIN)
				printf("EAGAIN\n");
			else if (got < 0)
				printf("error %d\n", errno);
			else
				printf("read %zd\n", got);
			return 0;
		}
		fprintf(stderr, "usage: calls.wasm write|pread|stat|copy|reread N [PATH], calls.wasm nbread|own\n");
		return 2;
	}
	long n = strtol(argv[2], 0, 10);
	char buf[16];
	struct stat st;

	if (!strcmp(argv[1], "write")) {
		for (long i = 0; i < n; i++)
			if (write(1, "x", 1) != 1)
				return 1;
		return 0;
	}
	if (!strcmp(argv[1], "copy")) {
		char *big = malloc(n);
		ssize_t got;

		if (!big)
			return 1;
		while ((got = read(0, big, n)) > 0)
			for (ssize_t at = 0; at < got;) {
				ssize_t w = write(1, big + at, got - at);
				if (w < 0)
					return 1;
				at += w;
			}
		return got < 0;
	}
	if (argc < 4)
		return 2;
	if (!strcmp(argv[1], "pread")) {
		int fd = open(argv[3], O_RDONLY);
		if (fd < 0)
			return 1;
		for (long i = 0; i < n; i++)
			if (pread(fd, buf, sizeof(buf), 0) < 0)
				return 1;
		return 0;
	}
	if (!strcmp(argv[1], "reread")) {
		int fd = open(argv[3], O_RDONLY);
		if (fd < 0)
			return 1;
		for (long i = 0; i < n; i++)
			if (lseek(fd, 0, SEEK_SET) || read(fd, buf, sizeof(buf)) <= 0)
				return 1;
		return 0;
	}
	if (!strcmp(argv[1], "stat")) {
		for (long i = 0; i < n; i++)
			if (stat(argv[3], &st))
				return 1;
		return 0;
	}
	return 2;
}
