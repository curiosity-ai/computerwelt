// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Unit tests for policyBackend() (net-policy.ts): SNI and Host sniffing, the
// policy's verdicts, the held bytes and the NetConnection contract around
// them, against a fake inner backend, and one run through NetStack.
//
//   node --test test/net-policy.test.ts
import test from "node:test";
import assert from "node:assert/strict";
import { createServer, type AddressInfo } from "node:net";
import { networkInterfaces } from "node:os";
import tls from "node:tls";
import { ip4, type NetBackend, type NetConnection, type NetConnectionEvents, type NetDatagramEvents } from "../js/core/net.ts";
import { isPublicAddress, policyBackend, sniffHttp, sniffTls, type NetPolicyInfo, type NetPolicyVerdict } from "../js/core/net-policy.ts";
import { directBackend } from "../js/node/net.ts";
import { mkStack, tcp, until, withWisp } from "./net-helpers.ts";

const enc = new TextEncoder();
const tick = () => new Promise((r) => setTimeout(r, 0));

/** The first flight of Node's TLS client for `servername` (its real ClientHello, with the post-quantum key share). */
async function captureClientHello(servername?: string): Promise<Uint8Array<ArrayBuffer>> {
	const chunks: Buffer[] = [];
	const srv = createServer((s) => s.on("data", (d) => chunks.push(d)));
	await new Promise<void>((r) => srv.listen(0, "127.0.0.1", r));
	const c = tls.connect({ port: (srv.address() as AddressInfo).port, host: "127.0.0.1", ...(servername ? { servername } : {}) });
	c.on("error", () => {});
	const done = () => {
		const b = Buffer.concat(chunks);
		return b.length >= 5 && b.length >= 5 + b.readUInt16BE(3);
	};
	await until(done);
	c.destroy();
	srv.close();
	const b = Buffer.concat(chunks);
	return new Uint8Array(b.subarray(0, 5 + b.readUInt16BE(3)));
}

/** The same handshake message, re-recorded into records of at most `size` bytes. */
function reRecord(hello: Uint8Array, size: number): Uint8Array {
	const msg = hello.subarray(5);
	const out: number[] = [];
	for (let o = 0; o < msg.length; o += size) {
		const part = msg.subarray(o, o + size);
		out.push(22, 3, 1, part.length >> 8, part.length & 255, ...part);
	}
	return Uint8Array.from(out);
}

let helloP: Promise<Uint8Array<ArrayBuffer>> | undefined;
const hello = () => (helloP ??= captureClientHello("Example.ORG."));

interface FakeConn {
	host: string;
	port: number;
	ev: NetConnectionEvents;
	written: Uint8Array[];
	ended: boolean;
	destroyed: boolean;
	paused: boolean;
	buffered: number;
}

/** An inner backend that records connects; `connected(c)` / `c.ev.onClose(err)` drive them. */
function fakeInner(opts: { autoConnect?: boolean } = {}) {
	const conns: FakeConn[] = [];
	const udps: { host: string; port: number; sent: string[]; closed: boolean; ev: NetDatagramEvents }[] = [];
	const backend: NetBackend = {
		connect({ host, port }, ev): NetConnection {
			const c: FakeConn = { host, port, ev, written: [], ended: false, destroyed: false, paused: false, buffered: 0 };
			conns.push(c);
			if (opts.autoConnect !== false) queueMicrotask(() => ev.onConnect());
			return {
				write: (u8) => { c.written.push(u8.slice()); },
				end: () => { c.ended = true; },
				destroy: () => { c.destroyed = true; },
				pause: () => { c.paused = true; },
				resume: () => { c.paused = false; },
				get buffered() { return c.buffered; },
			};
		},
		udp({ host, port }, ev) {
			const f = { host, port, sent: [] as string[], closed: false, ev };
			udps.push(f);
			return { send: (d) => f.sent.push(Buffer.from(d).toString()), close: () => { f.closed = true; } };
		},
		lookup: async (name) => (name.toLowerCase() === "dns.test" ? ["198.18.0.7"] : ["192.0.2.1"]),
	};
	return { conns, udps, backend };
}

