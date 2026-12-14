#!/usr/bin/env bash

# RAM multi-time params extraction

ram_collect() {
    local key val _ total avail
    while read -r key val _; do
        case $key in
            MemTotal:)     total=$val ;;
            MemAvailable:) avail=$val; break ;;   # comes after MemTotal in the file
        esac
    done < /proc/meminfo

    # total and avail may be empty so
    if [[ -z $avail || -z $total ]]; then
        $avail=1
        $total=1
    fi

    RAM_TOTAL_MB=$(( total / 1024 ))
    RAM_AVAIL_MB=$(( avail / 1024 ))
    RAM_USED_MB=$((  (total - avail) / 1024 ))

    local hundredths=$(( (total - avail) * 10000 / total ))
    printf -v RAM_PCT '%d.%02d' $((hundredths / 100)) $((hundredths % 100))
}


