# Shared by scripts/dr-drill.sh and scripts/redis-sentinel-test.sh (VIN-321): containers on a network of their own (nothing is published on the host, so a
# dev mail server or another Vinette on this machine is not touched), a test mail server (GreenMail) and Vinette with everything it can keep in Redis.
# Sourced by bash; the caller sets PREFIX before and calls cleanup_containers from its trap.
IMAGE=${IMAGE:-vinette:dev}
# The versions of deploy/helm/ci and of scripts/upgrade-test.sh.
REDIS_IMAGE=${REDIS_IMAGE:-$(sed -n 's/^ *image: \(redis:[^ ]*\).*/\1/p' deploy/helm/ci/redis.yaml)}
MAIL_IMAGE=${MAIL_IMAGE:-$(sed -n 's/^ *image: \(greenmail\/[^ ]*\).*/\1/p' deploy/helm/ci/greenmail.yaml)}
NODE_IMAGE=${NODE_IMAGE:-node:24-alpine@sha256:0b019592717d952c939500c73f855a8441f7b6d0b9ad4b4cdcaf086c7de477c4}
NETWORK=$PREFIX-net
# Git Bash for Windows: give Docker paths it can see and do not let the shell rewrite the paths inside containers.
export MSYS_NO_PATHCONV=1
hostpath() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi; }
step() { echo; echo "==> $*"; }
fail() { echo "FAILED: $*" >&2; exit 1; }
now() { date +%s; }

cleanup_containers() {
  docker ps -aq --filter "label=vinette.test=$PREFIX" | xargs -r docker rm -f >/dev/null 2>&1 || true
  docker volume ls -q --filter "label=vinette.test=$PREFIX" | xargs -r docker volume rm -f >/dev/null 2>&1 || true
  docker network rm "$NETWORK" >/dev/null 2>&1 || true
}

run() { docker run -d --label "vinette.test=$PREFIX" --network "$NETWORK" "$@" >/dev/null; }

start_mail() {
  run --name "$PREFIX-mail" --network-alias mail -e GREENMAIL_OPTS="-Dgreenmail.setup.test.all -Dgreenmail.hostname=0.0.0.0 -Dgreenmail.users=alice:alice-pass@vinette.test,bob:bob-pass@vinette.test -Dgreenmail.users.login=email -Dgreenmail.auth.disabled=false -Dgreenmail.startup.timeout=60000" "$MAIL_IMAGE"
  # The test mail server takes seconds to open its ports, much more on a loaded machine.
  docker run --rm --label "vinette.test=$PREFIX" --network "$NETWORK" "$NODE_IMAGE" node -e "
    const net = require('node:net');
    const open = () => new Promise((resolve) => {
      const socket = net.connect(3143, 'mail', () => { socket.end(); resolve(true); });
      socket.on('error', () => resolve(false));
    });
    (async () => {
      for (const end = Date.now() + 120000; Date.now() < end; ) {
        if (await open()) return;
        await new Promise((r) => setTimeout(r, 500));
      }
      process.exit(1);
    })();" || { docker logs --tail 20 "$PREFIX-mail" >&2 || true; fail "the test mail server did not start"; }
}

# start_vinette VOLUME REDIS_CONNECTION
start_vinette() {
  run --name "$PREFIX-app" --network-alias app --read-only --cap-drop ALL --security-opt no-new-privileges:true -v "$1":/data \
    -e VINETTE_Imap__Host=mail -e VINETTE_Imap__Port=3143 -e VINETTE_Imap__Security=None \
    -e VINETTE_Smtp__Host=mail -e VINETTE_Smtp__Port=3025 -e VINETTE_Smtp__Security=None \
    -e VINETTE_Redis__ConnectionString="$2" -e VINETTE_Session__Store=Redis -e VINETTE_Shared__Store=Redis -e VINETTE_TwoFactor__Store=Redis \
    -e VINETTE_Scheduling__Store=Redis -e VINETTE_AppTokens__Enabled=true -e VINETTE_AppTokens__Store=Redis \
    -e VINETTE_Security__LoginRateLimit__MaxFailuresPerIp=1000 -e VINETTE_Security__LoginRateLimit__MaxAttemptsPerMinutePerIp=1000 \
    "$IMAGE"
}

# A node script of scripts/ run inside the network: node_check NAME.mjs args...
node_check() {
  script=$1
  shift
  docker run --rm --label "vinette.test=$PREFIX" --network "$NETWORK" -e CHECK_SEND_IN_SECONDS="${CHECK_SEND_IN_SECONDS:-0}" \
    -v "$(hostpath "$PWD/scripts")":/s:ro -v "$(hostpath "$work")":/state "$NODE_IMAGE" node "/s/$script" "$@"
}

# wait_ready SECONDS: until the readiness of Vinette answers 200 (it looks at Redis and at the data directory).
wait_ready() {
  docker run --rm --label "vinette.test=$PREFIX" --network "$NETWORK" "$NODE_IMAGE" node -e "
    const end = Date.now() + $1 * 1000;
    (async () => {
      while (Date.now() < end) {
        try { if ((await fetch('http://app:8080/api/v1/health/ready', { signal: AbortSignal.timeout(2000) })).ok) return; } catch {}
        await new Promise((r) => setTimeout(r, 500));
      }
      process.exit(1);
    })();" || { docker logs --tail 60 "$PREFIX-app" >&2 || true; fail "Vinette was not ready within $1 seconds"; }
}