const joined = (parts: Uint8Array[]) => Buffer.concat(parts.map((p) => Buffer.from(p)));

/** A guest-side view of one connection: the events it got. */
function guest(b: NetBackend, host: string, port: number) {
	const g = {
		log: [] as string[],
		data: "",
		closeErr: undefined as Error | null | undefined,
		h: undefined as unknown as NetConnection,
	};
	g.h = b.connect({ host, port }, {
		onConnect: () => g.log.push("connect"),
		onData: (u8) => { g.data += Buffer.from(u8).toString(); },
		onEnd: () => g.log.push("end"),
		onDrain: () => g.log.push("drain"),
		onClose: (err) => { g.log.push("close"); g.closeErr = err; },
	});
	return g;
}

/** A policy that records what it was asked and answers `verdict`. */
function recorder(verdict: (i: NetPolicyInfo) => NetPolicyVerdict | Promise<NetPolicyVerdict> = () => true) {
	const asked: NetPolicyInfo[] = [];
	return { asked, policy: (i: NetPolicyInfo) => { asked.push(i); return verdict(i); } };
}

test("sniffTls: Node's real ClientHello (more than one MSS) gives its SNI; partial is undefined, no SNI is no name", async () => {
	const h = await hello();
	assert.ok(h.length > 1460, `a ClientHello of ${h.length} bytes spans TCP segments`);
	assert.deepEqual(sniffTls(h), { protocol: "tls", name: "example.org" });
	assert.equal(sniffTls(h.subarray(0, 3)), undefined);
	assert.equal(sniffTls(h.subarray(0, h.length - 1)), undefined);
	assert.deepEqual(sniffTls(reRecord(h, 512)), { protocol: "tls", name: "example.org" }, "across TLS records");
	assert.deepEqual(sniffTls(Uint8Array.from([...h, 20, 3, 3, 0, 1, 1])), { protocol: "tls", name: "example.org" }, "a ChangeCipherSpec after it");
	assert.deepEqual(sniffTls(await captureClientHello()), { protocol: "tls", name: undefined }, "an IP address: no SNI");
	assert.deepEqual(sniffTls(enc.encode("SSH-2.0-OpenSSH_9.9\r\n")), {});
	assert.deepEqual(sniffTls(Uint8Array.from([22, 3, 1, 0, 4, 2, 0, 0, 0])), { protocol: "tls" }, "a handshake that is not a ClientHello");
});

test("sniffHttp: the Host without its port; incomplete is undefined; other bytes are not HTTP", () => {
	assert.deepEqual(sniffHttp(enc.encode("GET /x HTTP/1.1\r\nUser-Agent: a\r\nHost: Example.COM:8080\r\n\r\n")), { protocol: "http", name: "example.com" });
	assert.deepEqual(sniffHttp(enc.encode("POST / HTTP/1.0\r\nhost:a.test\r\n")), { protocol: "http", name: "a.test" }, "decided at the Host line");
	assert.equal(sniffHttp(enc.encode("GET / HT")), undefined);
	assert.equal(sniffHttp(enc.encode("GET / HTTP/1.1\r\nAccept: */*\r\n")), undefined);
	assert.deepEqual(sniffHttp(enc.encode("GET / HTTP/1.0\r\n\r\n")), { protocol: "http" }, "no Host");
	assert.deepEqual(sniffHttp(enc.encode("GET / HTTP/1.1\r\nHost: [::1]:80\r\n")), { protocol: "http", name: undefined }, "an IPv6 literal is no name");
	assert.deepEqual(sniffHttp(enc.encode("SSH-2.0-x\r\n")), {});
	assert.deepEqual(sniffHttp(Uint8Array.from([22, 3, 1, 0, 5])), {});
});

