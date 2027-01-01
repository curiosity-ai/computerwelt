// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
// Optional real amd64 userland regression; prepare the disposable root with
// x86-userland-root.py, then: node test/x86-userland.mjs ROOT [LOGDIR]
import assert from "node:assert/strict";
import { writeFile, mkdir } from "node:fs/promises";
import { spawnSync } from "node:child_process";
import { resolve, join } from "node:path";
import { createKernel, nodeFs } from "../js/node.ts";

const root = resolve(process.argv[2]);
const out = resolve(process.argv[3] ?? "vendor/build/x64-audit/userland");
await mkdir(out, { recursive: true });
const python = `import json,zlib,hashlib,decimal,math,mmap,os
a=[{'n':i,'s':str(i*i)} for i in range(10000)]
b=json.dumps(a,sort_keys=True).encode()
assert zlib.decompress(zlib.compress(b))==b
assert decimal.Decimal(2).sqrt()**2>decimal.Decimal('1.99999999999999999999')
assert math.sin(0)==0
for r in range(16):
 m=mmap.mmap(-1,1048576); m[:]=b'x'*1048576
 p=os.fork()
 if p==0:
  m[0]=121; os._exit(0)
 assert os.waitpid(p,0)[1]==0
 m.close()
print(hashlib.sha512(b).hexdigest())`;
const native = spawnSync(join(root, "lib/ld-musl-x86_64.so.1"),
  ["--library-path", `${root}/lib:${root}/usr/lib`, join(root, "usr/bin/python3"), "-c", python],
  { encoding: "utf8", env: { ...process.env, PYTHONHOME: `${root}/usr` }, timeout: 120000 });
assert.equal(native.status, 0, native.stderr);
await writeFile(join(out, "python-native.log"), native.stdout);
await writeFile(join(root, "etc/ssh/sshd_config"), `ListenAddress 127.0.0.1
Port 2222
HostKey /etc/ssh/ssh_host_ed25519_key
PidFile /run/sshd.pid
AuthorizedKeysFile /root/.ssh/authorized_keys
PermitRootLogin prohibit-password
PasswordAuthentication no
StrictModes no
UseDNS no
`);
const results = [];
for (const cpus of [1, 2]) for (const jit of [true, false]) {
  const name = `${cpus}cpu-${jit ? "jit" : "nojit"}`;
  let consoleText = "";
  const vm = await createKernel({ cpus, jit, memoryMiB: 1024, worker: cpus > 1,
    mounts: { "/mnt/x86": nodeFs(root) },
    onOutput: (b) => { consoleText += new TextDecoder().decode(b); }, log: () => {} });
  async function run(args, timeout = 120000) {
    const r = await vm.exec("chroot", ["/tmp/x86", ...args], { timeout });
    assert.equal(r.exitCode, 0, `${name} ${args[0]}: ${JSON.stringify(r)}`);
    return r;
  }
  try {
    const bind = await vm.exec("sh", ["-c", "mkdir -p /tmp/x86/dev /tmp/x86/proc; cp -a /mnt/x86/bin /mnt/x86/lib /mnt/x86/usr /mnt/x86/etc /mnt/x86/root /mnt/x86/run /mnt/x86/var /tmp/x86/; chown -R 0:0 /tmp/x86; mount --bind /dev /tmp/x86/dev; mount --bind /proc /tmp/x86/proc"], { timeout: 30000 });
    assert.equal(bind.exitCode, 0, bind.stderr);
    await run(["/usr/bin/ssh-keygen", "-A"]);
    await run(["/bin/sh", "-c", "/bin/busybox cat /etc/ssh/ssh_host_ed25519_key.pub > /root/.ssh/authorized_keys"]);
    await run(["/usr/sbin/sshd", "-E", "/run/sshd.log"]);
    const login = await run(["/usr/bin/ssh", "-i", "/etc/ssh/ssh_host_ed25519_key", "-p", "2222",
      "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=no", "-o", "UserKnownHostsFile=/dev/null",
      "root@127.0.0.1", "printf 'ssh-isa-ok\\n'; /bin/busybox id -u"]);
    assert.equal(login.stdout, "ssh-isa-ok\n0\n");
    for (let i = 0; i < 12; i += 2) {
      const runs = await Promise.all([run(["/usr/bin/python3", "-c", python]), run(["/usr/bin/python3", "-c", python])]);
      for (const r of runs) assert.equal(r.stdout, native.stdout);
    }
    assert.doesNotMatch(consoleText, /BUG:|Bad page map|Kernel panic|FAIL/);
    results.push({ name, ssh: "public-key login: amd64 client and server", python: "12 native comparisons", passed: true });
    console.log(`ok ${name}: amd64 SSH login and 12 Python native comparisons`);
  } finally {
    await writeFile(join(out, `${name}.console.log`), consoleText);
    await vm.stop();
  }
}
await writeFile(join(out, "summary.json"), JSON.stringify(results, null, 2) + "\n");
