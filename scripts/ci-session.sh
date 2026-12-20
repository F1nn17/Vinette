#!/usr/bin/env sh
# Signs in to a running Vinette (dev mail account) and prints the value of a Cookie header with the session, for tools that cannot do the CSRF
# dance themselves (Schemathesis in .github/workflows/api-fuzz.yml). Usage: scripts/ci-session.sh http://localhost:5080 alice@vinette.test alice-pass
set -eu
url=$1
address=$2
password=$3
jar=$(mktemp)
trap 'rm -f "$jar"' EXIT

# The cookies are "Secure" and the application is on plain http here: curl keeps them in the jar but does not send them back. So the Cookie header is
# built from the jar by hand. Netscape jar: name and value are the last two fields; HttpOnly lines start with "#HttpOnly_" (a comment for most
# readers, a cookie here).
header() {
  sed 's/^#HttpOnly_//' "$jar" | awk -F'\t' 'NF >= 7 && $1 !~ /^#/ { printf "%s%s=%s", sep, $6, $7; sep = "; " }'
}

token=$(curl -fsS -c "$jar" "$url/api/v1/csrf" | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')
[ -n "$token" ] || { echo "no CSRF token" >&2; exit 1; }
curl -fsS -o /dev/null -b "$jar" -c "$jar" -X POST "$url/api/v1/auth/login" \
  -H "Cookie: $(header)" -H "Origin: $url" -H "Content-Type: application/json" -H "X-CSRF-Token: $token" \
  -d "{\"address\":\"$address\",\"password\":\"$password\",\"rememberMe\":false}" || { echo "sign-in failed" >&2; exit 1; }

header