test("443: accepted at once, the ClientHello split across writes and records is held, then replayed after the verdict", async () => {
	const h = reRecord(await hello(), 700);
	const { conns, backend } = fakeInner();
	const { asked, policy } = recorder();
	const pb = policyBackend(backend, policy);
	const g = guest(pb, "93.184.215.14", 443);
	await tick();
	assert.deepEqual(g.log, ["connect"], "SYN answered before the inner backend is asked");
	assert.equal(conns.length, 0);
	for (let o = 0; o < h.length; o += 100) {
		assert.equal(asked.length, 0, "no verdict before the whole ClientHello");
		g.h.write(h.subarray(o, o + 100));
	}
	assert.equal(g.h.buffered, h.length, "held bytes count against the window");
	await until(() => conns.length === 1);
	assert.deepEqual(asked, [{ transport: "tcp", host: "93.184.215.14", port: 443, protocol: "tls", name: "example.org" }]);
	assert.equal(conns[0]!.host, "93.184.215.14", "the guest's address, by default");
	await until(() => conns[0]!.written.length > 0);
	assert.deepEqual(joined(conns[0]!.written), Buffer.from(h));
	assert.equal(g.h.buffered, 0);
	assert.deepEqual(g.log, ["connect", "drain"]);
	g.h.write(enc.encode("more"));
	assert.equal(Buffer.from(conns[0]!.written.at(-1)!).toString(), "more", "then straight through");
	conns[0]!.ev.onData(enc.encode("hi"));
	conns[0]!.ev.onClose(null);
	assert.equal(g.data, "hi");
	assert.equal(g.closeErr, null);
});

test("443 with bytes that are not TLS: the policy is asked at once without a name; port 80 sniffs the Host", async () => {
	const { conns, backend } = fakeInner();
	const { asked, policy } = recorder();
	const pb = policyBackend(backend, policy);
	const g = guest(pb, "192.0.2.1", 443);
	await tick();
	g.h.write(enc.encode("hello\n"));
	await until(() => conns.length === 1);
	assert.deepEqual(asked[0], { transport: "tcp", host: "192.0.2.1", port: 443 });
	await until(() => conns[0]!.written.length === 1);
	assert.equal(Buffer.from(conns[0]!.written[0]!).toString(), "hello\n");

	const h = guest(pb, "192.0.2.1", 80);
	await tick();
	h.h.write(enc.encode("GET / HTTP/1.1\r\nHo"));
	h.h.write(enc.encode("st: www.Example.com\r\nAccept: */*\r\n\r\n"));
	await until(() => conns.length === 2);
	assert.deepEqual(asked[1], { transport: "tcp", host: "192.0.2.1", port: 80, protocol: "http", name: "www.example.com" });
});

test("deny resets an accepted connection; route and connectByName choose where the inner backend connects", async () => {
	const h = await hello();
	const { conns, backend } = fakeInner();
	const deny = policyBackend(backend, ({ name }) => name !== "example.org");
	const g = guest(deny, "192.0.2.1", 443);
	await tick();
	g.h.write(h);
	await until(() => g.closeErr !== undefined);
	assert.deepEqual(g.log, ["connect", "close"]);
	assert.match(g.closeErr!.message, /refused by policy/);
	assert.equal(conns.length, 0, "never connected");

	const route = policyBackend(backend, ({ name }) => (name === "example.org" ? { host: "mirror.test", port: 8443 } : true));
	guest(route, "192.0.2.1", 443).h.write(h);
	const byName = policyBackend(backend, () => true, { connectByName: true });
	guest(byName, "192.0.2.1", 443).h.write(h);
	const keep = policyBackend(backend, ({ host }) => ({ host }), { connectByName: true });
	guest(keep, "192.0.2.1", 443).h.write(h);
	await until(() => conns.length === 3);
	assert.deepEqual(conns.map((c) => `${c.host}:${c.port}`), ["mirror.test:8443", "example.org:443", "192.0.2.1:443"]);
});

