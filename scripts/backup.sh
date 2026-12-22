#!/usr/bin/env sh
# Backup of the data Vinette keeps itself (VIN-289, docs/backup-restore.md): the whole data directory in one archive, with a checksum.
#
#   scripts/backup.sh --docker VOLUME [--stop CONTAINER] [--out DIR]    a Docker volume (compose.yaml: vinette-data)
#   scripts/backup.sh --dir PATH [--stop-unit UNIT] [--out DIR]         a directory on the host (bare metal: /var/lib/vinette)
#   scripts/backup.sh --kubectl NAMESPACE TARGET [--path /data] [--out DIR]   a pod (TARGET is deploy/vinette or a pod name; Helm: the volume is /data)
#   add --redis-cli "redis-cli -u redis://..." to also take the Redis data of Store=Redis (an RDB snapshot, see the document)
#
# Stopping the application for the minute of the copy is the only way to get files that agree with each other (a scheduled mail is two files).
# Without --stop / --stop-unit the copy is taken while it runs: say so in your plan of restoring. The mail itself is on the mail server and is
# copied with it. Nothing here needs more than sh, tar, sha256sum and docker / kubectl for the mode you use.
set -eu

BACKUP_IMAGE=${BACKUP_IMAGE:-alpine:3.22}
mode=
target=
namespace=
stop=
unit=
out=.
path=/data
redis_cli=

# A path for `docker -v`: on Git Bash for Windows a path like /tmp/x is not one Docker can see; cygpath turns it into C:/... (elsewhere it is left as it is).
hostpath() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi; }

usage() { sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//'; exit "${1:-2}"; }

while [ $# -gt 0 ]; do
  case $1 in
    --docker) mode=docker; target=${2:?--docker needs a volume}; shift 2 ;;
    --dir) mode=dir; target=${2:?--dir needs a path}; shift 2 ;;
    --kubectl) mode=kubectl; namespace=${2:?--kubectl needs a namespace}; target=${3:?--kubectl needs deploy/NAME or a pod}; shift 3 ;;
    --stop) stop=${2:?--stop needs a container}; shift 2 ;;
    --stop-unit) unit=${2:?--stop-unit needs a unit}; shift 2 ;;
    --out) out=${2:?--out needs a directory}; shift 2 ;;
    --path) path=${2:?--path needs a path}; shift 2 ;;
    --redis-cli) redis_cli=${2:?--redis-cli needs a command}; shift 2 ;;
    -h|--help) usage 0 ;;
    *) echo "unknown option $1" >&2; usage ;;
  esac
done
[ -n "$mode" ] || usage

mkdir -p "$out"
out=$(cd "$out" && pwd)
stamp=$(date +%Y%m%d-%H%M%S)
archive="$out/vinette-data-$stamp.tgz"

restart() {
  [ -n "$stop" ] && docker start "$stop" >/dev/null || true
  [ -n "$unit" ] && systemctl start "$unit" || true
}
[ -n "$stop" ] && { docker stop "$stop" >/dev/null; trap restart EXIT; }
[ -n "$unit" ] && { systemctl stop "$unit"; trap restart EXIT; }

case $mode in
  docker)
    docker run --rm -v "$target":/data:ro -v "$(hostpath "$out")":/backup "$BACKUP_IMAGE" tar czf "/backup/vinette-data-$stamp.tgz" -C /data .
    ;;
  dir)
    tar czf "$archive" -C "$target" .
    ;;
  kubectl)
    kubectl -n "$namespace" exec "$target" -- tar czf - -C "$path" . > "$archive"
    ;;
esac

# The archive has to hold the keys: without them the rest cannot be read (docs/backup-restore.md). A copy without them is a copy of the wrong thing.
listing=$(tar tzf "$archive")
case $listing in
  *keys/*) ;;
  *) echo "WARNING: the archive has no keys/ directory. Is DataProtection:KeysPath inside the data directory? Otherwise copy the keys separately." >&2 ;;
esac

if [ -n "$redis_cli" ]; then
  # An RDB snapshot of the whole Redis; it holds what Store=Redis keeps (script keys, second factors, scheduled mail, refresh chains) and the sessions.
  # shellcheck disable=SC2086
  $redis_cli --rdb "$out/vinette-redis-$stamp.rdb"
  sha256sum "$out/vinette-redis-$stamp.rdb" | sed "s#$out/##" > "$out/vinette-redis-$stamp.rdb.sha256"
  echo "Redis snapshot: $out/vinette-redis-$stamp.rdb"
fi

( cd "$out" && sha256sum "vinette-data-$stamp.tgz" > "vinette-data-$stamp.tgz.sha256" )
echo "Archive:  $archive"
echo "Checksum: $archive.sha256"
echo "Entries:  $(printf '%s\n' "$listing" | wc -l)"
echo "Keep the key certificate (.pfx) and its password separately, and the archive off this machine."
