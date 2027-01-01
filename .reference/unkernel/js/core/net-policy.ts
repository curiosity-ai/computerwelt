// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// NetStack backend wrapper that asks a policy before each guest connection
// reaches the inner backend, with the server name sniffed from the first
// bytes on chosen ports: the SNI of a TLS ClientHello (443) or the Host of
// an HTTP/1.x request (80).
//
//   policyBackend(inner, ({ name }) => name === "example.org")
//
// A sniffed port is accepted at once (the guest's SYN is answered before the
// inner backend is asked), its bytes are held until the name is known (or
// the byte cap or the timeout hits), then the policy decides, and the inner
// connection gets the held bytes. A refusal there becomes a reset. Other
// ports wait for no bytes (the server may speak first): the policy decides
// at connect time, and a refusal is a refusal. UDP flows reach the policy
// too, without a name.

import { UDP_QUEUE, type NetBackend, type NetConnection, type NetConnectionEvents, type NetDatagramEvents, type NetDatagramSocket } from "./net.ts";

/** What the first bytes of a sniffed port are parsed as. */
export type SniffProtocol = "tls" | "http";

/** One guest connection or UDP flow, as the policy sees it. */
export interface NetPolicyInfo {
	transport: "tcp" | "udp";
	/** The address the stack passed to the backend (an IPv4 dotted quad; wispBackend()'s are placeholders in 198.18.0.0/15). */
	host: string;
	port: number;
	/** The name the guest last looked up through this backend that resolved to `host` (lower case), if any. */
	dnsName?: string;
	/** What the sniffed bytes were: a TLS ClientHello or an HTTP/1.x request; undefined when not sniffed or not recognised. */
	protocol?: SniffProtocol;
	/** The sniffed name: the ClientHello's SNI host_name or the request's Host without its port, lower case, no trailing dot. */
	name?: string;
}

/**
 * `true` or nothing: connect; `false`: refuse (a reset on a sniffed
 * port, ICMP port unreachable for UDP); `{ host, port }`: connect the
 * inner backend there instead (either may be left out).
 */
export type NetPolicyVerdict = boolean | void | { host?: string; port?: number };

export type NetPolicy = (info: NetPolicyInfo) => NetPolicyVerdict | Promise<NetPolicyVerdict>;

export interface PolicyBackendOptions {
	/** The ports whose first bytes are sniffed, and as what; default `{ 443: "tls", 80: "http" }`. `{}` sniffs none. */
	sniff?: Record<number, SniffProtocol>;
	/** Bytes held while sniffing before the policy is asked without a name; default 32 KiB. */
	maxBytes?: number;
	/** Time from connect to a complete ClientHello or request head before the policy is asked without a name; default 10 s. */
	timeoutMs?: number;
	/**
	 * Connect the inner backend to the sniffed name (and the guest's port)
	 * instead of the address the guest chose, unless the verdict routes
	 * elsewhere. Default false.
	 */
	connectByName?: boolean;
	log?: (msg: string) => void;
}

/** close() drops every connection waiting for a verdict and closes the inner backend. */
export interface PolicyBackend extends NetBackend {
	close(): void;
}

/** The result of sniffing: protocol undefined when the bytes are not that protocol. */
export interface Sniffed {
	protocol?: SniffProtocol;
	name?: string;
}

const DEFAULT_SNIFF: Record<number, SniffProtocol> = { 443: "tls", 80: "http" };
const MAX_BYTES = 32 * 1024;
const TIMEOUT_MS = 10_000;
/** Addresses whose looked-up name is remembered (the most recent ones). */
const MAX_NAMES = 4096;
/** TLS records carry at most 2^14 bytes of plaintext (RFC 8446 5.1); some slack for old stacks. */
const MAX_RECORD = 16384 + 2048;

const latin1 = new TextDecoder("latin1");
const HOSTNAME = /^[a-z0-9_-]+(\.[a-z0-9_-]+)*$/;

function normHost(s: string): string | undefined {
	const n = s.toLowerCase().replace(/\.$/, "");
	return n.length <= 253 && HOSTNAME.test(n) ? n : undefined;
}

