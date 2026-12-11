// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Writes a small C project for the C build row of test/work-bench.sh: UNITS
// translation units (default 8) of about 400 lines each (hash tables, a
// tokenizer, matrices, sorting, formatting, a large switch), a header, a
// main.c and a Makefile, so `make` runs gcc, cc1 and as once per unit and
// collect2 and ld once. The output is the same for the same arguments.
//   node gen-c.js DIR [UNITS] [FUNCS]
const fs = require("fs");
const path = require("path");
const dir = process.argv[2];
const units = Number(process.argv[3] || 8);
const funcs = Number(process.argv[4] || 3); // template rounds per unit
fs.mkdirSync(dir, { recursive: true });

const header = [`#ifndef WORK_H\n#define WORK_H\n#include <stddef.h>\n#include <stdint.h>\n`];
for (let u = 0; u < units; u++) header.push(`uint64_t unit${u}_run(uint32_t seed);`);
header.push("#endif");
fs.writeFileSync(path.join(dir, "work.h"), header.join("\n") + "\n");

function unit(u) {
	const o = [`#include <stdio.h>\n#include <stdlib.h>\n#include <string.h>\n#include <math.h>\n#include <ctype.h>\n#include "work.h"\n`];
	const runs = [];
	for (let f = 0; f < funcs; f++) {
		const p = `u${u}f${f}`, k = 7 + ((u * 5 + f * 3) % 11), sz = 64 << ((u + f) % 4);
		o.push(`
struct ${p}_entry { char key[64]; uint64_t value; int used; struct ${p}_entry *next; };
struct ${p}_table { struct ${p}_entry *slots[${sz}]; size_t count; };

static uint32_t ${p}_hash(const char *s) {
	uint32_t h = ${2166136261 + u * 31 + f};
	while (*s) { h ^= (unsigned char)*s++; h *= 16777619u; }
	return h;
}

static struct ${p}_entry *${p}_find(struct ${p}_table *t, const char *key, int create) {
	uint32_t i = ${p}_hash(key) % ${sz};
	for (struct ${p}_entry *e = t->slots[i]; e; e = e->next)
		if (strcmp(e->key, key) == 0) return e;
	if (!create) return NULL;
	struct ${p}_entry *e = calloc(1, sizeof *e);
	if (!e) abort();
	snprintf(e->key, sizeof e->key, "%s", key);
	e->next = t->slots[i];
	t->slots[i] = e;
	t->count++;
	return e;
}

static void ${p}_free(struct ${p}_table *t) {
	for (size_t i = 0; i < ${sz}; i++) {
		struct ${p}_entry *e = t->slots[i];
		while (e) { struct ${p}_entry *n = e->next; free(e); e = n; }
		t->slots[i] = NULL;
	}
	t->count = 0;
}

enum ${p}_tok { ${p}_END, ${p}_NUM, ${p}_IDENT, ${p}_STR, ${p}_OP, ${p}_SPACE };

static int ${p}_lex(const char **sp, char *buf, size_t n) {
	const char *s = *sp;
	size_t len = 0;
	int kind;
	if (!*s) return ${p}_END;
	if (isspace((unsigned char)*s)) { while (isspace((unsigned char)*s)) s++; kind = ${p}_SPACE; }
	else if (isdigit((unsigned char)*s)) { while (isdigit((unsigned char)*s) || *s == '.') { if (len + 1 < n) buf[len++] = *s; s++; } kind = ${p}_NUM; }
	else if (isalpha((unsigned char)*s) || *s == '_') { while (isalnum((unsigned char)*s) || *s == '_') { if (len + 1 < n) buf[len++] = *s; s++; } kind = ${p}_IDENT; }
	else if (*s == '"') { s++; while (*s && *s != '"') { if (*s == '\\\\' && s[1]) s++; if (len + 1 < n) buf[len++] = *s; s++; } if (*s) s++; kind = ${p}_STR; }
	else { if (len + 1 < n) buf[len++] = *s; s++; kind = ${p}_OP; }
	buf[len] = 0;
	*sp = s;
	return kind;
}

static uint64_t ${p}_count_words(const char *text) {
	struct ${p}_table t;
	char buf[64];
	uint64_t sum = 0;
	int kind;
	memset(&t, 0, sizeof t);
	while ((kind = ${p}_lex(&text, buf, sizeof buf)) != ${p}_END) {
		switch (kind) {
		case ${p}_IDENT: ${p}_find(&t, buf, 1)->value++; break;
		case ${p}_NUM: sum += strtoul(buf, NULL, 10); break;
		case ${p}_STR: sum += strlen(buf) * ${k}; break;
		case ${p}_OP: sum ^= (unsigned char)buf[0]; break;
		default: break;
		}
	}
	for (size_t i = 0; i < ${sz}; i++)
		for (struct ${p}_entry *e = t.slots[i]; e; e = e->next) sum += e->value * (i + 1);
	sum += t.count;
	${p}_free(&t);
	return sum;
}

struct ${p}_point { double x, y, z; int tag; };

static int ${p}_cmp(const void *a, const void *b) {
	const struct ${p}_point *p = a, *q = b;
	double dp = p->x * p->x + p->y * p->y + p->z * p->z;
	double dq = q->x * q->x + q->y * q->y + q->z * q->z;
	return dp < dq ? -1 : dp > dq ? 1 : p->tag - q->tag;
}

static double ${p}_matrix(uint32_t seed) {
	double a[${k}][${k}], b[${k}][${k}], c[${k}][${k}];
	for (int i = 0; i < ${k}; i++)
		for (int j = 0; j < ${k}; j++) {
			seed = seed * 1103515245u + 12345u;
			a[i][j] = (double)(seed >> 16) / 65536.0;
			b[j][i] = sin(a[i][j]) + ${f + 1}.0;
		}
	for (int i = 0; i < ${k}; i++)
		for (int j = 0; j < ${k}; j++) {
			double s = 0;
			for (int l = 0; l < ${k}; l++) s += a[i][l] * b[l][j];
			c[i][j] = s;
		}
	double tr = 0;
	for (int i = 0; i < ${k}; i++) tr += c[i][i] + sqrt(fabs(c[i][${k} - 1 - i]));
	return tr;
}

static uint64_t ${p}_points(uint32_t seed) {
	struct ${p}_point pts[${sz}];
	for (int i = 0; i < ${sz}; i++) {
		seed = seed * 69069u + 1u;
		pts[i].x = (int)(seed % 1000) - 500;
		pts[i].y = (int)((seed >> 10) % 1000) - 500;
		pts[i].z = ${p}_matrix(seed) / ${k};
		pts[i].tag = i;
	}
	qsort(pts, ${sz}, sizeof pts[0], ${p}_cmp);
	uint64_t sum = 0;
	for (int i = 0; i < ${sz}; i += ${1 + (f % 3)}) sum = sum * 31 + (uint64_t)pts[i].tag;
	return sum;
}

static const char *${p}_name(int op) {
	switch (op) {
${Array.from({ length: 24 + k }, (_, i) => `\tcase ${i * 3 + u}: return "op_${p}_${i}";`).join("\n")}
	default: return "unknown";
	}
}

static uint64_t ${p}_format(uint32_t seed) {
	char line[160];
	uint64_t sum = 0;
	for (int i = 0; i < ${16 + k}; i++) {
		seed = seed * 1664525u + 1013904223u;
		int n = snprintf(line, sizeof line, "%s(%u, %.3f, %-8s) -> %08x", ${p}_name((int)(seed % ${3 * (24 + k) + u})),
			seed >> 20, (double)seed / 4294967296.0, i & 1 ? "odd" : "even", seed);
		for (int j = 0; j < n; j++) sum += (unsigned char)line[j] * (j + 1);
	}
	return sum;
}

static uint64_t ${p}_run(uint32_t seed) {
	static const char text[] = "let ${p} = 12 + width * \\"height ${k}\\" ; if (x_${u} > 3.5) return y${f} - z;"
		" while (n < ${sz}) { n = n * 2 + ${k}; count_${p}++; } print(\\"done\\", n, x_${u});";
	return ${p}_count_words(text) + ${p}_points(seed) + ${p}_format(seed ^ ${u * 977 + f}) + (uint64_t)${p}_matrix(seed);
}
`);
		runs.push(`${p}_run(seed + ${f})`);
	}
	o.push(`uint64_t unit${u}_run(uint32_t seed) {\n\treturn ${runs.join(" + ")};\n}`);
	return o.join("");
}

for (let u = 0; u < units; u++) fs.writeFileSync(path.join(dir, `unit${u}.c`), unit(u) + "\n");
const calls = Array.from({ length: units }, (_, u) => `\tsum = sum * 7 + unit${u}_run(seed + ${u});`).join("\n");
fs.writeFileSync(path.join(dir, "main.c"), `#include <stdio.h>\n#include <stdlib.h>\n#include "work.h"\n\nint main(int argc, char **argv) {\n\tuint32_t seed = argc > 1 ? (uint32_t)atoi(argv[1]) : 1;\n\tuint64_t sum = 0;\n${calls}\n\tprintf("%llu\\n", (unsigned long long)sum);\n\treturn 0;\n}\n`);
const objs = [...Array.from({ length: units }, (_, u) => `unit${u}.o`), "main.o"].join(" ");
fs.writeFileSync(path.join(dir, "Makefile"), `CC ?= cc\nCFLAGS ?= -O1\nOBJS = ${objs}\n\nwork: $(OBJS)\n\t$(CC) -o $@ $(OBJS) -lm\n\n%.o: %.c work.h\n\t$(CC) $(CFLAGS) -c -o $@ $<\n\nclean:\n\trm -f work $(OBJS)\n\n.PHONY: clean\n`);
