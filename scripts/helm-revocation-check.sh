#!/usr/bin/env bash
# The revocation check of the mail server's certificate behind a network policy (VIN-357). CI runs it in kind (job "Helm chart"); by hand: a kind cluster that is
# the current kubectl context, the image loaded into it or present in Docker, plus docker, kind, helm and openssl.
#   scripts/helm-revocation-check.sh
# The mail server (GreenMail) gets a certificate of an authority made for this run; the certificate names a revocation list on a web server of its own, on port 80.
# Vinette is installed with networkPolicy.restrictEgress=true and:
#   1. networkPolicy.revocationPorts=[]  - the list cannot be fetched: signing in answers 503 and the log says why;
#   2. the default of the chart ([80])   - signing in answers 200.
# Before that it makes sure that the cluster enforces network policies at all: without that the first step would prove nothing.
# The authority, the keys and the passwords are made in a temporary directory and are gone afterwards.
# Variables: NAMESPACE (mail-crl), RELEASE (vinette-crl), IMAGE (vinette:dev), CLUSTER (vinette, the name of the kind cluster), LOCAL_PORT (18357).
set -euo pipefail

cd "$(dirname "$0")/.."
NAMESPACE=${NAMESPACE:-mail-crl}
RELEASE=${RELEASE:-vinette-crl}
IMAGE=${IMAGE:-vinette:dev}
CLUSTER=${CLUSTER:-vinette}
LOCAL_PORT=${LOCAL_PORT:-18357}
CHART=deploy/helm/vinette
TRUSTING_IMAGE=vinette-crl-check:ci
# Git Bash on Windows: do not rewrite "/CN=..." and the paths inside containers.
export MSYS_NO_PATHCONV=1

k() { kubectl --namespace "$NAMESPACE" "$@"; }
step() { echo; echo "==> $*"; }
fail() { echo "FAILED: $*" >&2; exit 1; }

