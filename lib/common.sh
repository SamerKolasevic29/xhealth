#!/usr/bin/env bash
# shellcheck shell=bash
# lib/common.sh — Shared configuration, runtime paths, JSON helpers, and logging

XHEALTH_VERSION="0.1.0"

CONFIG_FILE="${XHEALTH_CONFIG:-/etc/xhealth/xhealth.env}"
STATE_DIR="${XHEALTH_STATE_DIR:-/run/xhealth}"
SPOOL_DIR="${XHEALTH_SPOOL_DIR:-/var/lib/xhealth}"

# Logging to stdout/stderr (captured automatically by systemd journald)
log_info() { printf '[INFO] %s\n' "$*"; }
log_warn() { printf '[WARN] %s\n' "$*" >&2; }
log_err()  { printf '[ERROR] %s\n' "$*" >&2; }

# Ensure STATE_DIR is writable; fall back to per-user /tmp dir for unprivileged CLI runs
runtime_init() {
    if [[ ! -d $STATE_DIR ]]; then
        mkdir -p "$STATE_DIR" 2>/dev/null || STATE_DIR="/tmp/xhealth-${EUID:-$(id -u)}"
    fi
    if [[ ! -w $STATE_DIR ]]; then
        STATE_DIR="/tmp/xhealth-${EUID:-$(id -u)}"
    fi
    mkdir -p "$STATE_DIR" 2>/dev/null || true
}

# Fork-free, whitelist-only .env parser (safer than `source`)
config_load() {
    local file=${1:-$CONFIG_FILE}
    local line key val

    if [[ -r $file ]]; then
        while IFS= read -r line || [[ -n $line ]]; do
            [[ -z $line || $line == \#* || $line != *=* ]] && continue

            key=${line%%=*}
            val=${line#*=}

            # Trim leading/trailing spaces on key
            key=${key#"${key%%[![:space:]]*}"}
            key=${key%"${key##*[![:space:]]}"}

            # Strip matching single or double quotes around value
            if [[ $val == \"*\" && $val == *\" ]]; then
                val=${val:1:${#val}-2}
            elif [[ $val == \'*\' && $val == *\' ]]; then
                val=${val:1:${#val}-2}
            fi

            case $key in
                XHEALTH_API_URL|XHEALTH_API_KEY|XHEALTH_INTERVAL|XHEALTH_HEARTBEAT|\
                XHEALTH_TOP_N|XHEALTH_CPU_ALERT|XHEALTH_RAM_ALERT|XHEALTH_DISK_ALERT)
                    printf -v "$key" '%s' "$val"
                    ;;
            esac
        done < "$file"
    fi

    # Defaults if .env is missing or incomplete
    : "${XHEALTH_API_URL:=}"
    : "${XHEALTH_API_KEY:=}"
    : "${XHEALTH_INTERVAL:=30}"
    : "${XHEALTH_HEARTBEAT:=1800}"
    : "${XHEALTH_TOP_N:=5}"
    : "${XHEALTH_CPU_ALERT:=85}"
    : "${XHEALTH_RAM_ALERT:=90}"
    : "${XHEALTH_DISK_ALERT:=90}"
}

# Escape special characters for JSON string values (sets REPLY, zero forks)
json_escape() {
    local s=$1
    s=${s//\\/\\\\}
    s=${s//\"/\\\"}
    s=${s//$'\t'/\\t}
    s=${s//$'\n'/\\n}
    s=${s//$'\r'/\\r}
    REPLY=$s
}

# Format numeric value or JSON null (used on first tick when CPU_PCT is empty)
json_num_or_null() {
    if [[ -n $1 ]]; then
        REPLY=$1
    else
        REPLY="null"
    fi
}
