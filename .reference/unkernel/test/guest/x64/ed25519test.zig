// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const Ed = std.crypto.sign.Ed25519;
const Hash = std.crypto.hash.sha2.Sha512;

fn hex(comptime n: usize, comptime text: []const u8) [n]u8 {
    @setEvalBranchQuota(10000);
    var bytes: [n]u8 = undefined;
    _ = std.fmt.hexToBytes(&bytes, text) catch unreachable;
    return bytes;
}

const Vector = struct { seed: [32]u8, pk: [32]u8, signature: [64]u8, msg: []const u8 };
// RFC 8032 section 7.1, tests 1, 2 and 3. These are public test keys.
const vectors = [_]Vector{
    .{
        .seed = hex(32, "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60"),
        .pk = hex(32, "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a"),
        .signature = hex(64, "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b"),
        .msg = "",
    },
    .{
        .seed = hex(32, "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb"),
        .pk = hex(32, "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c"),
        .signature = hex(64, "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00"),
        .msg = "\x72",
    },
    .{
        .seed = hex(32, "c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7"),
        .pk = hex(32, "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025"),
        .signature = hex(64, "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a"),
        .msg = "\xaf\x82",
    },
};

noinline fn checkVector(v: *const Vector) !void {
    const key = try Ed.KeyPair.generateDeterministic(v.seed);
    if (!std.mem.eql(u8, &v.pk, &key.public_key.toBytes())) return error.PublicKeyMismatch;
    const signature = try key.sign(v.msg, null);
    if (!std.mem.eql(u8, &v.signature, &signature.toBytes())) return error.SignatureMismatch;
    try signature.verify(v.msg, key.public_key);
    try signature.verifyStrict(v.msg, key.public_key);
    var bad = v.signature;
    bad[0] ^= 1;
    Ed.Signature.fromBytes(bad).verify(v.msg, key.public_key) catch return;
    return error.AcceptedBadSignature;
}

noinline fn checkRandom(hash: *Hash, seed: [32]u8, msg: []const u8) !void {
    const key = try Ed.KeyPair.generateDeterministic(seed);
    const signature = try key.sign(msg, null);
    try signature.verify(msg, key.public_key);
    try signature.verifyStrict(msg, key.public_key);
    hash.update(&key.public_key.toBytes());
    hash.update(&signature.toBytes());
}

fn run() !void {
    for (&vectors) |*v| try checkVector(v);
    var rng = std.Random.DefaultPrng.init(0x6e8dc2f843751a90);
    var hash = Hash.init(.{});
    for (0..32) |i| {
        var seed: [32]u8 = undefined;
        var msg: [513]u8 = undefined;
        rng.random().bytes(&seed);
        rng.random().bytes(&msg);
        try checkRandom(&hash, seed, msg[0 .. i * 16 + 1]);
    }
    var digest: [64]u8 = undefined;
    hash.final(&digest);
    const encoded = std.fmt.bytesToHex(digest, .lower);
    const label = "ed25519: RFC8032=3 random=32 corrupted-signatures=rejected sha512=";
    _ = std.os.linux.write(1, label.ptr, label.len);
    _ = std.os.linux.write(1, &encoded, encoded.len);
    _ = std.os.linux.write(1, "\n", 1);
}

pub fn main() u8 {
    run() catch |err| {
        const name = @errorName(err);
        _ = std.os.linux.write(2, name.ptr, name.len);
        return 1;
    };
    return 0;
}
