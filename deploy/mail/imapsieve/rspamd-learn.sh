#!/bin/sh
# Called by the Dovecot IMAPSieve scripts with the message on standard input: $1 is "spam" or "ham", $2 the mailbox owner.
# Rspamd's own controller on this machine is used; nothing leaves it. Adjust the password to the one in your Rspamd's worker-controller.
exec /usr/bin/rspamc -h 127.0.0.1:11334 ${RSPAMD_PASSWORD:+-P "$RSPAMD_PASSWORD"} "learn_$1"
