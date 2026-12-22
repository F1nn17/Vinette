#!/bin/sh
# Coverage-guided fuzzing of the mail parser and the sanitizer (VIN-339, docs/testing.md): SharpFuzz instruments the assemblies, libfuzzer-dotnet
# (libFuzzer) makes the inputs. Linux x86-64 only; needs the .NET SDK, curl and sha256sum.
#
#   scripts/fuzz.sh [mime|html ...]        both targets when none is named
#
#   FUZZ_SECONDS   time per target (default 300)
#   FUZZ_DIR       working directory (default artifacts/fuzz): corpus/ grows from run to run, findings/ gets the inputs that failed
#
# Exit code: 0 nothing found, anything else a finding (the input is in FUZZ_DIR/findings) or a broken setup.
set -eu

root="$(cd "$(dirname "$0")/.." && pwd)"
seconds="${FUZZ_SECONDS:-300}"
work="${FUZZ_DIR:-$root/artifacts/fuzz}"
mkdir -p "$work/findings"
work="$(cd "$work" && pwd)"
[ "$#" -gt 0 ] || set -- mime html

# The engine is a release of https://github.com/Metalnem/libfuzzer-dotnet (MIT), checked against its checksum. To move it: change both lines.
engine_version=v2025.05.02.0904
engine_sha256=c2c2a90d94c409a4af339a0d4f244e0442c5a5d249be0f1252ba07871f285958
engine="$work/libfuzzer-dotnet"
if ! echo "$engine_sha256  $engine" | sha256sum -c - > /dev/null 2>&1; then
  curl -fsSL "https://github.com/Metalnem/libfuzzer-dotnet/releases/download/$engine_version/libfuzzer-dotnet-ubuntu" -o "$engine"
  echo "$engine_sha256  $engine" | sha256sum -c -
  chmod +x "$engine"
fi

app="$work/app"
rm -rf "$app" "$work/seed"
cd "$root/backend"
dotnet tool restore
dotnet publish tests/Vinette.Fuzz -c Release -o "$app"
# Before the instrumentation: an instrumented assembly runs only under the engine.
dotnet "$app/Vinette.Fuzz.dll" corpus tests "$work/seed"
# The code whose branches guide the fuzzer: ours and the libraries that read the mail.
for name in Vinette.Core Vinette.Mail MimeKit.Core HtmlSanitizer AngleSharp AngleSharp.Css; do
  dotnet tool run sharpfuzz "$app/$name.dll"
done

# A bomb in the input shows up as an exception instead of taking the machine's memory.
export DOTNET_GCHeapHardLimit=0x40000000
status=0
for target in "$@"; do
  case "$target" in
    mime) max_len=65536 ;;
    html) max_len=16384 ;;
    *) echo "unknown target: $target" >&2; exit 2 ;;
  esac
  mkdir -p "$work/corpus/$target"
  echo "== fuzzing $target for ${seconds}s"
  VINETTE_FUZZ_TARGET="$target" "$engine" --target_path=dotnet "--target_arg=$app/Vinette.Fuzz.dll" \
    -max_total_time="$seconds" -timeout=20 -max_len="$max_len" -print_final_stats=1 \
    "-dict=$root/backend/tests/Vinette.Fuzz/dictionaries/$target.dict" \
    "-artifact_prefix=$work/findings/$target-" \
    "$work/corpus/$target" "$work/seed/$target" || status=$?
done
exit "$status"
