# Dovecot IMAPSieve: a message moved OUT of the spam folder (Vinette's "Not spam") is shown to Rspamd as good mail.
# Part of the recipe in docs/mail-server.md ("Spam and learning"). Not run by Vinette.
require ["vnd.dovecot.pipe", "copy", "imapsieve", "environment", "variables"];

if environment :matches "imap.mailbox" "*" {
  set "mailbox" "${1}";
}

# moving between two folders that are not the inbox (the spam folder to the trash, say) teaches nothing
if string "${mailbox}" "Trash" {
  stop;
}

if environment :matches "imap.user" "*" {
  set "username" "${1}";
}

pipe :copy "rspamd-learn.sh" ["ham", "${username}"];
