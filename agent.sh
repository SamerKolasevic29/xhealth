#!/usr/bin/env bash
# shellcheck shell=bash
# /opt/xhealth/agent.sh — Periodic metric collector and shipper (run by systemd timer)

set -uo pipefail
export TZ=UTC

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LIB_DIR="$SCRIPT_DIR/lib"

# shellcheck source=lib/common.sh
source "$LIB_DIR/common.sh"
# shellcheck source=lib/static.sh
source "$LIB_DIR/static.sh"
# shellcheck source=lib/cpu.sh
source "$LIB_DIR/cpu.sh"
# shellcheck source=lib/ram.sh
source "$LIB_DIR/ram.sh"
# shellcheck source=lib/disk.sh
source "$LIB_DIR/disk.sh"
# shellcheck source=lib/procs.sh
source "$LIB_DIR/procs.sh"

MAX_SPOOL_LINES="${XHEALTH_MAX_SPOOL:-1000}"

# Return current UTC epoch seconds without forking `date`
now_epoch() {
    if [[ -n ${EPOCHSECONDS:-} ]]; then
        REPLY=$EPOCHSECONDS
    else
        printf -v REPLY '%(%s)T' -1
    fi
}

# Build the JSON payload for a single tick (sets REPLY, zero forks)
build_payload() {
    local ts=$1
    local include_static=$2

    local esc_host_id esc_ver cpu_val
    json_escape "${MACHINE_ID:-unknown}"; esc_host_id=$REPLY
    json_escape "$XHEALTH_VERSION";       esc_ver=$REPLY
    json_num_or_null "${CPU_PCT:-}";      cpu_val=$REPLY

    local static_block=""
    if (( include_static )); then
        local esc_host esc_distro esc_kernel esc_cpu esc_arch
        json_escape "${HOST:-unknown}";      esc_host=$REPLY
        json_escape "${DISTRO:-unknown}";    esc_distro=$REPLY
        json_escape "${KERNEL:-unknown}";    esc_kernel=$REPLY
        json_escape "${CPU_MODEL:-unknown}"; esc_cpu=$REPLY
        json_escape "${ARCH:-unknown}";      esc_arch=$REPLY

        printf -v static_block \
            '"static":{"hostname":"%s","distro":"%s","kernel":"%s","cpu_model":"%s","cores":%d,"ram_total_mb":%d,"arch":"%s","thresholds":{"cpu":%d,"ram":%d,"disk":%d}},' \
            "$esc_host" "$esc_distro" "$esc_kernel" "$esc_cpu" \
            "${CORES:-0}" "${RAM_TOTAL_MB:-0}" "$esc_arch" \
            "$XHEALTH_CPU_ALERT" "$XHEALTH_RAM_ALERT" "$XHEALTH_DISK_ALERT"
    fi

    printf -v REPLY \
        '{"schema":1,"host_id":"%s","ts":%d,"agent_version":"%s",%s"cpu":{"pct":%s},"ram":{"total_mb":%d,"used_mb":%d,"avail_mb":%d,"pct":%s},"disks":[%s],"top_cpu":[%s],"top_mem":[%s]}' \
        "$esc_host_id" "$ts" "$esc_ver" "$static_block" \
        "$cpu_val" \
        "${RAM_TOTAL_MB:-0}" "${RAM_USED_MB:-0}" "${RAM_AVAIL_MB:-0}" "${RAM_PCT:-0}" \
        "${DISKS_JSON:-}" "${TOP_CPU_JSON:-}" "${TOP_MEM_JSON:-}"
}

