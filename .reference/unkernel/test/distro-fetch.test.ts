// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// fetchDistro()'s downloader and cache (js/node/distro-fetch.ts) for an
// installed package (a package root without kernel/build.sh), against a
// local copy of a release: the versioned release (its GitHub URL sent to the
// local server by a fetch stub) and a custom release URL, the verification
// record, the network down, the default cache directory's fallback and
// calls at the same time. No kernel, no internet.
//
//   node --test test/distro-fetch.test.ts
import test from "node:test";
import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import type { AddressInfo } from "node:net";
import os from "node:os";
import path from "node:path";
import { promisify } from "node:util";
import { DistroFetchError, RELEASE_REPO, defaultCacheDir, fetchDistroFrom, type FetchDistroProgress } from "../js/node/distro-fetch.ts";

const VERSION = "0.0.0-test";
const GITHUB = `https://github.com/${RELEASE_REPO}/releases/download/v${VERSION}/`;

for (const k of ["UNKERNEL_RELEASE_URL", "UNKERNEL_CACHE_DIR", "XDG_CACHE_HOME"]) delete process.env[k];
const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "kw-distro-fetch-"));
test.after(() => fs.rmSync(tmp, { recursive: true, force: true }));
// os.tmpdir() follows TMPDIR: the default cache's fallback lands in here.
process.env.TMPDIR = path.join(tmp, "tmpdir");
fs.mkdirSync(process.env.TMPDIR);

// An installed package: package.json, no kernel/build.sh.
const pkg = path.join(tmp, "pkg");
fs.mkdirSync(pkg);
fs.writeFileSync(path.join(pkg, "package.json"), JSON.stringify({ name: "unkernel", version: VERSION }));

/** A release directory served over HTTP, counting requests by path. */
class Release {
	dir = fs.mkdtempSync(path.join(tmp, "release-"));
	requests: string[] = [];
	server = http.createServer((req, res) => {
		this.requests.push(req.url!);
		const f = path.join(this.dir, path.basename(req.url!));
		if (!fs.existsSync(f)) return void res.writeHead(404).end();
		res.writeHead(200, { "content-length": fs.statSync(f).size }).end(fs.readFileSync(f));
	});
	url = "";
	async start() {
		await new Promise<void>((r) => this.server.listen(0, "127.0.0.1", r));
		this.url = `http://127.0.0.1:${(this.server.address() as AddressInfo).port}/`;
		return this;
	}
	stop() {
		this.server.closeAllConnections();
		return new Promise<void>((r) => this.server.close(() => r()));
	}
	/** Put an image `name`.erofs of `size` random bytes and the index naming it; returns the bytes. */
	put(name: string, size = 300_000): Buffer {
		const data = randomBytes(size);
		fs.writeFileSync(path.join(this.dir, `${name}.erofs`), data);
		const sha256 = createHash("sha256").update(data).digest("hex");
		const ixFile = path.join(this.dir, "distros.json");
		const ix = fs.existsSync(ixFile) ? JSON.parse(fs.readFileSync(ixFile, "utf8")) : { distros: [] };
		ix.distros = ix.distros.filter((d: { name: string }) => d.name !== name).concat({ name, file: `${name}.erofs`, size, sha256 });
		fs.writeFileSync(ixFile, JSON.stringify(ix));
		return data;
	}
}

/** Route fetch() of the versioned release to `rel` (or fail, `down`), recording every URL asked for. */
function stubFetch(rel: Release) {
	const real = globalThis.fetch;
	const s = { calls: [] as string[], down: false, restore: () => { globalThis.fetch = real; } };
	globalThis.fetch = (async (input: string | URL | Request, init?: RequestInit) => {
		const u = String(input instanceof Request ? input.url : input);
		s.calls.push(u);
		if (s.down) throw new TypeError("fetch failed");
		return real(u.startsWith(GITHUB) ? rel.url + u.slice(GITHUB.length) : u, init);
	}) as typeof fetch;
	return s;
}

