// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
/*
 * The tools the graphics layer adds to kwbox (guest/src/kwbox.c), for its
 * build to include (-include) and link with the objects that
 * graphics/guest/build.sh compiles: T(NAME, PROG, MAIN) per tool, for
 * `kwbox NAME`, run as PROG by the function MAIN.
 *
 *   vtest   graphics/virgl/bridge/vtest-bridge.c, stream link only: the guest GL
 *           forwarder, vtest clients to the host (GL_FORWARDER, graphics/js/gl.ts)
 */
#define KWBOX_EXTRA_TOOLS(T) \
	T("vtest", "vtest-bridge", vtest_bridge_main)
