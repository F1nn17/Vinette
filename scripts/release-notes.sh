#!/bin/sh
# Writes the notes of a release from CHANGELOG.md (VIN-303): the section [X.Y.Z] of the version, or [Unreleased] for a pre-release (a version with a suffix).
#
#   scripts/release-notes.sh v0.3.0 notes.md          the section [0.3.0]
#   scripts/release-notes.sh v0.3.0-rc.1 notes.md     the section [Unreleased]
#
# The release workflow and its dry run use this one script, so that a dry run tests the same thing the release does.
set -eu

tag="${1:?usage: release-notes.sh TAG OUTPUT}"
out="${2:?usage: release-notes.sh TAG OUTPUT}"
root="$(cd "$(dirname "$0")/.." && pwd)"

version="${tag#v}"
section="$version"
# A pre-release is cut before the changelog is closed: its notes are the section [Unreleased].
case "$version" in *-*) section="Unreleased" ;; esac

awk -v v="$section" '
  index($0, "## [" v "]") == 1 { found = 1; next }
  found && index($0, "## [") == 1 { exit }
  found { print }
' "$root/CHANGELOG.md" > "$out"

if [ ! -s "$out" ]; then
  echo "No section [$section] found in CHANGELOG.md" >&2
  exit 1
fi
