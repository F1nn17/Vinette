#!/usr/bin/env sh
# Signs in to a running Vinette (dev mail account) and prints the value of a Cookie header with the session, for tools that cannot do the CSRF
# dance themselves (Schemathesis in .github/workflows/api-fuzz.yml). Usage: scripts/ci-session.sh http://localhost:5080 alice@vinette.test alice-pass
set -eu
url=$1
address=$2
password=$3
jar=$(mktemp)
trap 'rm -f "$jar"' EXIT

token=$(curl -fsS -c "$jar" -b "$jar" "$url/api/v1/csrf" | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')
[ -n "$token" ] || { echo "no CSRF token" >&2; exit 1; }
curl -fsS -o /dev/null -c "$jar" -b "$jar" -X POST "$url/api/v1/auth/login" \
  -H "Content-Type: application/json" -H "X-CSRF-Token: $token" \
  -d "{\"address\":\"$address\",\"password\":\"$password\",\"rememberMe\":false}" || { echo "sign-in failed" >&2; exit 1; }

# Netscape jar: name and value are the last two fields; HttpOnly lines start with "#HttpOnly_" (a comment for most readers, a cookie here).
sed 's/^#HttpOnly_//' "$jar" | awk -F'\t' 'NF >= 7 && $1 !~ /^#/ { printf "%s%s=%s", sep, $6, $7; sep = "; " }'
