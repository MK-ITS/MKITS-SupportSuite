#!/bin/sh
# SPDX-License-Identifier: AGPL-3.0-only
# Copyright (C) MK-ITSolutions and contributors
#
# Puts a backup made by mkits-backup.sh back into the MKITS data volume. Run as root (installation guide, section 10):
#
#   mkits-restore.sh [--yes] /var/backups/mkits/mkits-data-YYYY-MM-DD_HHMMSS.tar.gz
#
# It replaces ALL current data. The archive is read completely before anything is changed, and what the volume holds now
# is saved first, next to the archive, as mkits-before-restore-….tar.gz. --yes: do not ask.
#
# Environment: MKITS_DIR (folder with docker-compose.yml, default /opt/mkits), MKITS_VOLUME (default mkits_mkits-data),
# SAFETY_COPY=no (do not save the current data, e.g. because it can no longer be read). MKITS_DOCKER replaces the docker
# command (tests only).
set -eu

yes=no
if [ "${1:-}" = "--yes" ]; then
  yes=yes
  shift
fi
if [ $# -ne 1 ]; then
  echo "usage: mkits-restore.sh [--yes] <archive made by mkits-backup.sh>" >&2
  exit 2
fi

compose_dir=${MKITS_DIR:-/opt/mkits}
volume=${MKITS_VOLUME:-mkits_mkits-data}
docker=${MKITS_DOCKER:-docker}

if [ ! -f "$1" ]; then
  echo "$1 does not exist – nothing was changed" >&2
  exit 2
fi
archive_dir=$(cd "$(dirname "$1")" && pwd)
archive_name=$(basename "$1")
archive="$archive_dir/$archive_name"

umask 077
list=$(mktemp)
trap 'rm -f "$list"' EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

cd "$compose_dir"
if [ ! -f docker-compose.yml ]; then
  echo "no docker-compose.yml in $compose_dir: set up the server first (installation guide, section 4) or unpack mkits-config-….tar.gz there – nothing was changed" >&2
  exit 2
fi

# One at a time, backup or restore: a second one would start the server while the first still copies.
exec 9< .
if ! flock -n 9; then
  echo "another backup or restore is running – nothing was changed" >&2
  exit 4
fi

# Read to the end now: a truncated or damaged archive must be noticed before the volume is emptied.
echo "checking $archive_name ..."
if ! tar tvzf "$archive" > "$list" 2> /dev/null; then
  echo "$archive is damaged or not an archive – nothing was changed" >&2
  exit 3
fi
if ! awk '$NF == "./mkits.db" { found = 1 } END { exit !found }' "$list"; then
  echo "$archive holds no MKITS database – nothing was changed" >&2
  exit 3
fi
needed_kb=$(awk '{ sum += $3 } END { printf "%d", sum / 1024 }' "$list")

if [ "$yes" != yes ]; then
  echo "This replaces ALL data of the server (users, devices, sessions, recordings, audit log) with $archive_name."
  printf 'Type "restore" to go on: '
  read -r answer || answer=
  if [ "$answer" != restore ]; then
    echo "stopped – nothing was changed" >&2
    exit 1
  fi
fi

stage=stopped
finish() {
  code=$?
  trap '' HUP INT TERM # a second Ctrl+C must not stop this
  rm -f "$list" || true
  case "$stage" in
    stopped)
      echo "nothing was changed; starting the server again" >&2
      "$docker" compose start server || echo "the server could NOT be started: docker compose start server" >&2
      ;;
    replacing)
      # Half a backup is worse than no server: agents would be refused, and new data would mix with old.
      echo "the restore FAILED half-way. The server stays stopped. Run this script again (with SAFETY_COPY=no)${saved:+, or restore the previous data: $saved}" >&2
      ;;
  esac
  exit "$code"
}
trap finish EXIT
"$docker" compose stop server

# Creates volume and container if they do not exist yet (a new machine), without starting anything.
"$docker" compose up --no-start server

# Whatever is there is saved, also a volume whose database is missing. If looking fails, the script ends here.
saved=
content=
if [ "${SAFETY_COPY:-yes}" != no ]; then
  content=$("$docker" run --rm -v "$volume":/data:ro alpine ls -A /data)
fi
if [ -n "$content" ]; then
  current_kb=$("$docker" run --rm -v "$volume":/data:ro alpine du -sk /data | cut -f1)
  free_kb=$(df -Pk "$archive_dir" | awk 'NR == 2 { print $4 }')
  if [ "$free_kb" -lt "$current_kb" ]; then
    echo "not enough space in $archive_dir to save the current data first: ${free_kb} KB free, about ${current_kb} KB needed (SAFETY_COPY=no skips this)" >&2
    exit 3
  fi
  copy="mkits-before-restore-$(date +%Y-%m-%d_%H%M%S).tar.gz"
  echo "saving the current data as $copy ..."
  # Created here, for root only and never through an existing file or link: the container does not know this umask, so the
  # archive with all keys could be read by every user of the machine.
  (set -C; : > "$archive_dir/$copy")
  if ! "$docker" run --rm -v "$volume":/data:ro -v "$archive_dir":/backup alpine tar czf "/backup/$copy" -C /data .; then
    rm -f "$archive_dir/$copy" || true
    echo "the current data could not be saved (SAFETY_COPY=no skips this)" >&2
    exit 3
  fi
  saved="$archive_dir/$copy"
fi

# Room on Docker's disk: what is free there plus what the volume holds now.
# shellcheck disable=SC2016  # $4 belongs to awk in the container
room_kb=$("$docker" run --rm -v "$volume":/data:ro alpine sh -c 'echo $(( $(df -Pk /data | tail -n 1 | tr -s " " | cut -d " " -f 4) + $(du -sk /data | cut -f 1) ))')
if [ "$room_kb" -lt "$needed_kb" ]; then
  echo "not enough space for the restored data: about ${needed_kb} KB needed, ${room_kb} KB available" >&2
  exit 3
fi

echo "restoring $archive_name ..."
stage=replacing
# 1654 is the non-root user of the server's image.
# shellcheck disable=SC2016  # $1 belongs to the shell in the container
"$docker" run --rm -v "$volume":/data -v "$archive_dir":/backup:ro alpine \
  sh -c 'find /data -mindepth 1 -delete && tar xzf "/backup/$1" -C /data && chown -R 1654:1654 /data' sh "$archive_name"
stage=finished
rm -f "$list" || true
trap - EXIT HUP INT TERM

"$docker" compose start server
echo "restored: $archive_name"
if [ -n "$saved" ]; then
  echo "the data from before is in $saved – delete it when everything works"
fi
echo "Everything since the backup is undone, also revoked access: check users, permissions and enrollment tokens (installation guide, section 10)."