const fetchWith = async (name: string, opts: Parameters<typeof fetchDistroFrom>[2] = {}) => {
	const stages: FetchDistroProgress[] = [];
	const file = await fetchDistroFrom(pkg, name, { ...opts, onProgress: (p) => stages.push(p) });
	return { file, stages, done: stages.at(-1)! };
};
const leftovers = (dir: string) => fs.readdirSync(dir).filter((f) => /\.tmp-|\.part/.test(f));

test("versioned release: downloads once, then the cache without the network", async (t) => {
	const rel = await new Release().start();
	t.after(() => rel.stop());
	const img = rel.put("alpine");
	const net = stubFetch(rel);
	t.after(net.restore);
	const cacheDir = fs.mkdtempSync(path.join(tmp, "cache-"));

	const a = await fetchWith("alpine", { cacheDir });
	assert.equal(a.file, path.join(cacheDir, `v${VERSION}`, "alpine.erofs"));
	assert.deepEqual(fs.readFileSync(a.file), img);
	assert.equal(a.done.stage, "done");
	assert.equal(a.done.cached, false);
	assert.deepEqual(net.calls, [`${GITHUB}distros.json`, `${GITHUB}alpine.erofs`]);
	const rec = JSON.parse(fs.readFileSync(`${a.file}.verified`, "utf8"));
	assert.equal(rec.sha256, createHash("sha256").update(img).digest("hex"));
	assert.equal(rec.size, img.length);

	// Second call: no request at all.
	net.calls.length = 0;
	const b = await fetchWith("alpine", { cacheDir });
	assert.equal(b.file, a.file);
	assert.deepEqual(net.calls, []);
	assert.equal(b.done.cached, true);
	assert.deepEqual(b.stages.map((p) => p.stage), ["index", "verify", "done"]);
	assert.equal(b.stages[0]!.path, path.join(cacheDir, `v${VERSION}`, "distros.json"));

	// The network down: the same, without trying it.
	net.down = true;
	const c = await fetchWith("alpine", { cacheDir });
	assert.equal(c.file, a.file);
	assert.deepEqual(net.calls, []);
	assert.equal(c.done.cached, true);

	// Network down and nothing cached: an offline error that says where it would come from and go.
	const empty = fs.mkdtempSync(path.join(tmp, "cache-"));
	await assert.rejects(fetchWith("alpine", { cacheDir: empty }), (e: unknown) =>
		e instanceof DistroFetchError && e.offline && /cannot read .*distros\.json/.test(e.message) && e.message.includes(empty));
	assert.deepEqual(leftovers(path.join(cacheDir, `v${VERSION}`)), []);
});

test("versioned release: a cached image without a record is hashed once, a changed one downloaded again", async (t) => {
	const rel = await new Release().start();
	t.after(() => rel.stop());
	const img = rel.put("alpine");
	const net = stubFetch(rel);
	t.after(net.restore);
	const cacheDir = fs.mkdtempSync(path.join(tmp, "cache-"));
	const dir = path.join(cacheDir, `v${VERSION}`);
	// A cache from before the record existed.
	fs.mkdirSync(dir);
	fs.copyFileSync(path.join(rel.dir, "distros.json"), path.join(dir, "distros.json"));
	fs.writeFileSync(path.join(dir, "alpine.erofs"), img);
	net.down = true;

	const a = await fetchWith("alpine", { cacheDir });
	assert.equal(a.done.cached, true);
	assert.deepEqual(net.calls, []);
	assert.ok(fs.existsSync(`${a.file}.verified`));

	// A record that names another hash is not trusted: the file is hashed (and passes).
	const rec = JSON.parse(fs.readFileSync(`${a.file}.verified`, "utf8"));
	fs.writeFileSync(`${a.file}.verified`, JSON.stringify({ ...rec, sha256: "0".repeat(64) }));
	assert.equal((await fetchWith("alpine", { cacheDir })).done.cached, true);
	assert.equal(JSON.parse(fs.readFileSync(`${a.file}.verified`, "utf8")).sha256, rec.sha256);

	// The image changed in place (same size, new mtime): hashed, found wrong, downloaded again; the index stays cached.
	const bad = Buffer.from(img);
	bad[1000]! ^= 0xff;
	fs.writeFileSync(a.file, bad);
	// A later edit: past the file system's timestamp tick (a write in the same few ms keeps the mtime).
	const t0 = fs.statSync(a.file).mtime;
	fs.utimesSync(a.file, t0, new Date(t0.getTime() + 2000));
	net.down = false;
	const b = await fetchWith("alpine", { cacheDir });
	assert.equal(b.done.cached, false);
	assert.deepEqual(fs.readFileSync(b.file), img);
	assert.deepEqual(net.calls, [`${GITHUB}alpine.erofs`]);
	assert.equal((await fetchWith("alpine", { cacheDir })).done.cached, true);
	assert.deepEqual(net.calls, [`${GITHUB}alpine.erofs`]);
});

