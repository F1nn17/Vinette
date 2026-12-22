#!/usr/bin/env bash
# The drill of disaster recovery (VIN-321, docs/disaster-recovery.md, workflow dr-drill.yml): everything of an installation is lost, and it is raised again
# from a backup on a clean stand.
#
#   1. Vinette with all it can keep in Redis (AOF on) gets a second factor with recovery codes, a label, a key for scripts and a mail scheduled for soon;
#   2. scripts/backup.sh takes the data volume (files and the keys of Data Protection) and an RDB snapshot of Redis, with the application stopped;
#   3. DISASTER: the application, its volume, Redis and its volume are deleted. The mail server is not ours and survives;
#   4. restore as docs/backup-restore.md says, the clock runs (RTO); then sign-in, the second factor, a spent recovery code, the label, the key for
#      scripts and the delivery of the scheduled mail by the restored instance are checked (scripts/backup-restore-check.mjs);
#   5. the control: the same restore WITHOUT the Redis snapshot. The volume remembers the marker of the state that Redis lost, so sign-in has to stay
#      closed (shared_state_reset, VIN-313); after the administrator accepts the loss the check must still fail, or the drill proves nothing.
# Needs docker and the image (IMAGE, default vinette:dev: make docker). Nothing is published on the host and nothing is left behind.
# The summary goes to $GITHUB_STEP_SUMMARY when it is set.
set -euo pipefail

cd "$(dirname "$0")/.."
PREFIX=${PREFIX:-vinette-dr}
. scripts/dr-lib.sh
# Seconds until the scheduled mail is due: longer than the backup and the disaster take, so that the old instance cannot have sent it.
export CHECK_SEND_IN_SECONDS=${CHECK_SEND_IN_SECONDS:-180}

work=$(mktemp -d)
# The node containers run as their own user and write the state file here.
chmod 777 "$work"
data=$PREFIX-data
redisdata=$PREFIX-redisdata
trap 'status=$?; [ "$status" -eq 0 ] || docker logs --tail 60 "$PREFIX-app" || true; cleanup_containers; rm -rf "$work"' EXIT
cleanup_containers

new_volume() { docker volume create --label "vinette.test=$PREFIX" "$1" >/dev/null; }
start_redis() { # extra arguments of redis-server
  run --name "$PREFIX-redis" --network-alias redis -v "$redisdata":/data "$REDIS_IMAGE" "$@"
  for _ in $(seq 1 60); do
    [ "$(docker exec "$PREFIX-redis" redis-cli ping 2>/dev/null)" = PONG ] && return 0
    sleep 0.5
  done
  docker logs "$PREFIX-redis" >&2
  fail "Redis did not start"
}
info() { docker exec "$PREFIX-redis" redis-cli info persistence | tr -d '\r' | sed -n "s/^$1://p"; }

step "1. An installation with data (mail: GreenMail, Redis with AOF, Vinette)"
docker network create "$NETWORK" >/dev/null
start_mail
new_volume "$data"
new_volume "$redisdata"
start_redis --appendonly yes --appendfsync everysec --save ""
start_vinette "$data" redis:6379
wait_ready 90
node_check backup-restore-check.mjs seed http://app:8080 /state/state.json
due=$(sed -n 's/.*"sendAt":"\([^"]*\)".*/\1/p' "$work/state.json")
due=$(date -d "$due" +%s)

step "2. Backup: the files with the keys, and the RDB snapshot of Redis"
# backup.sh calls `<command> --rdb FILE` on the host: redis-cli is inside the container, the snapshot is copied out.
cat > "$work/redis-cli.sh" <<EOT
target="\$2"
if command -v cygpath >/dev/null 2>&1; then target=\$(cygpath -m "\$target"); fi
docker exec $PREFIX-redis redis-cli --rdb /tmp/dump.rdb >/dev/null && docker cp $PREFIX-redis:/tmp/dump.rdb "\$target"
EOT
backup_started=$(now)
sh scripts/backup.sh --docker "$data" --stop "$PREFIX-app" --out "$work" --redis-cli "sh $work/redis-cli.sh"
backup_seconds=$(($(now) - backup_started))
archive=$(ls "$work"/vinette-data-*.tgz)
rdb=$(ls "$work"/vinette-redis-*.rdb)
( cd "$work" && sha256sum -c "$(basename "$rdb").sha256" )