test("a policy that throws or rejects refuses; an async verdict is waited for", async () => {
	const h = await hello();
	const { conns, backend } = fakeInner();
	const logs: string[] = [];
	const throwing = policyBackend(backend, () => { throw new Error("boom"); }, { log: (m) => logs.push(m) });
	const g = guest(throwing, "192.0.2.1", 443);
	await tick();
	g.h.write(h);
	await until(() => g.closeErr !== undefined);
	assert.match(logs[0]!, /policy for tcp 192\.0\.2\.1:443 \(example\.org\) failed: boom/);
	const rejecting = policyBackend(backend, () => Promise.reject(new Error("no")));
	const r = guest(rejecting, "192.0.2.1", 22);
	await until(() => r.closeErr !== undefined);
	assert.deepEqual(r.log, ["close"]);
	const slow = policyBackend(backend, () => new Promise((res) => setTimeout(() => res(true), 30)));
	guest(slow, "192.0.2.1", 22);
	await until(() => conns.length === 1);
});

test("the byte cap and the timeout ask the policy without a name; the guest's FIN ends the sniff", async () => {
	const h = await hello();
	const { conns, backend } = fakeInner();
	const { asked, policy } = recorder();
	const capped = policyBackend(backend, policy, { maxBytes: 600 });
	const g = guest(capped, "192.0.2.1", 443);
	await tick();
	g.h.write(h.subarray(0, 500));
	await tick();
	assert.equal(asked.length, 0);
	g.h.write(h.subarray(500, 1000));
	await until(() => asked.length === 1);
	assert.deepEqual(asked[0], { transport: "tcp", host: "192.0.2.1", port: 443, protocol: "tls" });
	await until(() => conns[0]?.written.length === 2);
	g.h.write(h.subarray(1000));
	assert.deepEqual(joined(conns[0]!.written), Buffer.from(h), "nothing lost past the cap");

	const timed = policyBackend(backend, policy, { timeoutMs: 20 });
	const t = guest(timed, "192.0.2.1", 443);
	await until(() => asked.length === 2);
	assert.deepEqual(asked[1], { transport: "tcp", host: "192.0.2.1", port: 443 }, "no bytes: no protocol");
	await until(() => conns.length === 2);
	assert.deepEqual(t.log, ["connect"]);

	const fin = guest(policyBackend(backend, policy), "192.0.2.1", 80);
	await tick();
	fin.h.write(enc.encode("GET / HTTP/1.1\r\n"));
	fin.h.end();
	await until(() => conns.length === 3);
	assert.deepEqual(asked[2], { transport: "tcp", host: "192.0.2.1", port: 80, protocol: "http" });
	await until(() => conns[2]!.ended);
	assert.equal(Buffer.from(joined(conns[2]!.written)).toString(), "GET / HTTP/1.1\r\n", "replayed, then the FIN");
});

test("the guest closing before the verdict: no policy call or no connect, no events", async () => {
	const h = await hello();
	const { conns, backend } = fakeInner();
	const { asked, policy } = recorder();
	const pb = policyBackend(backend, policy, { timeoutMs: 20 });
	const g = guest(pb, "192.0.2.1", 443);
	await tick();
	g.h.write(h.subarray(0, 100));
	g.h.destroy();
	await new Promise((r) => setTimeout(r, 40));
	assert.equal(asked.length, 0, "the timer was cancelled");

	let release!: (v: NetPolicyVerdict) => void;
	const pending = policyBackend(backend, () => new Promise((r) => { release = r; }));
	const p = guest(pending, "192.0.2.1", 443);
	await tick();
	p.h.write(h);
	await until(() => release !== undefined);
	p.h.destroy();
	release(true);
	await tick();
	assert.equal(conns.length, 0, "never connected");

	const { conns: slow, backend: slowBackend } = fakeInner({ autoConnect: false });
	const c = guest(policyBackend(slowBackend, () => true), "192.0.2.1", 443);
	await tick();
	c.h.write(h);
	await until(() => slow.length === 1);
	c.h.destroy();
	assert.ok(slow[0]!.destroyed, "a connect in progress is dropped");
	slow[0]!.ev.onConnect();
	assert.equal(slow[0]!.written.length, 0);
	assert.deepEqual([g.log, p.log, c.log], [["connect"], ["connect"], ["connect"]]);
});