test("custom release URL: the index is read each time, the image only when it changed", async (t) => {
	const rel = await new Release().start();
	t.after(() => rel.stop());
	rel.put("alpine");
	const cacheDir = fs.mkdtempSync(path.join(tmp, "cache-"));

	const a = await fetchWith("alpine", { cacheDir, releaseUrl: rel.url });
	assert.equal(a.done.cached, false);
	assert.match(path.relative(cacheDir, a.file), /^url-[0-9a-f]{12}\/alpine\.erofs$/);
	assert.deepEqual(rel.requests, ["/distros.json", "/alpine.erofs"]);

	// Again: the index only (the location can change), the image trusted from its record.
	rel.requests.length = 0;
	const b = await fetchWith("alpine", { cacheDir, releaseUrl: rel.url });
	assert.equal(b.done.cached, true);
	assert.deepEqual(rel.requests, ["/distros.json"]);

	// The image rebuilt in place: downloaded again.
	rel.requests.length = 0;
	const img2 = rel.put("alpine");
	const c = await fetchWith("alpine", { cacheDir, releaseUrl: rel.url });
	assert.equal(c.done.cached, false);
	assert.deepEqual(fs.readFileSync(c.file), img2);
	assert.deepEqual(rel.requests, ["/distros.json", "/alpine.erofs"]);

	// The same through $UNKERNEL_RELEASE_URL.
	rel.requests.length = 0;
	process.env.UNKERNEL_RELEASE_URL = rel.url;
	t.after(() => { delete process.env.UNKERNEL_RELEASE_URL; });
	assert.equal((await fetchWith("alpine", { cacheDir })).done.cached, true);
	assert.deepEqual(rel.requests, ["/distros.json"]);
	delete process.env.UNKERNEL_RELEASE_URL;

	// Server stopped: the cached index and image; nothing cached: an offline error.
	await rel.stop();
	const d = await fetchWith("alpine", { cacheDir, releaseUrl: rel.url });
	assert.equal(d.file, c.file);
	assert.equal(d.done.cached, true);
	await assert.rejects(fetchWith("alpine", { cacheDir: fs.mkdtempSync(path.join(tmp, "cache-")), releaseUrl: rel.url }),
		(e: unknown) => e instanceof DistroFetchError && e.offline);
});

test("a cache that cannot be written still serves its images", { skip: process.getuid?.() === 0 && "root writes anyway" }, async (t) => {
	const rel = await new Release().start();
	t.after(() => rel.stop());
	rel.put("alpine");
	const cacheDir = fs.mkdtempSync(path.join(tmp, "cache-"));
	const a = await fetchWith("alpine", { cacheDir, releaseUrl: rel.url });
	fs.chmodSync(path.dirname(a.file), 0o555);
	t.after(() => fs.chmodSync(path.dirname(a.file), 0o755));
	const b = await fetchWith("alpine", { cacheDir, releaseUrl: rel.url });
	assert.equal(b.file, a.file);
	assert.equal(b.done.cached, true);
	// Nothing cached and nowhere to put it: an error that says what to do.
	rel.put("debian", 1000);
	await assert.rejects(fetchWith("debian", { cacheDir, releaseUrl: rel.url }), /cannot write the cache directory .*: .*permission denied.*; set UNKERNEL_CACHE_DIR or pass cacheDir/);
});

