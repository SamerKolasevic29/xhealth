#!/usr/bin/env bash
# shellcheck shell=bash
# lib/procs.sh — Top-N processes by CPU and RAM via ps (2 ps forks per tick)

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

# Internal helper: parses raw ps lines into parallel arrays and a JSON array body.
# Uses Bash namerefs (-n) to avoid duplicating parsing logic without extra forks.
_procs_parse_lines() {
    local -n _lines=$1
    local -n _pids=$2
    local -n _names=$3
    local -n _cpus=$4
    local -n _mems=$5
    local -n _rss=$6
    local -n _json_out=$7

    _pids=()
    _names=()
    _cpus=()
    _mems=()
    _rss=()
    _json_out=""

    local line pid pcpu pmem rss comm esc_comm entry
    for line in "${_lines[@]}"; do
        [[ -z $line ]] && continue

        # comm is last so process names with spaces remain intact
        read -r pid pcpu pmem rss comm <<< "$line"
        [[ -z $pid ]] && continue

        _pids+=("$pid")
        _names+=("$comm")
        _cpus+=("$pcpu")
        _mems+=("$pmem")
        _rss+=("$rss")

        json_escape "$comm"
        esc_comm=$REPLY

        printf -v entry '{"pid":%s,"name":"%s","cpu":%s,"mem":%s,"rss_kb":%s}' \
            "$pid" "$esc_comm" "$pcpu" "$pmem" "$rss"

        if [[ -z $_json_out ]]; then
            _json_out=$entry
        else
            _json_out+=",$entry"
        fi
    done
}

procs_collect() {
    local top_n=${XHEALTH_TOP_N:-5}
    case $top_n in
        ''|*[!0-9]*|0) top_n=5 ;;
    esac

    local -a raw_cpu=() raw_mem=()

    # LC_ALL=C guarantees dot-separated decimals (e.g. 8.1) regardless of host locale.
    # Trailing '=' suppresses headers; mapfile -n caps rows at top_n in builtin Bash.
    mapfile -t -n "$top_n" raw_cpu < <(LC_ALL=C ps -eo pid=,pcpu=,pmem=,rss=,comm= --sort=-pcpu)
    mapfile -t -n "$top_n" raw_mem < <(LC_ALL=C ps -eo pid=,pcpu=,pmem=,rss=,comm= --sort=-rss)

    TOP_CPU_PIDS=(); TOP_CPU_NAMES=(); TOP_CPU_PCTS=(); TOP_CPU_MEM_PCTS=(); TOP_CPU_RSS_KB=()
    TOP_CPU_JSON=""
    _procs_parse_lines raw_cpu \
        TOP_CPU_PIDS TOP_CPU_NAMES TOP_CPU_PCTS TOP_CPU_MEM_PCTS TOP_CPU_RSS_KB TOP_CPU_JSON

    TOP_MEM_PIDS=(); TOP_MEM_NAMES=(); TOP_MEM_PCTS=(); TOP_MEM_MEM_PCTS=(); TOP_MEM_RSS_KB=()
    TOP_MEM_JSON=""
    _procs_parse_lines raw_mem \
        TOP_MEM_PIDS TOP_MEM_NAMES TOP_MEM_PCTS TOP_MEM_MEM_PCTS TOP_MEM_RSS_KB TOP_MEM_JSON
}