test("an inner connect failure after the early accept becomes a reset; a clean close there too", async () => {
	const h = await hello();
	const { conns, backend } = fakeInner({ autoConnect: false });
	const pb = policyBackend(backend, () => true);
	const a = guest(pb, "192.0.2.1", 443);
	const b = guest(pb, "192.0.2.1", 443);
	await tick();
	a.h.write(h);
	b.h.write(h);
	await until(() => conns.length === 2);
	conns[0]!.ev.onClose(new Error("connection refused"));
	conns[1]!.ev.onClose(null);
	assert.deepEqual(a.log, ["connect", "close"]);
	assert.match(a.closeErr!.message, /connection refused/);
	assert.ok(b.closeErr instanceof Error, "an error, so the stack resets instead of ending cleanly");
});

test("other ports wait for no bytes: the policy at connect time, onConnect from the inner backend, deny is a refusal", async () => {
	const { conns, backend } = fakeInner({ autoConnect: false });
	const { asked, policy } = recorder(({ port }) => port !== 25);
	const pb = policyBackend(backend, policy);
	const lookedUp = await pb.lookup("DNS.test");
	assert.deepEqual(lookedUp, ["198.18.0.7"]);
	const g = guest(pb, "198.18.0.7", 22);
	await until(() => conns.length === 1);
	assert.deepEqual(asked[0], { transport: "tcp", host: "198.18.0.7", port: 22, dnsName: "dns.test" });
	assert.deepEqual(g.log, [], "not accepted early");
	conns[0]!.ev.onConnect();
	assert.deepEqual(g.log, ["connect"]);
	const d = guest(pb, "192.0.2.1", 25);
	await until(() => d.closeErr !== undefined);
	assert.deepEqual(d.log, ["close"]);
	assert.equal(conns.length, 1);
	// `sniff` chooses the ports: {} sniffs none.
	guest(policyBackend(backend, () => true, { sniff: {} }), "192.0.2.1", 443);
	await until(() => conns.length === 2);
});

test("pause, end and backpressure while held: applied to the inner connection once it is up", async () => {
	const h = await hello();
	const { conns, backend } = fakeInner({ autoConnect: false });
	const pb = policyBackend(backend, () => true);
	const g = guest(pb, "192.0.2.1", 443);
	await tick();
	g.h.write(h);
	g.h.write(enc.encode("early data"));
	g.h.end();
	g.h.pause();
	await until(() => conns.length === 1);
	assert.equal(g.h.buffered, h.length + 10);
	assert.equal(conns[0]!.written.length, 0, "nothing written before the inner onConnect");
	conns[0]!.buffered = 1234;
	conns[0]!.ev.onConnect();
	assert.ok(conns[0]!.paused);
	assert.ok(conns[0]!.ended);
	assert.equal(joined(conns[0]!.written).length, h.length + 10);
	assert.equal(g.h.buffered, 1234, "the inner connection's buffer from now on");
	g.h.resume();
	assert.ok(!conns[0]!.paused);
	conns[0]!.ev.onDrain();
	conns[0]!.ev.onEnd();
	assert.deepEqual(g.log, ["connect", "drain", "drain", "end"]);
});