function concat(parts: Uint8Array[], total: number): Uint8Array {
	if (parts.length === 1) return parts[0]!;
	const b = new Uint8Array(total);
	let o = 0;
	for (const p of parts) { b.set(p, o); o += p.length; }
	return b;
}

/** The SNI host_name of a ClientHello body (after the handshake header). */
function clientHelloName(h: Uint8Array): string | undefined {
	const u16 = (i: number) => (h[i]! << 8) | h[i + 1]!;
	let p = 2 + 32;                                   // legacy_version, random
	if (p + 1 > h.length) return;
	p += 1 + h[p]!;                                   // legacy_session_id
	if (p + 2 > h.length) return;
	p += 2 + u16(p);                                  // cipher_suites
	if (p + 1 > h.length) return;
	p += 1 + h[p]!;                                   // legacy_compression_methods
	if (p + 2 > h.length) return;
	const end = Math.min(h.length, p + 2 + u16(p));
	p += 2;
	while (p + 4 <= end) {
		const type = u16(p), len = u16(p + 2);
		p += 4;
		if (p + len > end) return;
		if (type === 0) {                             // server_name: a list of (type, name)
			if (len < 2) return;
			const listEnd = Math.min(p + len, p + 2 + u16(p));
			for (let q = p + 2; q + 3 <= listEnd;) {
				const nameType = h[q]!, n = u16(q + 1);
				q += 3;
				if (q + n > listEnd) return;
				if (nameType === 0) return normHost(latin1.decode(h.subarray(q, q + n)));
				q += n;
			}
			return;
		}
		p += len;
	}
	return;
}

/**
 * Sniff a TLS ClientHello from the start of a stream: undefined while more
 * bytes are needed, else the protocol ("tls" when the bytes begin with
 * handshake records) and the SNI host_name if there is one. The
 * ClientHello may span records and need not end a record.
 */
export function sniffTls(b: Uint8Array): Sniffed | undefined {
	const parts: Uint8Array[] = [];
	let have = 0, off = 0, other = false;
	// Handshake records (type 22, version 3.x), up to the first other one
	// (a ChangeCipherSpec or early data may follow the ClientHello).
	while (off < b.length) {
		const avail = b.length - off;
		const len = avail >= 5 ? (b[off + 3]! << 8) | b[off + 4]! : -1;
		if (b[off] !== 22 || (avail > 1 && b[off + 1] !== 3) || len === 0 || len > MAX_RECORD) {
			if (!off) return {};
			other = true;
			break;
		}
		if (len < 0) break;
		const body = b.subarray(off + 5, Math.min(off + 5 + len, b.length));
		parts.push(body);
		have += body.length;
		off += 5 + len;
	}
	const more = other ? { protocol: "tls" as const } : undefined;
	if (have < 4) return more;
	const hs = concat(parts, have);
	if (hs[0] !== 1) return { protocol: "tls" };   // not a ClientHello
	const msgLen = (hs[1]! << 16) | (hs[2]! << 8) | hs[3]!;
	if (have < 4 + msgLen) return more;
	return { protocol: "tls", name: clientHelloName(hs.subarray(4, 4 + msgLen)) };
}

const REQUEST_LINE = /^[A-Z]{1,20} \S+ HTTP\/1\.[01]$/;
const REQUEST_PREFIX = /^[A-Z]{0,20}(?: \S*(?: \S*)?)?\r?$/;

/**
 * Sniff an HTTP/1.x request head from the start of a stream: undefined
 * while more bytes are needed, else the protocol ("http" when it begins
 * with a request line) and the Host header's name, without its port.
 */
export function sniffHttp(b: Uint8Array): Sniffed | undefined {
	const text = latin1.decode(b);
	const lines = text.split("\n");
	const complete = lines.length - 1;                // the last piece has no newline yet
	if (!complete) return REQUEST_PREFIX.test(text) ? undefined : {};
	if (!REQUEST_LINE.test(lines[0]!.replace(/\r$/, ""))) return {};
	for (let i = 1; i < complete; i++) {
		const line = lines[i]!.replace(/\r$/, "");
		if (!line) return { protocol: "http" };       // end of the head, no Host
		const m = /^host:[ \t]*(.*?)[ \t]*$/i.exec(line);
		if (!m) continue;
		const v = m[1]!;
		const host = v.startsWith("[") ? v.slice(1, v.indexOf("]")) : v.replace(/:\d*$/, "");
		return { protocol: "http", name: normHost(host) };
	}
	return undefined;
}

