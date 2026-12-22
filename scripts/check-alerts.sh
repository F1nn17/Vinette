#!/usr/bin/env sh
# Unit tests of the alert rules (VIN-322, make check-alerts): the PrometheusRule is rendered from the chart, so that what is tested is what Helm installs, and
# `promtool check rules` and `promtool test rules` run on its spec with the tests of deploy/observability/prometheus-rules.test.yaml. Needs helm and docker.
set -eu

cd "$(dirname "$0")/.."
# prom/prometheus v3.5.0, by digest
PROMETHEUS_IMAGE=${PROMETHEUS_IMAGE:-prom/prometheus@sha256:63805ebb8d2b3920190daf1cb14a60871b16fd38bed42b857a3182bc621f4996}

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
helm template vinette deploy/helm/vinette --set mail.imap.host=mail.invalid --set monitoring.prometheusRule.enabled=true \
  --show-only templates/prometheusrule.yaml | awk 'spec { sub(/^  /, ""); print } /^spec:/ { spec = 1 }' > "$work/rules.yaml"
grep -q '^groups:' "$work/rules.yaml" || { echo "the PrometheusRule of the chart has no groups" >&2; exit 1; }
cp deploy/observability/prometheus-rules.test.yaml "$work/tests.yaml"
# The user of the image (nobody) has to read the files.
chmod 755 "$work"
chmod 644 "$work"/*.yaml

# On Git Bash for Windows: a path that Docker can see, and no rewriting of the paths inside the container.
dir=$work
if command -v cygpath >/dev/null 2>&1; then dir=$(cygpath -m "$work"); fi
export MSYS_NO_PATHCONV=1
docker run --rm --entrypoint promtool -v "$dir:/rules:ro" -w /rules "$PROMETHEUS_IMAGE" check rules rules.yaml
docker run --rm --entrypoint promtool -v "$dir:/rules:ro" -w /rules "$PROMETHEUS_IMAGE" test rules tests.yaml