test("UDP: decided without a name, sends held until then; deny is port unreachable; ping and close are forwarded", async () => {
	const { udps, backend } = fakeInner();
	let closed = false;
	backend.close = () => { closed = true; };
	backend.ping = async () => true;
	const { asked, policy } = recorder(({ port }) => (port === 443 ? false : port === 53 ? { host: "9.9.9.9" } : true));
	const pb = policyBackend(backend, policy);
	const okEv = { onMessage: (d: Uint8Array) => got.push(Buffer.from(d).toString()), onClose: () => {} };
	const got: string[] = [];
	const s = pb.udp!({ host: "192.0.2.1", port: 123 }, okEv);
	s.send(enc.encode("a"));
	s.send(enc.encode("b"));
	await until(() => udps.length === 1);
	assert.deepEqual(udps[0]!.sent, ["a", "b"]);
	udps[0]!.ev.onMessage(enc.encode("r"));
	assert.deepEqual(got, ["r"]);
	pb.udp!({ host: "192.0.2.1", port: 53 }, okEv);
	await until(() => udps.length === 2);
	assert.equal(udps[1]!.host, "9.9.9.9");
	const err = await new Promise<Error | null>((res) => pb.udp!({ host: "192.0.2.1", port: 443 }, { onMessage() {}, onClose: res }));
	assert.equal((err as Error & { code?: string }).code, "ECONNREFUSED");
	assert.equal(udps.length, 2);
	assert.equal(asked[0]!.transport, "udp");
	assert.equal(await pb.ping!("192.0.2.1", 100), true);
	const noUdp = fakeInner().backend;
	delete noUdp.udp;
	assert.equal(policyBackend(noUdp, () => true).udp, undefined, "no inner udp(), no udp()");
	assert.equal(policyBackend(noUdp, () => true).ping, undefined);

	const g = guest(pb, "192.0.2.1", 443);
	pb.close();
	assert.ok(closed);
	assert.match(g.closeErr!.message, /backend closed/);
});

test("through NetStack and the direct backend: SYN-ACK before the ClientHello, bytes reach the server intact; a denial is a reset", async () => {
	const h = await hello();
	const got: Buffer[] = [];
	const sockets: import("node:net").Socket[] = [];
	const srv = createServer((s) => {
		sockets.push(s);
		s.on("data", (d) => { got.push(d); if (Buffer.concat(got).length >= h.length) s.write("ok"); });
		s.on("error", () => {});
	});
	await new Promise<void>((r) => srv.listen(0, "127.0.0.1", r));
	const port = (srv.address() as AddressInfo).port;
	const { asked, policy } = recorder(({ name }) => name === "example.org");
	const { stack, out } = mkStack(policyBackend(directBackend(), policy, { sniff: { [port]: "tls" } }));
	const gw = ip4("10.0.2.2");
	stack.send(tcp(40100, gw, port, 1000, 0, 2, undefined, [2, 4, 0x05, 0xb4]));
	await until(() => out.length === 1);
	const synack = out.shift()!;
	assert.equal(synack.flags, 2 | 16, "accepted before the inner connect");
	let rcv = (synack.seq! + 1) >>> 0, snd = 1001;
	stack.send(tcp(40100, gw, port, snd, rcv, 16));
	for (let o = 0; o < h.length; o += 1000) {
		const seg = h.subarray(o, o + 1000);
		stack.send(tcp(40100, gw, port, snd, rcv, 16, seg));
		snd += seg.length;
	}
	let reply = "";
	await until(() => {
		for (const r of out.splice(0)) {
			assert.equal(r.flags! & 4, 0, "no reset");
			if (r.payload.length) { reply += Buffer.from(r.payload).toString(); rcv = (rcv + r.payload.length) >>> 0; }
		}
		return reply === "ok";
	});
	assert.deepEqual(Buffer.concat(got), Buffer.from(h));
	assert.equal(asked[0]!.name, "example.org");

	// The same with a name the policy refuses.
	const { stack: s2, out: o2 } = mkStack(policyBackend(directBackend(), () => false, { sniff: { [port]: "tls" } }));
	s2.send(tcp(40101, gw, port, 1000, 0, 2));
	await until(() => o2.length === 1);
	const sa = o2.shift()!;
	s2.send(tcp(40101, gw, port, 1001, (sa.seq! + 1) >>> 0, 16, h.subarray(0, 1000)));
	s2.send(tcp(40101, gw, port, 2001, (sa.seq! + 1) >>> 0, 16, h.subarray(1000)));
	await until(() => o2.some((r) => (r.flags! & 4) !== 0));
	assert.equal(Buffer.concat(got).length, h.length, "nothing more reached the server");
	assert.equal(sockets.length, 1, "the refused one never connected");
	stack.close();
	s2.close();
	for (const s of sockets) s.destroy();
	srv.close();
});

