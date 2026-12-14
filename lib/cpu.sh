#!/usr/bin/env bash

# this Bash script will extract params from /prc/stat for CPU%


cpu_collect() {
    local _ u n s i io irq sirq steal
    read -r _ u n s i io irq sirq steal _ < /proc/stat

    local total=$(( u + n + s + i + io + irq + sirq + steal ))
    local idle=$(( i + io ))
    local pt=0 pi=0
    [[ -r $STATE_DIR/cpu.prev ]] && read -r pt pi < "$STATE_DIR/cpu.prev"
    printf '%s %s\n' "$total" "$idle" > "$STATE_DIR/cpu.prev"

    local dt=$(( total - pt )) di=$(( idle - pi ))
    if (( pt > 0 && dt > 0 )); then
        local h=$(( (dt - di) * 10000 / dt ))
        printf -v CPU_PCT '%d.%02d' $((h / 100)) $((h % 100))
    else
        CPU_PCT=                 # no baseline yet (first tick / counter reset): send null
    fi
}

