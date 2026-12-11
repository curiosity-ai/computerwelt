#!/bin/bash
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
#
# The desktop row of test/work-bench.mjs: firefox-esr --headless on a
# profile (PROFILE, with ff-user.js as its user.js) loads URL, whose script
# dumps "WB phase ms" lines; once "WB done" comes, every Firefox process is
# killed. Exit 0 if the page finished within FF_TIMEOUT seconds (600). The
# page's phase lines go to /tmp/wb-info.
#   bash ff-run.sh PROFILE URL
log=/tmp/ff.log
firefox-esr --headless --no-remote --profile "$1" "$2" > $log 2>&1 &
pid=$!
if grep -m1 -q "^WB done" < <(timeout "${FF_TIMEOUT:-600}" tail -n +1 -f --pid=$pid $log); then rc=0; else rc=1; fi
grep "^WB " $log | tr '\n' ' ' > /tmp/wb-info
kill -9 $pid 2>/dev/null; pkill -9 -f firefox-esr 2>/dev/null
wait $pid 2>/dev/null
[ $rc = 0 ] || tail -5 $log >&2
exit $rc
