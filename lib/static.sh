#!/usr/bin/env bash

# the main goal of xhealth is:
#       -- giving one-time params [STATIC]
#       -- giving the dynamic (multi-time) params [DYNAMIC]

# This Script is prototype of extracting one-time params
        # -- hostname
        # -- os / distro
        # -- Kernel version
        # -- CPU model
        # -- Number of cores
        # -- Total RAM
	# -- Total Disk
        # -- Architecture


static_collect() {

    local key val

    read -r HOST < /proc/sys/kernel/hostname
    read -r KERNEL < /proc/sys/kernel/osrelease
    read -r MACHINE_id < /etc/machine-id

    local PRETTY_NAME
    . /etc/os-release 2>/dev/null || . /usr/lib/os-release
    DISTRO=${PRETTY_NAME:-unknown}

    # cores + cpu model in one pass over /proc/cpuinfo
    # number of cores (every mention of key processor)
    CORES=0; CPU_MODEL=
    while IFS=: read -r key val; do
        case $key in
            processor*) CORES=$((CORES + 1)) ;;
            "model name"*|Model*|Hardware*)

                # HERES CATCH: 
                # - separator is : BUT
                # - theres one space between separator and value so 
                # - we must trim that space
                [[ -z $CPU_MODEL  ]] && CPU_MODEL=${val# } ;;
        esac
    done < /proc/cpuinfo

    # total RAM (kB) from /proc/meminfo
    local _
    while read -r key val _; do
        [[ $key == MemTotal: ]] && { RAM_TOTAL_KB=$val; break; }
    done < /proc/meminfo
    prinf -v RAM_TOTAL_GB '%d.%02d' $((RAM_TOTAL_KB / 1048576)) $(( (RAM_TOTAL_KB % 1048576) * 100 / 1048576))
    ARCH=$HOSTTYPE

}
