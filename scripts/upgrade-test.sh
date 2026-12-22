#!/usr/bin/env bash
# The test of the upgrade (VIN-290, VIN-323): install a published release of the chart with its own image (the previous one by default), put data into it,
# `helm upgrade` to the chart and image of this branch, check that nothing was lost, and `helm rollback` to the release again and check what it still reads.
# MODE=redis (default): the upgrade moves the files into Redis, and before the rollback they are exported back (ExportToFiles, docs/upgrade.md).
# MODE=files: the plain upgrade of one instance, the data stays in files. RESULT_FILE: a line of a Markdown table with the outcome is appended to it. It runs in kind (workflow upgrade-test.yml); by hand: a disposable cluster and the image loaded
# into it (`kind load docker-image vinette:dev`).
#   scripts/upgrade-test.sh
# What is put in, and checked after: the settings of the user, a label, the keys of Data Protection (the same files, no new key ring), and a scheduled message
# that is queued in a FILE by the old version, is moved into Redis by the new one (ImportFromFiles, the file stays as *.migrated) and is then SENT by the new version:
# for that the new version must open the saved password with the old keys. Sign-in with the mailbox password works again (the sessions of the old version were in memory).
# Variables: FROM_REF (the newest release tag, for example v0.2.0), FROM_IMAGE (ghcr.io/f1nn17/vinette:0.2.0), NAMESPACE (mail-upgrade), RELEASE (vinette),
# IMAGE_REPOSITORY/IMAGE_TAG/IMAGE_PULL_POLICY of the new image (vinette, dev, Never), SCHEDULE_DELAY_SECONDS (300), MODE, RESULT_FILE.
set -euo pipefail

cd "$(dirname "$0")/.."
# The previous release: the newest tag without a suffix (a release candidate is not a release), unless FROM_REF says otherwise.
FROM_REF=${FROM_REF:-$(git tag --list 'v[0-9]*' --sort=-v:refname | grep -v -- - | head -n 1 || true)}
[ -n "$FROM_REF" ] || { echo "FAILED: no release tag in this clone (fetch the tags) and no FROM_REF" >&2; exit 1; }
FROM_IMAGE=${FROM_IMAGE:-ghcr.io/f1nn17/vinette:${FROM_REF#v}}
NAMESPACE=${NAMESPACE:-mail-upgrade}
RELEASE=${RELEASE:-vinette}
IMAGE_REPOSITORY=${IMAGE_REPOSITORY:-vinette}
IMAGE_TAG=${IMAGE_TAG:-dev}
IMAGE_PULL_POLICY=${IMAGE_PULL_POLICY:-Never}
MODE=${MODE:-redis}
case $MODE in redis|files) ;; *) echo "MODE is redis or files" >&2; exit 2 ;; esac
export SCHEDULE_DELAY_SECONDS=${SCHEDULE_DELAY_SECONDS:-300}
NODE_IMAGE=${NODE_IMAGE:-node:24-alpine@sha256:0b019592717d952c939500c73f855a8441f7b6d0b9ad4b4cdcaf086c7de477c4}
CURL_IMAGE=${CURL_IMAGE:-$(sed -n 's/^  image: \(docker.io\/curlimages\/curl:[^ ]*\).*/\1/p' deploy/helm/vinette/values.yaml | head -n 1)}

work=$(mktemp -d)
state="$work/state.json"
: > "$state"
k() { kubectl --namespace "$NAMESPACE" "$@"; }
step() { echo; echo "==> $*"; }
fail() { echo "FAILED: $*" >&2; exit 1; }

cleanup() {
  status=$?
  if [ "$status" -ne 0 ]; then
    echo "--- state of the namespace ---"
    k get all,pvc || true
    k logs --selector "app.kubernetes.io/instance=$RELEASE" --tail 60 --prefix || true
  fi
  rm -rf "$work"
}
trap cleanup EXIT

# The data side runs in a pod of the cluster (Node, scripts/upgrade-check.mjs): it asks the service by its name, so nothing is forwarded to this computer.
check() {
  mode=$1
  k create configmap upgrade-check --from-file=upgrade-check.mjs=scripts/upgrade-check.mjs --from-file=state.json="$state" --dry-run=client --output yaml | k apply -f - >/dev/null
  k delete pod check --ignore-not-found --wait=true >/dev/null
  service=$(k get service --selector "app.kubernetes.io/instance=$RELEASE" --output jsonpath='{.items[0].metadata.name}')
  overrides=$(printf '{"spec":{"securityContext":{"runAsNonRoot":true,"runAsUser":1000},"containers":[{"name":"check","image":"%s","env":[{"name":"SCHEDULE_DELAY_SECONDS","value":"%s"}],"command":["node","/w/upgrade-check.mjs","%s","http://%s"%s],"volumeMounts":[{"name":"w","mountPath":"/w"}]}],"volumes":[{"name":"w","configMap":{"name":"upgrade-check"}}]}}' \
    "$NODE_IMAGE" "$SCHEDULE_DELAY_SECONDS" "$mode" "$service" "$([ "$mode" != seed ] && echo ',"/w/state.json"')")
  k run check --image "$NODE_IMAGE" --restart=Never --overrides "$overrides" >/dev/null
  for _ in $(seq 1 120); do
    phase=$(k get pod check --output jsonpath='{.status.phase}')
    [ "$phase" = Succeeded ] || [ "$phase" = Failed ] && break
    sleep 5
  done
  k logs check | tee "$work/check.log"
  k delete pod check --wait=false >/dev/null
  [ "$phase" = Succeeded ] || fail "the check ($mode) did not succeed"
}

