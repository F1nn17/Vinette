#!/usr/bin/env bash
# Backup, wipe, restore (VIN-289, docs/backup-restore.md): the image `vinette:dev` (make docker) against the dev mail on Dovecot (make dev-mail).
#
#   1. a Vinette with a new data volume gets a second factor, a label, a key for scripts and a scheduled mail (scripts/backup-restore-check.mjs seed);
#   2. scripts/backup.sh takes the volume (the application stopped for it), the container and the volume are DELETED;
#   3. scripts/restore.sh puts the archive into a new volume, a new container starts, and the check signs in with the second factor, finds the label and
#      the scheduled mail and reads the mailbox with the key (check.mjs verify, a new process: nothing is carried over but the state file);
#   4. the same archive WITHOUT the keys is restored the same way, and the check has to FAIL: it is the proof that the check can tell a good restore from
#      a bad one (a restore that "passes" whatever happens is worse than none).
# Needs docker, node 24 and the dev mail up (the test does not start it). Nothing is left behind.
set -euo pipefail

cd "$(dirname "$0")/.."
IMAGE=${IMAGE:-vinette:dev}
PORT=${PORT:-8080}
# On a Linux runner the container shares the network of the host, where the dev mail listens (as the CSP check of the e2e job does). Where that is not so (Docker
# Desktop), put the container into the network of the dev mail and name it: NETWORK=docker_default MAIL_HOST=mailserver IMAP_PORT=993 SMTP_PORT=587.
NETWORK=${NETWORK:-host}
MAIL_HOST=${MAIL_HOST:-localhost}
IMAP_PORT=${IMAP_PORT:-3993}
SMTP_PORT=${SMTP_PORT:-3587}
URL=http://127.0.0.1:$PORT
# Where node cannot reach the container from the host (a proxy tool that takes the traffic of node.exe to localhost, see AGENTS.md): NODE_IMAGE=node:24-alpine runs
# the check inside the network of the container instead.
NODE_IMAGE=${NODE_IMAGE:-}
work=$(mktemp -d)
name=vinette-backup-test
volume=vinette-backup-test-data

cleanup() {
  docker rm -f "$name" >/dev/null 2>&1 || true
  docker volume rm -f "$volume" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

# A path for `docker -v`: on Git Bash for Windows a path like /tmp/x is not one Docker can see; cygpath turns it into C:/... (elsewhere it is left as it is).
hostpath() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi; }

check() {
  if [ -n "$NODE_IMAGE" ]; then
    docker run --rm --network "$NETWORK" -v "$(hostpath "$PWD/scripts")":/s:ro -v "$(hostpath "$work")":/state "$NODE_IMAGE" node /s/backup-restore-check.mjs "$1" "http://$name:$PORT" /state/state.json
  else
    node scripts/backup-restore-check.mjs "$1" "$URL" "$work/state.json"
  fi
}

start() {
  # The flags of the compose file and of the chart: read-only root, no capabilities (docs/image-security.md); the mail is the dev Dovecot on the host.
  publish=()
  if [ "$NETWORK" != host ]; then publish=(-p "$PORT:$PORT"); fi
  docker run -d --name "$name" --network "$NETWORK" ${publish[@]+"${publish[@]}"} --read-only --cap-drop ALL --security-opt no-new-privileges:true -v "$volume":/data \
    -e ASPNETCORE_HTTP_PORTS="$PORT" \
    -e VINETTE_Imap__Host="$MAIL_HOST" -e VINETTE_Imap__Port="$IMAP_PORT" -e VINETTE_Imap__Security=Tls -e VINETTE_Imap__AllowInvalidCertificate=true \
    -e VINETTE_Smtp__Host="$MAIL_HOST" -e VINETTE_Smtp__Port="$SMTP_PORT" -e VINETTE_Smtp__Security=StartTls -e VINETTE_Smtp__AllowInvalidCertificate=true \
    -e VINETTE_AppTokens__Enabled=true \
    -e VINETTE_Security__LoginRateLimit__MaxFailuresPerIp=1000 -e VINETTE_Security__LoginRateLimit__MaxAttemptsPerMinutePerIp=1000 \
    "$IMAGE" >/dev/null
  for _ in $(seq 1 45); do
    if curl -fs "$URL/api/v1/health" >/dev/null 2>&1; then return 0; fi
    sleep 2
  done
  docker logs "$name" >&2 || true
  echo "Vinette did not start" >&2
  exit 1
}

echo "== 1. a new Vinette, and the data a backup has to keep"
docker volume create "$volume" >/dev/null
start
check seed

echo "== 2. backup (the application is stopped for it), then everything is deleted"
sh scripts/backup.sh --docker "$volume" --stop "$name" --out "$work"
archive=$(ls "$work"/vinette-data-*.tgz)
docker rm -f "$name" >/dev/null
docker volume rm "$volume" >/dev/null
if docker volume inspect "$volume" >/dev/null 2>&1; then echo "the volume is still there" >&2; exit 1; fi

echo "== 3. restore into a new volume, a new container, the check"
sh scripts/restore.sh --docker "$volume" "$archive"
start
check verify

echo "== 4. the same archive without the keys: the check has to fail"
docker rm -f "$name" >/dev/null
docker volume rm "$volume" >/dev/null
mkdir "$work/nokeys"
tar xzf "$archive" -C "$work/nokeys" --exclude='./keys' --exclude='./keys/*'
( cd "$work/nokeys" && tar czf "$work/without-keys.tgz" . )
sh scripts/restore.sh --docker "$volume" "$work/without-keys.tgz"
start
if check verify; then
  echo "the check passed on a restore without the keys: the check proves nothing" >&2
  exit 1
fi
echo "The check failed on the restore without the keys, as it has to."
echo "OK: backup, wipe and restore keep the second factor, the label, the scheduled mail and the key for scripts."