test("over Wisp: the policy sees the placeholder address, its looked-up name and the SNI; connectByName sends the SNI to the server", async () => {
	const h = await captureClientHello("echo.test");
	await withWisp(async (wisp, seen) => {
		const { asked, policy } = recorder();
		const pb = policyBackend(wisp, policy, { connectByName: true });
		const [fake] = await pb.lookup("other.test");
		const echoed: Uint8Array[] = [];
		const c = pb.connect({ host: fake!, port: 443 }, { onConnect() {}, onData: (u8) => echoed.push(u8.slice()), onEnd() {}, onDrain() {}, onClose() {} });
		await tick();
		c.write(h);
		await until(() => joined(echoed).length === h.length);
		assert.deepEqual(asked, [{ transport: "tcp", host: fake, port: 443, dnsName: "other.test", protocol: "tls", name: "echo.test" }]);
		assert.deepEqual(seen.hosts, ["echo.test:443"], "the checked name, not the address the guest chose");
		assert.deepEqual(joined(echoed), Buffer.from(h));
		c.destroy();
	});
});

test("isPublicAddress: public IPv4 only; private, loopback, link-local, shared, multicast, documentation and reserved ranges and anything else are not", () => {
	for (const a of ["1.1.1.1", "8.8.8.8", "93.184.215.14", "100.63.255.255", "100.128.0.0", "172.15.255.255", "172.32.0.0", "192.169.0.0", "198.17.255.255", "198.20.0.0", "223.255.255.255"])
		assert.equal(isPublicAddress(a), true, a);
	for (const a of ["0.0.0.0", "10.0.2.2", "10.255.255.255", "100.64.0.1", "100.127.255.255", "127.0.0.1", "169.254.169.254", "172.16.0.1", "172.31.255.255",
		"192.0.0.8", "192.0.2.1", "192.168.1.1", "198.18.0.7", "198.19.255.255", "198.51.100.1", "203.0.113.9", "224.0.0.251", "239.255.255.250", "240.0.0.1", "255.255.255.255"])
		assert.equal(isPublicAddress(a), false, a);
	for (const a of ["", "example.org", "1.2.3", "1.2.3.4.5", "256.1.1.1", "01.2.3.4x", "::1", "2606:4700::1111", "::ffff:127.0.0.1", " 8.8.8.8",
		"012.0.0.1", "08.8.8.8", "1.1.1.01", "8.8.008.8", "00.0.0.0", "8.8.8.8\n", "１.1.1.1"])
		assert.equal(isPublicAddress(a), false, JSON.stringify(a));
});

test("as a policy over the direct backend: a guest connection to the host's own network address is refused and never reaches the host", async () => {
	const local = Object.values(networkInterfaces()).flat().find((i) => i && i.family === "IPv4" && !i.internal && !isPublicAddress(i.address))?.address;
	const sockets: import("node:net").Socket[] = [];
	const srv = createServer((s) => { sockets.push(s); s.on("error", () => {}); });
	await new Promise<void>((r) => srv.listen(0, "0.0.0.0", r));
	const port = (srv.address() as AddressInfo).port;
	const { asked, policy } = recorder(({ host }) => isPublicAddress(host));
	const pb = policyBackend(directBackend(), policy, { sniff: {} });
	for (const host of ["127.0.0.1", ...(local ? [local] : [])]) {
		const g = guest(pb, host, port);
		await until(() => g.closeErr !== undefined);
		assert.deepEqual(g.log, ["close"], `${host}: refused`);
	}
	assert.deepEqual(asked.map((a) => a.host), ["127.0.0.1", ...(local ? [local] : [])]);
	await new Promise((r) => setTimeout(r, 50));
	assert.equal(sockets.length, 0, "nothing reached the server");
	// The same backend without the policy does reach it.
	const open = guest(directBackend(), "127.0.0.1", port);
	await until(() => open.log.includes("connect"));
	await until(() => sockets.length === 1);
	open.h.destroy();
	pb.close();
	srv.close();
});
