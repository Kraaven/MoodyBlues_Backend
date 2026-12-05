#!/usr/bin/env bash
# MoodyBlues Backend -- one-file deploy/manage script for a Linux host.
#
# Drop this file anywhere on the box and run it: on first run it clones the
# repo (if not already present next to this script or in ./MoodyBlues_Backend),
# builds the Docker images, and starts Postgres + the backend. Re-run it with
# the commands below to manage the running stack.
#
# Usage: ./deploy.sh [start|stop|restart|reset|logs|status|backup|restore <archive>|wipe]
#
#   start    (default) Build (if needed) and start the stack.
#   stop     Stop the stack; containers/volumes are kept, so 'start' is fast.
#   restart  stop, then start.
#   reset    Stop the stack, git fetch/pull the latest changes, rebuild the
#            backend image, and start the stack again -- the "update and
#            restart" command. Keeps all data.
#   logs     Tail logs from both containers.
#   status   Show container status.
#   backup   Dump the database and archive the scene/session files into one
#            age-encrypted archive ./backups/moodyblues-<timestamp>.tar.age,
#            optionally copy it off the machine with rclone, prune old local
#            copies (7 daily + 4 weekly) and record the time for /health.
#            Needs MOODYBLUES_BACKUP_AGE_RECIPIENT. Meant to run nightly from
#            deploy/moodyblues-backup.timer (see README "Backup and restore").
#   restore <archive>
#            Restore an encrypted backup into the LOCAL stack, replacing its
#            data. For restore drills and disaster recovery; asks you to type
#            'restore' ('--yes' skips the question).
#   wipe     DELETES ALL DATA (database, scenes, sessions) and starts a fresh,
#            empty stack. Asks you to type 'wipe'; './deploy.sh wipe --yes'
#            skips the question for scripts. Run 'backup' first if unsure.
#
# All state (Postgres data, uploaded scenes, logs) lives in Docker named
# volumes, so 'reset' and 'restart' don't lose any data; only 'wipe' does.
set -euo pipefail

REPO_URL="https://github.com/Kraaven/MoodyBlues_Backend.git"
REPO_DIR="${MOODYBLUES_REPO_DIR:-MoodyBlues_Backend}"

resolve_repo_root() {
    local script_dir
    script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

    if [ -d "$script_dir/.git" ]; then
        REPO_ROOT="$script_dir"
        return
    fi
    if [ -d "$REPO_DIR/.git" ]; then
        REPO_ROOT="$(pwd)/$REPO_DIR"
        return
    fi

    echo "Cloning $REPO_URL into ./$REPO_DIR ..."
    git clone "$REPO_URL" "$REPO_DIR"
    REPO_ROOT="$(pwd)/$REPO_DIR"
}

compose() {
    (cd "$REPO_ROOT" && docker compose "$@")
}

cmd_start() {
    # The backend mounts backups/status read-only; create it as ourselves first, or Docker creates it as root.
    mkdir -p "$REPO_ROOT/backups/status"
    echo "Building and starting the stack..."
    compose up -d --build
    compose ps
}

cmd_stop() {
    echo "Stopping the stack..."
    compose stop
}

# Update and restart; keeps all data (the named volumes survive 'down').
cmd_reset() {
    echo "Stopping the stack..."
    compose down
    mkdir -p "$REPO_ROOT/backups/status"
    echo "Pulling latest changes..."
    (cd "$REPO_ROOT" && git fetch origin && git pull --ff-only)
    echo "Rebuilding and starting the stack..."
    compose up -d --build
    compose ps
}

cmd_logs() {
    compose logs -f
}

cmd_status() {
    compose ps
}

# backup.env (next to this script, optional, git-ignored) is read before anything else, so the systemd unit and a
# manual run see the same settings:
#   MOODYBLUES_BACKUP_AGE_RECIPIENT  age public key ("age1...") the archive is encrypted to. Required: backups hold
#                                    emails and password hashes, so an unencrypted archive is never written or uploaded.
#   MOODYBLUES_BACKUP_REMOTE         optional rclone destination, e.g. "oci-backup:moodyblues" (an Oracle Object Storage
#                                    remote configured with 'rclone config'). Unset: the backup stays on this machine only.
#   MOODYBLUES_BACKUP_AGE_IDENTITY   restore only: path to the age private key file.
load_backup_env() {
    if [ -f "$REPO_ROOT/backup.env" ]; then
        set -a
        # shellcheck disable=SC1091
        . "$REPO_ROOT/backup.env"
        set +a
    fi
}

BACKUP_PREFIX="moodyblues-"
BACKUP_SUFFIX=".tar.age"

