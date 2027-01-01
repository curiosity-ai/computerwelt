// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// A terminal for test/wasi/posix-tty.c and posix-tty-jobs.c (aarch64,
// test/wasi-binfmt.ts):
//   pty CMD   run sh -c CMD on a new pseudoterminal of 24 x 80, its
//             controlling one, and exit as it did
//   pty baud OUT IN   give stdin's terminal these speeds, any numbers (IN 0: OUT)
//   pty baud          print them
//   pty flow off|on   stop its output (tcflow()), start it again
// What it writes there goes to stdout, except that a line "type TEXT" has
// TEXT typed on the terminal instead (^X: a control character).
#include <errno.h>
#include <pty.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/wait.h>
#include <termios.h>
#include <unistd.h>

/* asm/termbits.h's, which does not go with <termios.h>. */
struct termios2 {
	unsigned int iflag, oflag, cflag, lflag;
	unsigned char line, cc[19];
	unsigned int ispeed, ospeed;
};
#define GETS2 _IOR('T', 0x2a, struct termios2)
#define SETS2 _IOW('T', 0x2b, struct termios2)
#define SPEED_BITS 0x100fu
#define OTHER 0x1000u /* BOTHER: the number is in ispeed or ospeed; 16 bits up, the input's */

static int baud(char **speeds, int n)
{
	struct termios2 t;

	if (ioctl(0, GETS2, &t))
		return 1;
	if (n) {
		t.ospeed = atoi(speeds[0]);
		t.ispeed = atoi(speeds[1]);
		t.cflag = (t.cflag & ~(SPEED_BITS | SPEED_BITS << 16)) | OTHER | (t.ispeed ? OTHER << 16 : 0);
		return ioctl(0, SETS2, &t) != 0;
	}
	return printf("%u %u\n", t.ospeed, t.ispeed) < 0;
}

int main(int argc, char **argv)
{
	struct winsize ws = { .ws_row = 24, .ws_col = 80 };
	char line[4096], c;
	int fd, status;
	size_t n = 0;
	pid_t pid;

	if ((argc == 2 || argc == 4) && !strcmp(argv[1], "baud"))
		return baud(argv + 2, argc - 2);
	if (argc == 3 && !strcmp(argv[1], "flow"))
		return tcflow(0, strcmp(argv[2], "on") ? TCOOFF : TCOON) != 0;
	if (argc != 2 || (pid = forkpty(&fd, NULL, NULL, &ws)) < 0)
		return 2;
	if (!pid) {
		execl("/bin/sh", "sh", "-c", argv[1], NULL);
		_exit(127);
	}
	// EIO: nobody has the terminal open any more.
	while (read(fd, &c, 1) == 1) {
		if (c == '\r')
			continue;
		line[n++] = c;
		if (c != '\n' && n < sizeof(line))
			continue;
		if (n > 5 && !memcmp(line, "type ", 5)) {
			for (size_t i = 5; i < n - 1; i++) {
				c = line[i] == '^' ? line[++i] & 31 : line[i];
				if (write(fd, &c, 1) != 1)
					return 3;
			}
		} else {
			fwrite(line, 1, n, stdout);
			fflush(stdout);
		}
		n = 0;
	}
	fwrite(line, 1, n, stdout);
	waitpid(pid, &status, 0);
	return WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
}