/** [network, prefix length] of the IPv4 ranges that are not the public internet (RFC 6890 and RFC 1112). */
const NOT_PUBLIC: ReadonlyArray<readonly [string, number]> = [
	["0.0.0.0", 8],        // this network
	["10.0.0.0", 8],       // private
	["100.64.0.0", 10],    // shared address space (carrier-grade NAT)
	["127.0.0.0", 8],      // loopback
	["169.254.0.0", 16],   // link local, cloud instance metadata among it
	["172.16.0.0", 12],    // private
	["192.0.0.0", 24],     // IETF protocol assignments
	["192.0.2.0", 24],     // documentation
	["192.168.0.0", 16],   // private
	["198.18.0.0", 15],    // benchmarking
	["198.51.100.0", 24],  // documentation
	["203.0.113.0", 24],   // documentation
	["224.0.0.0", 4],      // multicast
	["240.0.0.0", 4],      // reserved, and the broadcast address
];

/** A dotted quad in its canonical form (decimal, no leading zeros: other spellings are not read alike by every parser) as a number. */
function ip4Number(s: string): number | undefined {
	const m = /^(0|[1-9]\d{0,2})\.(0|[1-9]\d{0,2})\.(0|[1-9]\d{0,2})\.(0|[1-9]\d{0,2})$/.exec(s);
	if (!m) return;
	const b = m.slice(1).map(Number);
	if (b.some((x) => x > 255)) return;
	return ((b[0]! << 24) | (b[1]! << 16) | (b[2]! << 8) | b[3]!) >>> 0;
}

const NOT_PUBLIC_RANGES = NOT_PUBLIC.map(([net, bits]) => [ip4Number(net)!, bits === 0 ? 0 : (0xffffffff << (32 - bits)) >>> 0] as const);

/**
 * Whether `host` is an IPv4 address on the public internet: false for
 * private, loopback, link-local (cloud metadata), shared, multicast,
 * documentation and reserved ranges, and for anything that is not a dotted
 * quad in canonical form (as NetStack writes it: no leading zeros). As a
 * policy, `({ host }) => isPublicAddress(host)` keeps a guest on
 * directBackend() off the host's own networks: `host` is the address the
 * connection goes to there. Not with Wisp, whose addresses are placeholders
 * in 198.18.0.0/15, nor with `connectByName` or a verdict that reroutes,
 * since then the inner backend connects elsewhere.
 */
export function isPublicAddress(host: string): boolean {
	const n = ip4Number(host);
	return n !== undefined && NOT_PUBLIC_RANGES.every(([net, mask]) => ((n & mask) >>> 0) !== net);
}

/**
 * Wrap `inner` so that `policy` decides each guest TCP connection and UDP
 * flow: allow, refuse, or send it elsewhere. On the sniffed ports (443 as
 * TLS, 80 as HTTP; `sniff`) the connection is accepted at once and the
 * guest's first bytes are held until the ClientHello's SNI or the request's
 * Host is known; the policy then gets it as `name` and the inner backend
 * gets the held bytes. When the bytes are not that protocol, carry no name,
 * or do not complete within `maxBytes` or `timeoutMs`, the policy is asked
 * with `name` undefined. Other ports, and UDP, are decided at once without
 * a name. A policy that throws or rejects refuses.
 *
 * The sniffed name is what the guest wrote: SNI and Host are not
 * authenticated, and the guest chooses the address it connects to, so a
 * policy by name holds only if the connection goes to that name: set
 * `connectByName` (or return `{ host: info.name }`), or compare `name`
 * with `dnsName`. A guest using Encrypted Client Hello shows only the outer
 * name, and one without SNI (or on another port) none. Because a sniffed
 * port is accepted before the inner backend connects, a refusal or a failed
 * inner connect reaches the guest as a reset, not a refused connect.
 */
