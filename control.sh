#!/usr/bin/env bash
# shellcheck shell=bash
# /opt/xhealth/control.sh — the `xhealth` CLI
#
#   xhealth start | stop | remove [--yes] [--purge]
#   xhealth status
#   xhealth once                 run one collection, print the JSON (nothing is sent)
#   xhealth show                 live terminal view, q to quit
#   xhealth config set|get|list|check
#
# Dev mode: run it straight from the repo, e.g.
#   XHEALTH_CONFIG=./dev.env ./control.sh once

set -uo pipefail

# ---------------------------------------------------------------------------
# Locate the install dir. /usr/local/bin/xhealth is a symlink, so BASH_SOURCE
# points at the link, not at /opt/xhealth. readlink -f = 1 fork, once per run.
# ---------------------------------------------------------------------------
if [[ -z ${XHEALTH_HOME:-} ]]; then
    _self=$(readlink -f -- "${BASH_SOURCE[0]}")
    XHEALTH_HOME=${_self%/*}
    unset _self
fi
SELF="$XHEALTH_HOME/control.sh"

# shellcheck source=lib/common.sh
source "$XHEALTH_HOME/lib/common.sh"
# shellcheck source=lib/static.sh
source "$XHEALTH_HOME/lib/static.sh"
# shellcheck source=lib/cpu.sh
source "$XHEALTH_HOME/lib/cpu.sh"
# shellcheck source=lib/ram.sh
source "$XHEALTH_HOME/lib/ram.sh"
# shellcheck source=lib/disk.sh
source "$XHEALTH_HOME/lib/disk.sh"
# shellcheck source=lib/procs.sh
source "$XHEALTH_HOME/lib/procs.sh"

UNIT_NAME=xhealth-agent
TIMER_UNIT="$UNIT_NAME.timer"
SERVICE_UNIT="$UNIT_NAME.service"
UNIT_DIR=/etc/systemd/system
INSTALL_DIR=/opt/xhealth
BIN_LINK=/usr/local/bin/xhealth
CONF_DIR=/etc/xhealth
DATA_DIR=/var/lib/xhealth

ARGS=("$@")

# --- colours only when stdout is a terminal ---------------------------------
if [[ -t 1 ]]; then
    C_RED=$'\e[31m' C_GRN=$'\e[32m' C_YEL=$'\e[33m' C_CYN=$'\e[36m' C_DIM=$'\e[2m' C_BLD=$'\e[1m' C_OFF=$'\e[0m'
else
    C_RED='' C_GRN='' C_YEL='' C_CYN='' C_DIM='' C_BLD='' C_OFF=''
fi

ok()   { printf '%s✔%s %s\n' "$C_GRN" "$C_OFF" "$*"; }
bad()  { printf '%s✖%s %s\n' "$C_RED" "$C_OFF" "$*"; }
note() { printf '%s!%s %s\n' "$C_YEL" "$C_OFF" "$*"; }
die()  { printf '%sxhealth:%s %s\n' "$C_RED" "$C_OFF" "$*" >&2; exit 1; }

# ---------------------------------------------------------------------------
# helpers
# ---------------------------------------------------------------------------

# Re-exec through sudo when not root. Uses the original CLI arguments.
need_root() {
    (( EUID == 0 )) && return 0
    if command -v sudo >/dev/null 2>&1; then
        exec sudo -- "$SELF" "${ARGS[@]}"
    fi
    die "this command needs root (run as root or install sudo)"
}

have_systemd() { command -v systemctl >/dev/null 2>&1 && [[ -d /run/systemd/system ]]; }

# in_range VALUE MIN MAX  (builtin-only integer validation)
in_range() { [[ $1 =~ ^[0-9]+$ ]] && (( 10#$1 >= $2 && 10#$1 <= $3 )); }

# Sleep without forking `sleep`: a read with a timeout on a fd that never gets EOF.
# (<(:) costs one short-lived fork, only used by the non-interactive `once` warm-up.)
pause_s() { read -rt "$1" _ <> <(:) || true; }

# human_kb KB -> REPLY
human_kb() {
    local kb=${1:-0}
    if   (( kb >= 1048576 )); then printf -v REPLY '%d.%d GB' $((kb / 1048576)) $(( (kb % 1048576) * 10 / 1048576 ))
    elif (( kb >= 1024 ));    then printf -v REPLY '%d MB' $((kb / 1024))
    else                           printf -v REPLY '%d KB' "$kb"
    fi
}

# human_secs SECONDS -> REPLY  (e.g. "3d 4h 12m", "45s")
human_secs() {
    local s=${1:-0} d h m
    d=$((s / 86400)); h=$(( (s % 86400) / 3600 )); m=$(( (s % 3600) / 60 ))
    if   (( d > 0 )); then REPLY="${d}d ${h}h ${m}m"
    elif (( h > 0 )); then REPLY="${h}h ${m}m"
    elif (( m > 0 )); then REPLY="${m}m $((s % 60))s"
    else                   REPLY="${s}s"
    fi
}

# ---------------------------------------------------------------------------
# start / stop / remove
# ---------------------------------------------------------------------------
cmd_start() {
    need_root
    have_systemd || die "systemd not available on this host"
    [[ -f $UNIT_DIR/$TIMER_UNIT ]] || die "$TIMER_UNIT is not installed (run install.sh first)"

    config_load
    if [[ -z $XHEALTH_API_URL || -z $XHEALTH_API_KEY ]]; then
        note "API url/key not set; ticks will report 'misconfigured'. Use: xhealth config set api-url <url>"
    fi

    systemctl enable --now "$TIMER_UNIT" || die "could not start $TIMER_UNIT"
    systemctl start --no-block "$SERVICE_UNIT"      # first tick right away, don't wait for the timer
    ok "started. Check with: xhealth status"
}

cmd_stop() {
    need_root
    have_systemd || die "systemd not available on this host"
    systemctl disable --now "$TIMER_UNIT" 2>/dev/null
    systemctl stop "$SERVICE_UNIT" 2>/dev/null
    ok "stopped (timer disabled)"
}

cmd_remove() {
    need_root
    local yes=0 purge=0 a reply
    for a in "${ARGS[@]:1}"; do
        case $a in
            --yes|-y) yes=1 ;;
            --purge)  purge=1 ;;
            *) die "unknown option for remove: $a" ;;
        esac
    done

    if (( ! yes )); then
        read -r -p "Remove xhealth agent from this host? [y/N] " reply
        [[ $reply == [yY]* ]] || { echo "aborted"; return 0; }
    fi

    if have_systemd; then
        systemctl disable --now "$TIMER_UNIT" 2>/dev/null
        systemctl stop "$SERVICE_UNIT" 2>/dev/null
        rm -f "$UNIT_DIR/$TIMER_UNIT" "$UNIT_DIR/$SERVICE_UNIT"
        rm -rf "$UNIT_DIR/$TIMER_UNIT.d"
        systemctl daemon-reload
    fi
    rm -f "$BIN_LINK"

    if (( purge )); then
        rm -rf "$CONF_DIR" "$DATA_DIR"
        ok "config and data purged"
    else
        note "kept $CONF_DIR and $DATA_DIR (use --purge to delete them)"
    fi

    note "the server stack (docker compose: api + postgres) was NOT touched"
    # Last: delete the code. Safe even though this script lives here: the open file
    # stays valid until we exit, and we exit right after.
    [[ $INSTALL_DIR == /opt/xhealth ]] && rm -rf "$INSTALL_DIR"
    ok "agent removed"
    exit 0
}

# ---------------------------------------------------------------------------
# status
# ---------------------------------------------------------------------------
cmd_status() {
    config_load
    local active=unknown enabled=unknown nxt=""
    if have_systemd; then
        active=$(systemctl is-active "$TIMER_UNIT" 2>/dev/null)
        enabled=$(systemctl is-enabled "$TIMER_UNIT" 2>/dev/null)
        nxt=$(systemctl show "$TIMER_UNIT" -p NextElapseUSecRealtime --value 2>/dev/null)
    fi
    printf '%sxhealth %s%s\n' "$C_BLD" "$XHEALTH_VERSION" "$C_OFF"
    printf '  timer      : %s (%s)\n' "${active:-unknown}" "${enabled:-unknown}"
    [[ -n $nxt ]] && printf '  next run   : %s\n' "$nxt"
    printf '  interval   : %ss, heartbeat %ss, top-n %s\n' "$XHEALTH_INTERVAL" "$XHEALTH_HEARTBEAT" "$XHEALTH_TOP_N"
    printf '  api        : %s\n' "${XHEALTH_API_URL:-<not set>}"

    local f="$STATE_DIR/status" key val
    local LAST_TICK_TS='' LAST_SEND_RESULT='' LAST_HTTP_CODE='' SPOOL_COUNT=''
    if [[ -r $f ]]; then
        while IFS='=' read -r key val; do
            case $key in
                LAST_TICK_TS|LAST_SEND_RESULT|LAST_HTTP_CODE|SPOOL_COUNT) printf -v "$key" '%s' "$val" ;;
            esac
        done < "$f"
        if [[ $LAST_TICK_TS =~ ^[0-9]+$ ]]; then
            human_secs $(( EPOCHSECONDS - LAST_TICK_TS ))
            printf '  last tick  : %s ago, result %s (HTTP %s)\n' "$REPLY" "$LAST_SEND_RESULT" "$LAST_HTTP_CODE"
            printf '  spool      : %s sample(s) waiting\n' "${SPOOL_COUNT:-0}"
        fi
    else
        printf '  last tick  : no status yet (%s missing)\n' "$f"
    fi
}

# ---------------------------------------------------------------------------
# once: one collection, JSON to stdout, nothing sent
# Uses its own state dir so it never disturbs the agent's CPU baseline (cpu.prev).
# ---------------------------------------------------------------------------
private_state_dir() {   # private_state_dir NAME -> REPLY
    REPLY="${XDG_RUNTIME_DIR:-/tmp}/xhealth-$1-$EUID"
    [[ -d $REPLY ]] || mkdir -m 700 "$REPLY" 2>/dev/null
    [[ -d $REPLY && -O $REPLY ]] || die "cannot use private state dir $REPLY"
}

cmd_once() {
    private_state_dir once; local dir=$REPLY

    # No baseline yet? take one and wait a moment so cpu.pct is a number, not null.
    if [[ ! -e $dir/cpu.prev ]]; then
        STATE_DIR=$dir cpu_collect
        pause_s 1
    fi

    if [[ -t 1 ]] && command -v jq >/dev/null 2>&1; then
        XHEALTH_STATE_DIR=$dir bash "$XHEALTH_HOME/agent.sh" --once | jq .
    else
        XHEALTH_STATE_DIR=$dir bash "$XHEALTH_HOME/agent.sh" --once
    fi
}

# ---------------------------------------------------------------------------
# show: small htop-style live view
# ---------------------------------------------------------------------------
if [[ ${LC_ALL:-${LC_CTYPE:-${LANG:-}}} == *[Uu][Tt][Ff]-8* ]]; then
    BAR_FULL='█' BAR_EMPTY='░'
else
    BAR_FULL='#' BAR_EMPTY='-'
fi

# bar PCT WIDTH THRESHOLD -> REPLY   (green < 75% of threshold, yellow < threshold, red >=)
bar() {
    local pct=${1%%.*} width=$2 thr=${3:-90} color f e filled
    [[ $pct =~ ^[0-9]+$ ]] || pct=0
    (( pct > 100 )) && pct=100
    filled=$(( pct * width / 100 ))
    if   (( pct >= thr ));            then color=$C_RED
    elif (( pct * 100 >= thr * 75 )); then color=$C_YEL
    else                                   color=$C_GRN
    fi
    printf -v f '%*s' "$filled" ''
    printf -v e '%*s' "$(( width - filled ))" ''
    REPLY="${color}${f// /$BAR_FULL}${C_DIM}${e// /$BAR_EMPTY}${C_OFF}"
}

# Frame is assembled in one string and written with a single printf (no flicker).
FRAME=
emit() { FRAME+="$1"$'\e[K\n'; }

render_procs() {   # render_procs TITLE NAME_ARRAY CPU_ARRAY MEM_ARRAY RSS_ARRAY PID_ARRAY
    local title=$1
    local -n _n=$2 _c=$3 _m=$4 _r=$5 _p=$6
    local i line nw=$(( ${COLUMNS:-80} - 34 ))
    (( nw < 10 )) && nw=10
    emit ""
    emit "${C_BLD}${title}${C_OFF}"
    printf -v line ' %7s  %-*s %6s %6s %10s' PID "$nw" NAME 'CPU%' 'MEM%' RSS
    emit "${C_DIM}${line}${C_OFF}"
    for i in "${!_p[@]}"; do
        human_kb "${_r[i]}"
        printf -v line ' %7s  %-*.*s %6s %6s %10s' "${_p[i]}" "$nw" "$nw" "${_n[i]}" "${_c[i]}" "${_m[i]}" "$REPLY"
        emit "$line"
    done
}

render_frame() {
    local refresh=$1 now up l1 l5 l15 d h m line cpu_txt
    FRAME=$'\e[H'

    printf -v now '%(%H:%M:%S)T' -1
    read -r up _ < /proc/uptime
    read -r l1 l5 l15 _ < /proc/loadavg
    human_secs "${up%.*}"; local up_h=$REPLY

    emit " ${C_BLD}xhealth${C_OFF} ${C_DIM}${XHEALTH_VERSION}${C_OFF}   ${C_CYN}${HOST}${C_OFF}   ${now}"
    emit " ${DISTRO} · kernel ${KERNEL} · ${ARCH}"
    emit " ${CPU_MODEL} · ${CORES} cores · RAM ${RAM_TOTAL_GB} GB"
    emit " up ${up_h} · load ${l1} ${l5} ${l15}"
    emit ""

    # CPU
    if [[ -n ${CPU_PCT:-} ]]; then bar "$CPU_PCT" 30 "$XHEALTH_CPU_ALERT"; cpu_txt="${CPU_PCT}%"
    else                           bar 0 30 "$XHEALTH_CPU_ALERT";           cpu_txt="measuring…"
    fi
    printf -v line ' %sCPU%s  %s  %s' "$C_BLD" "$C_OFF" "$REPLY" "$cpu_txt"
    emit "$line"

    # RAM
    bar "$RAM_PCT" 30 "$XHEALTH_RAM_ALERT"
    printf -v line ' %sRAM%s  %s  %s%%  (%d / %d MB)' "$C_BLD" "$C_OFF" "$REPLY" "$RAM_PCT" "$RAM_USED_MB" "$RAM_TOTAL_MB"
    emit "$line"

    # Disks (one row per mount, deduplicated by device in disk.sh)
    emit ""
    emit "${C_BLD}DISKS${C_OFF}"
    local i shown=0 max_rows=8 mw=16 hu ht dbar
    for i in "${!DISK_MOUNTS[@]}"; do
        (( shown >= max_rows )) && { emit " ${C_DIM}… +$(( DISK_COUNT - max_rows )) more${C_OFF}"; break; }
        bar "${DISK_PCT[i]}" 30 "$XHEALTH_DISK_ALERT"; dbar=$REPLY   # REPLY is reused by human_kb
        human_kb "${DISK_USED_KB[i]}"; hu=$REPLY
        human_kb "${DISK_TOTAL_KB[i]}"; ht=$REPLY
        printf -v line ' %-*.*s  %s  %3s%%  %s / %s' "$mw" "$mw" "${DISK_MOUNTS[i]}" "$dbar" "${DISK_PCT[i]}" "$hu" "$ht"
        emit "$line"
        shown=$((shown + 1))
    done

    render_procs "TOP PROCESSES BY CPU" TOP_CPU_NAMES TOP_CPU_PCTS TOP_CPU_MEM_PCTS TOP_CPU_RSS_KB TOP_CPU_PIDS
    render_procs "TOP PROCESSES BY RAM" TOP_MEM_NAMES TOP_MEM_PCTS TOP_MEM_MEM_PCTS TOP_MEM_RSS_KB TOP_MEM_PIDS

    emit ""
    emit " ${C_DIM}q quit · +/- refresh (${refresh}s) · CPU% per process is ps lifetime average${C_OFF}"
    FRAME+=$'\e[J'
}

show_cleanup() { printf '\e[?25h\e[?1049l'; }

cmd_show() {
    [[ -t 0 && -t 1 ]] || die "'show' needs an interactive terminal"
    config_load
    shopt -s checkwinsize

    # Private CPU baseline: must not share cpu.prev with the systemd agent.
    private_state_dir show; STATE_DIR=$REPLY

    static_collect
    cpu_collect                       # baseline for the first delta

    local refresh=2 key=''
    trap show_cleanup EXIT
    trap 'exit 0' INT TERM
    printf '\e[?1049h\e[?25l'         # alternate screen + hide cursor

    read -rsn1 -t 0.5 key             # short pause so frame 1 already has a CPU value
    while :; do
        cpu_collect; ram_collect; disk_collect; procs_collect
        render_frame "$refresh"
        printf '%s' "$FRAME"
        key=''
        if read -rsn1 -t "$refresh" key; then
            case $key in
                q|Q) break ;;
                +|=) (( refresh < 30 )) && refresh=$((refresh + 1)) ;;
                -|_) (( refresh > 1 ))  && refresh=$((refresh - 1)) ;;
            esac
        fi
    done
}

# ---------------------------------------------------------------------------
# config
# ---------------------------------------------------------------------------
declare -A CFG_VAR=(
    [cpu-alert]=XHEALTH_CPU_ALERT   [ram-alert]=XHEALTH_RAM_ALERT   [disk-alert]=XHEALTH_DISK_ALERT
    [top-n]=XHEALTH_TOP_N           [interval]=XHEALTH_INTERVAL     [heartbeat]=XHEALTH_HEARTBEAT
    [api-url]=XHEALTH_API_URL       [api-key]=XHEALTH_API_KEY
)
declare -A CFG_MIN=( [cpu-alert]=1 [ram-alert]=1 [disk-alert]=1 [top-n]=1  [interval]=5  [heartbeat]=30 )
declare -A CFG_MAX=( [cpu-alert]=100 [ram-alert]=100 [disk-alert]=100 [top-n]=50 [interval]=86400 [heartbeat]=86400 )
CFG_ORDER=(api-url api-key interval heartbeat top-n cpu-alert ram-alert disk-alert)

# validate_cfg KEY VALUE  -> 0 ok / 1 invalid (prints why)
validate_cfg() {
    local k=$1 v=$2
    case $k in
        api-url)
            [[ $v =~ ^https?://[^[:space:]]+$ ]] || { bad "api-url must look like https://host/api/v1"; return 1; } ;;
        api-key)
            [[ -n $v && $v != *[[:space:]]* ]] || { bad "api-key must be non-empty with no spaces"; return 1; } ;;
        *)
            in_range "$v" "${CFG_MIN[$k]}" "${CFG_MAX[$k]}" \
                || { bad "$k must be an integer between ${CFG_MIN[$k]} and ${CFG_MAX[$k]}"; return 1; } ;;
    esac
}

# env_set VAR VALUE: replace the VAR= line in place (keeps owner/mode), append if missing
env_set() {
    local var=$1 val=$2 file=$CONFIG_FILE i found=0
    local -a lines=()
    if [[ -f $file ]]; then
        mapfile -t lines < "$file"
    else
        mkdir -p "${file%/*}"
    fi
    for i in "${!lines[@]}"; do
        if [[ ${lines[i]} == "$var="* ]]; then lines[i]="$var=$val"; found=1; fi
    done
    (( found )) || lines+=("$var=$val")
    ( umask 027; printf '%s\n' "${lines[@]}" > "$file" )
}

# Timer interval lives in a systemd drop-in; empty line resets the original value first.
apply_interval() {
    local sec=$1 dir="$UNIT_DIR/$TIMER_UNIT.d"
    have_systemd || { note "systemd not available; interval saved to env only"; return 0; }
    [[ -f $UNIT_DIR/$TIMER_UNIT ]] || { note "$TIMER_UNIT not installed yet; interval saved to env only"; return 0; }
    mkdir -p "$dir"
    printf '[Timer]\nOnUnitActiveSec=\nOnUnitActiveSec=%ss\n' "$sec" > "$dir/interval.conf"
    systemctl daemon-reload
    systemctl is-active --quiet "$TIMER_UNIT" && systemctl restart "$TIMER_UNIT"
}

mask_secret() {   # mask_secret VALUE -> REPLY
    if (( ${#1} > 4 )); then REPLY="****${1: -4}"; elif [[ -n $1 ]]; then REPLY="****"; else REPLY="<not set>"; fi
}

cmd_config() {
    local sub=${ARGS[1]:-} key=${ARGS[2]:-} val=${ARGS[3]:-} var
    case $sub in
        set)
            [[ -n $key && -n ${ARGS[3]+x} ]] || die "usage: xhealth config set <key> <value>   (keys: ${CFG_ORDER[*]})"
            [[ -n ${CFG_VAR[$key]+x} ]] || die "unknown key '$key' (keys: ${CFG_ORDER[*]})"
            validate_cfg "$key" "$val" || exit 1
            need_root
            var=${CFG_VAR[$key]}
            env_set "$var" "$val"
            ok "$key saved to $CONFIG_FILE"
            case $key in
                interval)                       apply_interval "$val" ;;
                cpu-alert|ram-alert|disk-alert)
                    # agent re-sends static block (incl. thresholds) on next tick
                    mkdir -p "$SPOOL_DIR" && : > "$SPOOL_DIR/heartbeat.dirty"
                    note "thresholds will be re-sent to the API on the next tick" ;;
            esac
            ;;
        get)
            [[ -n $key && -n ${CFG_VAR[$key]+x} ]] || die "usage: xhealth config get <key>   (keys: ${CFG_ORDER[*]})"
            config_load; var=${CFG_VAR[$key]}; val=${!var}
            if [[ $key == api-key ]]; then mask_secret "$val"; val=$REPLY; fi
            printf '%s\n' "$val"
            ;;
        list)
            config_load
            [[ -r $CONFIG_FILE ]] || note "$CONFIG_FILE not readable; showing defaults"
            for key in "${CFG_ORDER[@]}"; do
                var=${CFG_VAR[$key]}; val=${!var}
                if [[ $key == api-key ]]; then mask_secret "$val"; val=$REPLY; fi
                printf '  %-11s %s\n' "$key" "${val:-<not set>}"
            done
            ;;
        check) cmd_config_check ;;
        *)     die "usage: xhealth config set|get|list|check" ;;
    esac
}

cmd_config_check() {
    local errors=0 key var val code
    config_load

    if [[ -r $CONFIG_FILE ]]; then ok "config file: $CONFIG_FILE"
    elif [[ -e $CONFIG_FILE ]]; then bad "config file exists but is not readable by you (try sudo)"; errors=$((errors + 1))
    else note "config file $CONFIG_FILE missing; using built-in defaults"
    fi

    for key in interval heartbeat top-n cpu-alert ram-alert disk-alert; do
        var=${CFG_VAR[$key]}; val=${!var}
        if in_range "$val" "${CFG_MIN[$key]}" "${CFG_MAX[$key]}"; then ok "$key = $val"
        else bad "$key = '$val' (expected ${CFG_MIN[$key]}-${CFG_MAX[$key]})"; errors=$((errors + 1)); fi
    done

    if [[ -z $XHEALTH_API_URL ]]; then bad "api-url not set"; errors=$((errors + 1))
    elif validate_cfg api-url "$XHEALTH_API_URL" >/dev/null; then
        ok "api-url = $XHEALTH_API_URL"
        [[ $XHEALTH_API_URL == http://* ]] && note "plain http: metrics and the API key travel unencrypted"
    else bad "api-url is malformed"; errors=$((errors + 1)); fi

    if [[ -z $XHEALTH_API_KEY ]]; then bad "api-key not set"; errors=$((errors + 1)); else ok "api-key is set"; fi

    if [[ -n $XHEALTH_API_URL ]] && command -v curl >/dev/null 2>&1; then
        code=$(curl -sS -o /dev/null -w '%{http_code}' --connect-timeout 3 --max-time 5 \
                    "${XHEALTH_API_URL%/}/health" 2>/dev/null) || code=000
        if [[ $code == 2?? ]]; then ok "API reachable (GET /health -> $code)"
        else note "API /health not reachable (HTTP $code); fine if the API is not built yet"; fi
    fi

    (( errors == 0 )) && { ok "config looks good"; return 0; }
    bad "$errors problem(s) found"
    return 1
}

# ---------------------------------------------------------------------------
usage() {
    cat <<EOF
xhealth $XHEALTH_VERSION

Usage: xhealth <command>

  start                    enable and start the collection timer   (root)
  stop                     stop and disable the timer              (root)
  remove [--yes] [--purge] uninstall the agent                     (root)
  status                   timer state, last tick, spool
  once                     collect once and print the JSON (nothing is sent)
  show                     live terminal view (q to quit)
  config set <key> <val>   keys: ${CFG_ORDER[*]}
  config get <key>
  config list
  config check             validate the config file and API reachability
  version
EOF
}

case ${1:-help} in
    start)    cmd_start ;;
    stop)     cmd_stop ;;
    remove)   cmd_remove ;;
    status)   cmd_status ;;
    once)     cmd_once ;;
    show)     cmd_show ;;
    config)   cmd_config ;;
    version|--version|-V) printf 'xhealth %s\n' "$XHEALTH_VERSION" ;;
    help|--help|-h)       usage ;;
    *)        usage >&2; exit 2 ;;
esac
