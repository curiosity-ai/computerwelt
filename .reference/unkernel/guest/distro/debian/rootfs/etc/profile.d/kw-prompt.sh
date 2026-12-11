# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
# Prompt: a minimal take on oh-my-zsh's pygmalion theme, "dir ⇒".
# 20locale.sh (sourced first) sets LANG=C.UTF-8, so ash counts ⇒ as one
# column.
#
# History: bash writes ~/.bash_history only when the shell exits, and the
# console's shell never does (closing or reloading the page, a reboot or
# poweroff ends it with the machine), which would lose a boot's commands.
# Each command is appended to it at the next prompt instead, as
# Alpine's busybox ash does. Not exported: every interactive bash reads
# this file (/etc/profile, or /usr/lib/kw/shrc), other shells ignore it.

export LANG=${LANG:-C.UTF-8}
PS1='\[\033[36m\]\w \[\033[35m\]⇒\[\033[0m\] '
case ${PROMPT_COMMAND-} in
*'history -a'*) ;;
*) PROMPT_COMMAND="history -a${PROMPT_COMMAND:+; $PROMPT_COMMAND}" ;;
esac
