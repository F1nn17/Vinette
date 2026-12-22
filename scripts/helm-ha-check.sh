#!/usr/bin/env bash
# The profile of high availability tried in a real cluster (VIN-287). CI runs it in kind (job "Helm chart"); by hand: a cluster whose current kubectl context
# you do not mind, and the image loaded into it (`kind load docker-image vinette:dev`).
#   scripts/helm-ha-check.sh
# What it checks, with the numbers it prints:
#   1. the chart installs with two pods behind one service, with a budget for disruptions, and both are ready (the readiness looks at Redis);
#   2. a rolling update of the pods and the loss of a pod do not cost one request: a pod in the cluster asks the service five times a second all the time;
#   3. when Redis is gone the pods leave the balancing (not ready) and are NOT restarted (the liveness does not look at Redis), and they are ready again when it is back;
#   4. when Redis lost its data the pods stay not ready until `admin accept-shared-state-reset` (VIN-313).
# Variables: NAMESPACE (mail-ha), RELEASE (vinette-ha), IMAGE_REPOSITORY (vinette), IMAGE_TAG (dev), IMAGE_PULL_POLICY (Never: the image is loaded into the cluster),
# PROBE_SECONDS (150), CURL_IMAGE (the image of `helm test` in values.yaml).
set -euo pipefail

cd "$(dirname "$0")/.."
NAMESPACE=${NAMESPACE:-mail-ha}
RELEASE=${RELEASE:-vinette-ha}
IMAGE_REPOSITORY=${IMAGE_REPOSITORY:-vinette}
IMAGE_TAG=${IMAGE_TAG:-dev}
IMAGE_PULL_POLICY=${IMAGE_PULL_POLICY:-Never}
PROBE_SECONDS=${PROBE_SECONDS:-150}
CURL_IMAGE=${CURL_IMAGE:-$(sed -n 's/^  image: \(docker.io\/curlimages\/curl:[^ ]*\).*/\1/p' deploy/helm/vinette/values.yaml | head -n 1)}
CHART=deploy/helm/vinette

k() { kubectl --namespace "$NAMESPACE" "$@"; }
step() { echo; echo "==> $*"; }
fail() { echo "FAILED: $*" >&2; exit 1; }

helm_set=(
  --set ha.enabled=true --set ha.replicas=2
  # One node in kind: a ReadWriteOnce volume is shared by pods of that node; on several nodes use ReadWriteMany (docs/helm.md).
  --set ha.acceptReadWriteOnce=true
  --set mail.imap.host=mail.invalid
  --set "secret.values.Redis__ConnectionString=redis:6379"
  --set-string config.Session__Store=Redis --set-string config.Shared__Store=Redis
  --set-string config.TwoFactor__Store=Redis --set-string config.Scheduling__Store=Redis
  --set "image.repository=$IMAGE_REPOSITORY" --set "image.tag=$IMAGE_TAG" --set "image.pullPolicy=$IMAGE_PULL_POLICY"
)

dump() {
  echo "--- state of the namespace ---"
  k get all,pvc,pdb || true
  k describe pods || true
  k logs --selector "app.kubernetes.io/instance=$RELEASE" --tail 40 --prefix || true
}
trap 'status=$?; if [ "$status" -ne 0 ]; then dump; fi' EXIT

step "Redis (a single pod for the test; production uses a managed Redis or Sentinel)"
kubectl get namespace "$NAMESPACE" >/dev/null 2>&1 || kubectl create namespace "$NAMESPACE"
k apply -f deploy/helm/ci/redis.yaml
k rollout status deployment/redis --timeout=120s