# The files on the data volume, looked at by a pod that mounts the same claim (the pods of this test all run on the one node of kind).
volume() {
  claim=$(k get pvc --selector "app.kubernetes.io/instance=$RELEASE" --output jsonpath='{.items[0].metadata.name}')
  k delete pod files --ignore-not-found --wait=true >/dev/null
  overrides=$(printf '{"spec":{"securityContext":{"runAsUser":1654,"runAsGroup":1654,"fsGroup":1654},"containers":[{"name":"files","image":"%s","command":["sh","-c","%s"],"volumeMounts":[{"name":"data","mountPath":"/data"}]}],"volumes":[{"name":"data","persistentVolumeClaim":{"claimName":"%s"}}]}}' "$CURL_IMAGE" "$1" "$claim")
  k run files --image "$CURL_IMAGE" --restart=Never --overrides "$overrides" >/dev/null
  k wait --for=jsonpath='{.status.phase}'=Succeeded pod/files --timeout=90s >/dev/null
  k logs files
  k delete pod files --wait=false >/dev/null
}

step "A test mail server (GreenMail) and Redis"
kubectl get namespace "$NAMESPACE" >/dev/null 2>&1 || kubectl create namespace "$NAMESPACE"
k apply -f deploy/helm/ci/greenmail.yaml -f deploy/helm/ci/redis.yaml
k rollout status deployment/greenmail --timeout=180s
k rollout status deployment/redis --timeout=120s

step "The previous release: chart of $FROM_REF with the image $FROM_IMAGE"
git rev-parse --verify --quiet "$FROM_REF^{commit}" >/dev/null || fail "the tag $FROM_REF is not in this clone (fetch the tags)"
mkdir -p "$work/old"
git archive "$FROM_REF" deploy/helm/vinette | tar -x -C "$work/old"
mail_set=(
  --set mail.imap.host=greenmail --set mail.imap.port=3143 --set mail.imap.security=None
  --set mail.smtp.host=greenmail --set mail.smtp.port=3025 --set mail.smtp.security=None
)
helm upgrade --install "$RELEASE" "$work/old/deploy/helm/vinette" --namespace "$NAMESPACE" "${mail_set[@]}" \
  --set "image.repository=${FROM_IMAGE%:*}" --set "image.tag=${FROM_IMAGE##*:}" --set image.pullPolicy=IfNotPresent --wait --timeout 300s

step "Put data into the old version"
check seed
sed -n 's/^STATE //p' "$work/check.log" > "$state"
[ -s "$state" ] || fail "the seed did not report its state"
keys_before=$(volume 'ls /data/keys | sort')
echo "keys of Data Protection on the volume:"; echo "$keys_before"
[ -n "$keys_before" ] || fail "the old version has written no keys of Data Protection"
echo "files of the queue of scheduled messages:"; volume 'ls /data/scheduled'

step "Upgrade to the chart and image of this branch ($MODE)"
new_set=(
  "${mail_set[@]}"
  --set "image.repository=$IMAGE_REPOSITORY" --set "image.tag=$IMAGE_TAG" --set "image.pullPolicy=$IMAGE_PULL_POLICY"
)
# The profile of this chart on one pod with Redis: sessions, the shared state, the queue (moved from the files) and the second step in Redis.
if [ "$MODE" = redis ]; then
  new_set+=(
    --set "secret.values.Redis__ConnectionString=redis:6379"
    --set-string config.Session__Store=Redis --set-string config.Shared__Store=Redis
    --set-string config.Scheduling__Store=Redis --set-string config.TwoFactor__Store=Redis
  )
fi
helm upgrade "$RELEASE" deploy/helm/vinette --namespace "$NAMESPACE" "${new_set[@]}" --wait --timeout 300s

step "The data survived"
keys_after=$(volume 'ls /data/keys | sort')
[ "$keys_before" = "$keys_after" ] || fail "the keys of Data Protection changed: before [$keys_before], after [$keys_after]"
echo "the same keys of Data Protection, no new ring"
if [ "$MODE" = redis ]; then
  migrated=$(volume "ls /data/scheduled | grep -c 'migrated\$' || true")
  [ "$migrated" -ge 1 ] || fail "no file of the queue was moved into Redis (no *.migrated in /data/scheduled; the message was probably sent before the upgrade: raise SCHEDULE_DELAY_SECONDS)"
  echo "$migrated file(s) of the queue moved into Redis and kept as *.migrated"
fi
check verify
sed -n 's/^STATE //p' "$work/check.log" > "$state"

if [ "$MODE" = redis ]; then
  step "Before the rollback: what is in Redis goes back into files (docs/upgrade.md)"
  helm upgrade "$RELEASE" deploy/helm/vinette --namespace "$NAMESPACE" "${new_set[@]}" \
    --set-string config.Scheduling__ExportToFiles=true --set-string config.TwoFactor__ExportToFiles=true --wait --timeout 300s
  k rollout status deployment --selector "app.kubernetes.io/instance=$RELEASE" --timeout=120s
fi

step "Rollback to $FROM_REF"
helm rollback "$RELEASE" 1 --namespace "$NAMESPACE" --wait --timeout 300s
k rollout status deployment --selector "app.kubernetes.io/instance=$RELEASE" --timeout=120s
check rollback
result=$(sed -n 's/^RESULT {"secondFactor":"\(.*\)"}$/\1/p' "$work/check.log")
[ -z "${RESULT_FILE:-}" ] || echo "| ${FROM_REF#v} | $MODE | passed | settings, label, queue: kept; second step: ${result:-not reported} |" >> "$RESULT_FILE"
echo
echo "The upgrade from $FROM_REF ($MODE) works: settings, label, keys and the queue survived, the new version sent the message the old one queued."
