#!/bin/sh
# SPDX-License-Identifier: AGPL-3.0-only
# Copyright (C) MK-ITSolutions and contributors
#
# Consistent backup of the MKITS data volume (database, keys, recordings, agent packages) with a short downtime, and
# rotation: only the newest KEEP archives stay. The settings (.env, docker-compose.yml) go into a small archive of their
# own next to it. mkits-restore.sh puts a backup back. Run as root, e.g. daily from cron (installation guide, section 10):
#
#   mkits-backup.sh [backup directory]          default: /var/backups/mkits
#
# Environment: KEEP (default 7), MKITS_DIR (folder with docker-compose.yml, default /opt/mkits),
# MKITS_VOLUME (default mkits_mkits-data). MKITS_DOCKER replaces the docker command (tests only).
#
# The archives contain key material: they are readable by root only. Copy them to another machine as well – a backup
# on the server's own disk does not survive the loss of that disk.
set -eu

backup_dir=${1:-/var/backups/mkits}
keep=${KEEP:-7}
compose_dir=${MKITS_DIR:-/opt/mkits}
volume=${MKITS_VOLUME:-mkits_mkits-data}
docker=${MKITS_DOCKER:-docker}

case "$keep" in
  '' | *[!0-9]*) echo "KEEP must be a number" >&2; exit 2 ;;
esac
# Decimal, also for "08": shell arithmetic would read a leading zero as octal (and fail only after the copy).
keep=$(printf '%s' "$keep" | sed 's/^0*//')
keep=${keep:-0}
if [ "$keep" -lt 1 ]; then
  echo "KEEP must be at least 1" >&2
  exit 2
fi

umask 077
mkdir -p "$backup_dir"
backup_dir=$(cd "$backup_dir" && pwd) # also right after the change of folder below

cd "$compose_dir"

# One at a time, backup or restore: a second one would start the server while the first still copies.
exec 9< .
if ! flock -n 9; then
  echo "another backup or restore is running – no backup made" >&2
  exit 4
fi

# Left by a power failure during an earlier backup (nothing else keeps them): as large as a real one.
find "$backup_dir" -maxdepth 1 -name 'mkits-*.partial' -mmin +720 -exec rm -f {} +

# A mistyped volume name would make "docker run -v" create a new, empty volume: the "backup" would be empty, and the
# rotation would then delete the good ones. Only a volume that exists and holds the database counts.
if ! "$docker" volume inspect "$volume" > /dev/null 2>&1; then
  echo "volume $volume does not exist (set MKITS_VOLUME; see: docker volume ls) – no backup made" >&2
  exit 2
fi
if ! "$docker" run --rm -v "$volume":/data:ro alpine test -f /data/mkits.db; then
  echo "volume $volume holds no MKITS database – no backup made" >&2
  exit 2
fi

# Room for one more archive: as much as the volume holds (recordings are encrypted and hardly compress). Without this
# check a daily backup on the same disk fills it, and the server stops recordings and, finally, cannot write at all.
needed_kb=$("$docker" run --rm -v "$volume":/data:ro alpine du -sk /data | cut -f1)
free_kb=$(df -Pk "$backup_dir" | awk 'NR == 2 { print $4 }')
if [ "$free_kb" -lt "$needed_kb" ]; then
  echo "not enough space in $backup_dir: ${free_kb} KB free, about ${needed_kb} KB needed – no backup made" >&2
  exit 3
fi

stamp=$(date +%Y-%m-%d_%H%M%S)
name="mkits-data-$stamp.tar.gz"
partial="$backup_dir/$name.partial"

# Created here, for root only and never through an existing file or link: the container does not know this umask, so the
# archive with all keys could be read by every user of the machine.
create_private() {
  (set -C; : > "$1") # set -C: fails if it exists
}

# The server is stopped only for the copy; it is started again whatever happens. sh (dash) does not run the EXIT trap when
# a signal ends the script (Ctrl+C, a closed terminal, a shutdown): turned into a normal exit, or the server stays down.
start_server_again() {
  trap '' HUP INT TERM # a second Ctrl+C must not stop this
  "$docker" compose start server || echo "the server could NOT be started: docker compose start server" >&2
  rm -f "$partial" || true
}
trap start_server_again EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
create_private "$partial"
"$docker" compose stop server
"$docker" run --rm -v "$volume":/data:ro -v "$backup_dir":/backup alpine tar czf "/backup/$name.partial" -C /data .
mv "$partial" "$backup_dir/$name"
"$docker" compose start server
trap - EXIT HUP INT TERM

# The settings are not in the volume: without them a new machine lacks the address, the mail server and everything else
# that was set. Not fatal: the data is what cannot be replaced.
if [ -f .env ]; then
  config="$backup_dir/mkits-config-$stamp.tar.gz"
  if ! { create_private "$config.partial" && tar czf "$config.partial" .env docker-compose.yml && mv "$config.partial" "$config"; }; then
    rm -f "$config.partial" || true
    echo "the settings (.env, docker-compose.yml) could not be saved" >&2
  fi
fi

# Rotation: the newest KEEP archives stay (the names sort by time). Each kind by itself: if the settings cannot be saved
# for a while, their last good archives stay.
for kind in data config; do
  ls -1 "$backup_dir" | grep -E "^mkits-$kind-[0-9_-]+\.tar\.gz\$" | sort -r | tail -n +"$((keep + 1))" | while read -r old; do
    rm -f -- "$backup_dir/$old"
  done
done

echo "backup written: $backup_dir/$name"
