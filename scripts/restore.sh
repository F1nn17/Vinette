#!/usr/bin/env sh
# Restore of a backup made by scripts/backup.sh (VIN-289, docs/backup-restore.md). It checks the checksum first and refuses a target that is not empty.
#
#   scripts/restore.sh --docker VOLUME ARCHIVE [--uid 1654]            into a new Docker volume (the owner of the files is the user of the image)
#   scripts/restore.sh --dir PATH ARCHIVE [--owner vinette:vinette]    into an empty directory on the host
#   scripts/restore.sh --kubectl NAMESPACE TARGET ARCHIVE [--path /data]   into the data volume of a running pod (the application is stopped by you)
#   add --force to restore into a target that has files (they are NOT removed: the archive is unpacked over them)
#   add --redis-rdb FILE to print how the Redis snapshot is put back (it is not done for you: Redis is stopped and its file replaced by hand)
#
# Start the application only after this has finished, and with the same configuration and the same key certificate as before.
set -eu

BACKUP_IMAGE=${BACKUP_IMAGE:-alpine:3.22}
mode=
target=
namespace=
archive=
path=/data
uid=1654
owner=
force=0
redis_rdb=

# A path for `docker -v`: on Git Bash for Windows a path like /tmp/x is not one Docker can see; cygpath turns it into C:/... (elsewhere it is left as it is).
hostpath() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi; }

usage() { sed -n '2,11p' "$0" | sed 's/^# \{0,1\}//'; exit "${1:-2}"; }

while [ $# -gt 0 ]; do
  case $1 in
    --docker) mode=docker; target=${2:?--docker needs a volume}; archive=${3:?needs the archive}; shift 3 ;;
    --dir) mode=dir; target=${2:?--dir needs a path}; archive=${3:?needs the archive}; shift 3 ;;
    --kubectl) mode=kubectl; namespace=${2:?needs a namespace}; target=${3:?needs deploy/NAME or a pod}; archive=${4:?needs the archive}; shift 4 ;;
    --uid) uid=${2:?--uid needs a number}; shift 2 ;;
    --owner) owner=${2:?--owner needs user:group}; shift 2 ;;
    --path) path=${2:?--path needs a path}; shift 2 ;;
    --force) force=1; shift ;;
    --redis-rdb) redis_rdb=${2:?--redis-rdb needs a file}; shift 2 ;;
    -h|--help) usage 0 ;;
    *) echo "unknown option $1" >&2; usage ;;
  esac
done
[ -n "$mode" ] || usage
[ -f "$archive" ] || { echo "no such archive: $archive" >&2; exit 1; }

# The checksum: a damaged or a replaced archive is not unpacked.
if [ -f "$archive.sha256" ]; then
  ( cd "$(dirname "$archive")" && sha256sum -c "$(basename "$archive").sha256" ) || { echo "the checksum does not match: the archive is damaged" >&2; exit 1; }
else
  echo "WARNING: no $archive.sha256: the archive is not checked." >&2
fi
tar tzf "$archive" >/dev/null || { echo "the archive cannot be read" >&2; exit 1; }
archive=$(cd "$(dirname "$archive")" && pwd)/$(basename "$archive")

case $mode in
  docker)
    docker volume create "$target" >/dev/null
    present=$(docker run --rm -v "$target":/data "$BACKUP_IMAGE" sh -c 'ls -A /data | head -1')
    if [ -n "$present" ] && [ "$force" -ne 1 ]; then echo "the volume $target is not empty (use --force to unpack over it)" >&2; exit 1; fi
    # tar as root keeps the owner and the rights stored in the archive; --uid makes sure the application's user can read the volume anyway.
    docker run --rm -v "$target":/data -v "$(hostpath "$(dirname "$archive")")":/backup:ro "$BACKUP_IMAGE" \
      sh -c "tar xzf /backup/$(basename "$archive") -C /data && chown -R $uid:$uid /data && chmod 700 /data"
    ;;
  dir)
    mkdir -p "$target"
    if [ -n "$(ls -A "$target")" ] && [ "$force" -ne 1 ]; then echo "$target is not empty (use --force to unpack over it)" >&2; exit 1; fi
    tar xzf "$archive" -C "$target"
    if [ -n "$owner" ]; then chown -R "$owner" "$target"; fi
    chmod 700 "$target"
    ;;
  kubectl)
    kubectl -n "$namespace" exec -i "$target" -- tar xzf - -C "$path" < "$archive"
    ;;
esac

if [ -n "$redis_rdb" ]; then
  echo "Redis: stop Redis, put $redis_rdb in its data directory as dump.rdb, remove appendonlydir, and start it with --appendonly no:"
  echo "a Redis with AOF on does NOT read dump.rdb, it starts empty. Then: redis-cli CONFIG SET appendonly yes, wait for aof_rewrite_in_progress:0"
  echo "(redis-cli INFO persistence), and restart Redis with its usual settings (docs/backup-restore.md)."
fi
echo "Restored. Start the application with the same configuration and key certificate; then check it as docs/backup-restore.md says."
