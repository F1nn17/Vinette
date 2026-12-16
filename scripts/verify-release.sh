#!/bin/sh
# Verifies a published release of Vinette from the outside, the way a customer would (VIN-192):
#
#   scripts/verify-release.sh 0.1.6            image and archive of that version
#
# It checks that the image's signature, its SBOM attestations (SPDX and CycloneDX) and its SLSA provenance were made by the release workflow of this repository,
# and that the bare-metal archive matches its checksum and its signature. Needs cosign, curl and sha256sum; for the provenance checks also the GitHub CLI (gh,
# signed in). Nothing here trusts anything that the release itself says about itself except the public Sigstore log.
set -eu

version="${1:?usage: verify-release.sh VERSION (for example 0.1.6)}"
owner="${VINETTE_OWNER:-F1nn17}"
repo="${VINETTE_REPO:-Vinette}"
lower="$(printf '%s' "$owner" | tr '[:upper:]' '[:lower:]')"
image="ghcr.io/${lower}/vinette:${version}"
issuer="https://token.actions.githubusercontent.com"
identity="^https://github.com/${owner}/${repo}/\\.github/workflows/release\\.yml@refs/tags/v"

step() { printf '\n== %s ==\n' "$1"; }

step "Signature of the image ($image)"
cosign verify "$image" --certificate-oidc-issuer "$issuer" --certificate-identity-regexp "$identity" > /dev/null
echo "ok"

step "SBOM attestation (SPDX)"
cosign verify-attestation "$image" --type spdxjson --certificate-oidc-issuer "$issuer" --certificate-identity-regexp "$identity" > /dev/null
echo "ok"

step "SBOM attestation (CycloneDX)"
cosign verify-attestation "$image" --type cyclonedx --certificate-oidc-issuer "$issuer" --certificate-identity-regexp "$identity" > /dev/null
echo "ok"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
base="https://github.com/${owner}/${repo}/releases/download/v${version}"
archive="vinette-${version}.tar.gz"

step "Archive for a bare-metal install ($archive)"
curl -fsSL -o "$work/$archive" "$base/$archive"
curl -fsSL -o "$work/$archive.sha256" "$base/$archive.sha256"
curl -fsSL -o "$work/$archive.sigstore.json" "$base/$archive.sigstore.json"
(cd "$work" && sha256sum -c "$archive.sha256")
cosign verify-blob "$work/$archive" --bundle "$work/$archive.sigstore.json" --certificate-oidc-issuer "$issuer" --certificate-identity-regexp "$identity" > /dev/null
echo "signature ok"

if command -v gh > /dev/null 2>&1; then
  step "Provenance (SLSA) of the image and of the archive"
  gh attestation verify "oci://${image}" --repo "${owner}/${repo}" > /dev/null
  gh attestation verify "$work/$archive" --repo "${owner}/${repo}" > /dev/null
  echo "ok"
else
  echo "gh is not installed: provenance checks skipped (gh attestation verify)."
fi

echo
echo "Release ${version} verified."