# Keeps the 7 newest backups (daily) plus the newest backup of each of the 4 most recent ISO weeks (weekly); deletes the
# other local archives. Names sort chronologically, so "newest" is just the sort order. Only files named like a backup
# are touched.
prune_backups() {
    local dir="$1" file name day week kept=0 weeks_seen="" weeks=0
    local -a all=()
    while IFS= read -r file; do all+=("$file"); done < <(
        find "$dir" -maxdepth 1 -type f -name "${BACKUP_PREFIX}*${BACKUP_SUFFIX}" | sort -r)

    for file in "${all[@]}"; do
        name="$(basename "$file")"
        day="${name#"$BACKUP_PREFIX"}"; day="${day:0:8}"
        week="$(date -u -d "$day" +%G-%V 2>/dev/null || echo "$day")"
        if [ "$kept" -lt 7 ]; then
            kept=$((kept + 1))
            case " $weeks_seen " in *" $week "*) ;; *) weeks_seen="$weeks_seen $week"; weeks=$((weeks + 1)) ;; esac
            continue
        fi
        case " $weeks_seen " in
            *" $week "*) rm -f -- "$file"; echo "Pruned $name" ;;
            *)
                if [ "$weeks" -lt 4 ]; then
                    weeks_seen="$weeks_seen $week"; weeks=$((weeks + 1))
                else
                    rm -f -- "$file"; echo "Pruned $name"
                fi
                ;;
        esac
    done
}

# One encrypted archive, backups/moodyblues-<UTC timestamp>.tar.age, holding db.dump (pg_dump custom format) and
# files.tar.gz (the scenes and sessions volumes). The stack keeps running. The database is dumped first, so files
# written in between are at worst extra files the database does not know about. The plain pieces exist only in a
# mode-700 staging folder that is removed on exit; only the encrypted archive stays or leaves the machine. After a
# successful run backups/status/last-backup holds the finish time; the backend reads it (MOODYBLUES_BACKUP_STATUS_FILE)
# and emails the admin when it gets older than 26 hours, so this script emails nothing itself.
cmd_backup() {
    load_backup_env
    if [ -z "${MOODYBLUES_BACKUP_AGE_RECIPIENT:-}" ]; then
        echo "MOODYBLUES_BACKUP_AGE_RECIPIENT is not set: refusing to write an unencrypted backup." >&2
        echo "Generate a key pair with 'age-keygen', keep the private key off this machine, and put the public key" >&2
        echo "('age1...') in backup.env or the environment. See README \"Backup and restore\"." >&2
        exit 1
    fi
    command -v age >/dev/null || { echo "'age' is not installed." >&2; exit 1; }
    if [ -n "${MOODYBLUES_BACKUP_REMOTE:-}" ]; then
        command -v rclone >/dev/null || { echo "MOODYBLUES_BACKUP_REMOTE is set but 'rclone' is not installed." >&2; exit 1; }
    fi

    local stamp root stage archive backend
    stamp="$(date -u +%Y%m%dT%H%M%SZ)"
    root="$REPO_ROOT/backups"
    archive="$root/${BACKUP_PREFIX}${stamp}${BACKUP_SUFFIX}"
    mkdir -p "$root" "$root/status"
    chmod 700 "$root"
    chmod 755 "$root/status" # the backend container reads last-backup through a read-only mount

    backend="$(compose ps -aq backend)"
    if [ -z "$backend" ]; then
        echo "The backend container does not exist; run '$0 start' first." >&2
        exit 1
    fi

    stage="$(mktemp -d "$root/.stage-XXXXXX")"
    trap 'rm -rf "$stage"; rm -f "$archive.partial"' EXIT
    chmod 700 "$stage"

    echo "Dumping the database..."
    compose exec -T db pg_dump -U moodyblues -d moodyblues --format=custom > "$stage/db.dump"

    echo "Archiving scene and session files..."
    docker run --rm --volumes-from "$backend" -v "$stage":/backup alpine \
        tar czf /backup/files.tar.gz -C /app/data scenes sessions

    echo "Encrypting..."
    tar cf - -C "$stage" db.dump files.tar.gz | age -r "$MOODYBLUES_BACKUP_AGE_RECIPIENT" -o "$archive.partial"
    mv "$archive.partial" "$archive"
    chmod 600 "$archive"
    rm -rf "$stage"

    if [ -n "${MOODYBLUES_BACKUP_REMOTE:-}" ]; then
        echo "Uploading to $MOODYBLUES_BACKUP_REMOTE ..."
        rclone copy "$archive" "$MOODYBLUES_BACKUP_REMOTE"
    fi

    prune_backups "$root"

    # Written last and atomically: its age is the "backup is overdue" signal, so it must only move on full success.
    date -u +%Y-%m-%dT%H:%M:%SZ > "$root/status/last-backup.tmp"
    mv "$root/status/last-backup.tmp" "$root/status/last-backup"
    chmod 644 "$root/status/last-backup"

    echo "Backup written to $archive"
    ls -lh "$archive"
}

