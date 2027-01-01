/* SPDX-License-Identifier: GPL-2.0-or-later */
/* Copyright (C) 2026 ibisrat */
/*
 * kw_connect(): a connection to a vsock port (close-on-exec), or -1 with
 * errno.
 *
 * A park cycle (every snapshot runs one) ends a connect() that waits for
 * the host's answer with EINTR. The kernel does not restart it, because
 * vsock's connect() has a timeout (2 s), and it has given the attempt up.
 * The host may have accepted it already: another request from the same port
 * would get a reset. So each try has a socket, and a port, of its own.
 */
#ifndef KWCONNECT_H
#define KWCONNECT_H

#include <errno.h>
#include <unistd.h>
#include <sys/socket.h>
#include <linux/vm_sockets.h>

static inline int kw_connect(unsigned int cid, unsigned int port)
{
	struct sockaddr_vm a = { .svm_family = AF_VSOCK, .svm_cid = cid, .svm_port = port };
	int s, err;

	do {
		s = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
		if (s < 0 || !connect(s, (struct sockaddr *)&a, sizeof(a)))
			return s;
		err = errno;
		close(s);
	} while (err == EINTR);
	errno = err;
	return -1;
}

#endif