step "Install the profile of high availability"
helm upgrade --install "$RELEASE" "$CHART" --namespace "$NAMESPACE" "${helm_set[@]}" --wait --timeout 300s
service=$(k get service --selector "app.kubernetes.io/instance=$RELEASE" --output name | head -n 1)
service=${service#service/}
ready=$(k get deployment --selector "app.kubernetes.io/instance=$RELEASE" --output jsonpath='{.items[0].status.readyReplicas}')
[ "$ready" = "2" ] || fail "expected 2 ready pods, found '$ready'"
allowed=$(k get pdb --selector "app.kubernetes.io/instance=$RELEASE" --output jsonpath='{.items[0].spec.maxUnavailable}')
[ "$allowed" = "1" ] || fail "the budget for disruptions is missing or not 1 (found '$allowed')"
strategy=$(k get deployment --selector "app.kubernetes.io/instance=$RELEASE" --output jsonpath='{.items[0].spec.strategy.rollingUpdate.maxUnavailable}')
[ "$strategy" = "0" ] || fail "a rolling update must not take a pod before the new one is ready (maxUnavailable=$strategy)"
echo "two pods ready, a budget for disruptions, rolling update with no pod taken early"

step "A probe in the cluster asks the service five times a second for ${PROBE_SECONDS} seconds"
k delete pod probe --ignore-not-found --wait=true
k run probe --image "$CURL_IMAGE" --restart=Never --command -- sh -c "
  total=0; bad=0; end=\$(( \$(date +%s) + $PROBE_SECONDS ))
  while [ \$(date +%s) -lt \$end ]; do
    code=\$(curl --silent --output /dev/null --max-time 2 --write-out '%{http_code}' http://$service:80/api/v1/health || true)
    total=\$((total + 1)); [ \"\$code\" = 200 ] || { bad=\$((bad + 1)); echo \"bad answer: \$code\"; }
    sleep 0.2
  done
  echo \"requests=\$total failures=\$bad\""
k wait --for=condition=Ready pod/probe --timeout=60s
sleep 10

step "A rolling update of the pods"
helm upgrade "$RELEASE" "$CHART" --namespace "$NAMESPACE" "${helm_set[@]}" --set-string "podAnnotations.test/rollout=$(date +%s)" --wait --timeout 300s
k rollout status deployment --selector "app.kubernetes.io/instance=$RELEASE" --timeout=120s

step "The loss of a pod"
victim=$(k get pods --selector "app.kubernetes.io/instance=$RELEASE" --output name | head -n 1)
k delete "$victim" --wait=false
sleep 5
k rollout status deployment --selector "app.kubernetes.io/instance=$RELEASE" --timeout=120s
k wait --for=condition=Ready pod --selector "app.kubernetes.io/instance=$RELEASE" --timeout=120s

step "Result of the probe"
k wait --for=jsonpath='{.status.phase}'=Succeeded pod/probe --timeout=$((PROBE_SECONDS + 60))s
result=$(k logs probe | tail -n 1)
k logs probe | tail -n 5
requests=$(echo "$result" | sed -n 's/.*requests=\([0-9]*\).*/\1/p')
failures=$(echo "$result" | sed -n 's/.*failures=\([0-9]*\).*/\1/p')
[ -n "$requests" ] && [ "$requests" -ge 100 ] || fail "the probe asked only '$requests' times: $result"
[ "$failures" = "0" ] || fail "$failures of $requests requests failed during the update and the loss of a pod: $result"
echo "no request failed ($requests asked)"

step "Redis is gone: the pods leave the balancing but are not restarted"
before=$(k get pods --selector "app.kubernetes.io/instance=$RELEASE" --output jsonpath='{range .items[*]}{.status.containerStatuses[0].restartCount}{" "}{end}')
k scale deployment/redis --replicas=0
for _ in $(seq 1 30); do
  not_ready=$(k get pods --selector "app.kubernetes.io/instance=$RELEASE" --output jsonpath='{range .items[*]}{.status.conditions[?(@.type=="Ready")].status}{" "}{end}' | tr ' ' '\n' | grep -c False || true)
  [ "$not_ready" = "2" ] && break
  sleep 5
done
[ "$not_ready" = "2" ] || fail "with Redis gone the pods did not become not ready ($not_ready of 2)"
after=$(k get pods --selector "app.kubernetes.io/instance=$RELEASE" --output jsonpath='{range .items[*]}{.status.containerStatuses[0].restartCount}{" "}{end}')
[ "$before" = "$after" ] || fail "the pods were restarted while Redis was gone (restarts before: $before, after: $after)"
echo "not ready, not restarted (restarts: $after)"

step "Redis is back: the pods are ready again"
k scale deployment/redis --replicas=1
k rollout status deployment/redis --timeout=120s
k wait --for=condition=Ready pod --selector "app.kubernetes.io/instance=$RELEASE" --timeout=180s
echo "ready again"

step "Redis lost its data: the pods are not ready until an administrator accepts the loss (VIN-313)"
k exec deployment/redis -- redis-cli FLUSHALL
for _ in $(seq 1 30); do
  not_ready=$(k get pods --selector "app.kubernetes.io/instance=$RELEASE" --output jsonpath='{range .items[*]}{.status.conditions[?(@.type=="Ready")].status}{" "}{end}' | tr ' ' '\n' | grep -c False || true)
  [ "$not_ready" = "2" ] && break
  sleep 5
done
[ "$not_ready" = "2" ] || fail "after FLUSHALL the pods did not become not ready ($not_ready of 2)"
pod=$(k get pods --selector "app.kubernetes.io/instance=$RELEASE" --output name | head -n 1)
k exec "$pod" -- dotnet Vinette.Api.dll admin accept-shared-state-reset
k wait --for=condition=Ready pod --selector "app.kubernetes.io/instance=$RELEASE" --timeout=180s
echo "closed, accepted, ready again"

k delete pod probe --ignore-not-found --wait=false
echo
echo "The profile of high availability works: update and loss of a pod without a failed request, Redis outage and return as designed."
