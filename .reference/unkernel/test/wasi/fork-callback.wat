;; SPDX-License-Identifier: MIT
;; Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
;; pp_fork() (posix.h) from a function that the embedder's import module calls
;; back, so with a frame of the host's on the stack: ENOTSUP, its exit status.
;; Asyncify is run on it as on fork.c. Run by test/wasi-binfmt.ts.
(module
  (import "posix_v0" "fork" (func $fork (param i32 i32 i32 i32) (result i32)))
  (import "test_host" "call" (func $call (param funcref)))
  (import "wasi_snapshot_preview1" "proc_exit" (func $exit (param i32)))
  (memory (export "memory") 1)
  (global $sp (export "__stack_pointer") (mut i32) (i32.const 65536))
  (global $e (export "e") (mut i32) (i32.const 0))
  (elem declare func $back)
  (func $back
    (global.set $e (call $fork (i32.const 0) (i32.const 1024) (i32.const 1024) (i32.const 16))))
  (func (export "_start")
    (call $call (ref.func $back))
    (call $exit (global.get $e))))
