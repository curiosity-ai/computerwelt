// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// pin CPUS CMD [ARGS...]: run CMD with its affinity set to CPUS (a comma
// list), for test/smp-scale.ts --pin. Static, so it runs on the base shell:
//   zig cc -target aarch64-linux-musl -mcpu=generic -static -O2 -o pin test/smp-pin.c
#define _GNU_SOURCE
#include <sched.h>
#include <stdio.h>
#include <stdlib.h>
#include <unistd.h>

int main(int argc, char **argv)
{
	cpu_set_t set;

	if (argc < 3) {
		fprintf(stderr, "usage: pin CPUS CMD [ARGS...]\n");
		return 2;
	}
	CPU_ZERO(&set);
	for (const char *p = argv[1];;) {
		char *end;
		long cpu = strtol(p, &end, 10);

		if (end == p || cpu < 0 || cpu >= CPU_SETSIZE ||
		    (*end && *end != ',')) {
			fprintf(stderr, "invalid CPU list: %s\n", argv[1]);
			return 2;
		}
		CPU_SET((size_t)cpu, &set);
		if (!*end)
			break;
		p = end + 1;
	}
	if (sched_setaffinity(0, sizeof(set), &set)) {
		perror("sched_setaffinity");
		return 1;
	}
	execvp(argv[2], argv + 2);
	perror(argv[2]);
	return 127;
}
