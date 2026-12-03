#!/usr/bin/env bash
# shellcheck shell=bash
# lib/disk.sh — Mounted filesystem usage collection (1 df fork per tick)

# Fallback if sourced standalone outside common.sh
declare -F json_escape >/dev/null || json_escape() {
    local s=$1
    s=${s//\\/\\\\}
    s=${s//\"/\\\"}
    s=${s//$'\t'/\\t}
    s=${s//$'\n'/\\n}
    s=${s//$'\r'/\\r}
    REPLY=$s
}

disk_collect() {
    DISK_MOUNTS=()
    DISK_DEVICES=()
    DISK_FSTYPES=()
    DISK_TOTAL_KB=()
    DISK_USED_KB=()
    DISK_AVAIL_KB=()
    DISK_PCT=()
    DISK_COUNT=0
    DISKS_JSON=""

    local -A seen=()
    local fs type blocks used avail cap mnt pct
    local esc_mnt esc_dev esc_type entry

    # -P: POSIX portable single-line output; -T: include filesystem type
    # Process substitution keeps the while-loop in the current shell (no subshell variable loss)
    while read -r fs type blocks used avail cap mnt; do
        # Skip header line
        [[ $fs == Filesystem ]] && continue

        # Keep real block/LVM devices; ignore pseudo-filesystems without a device path
        [[ $fs == /* ]] || continue

        # Deduplicate bind mounts, btrfs subvolumes, and container mounts by backing device
        [[ -n ${seen[$fs]+x} ]] && continue
        seen[$fs]=1

        # Strip trailing '%' from df Capacity column and validate integer
        pct=${cap%\%}
        case $pct in
            ''|*[!0-9]*) pct=0 ;;
        esac

        DISK_MOUNTS+=("$mnt")
        DISK_DEVICES+=("$fs")
        DISK_FSTYPES+=("$type")
        DISK_TOTAL_KB+=("$blocks")
        DISK_USED_KB+=("$used")
        DISK_AVAIL_KB+=("$avail")
        DISK_PCT+=("$pct")
        DISK_COUNT=$((DISK_COUNT + 1))

        json_escape "$mnt";  esc_mnt=$REPLY
        json_escape "$fs";   esc_dev=$REPLY
        json_escape "$type"; esc_type=$REPLY

        printf -v entry '{"mount":"%s","device":"%s","fstype":"%s","total_kb":%s,"used_kb":%s,"pct":%s}' \
            "$esc_mnt" "$esc_dev" "$esc_type" "$blocks" "$used" "$pct"

        if [[ -z $DISKS_JSON ]]; then
            DISKS_JSON=$entry
        else
            DISKS_JSON+=",$entry"
        fi
    done < <(LC_ALL=C df -PT -x tmpfs -x devtmpfs -x squashfs -x overlay -x efivarfs)
}