test("calls at the same time share the cache", async (t) => {
	const rel = await new Release().start();
	t.after(() => rel.stop());
	const img = rel.put("alpine", 2_000_000);
	const cacheDir = fs.mkdtempSync(path.join(tmp, "cache-"));
	const files = await Promise.all([1, 2, 3].map(() => fetchDistroFrom(pkg, "alpine", { cacheDir, releaseUrl: rel.url })));
	assert.equal(new Set(files).size, 1);
	assert.deepEqual(fs.readFileSync(files[0]!), img);
	assert.deepEqual(leftovers(path.dirname(files[0]!)), []);
	const rec = JSON.parse(fs.readFileSync(`${files[0]}.verified`, "utf8"));
	assert.equal(rec.mtimeNs, String(fs.statSync(files[0]!, { bigint: true }).mtimeNs));

	// Two processes.
	const cacheDir2 = fs.mkdtempSync(path.join(tmp, "cache-"));
	const mod = new URL("../js/node/distro-fetch.ts", import.meta.url).href;
	const script = `const { fetchDistroFrom } = await import(${JSON.stringify(mod)});
		process.stdout.write(await fetchDistroFrom(${JSON.stringify(pkg)}, "alpine", { cacheDir: ${JSON.stringify(cacheDir2)}, releaseUrl: ${JSON.stringify(rel.url)} }));`;
	const run = () => promisify(execFile)(process.execPath, ["--input-type=module", "-e", script]);
	const outs = await Promise.all([run(), run()]);
	assert.equal(outs[0].stdout, outs[1].stdout);
	assert.deepEqual(fs.readFileSync(outs[0].stdout), img);
	assert.deepEqual(leftovers(path.dirname(outs[0].stdout)), []);
});

test("default cache directory: the home cache, else one under os.tmpdir(); cacheDir wins", async (t) => {
	const rel = await new Release().start();
	t.after(() => rel.stop());
	rel.put("alpine", 1000);
	const net = stubFetch(rel);
	t.after(net.restore);
	t.after(() => { delete process.env.XDG_CACHE_HOME; delete process.env.UNKERNEL_CACHE_DIR; });

	const xdg = path.join(tmp, "xdg");
	process.env.XDG_CACHE_HOME = xdg;
	assert.equal(defaultCacheDir(), path.join(xdg, "unkernel"));

	// A home cache that cannot be created (under a regular file): the temporary directory's.
	const file = path.join(tmp, "a-file");
	fs.writeFileSync(file, "");
	process.env.XDG_CACHE_HOME = path.join(file, "cache");
	const uid = process.getuid?.();
	const fallback = path.join(process.env.TMPDIR!, uid === undefined ? "unkernel-cache" : `unkernel-cache-${uid}`);
	assert.equal(defaultCacheDir(), fallback);
	const a = await fetchWith("alpine");
	assert.equal(a.file, path.join(fallback, `v${VERSION}`, "alpine.erofs"));
	net.calls.length = 0;
	assert.equal((await fetchWith("alpine")).done.cached, true);
	assert.deepEqual(net.calls, []);

	// $UNKERNEL_CACHE_DIR and cacheDir are used as given, with an error that says what to do when they cannot be.
	process.env.UNKERNEL_CACHE_DIR = path.join(file, "env");
	assert.equal(defaultCacheDir(), path.join(file, "env"));
	await assert.rejects(fetchWith("alpine"), /cannot write the cache directory .*env.*: .*; set UNKERNEL_CACHE_DIR or pass cacheDir/);
	const cacheDir = fs.mkdtempSync(path.join(tmp, "cache-"));
	assert.equal((await fetchWith("alpine", { cacheDir })).file, path.join(cacheDir, `v${VERSION}`, "alpine.erofs"));
});