# Restores an encrypted backup into THIS machine's stack, replacing its database and files; used for the restore drill
# (README) and for recovery on a new machine. Needs the age private key file (MOODYBLUES_BACKUP_AGE_IDENTITY).
cmd_restore() {
    load_backup_env
    local archive="${2:-}" yes="${3:-}"
    if [ -z "$archive" ] || [ ! -f "$archive" ]; then
        echo "Usage: $0 restore <backup archive .tar.age> [--yes]" >&2
        exit 1
    fi
    local identity="${MOODYBLUES_BACKUP_AGE_IDENTITY:-}"
    if [ -z "$identity" ] || [ ! -f "$identity" ]; then
        echo "Set MOODYBLUES_BACKUP_AGE_IDENTITY to the age private key file that matches the backup's recipient." >&2
        exit 1
    fi
    command -v age >/dev/null || { echo "'age' is not installed." >&2; exit 1; }

    cat <<MSG
This REPLACES the database and every scene and session file of the stack in
$REPO_ROOT with the contents of $archive.
MSG
    if [ "$yes" != "--yes" ]; then
        local answer
        read -r -p "Type 'restore' to continue: " answer
        [ "$answer" = "restore" ] || { echo "Aborted; nothing was changed."; exit 1; }
    fi

    local work
    work="$(mktemp -d "${TMPDIR:-/tmp}/moodyblues-restore-XXXXXX")"
    chmod 700 "$work"
    trap 'rm -rf "$work"' EXIT

    echo "Decrypting..."
    age -d -i "$identity" "$archive" | tar xf - -C "$work"
    [ -f "$work/db.dump" ] && [ -f "$work/files.tar.gz" ] || { echo "The archive does not contain db.dump and files.tar.gz." >&2; exit 1; }

    echo "Making sure the containers and volumes exist..."
    compose up -d --no-start backend
    compose up -d db
    compose stop backend >/dev/null 2>&1 || true
    until compose exec -T db pg_isready -U moodyblues -d moodyblues >/dev/null 2>&1; do sleep 1; done

    echo "Restoring the database..."
    compose exec -T db pg_restore -U moodyblues -d moodyblues --clean --if-exists --no-owner < "$work/db.dump"

    echo "Restoring scene and session files..."
    local backend
    backend="$(compose ps -aq backend)"
    # 1654 is the UID of the non-root 'app' user the .NET image runs the server as.
    docker run --rm --volumes-from "$backend" -v "$work":/backup alpine \
        sh -c 'rm -rf /app/data/scenes/* /app/data/sessions/* && tar xzf /backup/files.tar.gz -C /app/data && chown -R 1654:1654 /app/data'

    echo "Starting the backend..."
    compose up -d backend
    compose ps
    echo "Restored from $archive."
}

# Removes the stack's named volumes (moodyblues-db-data, moodyblues-scenes, moodyblues-sessions;
# see docker-compose.yml), then starts again. The backend creates the empty schema at startup.
cmd_wipe() {
    cat <<'MSG'
This DELETES ALL DATA of this MoodyBlues stack and cannot be undone:
  - the database (accounts, projects, scenes, sessions)    volume moodyblues-db-data
  - every stored scene file                                volume moodyblues-scenes
  - every recorded session and replay file                 volume moodyblues-sessions
Then it rebuilds and starts a fresh, empty stack. Consider './deploy.sh backup' first.
MSG

    if [ "${2:-}" != "--yes" ]; then
        local answer
        read -r -p "Type 'wipe' to continue: " answer
        if [ "$answer" != "wipe" ]; then
            echo "Aborted; nothing was deleted."
            exit 1
        fi
    fi

    echo "Removing the stack and its volumes..."
    compose down -v
    echo "Rebuilding and starting an empty stack..."
    compose up -d --build
    compose ps
}

resolve_repo_root

case "${1:-start}" in
    start)   cmd_start ;;
    stop)    cmd_stop ;;
    restart) cmd_stop; cmd_start ;;
    reset)   cmd_reset ;;
    logs)    cmd_logs ;;
    status)  cmd_status ;;
    backup)  cmd_backup ;;
    restore) cmd_restore "$@" ;;
    wipe)    cmd_wipe "$@" ;;
    *)
        echo "Usage: $0 {start|stop|restart|reset|logs|status|backup|restore <archive> [--yes]|wipe [--yes]}" >&2
        exit 1
        ;;
esac