step "3. Disaster: the application, Redis and both volumes are gone"
docker rm -f "$PREFIX-app" "$PREFIX-redis" >/dev/null
docker volume rm "$data" "$redisdata" >/dev/null
[ "$(now)" -lt "$due" ] || fail "the scheduled mail was due before the disaster: raise CHECK_SEND_IN_SECONDS"

restore() { # $1: "with-redis" or "without-redis"
  sh scripts/restore.sh --docker "$data" "$archive"
  docker volume ls -q --filter "name=^$data\$" | grep -q . || fail "no data volume"
  new_volume "$redisdata"
  if [ "$1" = with-redis ]; then
    # docs/backup-restore.md: Redis with AOF on does not read dump.rdb. Load it with AOF off, switch AOF on, wait for the rewrite, restart as usual.
    docker create --name "$PREFIX-copy" --label "vinette.test=$PREFIX" -v "$redisdata":/data "$REDIS_IMAGE" >/dev/null
    docker cp "$(hostpath "$rdb")" "$PREFIX-copy":/data/dump.rdb
    docker rm "$PREFIX-copy" >/dev/null
    start_redis --appendonly no
    keys=$(docker exec "$PREFIX-redis" redis-cli dbsize)
    [ "$keys" -gt 0 ] || fail "Redis loaded no key from the snapshot"
    echo "Redis loaded $keys key(s) from the snapshot"
    docker exec "$PREFIX-redis" redis-cli config set appendonly yes >/dev/null
    for _ in $(seq 1 60); do
      [ "$(info aof_rewrite_in_progress)$(info aof_rewrite_scheduled)" = 00 ] && break
      sleep 0.5
    done
    docker rm -f "$PREFIX-redis" >/dev/null
  fi
  start_redis --appendonly yes --appendfsync everysec --save ""
  [ "$1" = with-redis ] && { [ "$(docker exec "$PREFIX-redis" redis-cli dbsize)" -gt 0 ] || fail "the data was lost when AOF was switched back on"; }
  start_vinette "$data" redis:6379
}

# wait_reset SECONDS: until the readiness of Vinette says that the shared state of Redis is lost.
wait_reset() {
  docker run --rm --label "vinette.test=$PREFIX" --network "$NETWORK" "$NODE_IMAGE" node -e "
    const end = Date.now() + $1 * 1000;
    (async () => {
      while (Date.now() < end) {
        try {
          const r = await fetch('http://app:8080/api/v1/health/ready', { signal: AbortSignal.timeout(2000) });
          if (r.status === 503 && (await r.json()).reason === 'shared_state_reset') return;
        } catch {}
        await new Promise((r) => setTimeout(r, 500));
      }
      process.exit(1);
    })();" || { docker logs --tail 60 "$PREFIX-app" >&2 || true; fail "Vinette did not report shared_state_reset within $1 seconds"; }
}

step "4. Restore on a clean stand; the clock runs"
restore_started=$(now)
restore with-redis
wait_ready 90
ready_seconds=$(($(now) - restore_started))
node_check backup-restore-check.mjs verify http://app:8080 /state/state.json
verified_seconds=$(($(now) - restore_started))

step "5. The control: without the Redis snapshot the check has to fail"
docker rm -f "$PREFIX-app" "$PREFIX-redis" >/dev/null
docker volume rm "$data" "$redisdata" >/dev/null
restore without-redis
wait_reset 90
echo "Sign-in is closed with shared_state_reset, as it has to be."
docker exec "$PREFIX-app" dotnet /app/Vinette.Api.dll admin accept-shared-state-reset
wait_ready 30
if node_check backup-restore-check.mjs verify http://app:8080 /state/state.json; then
  fail "the check passed on a restore without the Redis snapshot: the check proves nothing"
fi
echo "The check failed without the Redis snapshot, as it has to."

{
  echo "### Drill of disaster recovery: passed"
  echo
  echo "| Measured on this runner, with the data of one test mailbox | Seconds |"
  echo "| --- | --- |"
  echo "| Backup (application stopped) | $backup_seconds |"
  echo "| RTO: start of the restore to a ready instance | $ready_seconds |"
  echo "| Start of the restore to every check passed (includes the wait for the scheduled mail and for a new authenticator code) | $verified_seconds |"
  echo
  echo "Restored and checked: sign-in, second factor, a spent recovery code stays spent, label and colour, key for scripts, scheduled mail delivered."
  echo "Control without the Redis snapshot: sign-in closed (shared_state_reset) until the loss was accepted, then the check failed."
  echo "RPO (ADR-0032): everything written after the backup is lost with the volumes. The time does not include fetching a backup, DNS or a new machine."
} | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
