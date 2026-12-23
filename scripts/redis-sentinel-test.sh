#!/usr/bin/env bash
# The loss of the Redis master behind Sentinel (VIN-321, ADR-0032, workflow dr-drill.yml): a master, a replica and three sentinels; Vinette keeps the sessions,
# the second factor, the keys for scripts and the queue there.
#
#   1. Data that the replica has, then the master is killed: requests are refused (503, never "let through") until Sentinel promotes the replica, then
#      everything is there. The time of the refusals is measured.
#   2. The replica is cut off, a key for scripts is revoked (the answer is 204) and a recovery code is used, both answered as "not confirmed by a replica";
#      the master is killed before the replica hears of it. Redis itself loses both (replication is asynchronous, ADR-0032); Vinette takes them away again
#      from its journal on the volume (VIN-341), so the revoked key and the used code must be refused after the failover.
# Needs docker and the image (IMAGE, default vinette:dev). Nothing is published on the host and nothing is left behind.
set -euo pipefail

cd "$(dirname "$0")/.."
PREFIX=${PREFIX:-vinette-sentinel}
. scripts/dr-lib.sh
# Static addresses, so that a container keeps its address when it comes back to the network.
SUBNET_PREFIX=${SUBNET_PREFIX:-10.231.57}

work=$(mktemp -d)
chmod 777 "$work"
trap 'status=$?; [ "$status" -eq 0 ] || { docker logs --tail 40 "$PREFIX-app"; docker logs --tail 40 "$PREFIX-s1"; } || true; cleanup_containers; rm -rf "$work"' EXIT
cleanup_containers

redis_node() { # name address [redis-server arguments]
  name=$1
  address=$2
  shift 2
  run --name "$PREFIX-$name" --ip "$SUBNET_PREFIX.$address" "$REDIS_IMAGE" --appendonly yes --appendfsync everysec --save "" "$@"
}
cli() { node=$1; shift; docker exec "$PREFIX-$node" redis-cli "$@" | tr -d '\r'; }
master_address() { docker exec "$PREFIX-s1" redis-cli -p 26379 sentinel get-master-addr-by-name mymaster | head -n 1 | tr -d '\r'; }
wait_replica() { # node that is the master
  for _ in $(seq 1 120); do
    cli "$1" info replication | grep -q 'slave0:.*state=online' && return 0
    sleep 0.5
  done
  fail "$1 has no replica that is online"
}
wait_failover() { # the address of the old master
  for _ in $(seq 1 180); do
    [ "$(master_address)" != "$1" ] && return 0
    sleep 0.5
  done
  fail "Sentinel did not promote the replica"
}

step "A master, a replica, three sentinels, the test mail server and Vinette"
docker network create --subnet "$SUBNET_PREFIX.0/24" "$NETWORK" >/dev/null
redis_node r1 10
redis_node r2 11 --replicaof "$SUBNET_PREFIX.10" 6379
for i in 1 2 3; do
  run --name "$PREFIX-s$i" --network-alias "sentinel$i" --entrypoint sh "$REDIS_IMAGE" -c "printf '%s\n' \
    'port 26379' 'sentinel monitor mymaster $SUBNET_PREFIX.10 6379 2' 'sentinel down-after-milliseconds mymaster 3000' \
    'sentinel failover-timeout mymaster 10000' > /tmp/sentinel.conf && exec redis-sentinel /tmp/sentinel.conf"
done
start_mail
docker volume create --label "vinette.test=$PREFIX" "$PREFIX-data" >/dev/null
wait_replica r1
start_vinette "$PREFIX-data" "sentinel1:26379,sentinel2:26379,sentinel3:26379,serviceName=mymaster"
wait_ready 90
node_check backup-restore-check.mjs seed http://app:8080 /state/state.json
node_check redis-sentinel-check.mjs signin http://app:8080 /state/state.json

step "1. The master dies; its writes have reached the replica"
[ "$(cli r1 wait 1 5000)" -ge 1 ] || fail "the replica did not acknowledge"
node_check redis-sentinel-check.mjs probe http://app:8080 /state/state.json 90 > "$work/probe.log" 2>&1 &
probe=$!
sleep 5
docker kill "$PREFIX-r1" >/dev/null
killed=$(now)
wait_failover "$SUBNET_PREFIX.10"
failover_seconds=$(($(now) - killed))
wait "$probe" || { cat "$work/probe.log"; fail "the probe failed"; }
cat "$work/probe.log"
outage=$(sed -n 's/^OUTAGE //p' "$work/probe.log")
longest=$(sed -n 's/^LONGEST //p' "$work/probe.log")
wait_ready 60
node_check redis-sentinel-check.mjs alive http://app:8080 /state/state.json

step "2. The master dies with a write the replica never got"
docker start "$PREFIX-r1" >/dev/null
wait_replica r2
# Sentinel does not start a second failover of the same master at once (twice the failover-timeout).
sleep 25
docker network disconnect "$NETWORK" "$PREFIX-r1"
node_check redis-sentinel-check.mjs revoke http://app:8080 /state/state.json
docker kill "$PREFIX-r2" >/dev/null
docker network connect --ip "$SUBNET_PREFIX.10" "$NETWORK" "$PREFIX-r1"
wait_failover "$SUBNET_PREFIX.11"
wait_ready 90
node_check redis-sentinel-check.mjs stays http://app:8080 /state/state.json

{
  echo "### Loss of the Redis master (Sentinel): behaviour as described"
  echo
  echo "| Measured on this runner (down-after-milliseconds 3000) | Seconds |"
  echo "| --- | --- |"
  echo "| Kill of the master to a new master known to Sentinel | $failover_seconds |"
  echo "| Time from the first to the last refused request (503, or 429 for a sign-in) | $outage |"
  echo "| Longest wait for an answer (a request can wait for the new master instead of being refused) | $longest |"
  echo
  echo "Replicated data (session, second factor, label, key for scripts, scheduled mail) survived; no sign-in got in without the second step."
  echo "A revocation and a used recovery code that the replica never received were answered as unconfirmed and applied again from the journal after the failover (VIN-341)."
} | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