# Append a failed payload to the capped NDJSON spool file
spool_append() {
    local line=$1
    local spool_file="$SPOOL_DIR/spool.ndjson"

    if [[ -s $spool_file ]]; then
        local -a existing=()
        mapfile -t existing < "$spool_file"
        if (( ${#existing[@]} >= MAX_SPOOL_LINES )); then
            local keep=$(( MAX_SPOOL_LINES - 1 ))
            existing=("${existing[@]: -$keep}")
            printf '%s\n' "${existing[@]}" "$line" > "$spool_file.tmp" && mv -f "$spool_file.tmp" "$spool_file"
            return
        fi
    fi

    printf '%s\n' "$line" >> "$spool_file"
}

# Persist last tick metadata for `xhealth status` (fork-free key=value file)
write_status() {
    local ts=$1 result=$2 http_code=$3 spool_count=$4
    printf 'LAST_TICK_TS=%s\nLAST_SEND_RESULT=%s\nLAST_HTTP_CODE=%s\nSPOOL_COUNT=%s\n' \
        "$ts" "$result" "$http_code" "$spool_count" > "$STATE_DIR/status"
}

main() {
    local mode="run"
    [[ ${1:-} == "--once" ]] && mode="once"

    config_load
    runtime_init

    now_epoch
    local now=$REPLY

    # In --once (debug) mode, always collect static info and print JSON without sending
    if [[ $mode == "once" ]]; then
        static_collect
        cpu_collect
        ram_collect
        disk_collect
        procs_collect
        build_payload "$now" 1
        printf '%s\n' "$REPLY"
        return 0
    fi

    if [[ -z $XHEALTH_API_URL || -z $XHEALTH_API_KEY ]]; then
        log_err "XHEALTH_API_URL or XHEALTH_API_KEY is not configured in $CONFIG_FILE"
        write_status "$now" "misconfigured" "000" 0
        return 1
    fi

    mkdir -p "$SPOOL_DIR" 2>/dev/null || true

    local hb_file="$SPOOL_DIR/heartbeat.ts"
    local dirty_file="$SPOOL_DIR/heartbeat.dirty"
    local spool_file="$SPOOL_DIR/spool.ndjson"

    # Determine if static params + thresholds must be included in this tick
    local include_static=0 last_hb=0
    [[ -r $hb_file ]] && read -r last_hb < "$hb_file"
    case $last_hb in
        ''|*[!0-9]*) last_hb=0 ;;
    esac

    if (( last_hb == 0 )) || [[ -e $dirty_file ]] || (( now - last_hb >= XHEALTH_HEARTBEAT )); then
        include_static=1
        static_collect
    else
        # Always need MACHINE_ID for host_id
        read -r MACHINE_ID < /etc/machine-id
    fi

    # Dynamic metrics
    cpu_collect
    ram_collect
    disk_collect
    procs_collect

    build_payload "$now" "$include_static"
    local current_payload=$REPLY

    # Check for spooled samples; if present, send oldest-first batch + current sample in 1 request
    local -a spooled=()
    local post_body="" spool_count=0
    if [[ -s $spool_file ]]; then
        mapfile -t spooled < "$spool_file"
        spool_count=${#spooled[@]}
    fi

    if (( spool_count > 0 )); then
        local joined="" item
        for item in "${spooled[@]}"; do
            [[ -z $item ]] && continue
            joined+="${joined:+,}$item"
        done
        joined+="${joined:+,}$current_payload"
        post_body="[$joined]"
    else
        post_body=$current_payload
    fi

    local endpoint="${XHEALTH_API_URL%/}/ingest"
    local http_code
    http_code=$(
        curl -sS -o /dev/null -w '%{http_code}' \
            --connect-timeout 5 --max-time 15 \
            -H "Authorization: Bearer $XHEALTH_API_KEY" \
            -H "Content-Type: application/json" \
            -H "X-Agent-Version: $XHEALTH_VERSION" \
            --data-binary @- \
            "$endpoint" <<< "$post_body"
    ) || http_code="000"

    if [[ $http_code == 2?? ]]; then
        if (( spool_count > 0 )); then
            : > "$spool_file"
            log_info "Flushed $spool_count spooled sample(s) + current tick (HTTP $http_code)"
        fi
        if (( include_static )); then
            printf '%s\n' "$now" > "$hb_file"
            rm -f "$dirty_file"
        fi
        write_status "$now" "ok" "$http_code" 0
        return 0
    else
        spool_append "$current_payload"
        spool_count=$(( spool_count + 1 ))
        (( spool_count > MAX_SPOOL_LINES )) && spool_count=$MAX_SPOOL_LINES
        log_warn "Ingest failed (HTTP $http_code); sample spooled ($spool_count/$MAX_SPOOL_LINES)"
        write_status "$now" "failed" "$http_code" "$spool_count"
        return 1
    fi
}

main "$@"