export function policyBackend(inner: NetBackend, policy: NetPolicy, opts: PolicyBackendOptions = {}): PolicyBackend {
	const log = opts.log;
	const sniffPorts = opts.sniff ?? DEFAULT_SNIFF;
	const maxBytes = opts.maxBytes ?? MAX_BYTES;
	const timeoutMs = opts.timeoutMs ?? TIMEOUT_MS;
	const byName = opts.connectByName ?? false;
	const names = new Map<string, string>();       // address -> the name last looked up for it
	const waiting = new Set<() => void>();         // each undecided connection's abort()
	const innerUdp = inner.udp?.bind(inner);
	const innerPing = inner.ping?.bind(inner);

	const describe = (i: NetPolicyInfo) => `${i.transport} ${i.host}:${i.port}${i.name ? ` (${i.name})` : ""}`;

	/** The policy's verdict; a throw or a rejection refuses. Always asynchronous. */
	function ask(info: NetPolicyInfo): Promise<NetPolicyVerdict> {
		return new Promise<NetPolicyVerdict>((res) => res(policy({ ...info }))).catch((e: unknown) => {
			log?.(`[net] policy for ${describe(info)} failed: ${(e as Error)?.message ?? e}`);
			return false;
		});
	}

	/** Where an allowed connection goes, or null for a refusal. */
	function target(info: NetPolicyInfo, v: NetPolicyVerdict): { host: string; port: number } | null {
		if (v === false) return null;
		const host = byName && info.name ? info.name : info.host;
		if (v && typeof v === "object") return { host: v.host ?? host, port: v.port ?? info.port };
		return { host, port: info.port };
	}

	const refusedError = () => Object.assign(new Error("connection refused by policy"), { code: "ECONNREFUSED" });

	function gated(addr: { host: string; port: number }, ev: NetConnectionEvents, proto: SniffProtocol | undefined): NetConnection {
		const early = proto !== undefined;
		const info: NetPolicyInfo = { transport: "tcp", host: addr.host, port: addr.port };
		const dnsName = names.get(addr.host);
		if (dnsName) info.dnsName = dnsName;
		// sniff: holding bytes until a name; wait: the verdict or the inner connect;
		// open: the inner connection is up and events pass through; dead: no events follow.
		let state: "sniff" | "wait" | "open" | "dead" = early ? "sniff" : "wait";
		let held: Uint8Array[] = [], heldBytes = 0;
		let ended = false, paused = false;
		let conn: NetConnection | null = null;
		let timer: ReturnType<typeof setTimeout> | undefined;

		const kill = () => {
			state = "dead";
			clearTimeout(timer);
			waiting.delete(abort);
			held = [];
			heldBytes = 0;
		};
		const abort = () => {
			if (state === "dead") return;
			const c = conn;
			kill();
			c?.destroy();
			ev.onClose(new Error("backend closed"));
		};
		waiting.add(abort);

		/** The sniff so far, or the unfinished one (cap, timeout, guest FIN). */
		function sniff(final: boolean): Sniffed | undefined {
			const b = concat(held, heldBytes);
			const s = proto === "tls" ? sniffTls(b.subarray(0, maxBytes)) : sniffHttp(b.subarray(0, maxBytes));
			if (s || !(final || heldBytes >= maxBytes)) return s;
			return heldBytes ? { protocol: proto } : {};
		}

		function decide(s: Sniffed): void {
			state = "wait";
			clearTimeout(timer);
			if (s.protocol) info.protocol = s.protocol;
			if (s.name) info.name = s.name;
			void ask(info).then((v) => {
				if (state === "dead") return;
				const t = target(info, v);
				if (!t) {
					kill();
					ev.onClose(refusedError());
					return;
				}
				connectInner(t);
			});
		}

		function connectInner(t: { host: string; port: number }): void {
			let up = false;
			const c = inner.connect(t, {
				onConnect: () => {
					up = true;
					if (conn && state === "wait") opened();
				},
				onData: (u8) => { if (state === "open") ev.onData(u8); },
				onEnd: () => { if (state === "open") ev.onEnd(); },
				onDrain: () => { if (state === "open") ev.onDrain(); },
				onClose: (err) => {
					if (state === "dead") return;
					const wasOpen = state === "open";
					kill();
					// Accepted already: a failed connect must reach the guest as a reset.
					ev.onClose(!wasOpen && early && !err ? new Error("connection refused") : err);
				},
			});
			if (state === "dead") return;               // closed during connect()
			conn = c;
			if (up) opened();
		}

		function opened(): void {
			state = "open";
			waiting.delete(abort);
			const c = conn!;
			if (paused) c.pause();
			const replay = held, had = heldBytes;
			held = [];
			heldBytes = 0;
			for (const b of replay) {
				if (state !== "open") return;
				c.write(b);
			}
			if (state !== "open") return;
			if (ended) c.end();
			if (!early) ev.onConnect();
			else if (had) ev.onDrain();               // the held bytes left this layer's buffer
		}

		if (early) {
			queueMicrotask(() => { if (state !== "dead") ev.onConnect(); });
			timer = setTimeout(() => { if (state === "sniff") decide(sniff(true)!); }, timeoutMs);
		} else decide({});

		return {
			write(u8) {
				if (state === "dead") return;
				if (state === "open") return conn!.write(u8);
				held.push(u8.slice());
				heldBytes += u8.length;
				if (state !== "sniff") return;
				const s = sniff(false);
				if (s) decide(s);
			},
			end() {
				if (state === "dead") return;
				if (state === "open") return conn!.end();
				ended = true;
				if (state === "sniff") decide(sniff(true)!);
			},
			destroy() {
				if (state === "dead") return;
				const c = conn;
				kill();
				c?.destroy();
			},
			pause() {
				paused = true;
				if (state === "open") conn!.pause();
			},
			resume() {
				paused = false;
				if (state === "open") conn!.resume();
			},
			get buffered() { return heldBytes + (state === "open" ? conn!.buffered : 0); },
		};
	}

	return {
		connect(addr, ev) {
			return gated(addr, ev, sniffPorts[addr.port]);
		},
		...(innerUdp && {
			udp(addr: { host: string; port: number }, ev: NetDatagramEvents): NetDatagramSocket {
				const info: NetPolicyInfo = { transport: "udp", host: addr.host, port: addr.port };
				const dnsName = names.get(addr.host);
				if (dnsName) info.dnsName = dnsName;
				let sock: NetDatagramSocket | null = null, dead = false;
				const queue: Uint8Array[] = [];
				const finish = (err: Error | null) => {
					if (dead) return;
					dead = true;
					waiting.delete(abort);
					ev.onClose(err);
				};
				const abort = () => finish(new Error("backend closed"));
				waiting.add(abort);
				void ask(info).then((v) => {
					if (dead) return;
					const t = target(info, v);
					if (!t) return finish(refusedError());
					waiting.delete(abort);
					const s = innerUdp(t, { onMessage: (d) => { if (!dead) ev.onMessage(d); }, onClose: finish });
					if (dead) return;
					sock = s;
					for (const d of queue.splice(0)) s.send(d);
				});
				return {
					send(data) {
						if (dead) return;
						if (sock) sock.send(data);
						else if (queue.length < UDP_QUEUE) queue.push(data);
					},
					close() {
						if (dead) return;
						dead = true;
						waiting.delete(abort);
						sock?.close();
					},
				};
			},
		}),
		lookup(name) {
			return inner.lookup(name).then((ips) => {
				const n = normHost(name);
				if (n) {
					for (const ip of ips) {
						if (ip === n) continue;
						names.delete(ip);
						names.set(ip, n);
						if (names.size > MAX_NAMES) names.delete(names.keys().next().value!);
					}
				}
				return ips;
			});
		},
		...(innerPing && { ping: innerPing }),
		close() {
			for (const abort of [...waiting]) abort();
			inner.close?.();
		},
	};
}
