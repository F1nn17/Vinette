#!/usr/bin/env bash
# The examples of deploy/policy tried in a real cluster (VIN-322, workflow policy-test.yml): each admission controller is installed, the policy of the
# repository is applied, and pods are asked for with a server-side dry run (the webhooks run, nothing is started):
#   - the signed image of a release is ADMITTED by the policy as it is in the repository;
#   - the same image is REFUSED when the policy expects another signer (the identity is checked, not only that there is a signature);
#   - an UNSIGNED image (busybox, added to the images of the policy for this test: the repository publishes no unsigned image) is REFUSED.
# Needs kubectl with a DISPOSABLE cluster (kind) as the current context, helm, and a network that reaches ghcr.io, Docker Hub and Sigstore.
set -euo pipefail

cd "$(dirname "$0")/.."
# A release (by digest) that the release workflow signed: 0.2.0.
SIGNED_IMAGE=${SIGNED_IMAGE:-ghcr.io/f1nn17/vinette@sha256:1bbb66b92a6ad9ea4e666fbdfc3c186cca92fc68d717c79cc0a34e9004115968}
UNSIGNED_IMAGE=${UNSIGNED_IMAGE:-docker.io/library/busybox@sha256:73aaf090f3d85aa34ee199857f03fa3a95c8ede2ffd4cc2cdb5b94e566b11662}
KYVERNO_CHART=3.10.0
POLICY_CONTROLLER_CHART=0.10.8
NAMESPACE=${NAMESPACE:-policy-test}

step() { echo; echo "==> $*"; }
fail() { echo "FAILED: $*" >&2; exit 1; }
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# The webhook of a controller that has just been installed may refuse connections for a few seconds: a policy is applied again until it is taken.
apply() {
  for _ in $(seq 1 24); do
    kubectl apply -f "$1" && return 0
    sleep 5
  done
  fail "$1 was not accepted by the cluster"
}
# pod IMAGE: ask the API server whether a pod with this image would be admitted.
pod() {
  kubectl --namespace "$NAMESPACE" run probe --image "$1" --restart=Never --dry-run=server --output name > "$work/answer" 2>&1
}
admitted() {
  # The webhooks need a moment after a policy is applied; a refusal for that reason is tried again.
  for _ in $(seq 1 12); do
    if pod "$1"; then echo "admitted, as it has to be: $1"; return 0; fi
    sleep 5
  done
  cat "$work/answer"
  fail "$2: the image was refused"
}
refused() { # IMAGE PATTERN WHY
  for _ in $(seq 1 12); do
    if ! pod "$1" && grep -qiE "$2" "$work/answer"; then
      echo "refused, as it has to be ($3):"
      sed 's/^/    /' "$work/answer" | head -n 12
      return 0
    fi
    sleep 5
  done
  cat "$work/answer"
  fail "$3: the image was not refused by the policy"
}
step "A namespace for the probes"
kubectl get namespace "$NAMESPACE" >/dev/null 2>&1 || kubectl create namespace "$NAMESPACE"

# run_checks POLICY_FILE GLOB_LINE_SED
run_checks() {
  file=$1
  step "$file: a release is admitted"
  apply "$file"
  sleep 10
  admitted "$SIGNED_IMAGE" "$file"

  step "$file: another signer is expected"
  sed 's#F1nn17/Vinette/#somebody-else/Vinette/#' "$file" > "$work/other.yaml"
  grep -q somebody-else "$work/other.yaml" || fail "the identity was not replaced in $file"
  apply "$work/other.yaml"
  sleep 10
  refused "$SIGNED_IMAGE" 'verify-vinette-image|release-workflow|policy\.sigstore\.dev' "signed by somebody else than the policy expects"

  step "$file: an unsigned image"
  sed "$2" "$file" > "$work/unsigned.yaml"
  grep -q busybox "$work/unsigned.yaml" || fail "busybox was not added to $file"
  apply "$work/unsigned.yaml"
  sleep 10
  refused "$UNSIGNED_IMAGE" 'verify-vinette-image|release-workflow|policy\.sigstore\.dev' "no signature"
  kubectl delete -f "$file"
}

step "Kyverno (chart $KYVERNO_CHART)"
helm upgrade --install kyverno kyverno --repo https://kyverno.github.io/kyverno/ --version "$KYVERNO_CHART" --namespace kyverno --create-namespace --wait --timeout 600s
run_checks deploy/policy/kyverno-verify-image.yaml 's#^\( *\)- glob: "ghcr.io/f1nn17/vinette\*"#&\n\1- glob: "*busybox*"#'
# The policy is about the images of Vinette only: another image of the cluster is not its business.
apply deploy/policy/kyverno-verify-image.yaml
sleep 10
admitted "$UNSIGNED_IMAGE" "an image the Kyverno policy does not match"
kubectl delete -f deploy/policy/kyverno-verify-image.yaml
helm uninstall kyverno --namespace kyverno --wait

step "Sigstore policy-controller (chart $POLICY_CONTROLLER_CHART)"
helm upgrade --install policy-controller policy-controller --repo https://sigstore.github.io/helm-charts --version "$POLICY_CONTROLLER_CHART" \
  --namespace cosign-system --create-namespace --wait --timeout 600s
kubectl label namespace "$NAMESPACE" policy.sigstore.dev/include=true --overwrite
run_checks deploy/policy/policy-controller-verify-image.yaml 's#^\( *\)- glob: "ghcr.io/f1nn17/vinette\*\*"#&\n\1- glob: "index.docker.io/library/busybox**"#'

echo
echo "Both examples admit the signed release and refuse another signer and an unsigned image."