work=$(mktemp -d)
# With the conversion of paths off, the Windows programs of Git Bash (curl, docker) need a path they know.
command -v cygpath >/dev/null 2>&1 && work=$(cygpath -m "$work")
forward=""
container=""
dump() {
  echo "--- state of the namespace ---"
  k get all,networkpolicy || true
  k describe pods || true
  k logs --selector "app.kubernetes.io/instance=$RELEASE" --tail 60 --prefix || true
}
cleanup() {
  status=$?
  [ "$status" -eq 0 ] || dump
  [ -z "$forward" ] || kill "$forward" 2>/dev/null || true
  [ -z "$container" ] || docker rm "$container" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

step "An authority, a certificate for the mail server that names a revocation list, and the list itself (empty)"
(
  cd "$work"
  openssl req -x509 -newkey rsa:2048 -nodes -days 2 -keyout ca.key -out ca.pem -subj "/CN=Vinette revocation check CA" \
    -addext "keyUsage=critical,keyCertSign,cRLSign" 2>/dev/null
  openssl req -newkey rsa:2048 -nodes -keyout mail.key -out mail.csr -subj "/CN=mail" 2>/dev/null
  printf 'subjectAltName=DNS:mail\nextendedKeyUsage=serverAuth\nbasicConstraints=CA:FALSE\ncrlDistributionPoints=URI:http://crl/ca.crl\n' > mail.ext
  openssl x509 -req -in mail.csr -CA ca.pem -CAkey ca.key -CAcreateserial -days 2 -extfile mail.ext -out mail.pem 2>/dev/null
  openssl rand -hex 16 | tr -d '\r\n' > password.txt
  openssl pkcs12 -export -inkey mail.key -in mail.pem -certfile ca.pem -out mail.p12 -passout file:password.txt
  : > index.txt
  printf '[ca]\ndefault_ca = check\n[check]\ndatabase = index.txt\ndefault_md = sha256\ndefault_crl_days = 2\n' > ca.cnf
  openssl ca -gencrl -config ca.cnf -keyfile ca.key -cert ca.pem -out crl.pem 2>/dev/null
  openssl crl -in crl.pem -outform DER -out ca.crl
)

step "An image that trusts this authority (the chart has no setting for it: docs/admin-guide.md)"
container=$(docker create "$IMAGE")
(
  cd "$work"
  docker cp "$container:/etc/ssl/certs/ca-certificates.crt" bundle.crt >/dev/null
  cat ca.pem >> bundle.crt
  chmod 644 bundle.crt
  mkdir image
  cp bundle.crt image/ca-certificates.crt
  printf 'FROM %s\nCOPY ca-certificates.crt /etc/ssl/certs/ca-certificates.crt\n' "$IMAGE" > image/Dockerfile
  docker build --quiet --tag "$TRUSTING_IMAGE" image
)
kind load docker-image "$TRUSTING_IMAGE" --name "$CLUSTER"

step "The mail server and the web server of the revocation list"
kubectl get namespace "$NAMESPACE" >/dev/null 2>&1 || kubectl create namespace "$NAMESPACE"
(
  cd "$work"
  k create secret generic mail-certificate --from-file=mail.p12 --from-file=password=password.txt --dry-run=client -o yaml | k apply -f -
  k create configmap crl --from-file=ca.crl --dry-run=client -o yaml | k apply -f -
)
k apply -f deploy/helm/ci/revocation.yaml
k rollout status deployment/mail --timeout=180s
k rollout status deployment/crl --timeout=120s

step "The cluster enforces network policies: a pod that may only ask DNS cannot fetch the list, another one can"
k delete pod --selector check=policy --ignore-not-found --wait=true
fetch='sleep 10; for i in 1 2 3; do wget -q -T 5 -O /dev/null http://crl/ca.crl && exit 0; sleep 2; done; exit 1'
probe_image=$(sed -n 's/^ *image: \(busybox:[^ ]*\).*/\1/p' deploy/helm/ci/revocation.yaml | head -n 1)
k run probe-open --image "$probe_image" --restart=Never --labels check=policy --command -- sh -c "$fetch"
k run probe-closed --image "$probe_image" --restart=Never --labels check=policy,egress=dns-only --command -- sh -c "$fetch"
k wait --for=jsonpath='{.status.phase}'=Succeeded pod/probe-open --timeout=120s || fail "a pod without a policy cannot fetch the revocation list"
k wait --for=jsonpath='{.status.phase}'=Failed pod/probe-closed --timeout=120s || fail "the cluster does not enforce network policies (its network plugin ignores them): this check would prove nothing"
k delete pod --selector check=policy --wait=false

helm_set=(
  --set "image.repository=${TRUSTING_IMAGE%:*}" --set "image.tag=${TRUSTING_IMAGE#*:}" --set image.pullPolicy=Never
  --set mail.imap.host=mail --set mail.imap.port=3993 --set mail.imap.security=Tls
  --set mail.smtp.host=mail --set mail.smtp.port=3465 --set mail.smtp.security=Tls
  # Nothing is kept between restarts, so no list that was fetched earlier can answer for the policy.
  --set persistence.enabled=false
  --set networkPolicy.enabled=true --set networkPolicy.restrictEgress=true
  --set "networkPolicy.from[0].podSelector.matchLabels.role=nobody"
)

# install <extra helm arguments>: installs or upgrades and restarts the pod, so that it starts under the policy of this step.
install() {
  helm upgrade --install "$RELEASE" "$CHART" --namespace "$NAMESPACE" "${helm_set[@]}" "$@" | tee "$work/notes.txt"
  k rollout restart deployment --selector "app.kubernetes.io/instance=$RELEASE"
  k rollout status deployment --selector "app.kubernetes.io/instance=$RELEASE" --timeout=180s
  # A policy reaches a new pod a moment after it starts.
  sleep 10
}

# Signs in as alice through a port-forward and prints the status of the answer.
sign_in() {
  service=$(k get service --selector "app.kubernetes.io/instance=$RELEASE" --output name | head -n 1)
  kubectl --namespace "$NAMESPACE" port-forward "$service" "$LOCAL_PORT:80" >"$work/forward.log" 2>&1 &
  forward=$!
  url="http://localhost:$LOCAL_PORT"
  curl --silent --fail --retry 20 --retry-delay 1 --retry-all-errors "$url/api/v1/health" >/dev/null
  token=$(curl --silent --show-error --fail --dump-header "$work/headers" "$url/api/v1/csrf" | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')
  [ -n "$token" ] || fail "no CSRF token"
  # The cookies are Secure: they are passed by hand over the plain HTTP of the port-forward.
  cookies=$(tr -d '\r' < "$work/headers" | sed -n 's/^[Ss]et-[Cc]ookie: \([^;]*\).*/\1/p' | paste -sd ';' -)
  curl --silent --show-error --max-time 120 --output "$work/answer" --write-out '%{http_code}' \
    --header "Origin: $url" --header "X-CSRF-Token: $token" --header "Cookie: $cookies" --header 'Content-Type: application/json' \
    --data '{"address":"alice@vinette.test","password":"alice-pass","rememberMe":false}' "$url/api/v1/auth/login"
  kill "$forward" 2>/dev/null || true
  wait "$forward" 2>/dev/null || true
}

logs() { k logs --selector "app.kubernetes.io/instance=$RELEASE" --tail -1; }

step "Without the port of the revocation list: signing in must answer 503"
install --set-json 'networkPolicy.revocationPorts=[]'
grep -q 'networkPolicy.revocationPorts is empty' "$work/notes.txt" || fail "the chart did not warn about the empty revocationPorts"
code=$(sign_in)
forward=""
echo "sign-in answered $code: $(cat "$work/answer")"
[ "$code" = 503 ] || fail "expected 503 without the port of the revocation list, got $code"
logs > "$work/log.txt"
grep -o -m 1 'unable to get certificate CRL' "$work/log.txt" || fail "the log does not say that the revocation could not be checked"

step "With the default of the chart (port 80): signing in must work"
install
if grep -q 'networkPolicy.revocationPorts is empty' "$work/notes.txt"; then fail "the chart warned although the port is open"; fi
code=$(sign_in)
forward=""
echo "sign-in answered $code"
[ "$code" = 200 ] || fail "expected 200 with the port of the revocation list open, got $code: $(cat "$work/answer")"

echo
echo "Behind a network policy the certificate is checked for revocation: 503 without the port of the list, sign-in with it."
