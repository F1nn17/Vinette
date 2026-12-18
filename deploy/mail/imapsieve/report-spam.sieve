# Dovecot IMAPSieve: a message moved INTO the spam folder is shown to Rspamd as spam.
# Part of the recipe in docs/mail-server.md ("Spam and learning"). Not run by Vinette.
require ["vnd.dovecot.pipe", "copy", "imapsieve", "environment", "variables"];

if environment :matches "imap.user" "*" {
  set "username" "${1}";
}

pipe :copy "rspamd-learn.sh" ["spam", "${username}"];
