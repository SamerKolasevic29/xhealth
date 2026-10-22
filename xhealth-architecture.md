# xhealth: Architecture

> Status: **draft v0.1**. Shell layer is specified in detail. API, database and frontend are placeholders to be filled in.
> Items marked **[DECISION]** are open. Items marked **[DRAFT]** are proposals, not agreed.

---

## 1. Goals

- Lightweight Linux host monitoring: a small Bash agent collects metrics and ships them to an ASP.NET API, which stores them in PostgreSQL and serves a dashboard.
- **Fork-minimal collection.** The agent reads `/proc` and `/sys` directly with Bash builtins. External processes (`awk`, `sed`, `grep`, `cat`, pipes) are avoided wherever a builtin can do the job. Reason: performance, and learning Bash properly.
- Native-feeling CLI: `xhealth` behaves like any installed command (like `htop` or `cmatrix`).

## 2. Terminology

| Term | Meaning |
|---|---|
| **Static params** | Slow-changing host facts: hostname, distro, kernel, CPU model, core count, total RAM, architecture. (Replaces "one-time", which is inaccurate: the kernel changes after updates, hostnames can change, RAM can be resized on VMs.) |
| **Dynamic params** | Values sampled every tick: CPU %, RAM usage, disk usage per mount, top processes. (Replaces "multi-time".) |
| **Tick** | One run of `agent.sh`, triggered by the systemd timer. |
| **Sample** | The set of dynamic values collected in one tick. |
| **Heartbeat** | A tick that also re-sends static params. |

Static params are sent on agent start/boot and then on a slow heartbeat (e.g. every 10-60 min), not on every tick.

## 3. High-level architecture

```
 Host (Linux)                                        Server side (docker compose)
┌──────────────────────────────┐                  ┌───────────────────────────────┐
│ systemd timer (every N sec)  │                  │  ASP.NET API  ──►  PostgreSQL │
│        │                     │   HTTPS + JSON   │     │                         │
│        ▼                     │ ───────────────► │     ├─ alert evaluation       │
│ agent.sh ──► lib/*.sh        │   (API key)      │     └─ REST / (SignalR)       │
│        │                     │                  │             │                 │
│   spool (if API down)        │                  │             ▼                 │
│                              │                  │        Frontend dashboard     │
│ xhealth CLI (control.sh)     │                  └───────────────────────────────┘
└──────────────────────────────┘
```

The agent host and the server stack can be the same machine or different ones. The agent only needs the API URL and an API key.

---

## 4. Bash layer

### 4.1 Installed layout

```
/opt/xhealth/
├── agent.sh              # entrypoint run by systemd
├── control.sh            # the `xhealth` CLI
└── lib/
    ├── common.sh         # config loading, JSON helpers, logging
    ├── static.sh         # hostname, distro, kernel, CPU model, cores, RAM total, arch
    ├── cpu.sh
    ├── ram.sh
    ├── disk.sh
    └── procs.sh

/usr/local/bin/xhealth  →  /opt/xhealth/control.sh      (symlink)
/etc/xhealth/xhealth.env                                 (config, mode 0640)
/var/lib/xhealth/                                        (persistent: spool, machine state)
/run/xhealth/                                            (volatile: previous CPU sample)
/etc/systemd/system/xhealth-agent.service
/etc/systemd/system/xhealth-agent.timer
```

### 4.2 install.sh

Runs as root. Must be **idempotent** (safe to run twice).

1. Check requirements: Bash ≥ 5.0 (for `EPOCHREALTIME`; ≥ 4.4 is the hard minimum), systemd, `curl`, Docker + Compose plugin (server part only).
2. Create a system user `xhealth` (no login shell) so the agent does not run as root.
3. Copy files to `/opt/xhealth`, create the symlink in `/usr/local/bin`, create `/etc/xhealth/xhealth.env` from a template **only if it does not exist** (never overwrite user config on upgrade).
4. Install `xhealth-agent.service` (`Type=oneshot`) and `xhealth-agent.timer`; `systemctl daemon-reload`.
5. Server part: write `docker-compose.yml` (see 4.3), `docker compose up -d`.
6. Do **not** auto-start silently; end with a message telling the user to run `xhealth start` (or offer a flag `--start`).

Uninstall is `xhealth remove` (section 4.4), not a separate script.

### 4.3 Docker / Postgres layout

**Recommendation:** separate containers in one `docker-compose.yml`: `api` and `postgres`, with a named volume for Postgres data. Not the same container (one process per container, independent upgrades, simpler backups).

```yaml
services:
  postgres:
    image: postgres:16
    restart: unless-stopped
    environment:
      POSTGRES_DB: xhealth
      POSTGRES_USER: xhealth
      POSTGRES_PASSWORD_FILE: /run/secrets/pg_password
    volumes:
      - pgdata:/var/lib/postgresql/data
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U xhealth"]
  api:
    image: xhealth-api:latest
    restart: unless-stopped
    depends_on:
      postgres: { condition: service_healthy }
    ports: ["8080:8080"]          # put a TLS reverse proxy in front
volumes:
  pgdata:
```

### 4.4 control.sh: the `xhealth` CLI

**[DRAFT]** Subcommands instead of mixed flags. Mapping from the original notes:

| Original | Proposed | Notes |
|---|---|---|
| `xhealth start` | `xhealth start` | `systemctl enable --now xhealth-agent.timer`. Needs sudo. |
| `xhealth stop` | `xhealth stop` | Stops and disables the timer. Needs sudo. |
| `xhealth remove` | `xhealth remove` | Stops, removes units, symlink, `/opt/xhealth`. Asks before deleting `/etc/xhealth` and `/var/lib/xhealth` (config/data). Needs sudo. |
| `--cpu-alert N` | `xhealth config set cpu-alert N` | Validates 1-100, writes to env file. |
| `--ram-alert N` | `xhealth config set ram-alert N` | |
| `--disk-alert N` | `xhealth config set disk-alert N` | Applies per mount point (see 5.3). |
| `--p N` | `xhealth config set top-n N` | Number of top processes in payload. |
| (interval) | `xhealth config set interval SECONDS` | Needs a systemd timer drop-in rewrite + `daemon-reload`. |
| `-t` | `xhealth config check` | Validates env file (URL reachable, numbers in range, key present). |
| `-show` | `xhealth show` | Live view, see below. |
| | `xhealth status` | Timer state, last tick time, last send result, spool size. |
| | `xhealth once` | Run one tick now and print the JSON (debug). |

`xhealth show`: a small htop-style loop. Hide cursor, redraw with ANSI escapes, `read -rsn1 -t REFRESH key` as both the refresh timer and the keypress listener (no `sleep` fork), exit on `q`, restore the terminal with a `trap ... EXIT`. It reuses the same `lib/*.sh` functions as the agent.

`xhealth config *`, `start`, `stop`, `remove` need root because they touch `/etc` and systemd. `show`, `status`, `once` should work unprivileged where possible.

### 4.5 Config: `/etc/xhealth/xhealth.env`

Plain `KEY=value` file, loaded by systemd (`EnvironmentFile=`) and sourced by `control.sh`.

```
XHEALTH_API_URL=https://example.host/api/v1
XHEALTH_API_KEY=...
XHEALTH_INTERVAL=30
XHEALTH_HEARTBEAT=1800
XHEALTH_TOP_N=5
XHEALTH_CPU_ALERT=85
XHEALTH_RAM_ALERT=90
XHEALTH_DISK_ALERT=90
```

Never `source` the file blindly if it may be writable by non-root users. Keep it `root:xhealth 0640`.

### 4.6 agent.sh flow

```
load config
if heartbeat due or first run:  collect static
collect dynamic: cpu, ram, disk, procs
build JSON (printf, no jq)
POST to API (one curl)
  on failure → append to spool (/var/lib/xhealth/spool, capped)
  on success → flush spool oldest-first
exit
```

`curl` is the one unavoidable fork per tick. Using `/dev/tcp` would avoid it but has no TLS, so it is not recommended.

---

## 5. Metric collection

### 5.1 Fork-minimal rules (the learning goal)

| Instead of | Use |
|---|---|
| `X=$(cat file)` | `read -r X < file` |
| `read a b <<< $(awk ...)` | `read -r _ a b ... < /proc/...` (the `$(...)` forks a subshell **and** `awk` execs) |
| `awk`/`bc` for percentages | integer math `$(( ))` with scaling (e.g. hundredths of a percent) |
| `X=$(printf ...)` | `printf -v X ...` |
| `grep -c ^processor` | `while read` + `case` loop |
| `date +%s` | `$EPOCHSECONDS` / `$EPOCHREALTIME` (Bash 5) or `printf '%(%s)T'` (4.2+) |
| `uname -m` | `$HOSTTYPE` (caveat: reports the Bash build arch, which can differ from the kernel on 32-bit userland over a 64-bit kernel) |
| `sleep 1` | not needed if you keep the previous sample in a state file (see 5.2.2) |
| `a \| b` pipelines | redirection `< file`, `mapfile`, here-strings |
| `head -n N` | `mapfile -n N` |

Notes:
- `$(...)`, `<(...)` and every pipeline stage fork. A `while read` loop reading a file with `< file` does **not** (the loop runs in the current shell). `cmd | while read` runs the loop in a subshell, so variables set inside are lost, which is a common bug.
- `read` is a builtin; `echo`, `printf`, `test`/`[[ ]]`, `mapfile`, `source` too. `sleep`, `cat`, `awk`, `df`, `ps`, `curl` are **not**.
- Measure, do not guess:
  ```bash
  strace -f -c -e trace=execve,clone,clone3,fork,vfork bash agent.sh
  ```
  Track forks per tick as a number you try to reduce. `time` and `EPOCHREALTIME` deltas for wall time.
- Run `shellcheck` on everything.

### 5.2 Static params (`lib/static.sh`)

Reference implementation (no external commands except none; all builtins):

```bash
static_collect() {
    local key val

    read -r HOST   < /proc/sys/kernel/hostname      # not $HOSTNAME: that is a Bash special variable
    read -r KERNEL < /proc/sys/kernel/osrelease
    read -r MACHINE_ID < /etc/machine-id            # stable host identity for the API

    # distro: source directly in this shell (no $(...) subshell)
    local PRETTY_NAME
    . /etc/os-release 2>/dev/null || . /usr/lib/os-release
    DISTRO=${PRETTY_NAME:-unknown}

    # cores + CPU model in one pass over /proc/cpuinfo
    CORES=0; CPU_MODEL=
    while IFS=: read -r key val; do
        case $key in
            processor*)  CORES=$((CORES + 1)) ;;
            "model name"*|Model*|Hardware*)
                [[ -z $CPU_MODEL ]] && CPU_MODEL=${val# } ;;
        esac
    done < /proc/cpuinfo

    # total RAM (kB) from /proc/meminfo
    local _ 
    while read -r key val _; do
        [[ $key == MemTotal: ]] && { RAM_TOTAL_KB=$val; break; }
    done < /proc/meminfo
    printf -v RAM_TOTAL_GB '%d.%02d' $((RAM_TOTAL_KB / 1048576)) $(( (RAM_TOTAL_KB % 1048576) * 100 / 1048576 ))

    ARCH=$HOSTTYPE
}
```

CPU model per architecture (`/proc/cpuinfo` is not uniform):

| Arch | Fields |
|---|---|
| x86 / x86_64 | `model name` |
| ARM / Raspberry Pi | `Model`, `Hardware`, `Processor` |
| ARM64 | often only `CPU implementer` / `CPU part` (no readable name); `lscpu` gives a better string |
| PowerPC | `cpu`, `clock` |
| s390 | `vendor_id` |

**[DECISION]** For ARM64 where no name is present: accept one `lscpu` fork, but only on the static (rare) path, never on the dynamic tick.

Integer division loses precision (7.6 GB → 7). Either report MB, or use the scaled `printf -v` form above.

### 5.3 Dynamic params

#### 5.3.1 RAM (`lib/ram.sh`)

Parse by **key name**, not line number (`NR==3` is MemAvailable on current kernels, but relying on line position is fragile). Use `MemAvailable`, not `MemFree`; MemFree ignores reclaimable cache and overstates usage.

```bash
ram_collect() {
    local key val _ total= avail=
    while read -r key val _; do
        case $key in
            MemTotal:)     total=$val ;;
            MemAvailable:) avail=$val; break ;;   # comes after MemTotal in the file
        esac
    done < /proc/meminfo

    RAM_TOTAL_MB=$(( total / 1024 ))
    RAM_AVAIL_MB=$(( avail / 1024 ))
    RAM_USED_MB=$((  (total - avail) / 1024 ))

    local hundredths=$(( (total - avail) * 10000 / total ))
    printf -v RAM_PCT '%d.%02d' $((hundredths / 100)) $((hundredths % 100))
}
```

Zero forks. Swap (`SwapTotal`/`SwapFree`) is a natural extension: drop the `break` and add two cases.

#### 5.3.2 CPU % (`lib/cpu.sh`)

CPU% cannot come from a single read; it is a **delta** of the cumulative counters in the first line of `/proc/stat`:

`user nice system idle iowait irq softirq steal guest guest_nice`

- **idle** = `idle + iowait`
- **total** = `user + nice + system + idle + iowait + irq + softirq + steal`
- `guest` and `guest_nice` are **already included** in `user` / `nice`, so they must **not** be added again.
- `CPU% = (Δtotal - Δidle) / Δtotal × 100`

Instead of `sleep 1` between two reads inside a single run (blocks the tick, and `sleep` is a fork), store the previous sample in `/run/xhealth/cpu.prev` and diff against it on the next tick. The measurement window is then exactly the tick interval, and the tick returns immediately.

```bash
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
```

Guards: division by zero (`dt == 0`), first run (no baseline), counter reset after reboot (`dt < 0`). Per-core usage is possible by reading the `cpuN` lines the same way; **[DECISION]** whether the dashboard needs it.

#### 5.3.3 Disk (`lib/disk.sh`)

There is no procfs file with filesystem usage; it requires `statvfs`. So **one** `df` fork per tick is the budget. Do not call `df`/`stat -f` per mount point.

```bash
df -PT -x tmpfs -x devtmpfs -x squashfs -x overlay -x efivarfs
```
`-P` gives stable POSIX output. Columns: `Filesystem Type 1K-blocks Used Available Use% Mounted-on`. Parse with `read -r fs type blocks used avail cap mnt` so the last variable captures a mount point containing spaces.

Decisions:
- **Alert per mount point**, not only `/`. A full `/var` or `/home` on its own partition is just as critical.
- **Deduplicate by filesystem device** (`declare -A seen`). Bind mounts, btrfs subvolumes and Docker mounts show the same device many times and create alert noise.
- **LVM is already visible for free**: `df` reports `/dev/mapper/vg-lv` for a mounted LV, so usage per LV needs no LVM tooling. `lvs`/`vgs` are only needed for **unallocated VG free space** and **thin-pool data/metadata %**, and they require root. Treat as an optional module; **[DECISION]** whether to include it in v1.
- `lsblk -J` (partition / LVM topology) is for the dashboard's structure view, collected on the static/heartbeat path, not every tick.
- Caveats: btrfs/ZFS `df` numbers are misleading (shared pools, snapshots); thin-provisioned LVs can show free space that the pool cannot actually back. Exclude or special-case them.
- Also watch **inodes** (`df -i`): a disk can be "full" at 20% usage. **[DRAFT]** add later.

Payload per mount: `{ "mount", "device", "fstype", "total_kb", "used_kb", "pct" }`.

#### 5.3.4 Processes (`lib/procs.sh`)

Top-N by CPU and top-N by RAM, as separate lists. One `ps` call per list (or one call sorted twice is not possible, so two calls; **[DECISION]** or one call and sort in Bash).

```bash
# comm LAST so it can contain spaces; trailing "=" suppresses the header
mapfile -t -n "$XHEALTH_TOP_N" TOP_CPU < <(ps -eo pid=,pcpu=,pmem=,rss=,comm= --sort=-pcpu)
mapfile -t -n "$XHEALTH_TOP_N" TOP_MEM < <(ps -eo pid=,pcpu=,pmem=,rss=,comm= --sort=-rss)
```

Caveats:
- `ps` `%CPU` is **average over the process lifetime**, not current usage. A process that was busy yesterday and idle now still ranks high.
- Accurate current CPU per process needs a delta of `utime + stime` (fields 14 and 15 of `/proc/<pid>/stat`) between ticks. It is doable in pure Bash but costs one file read per PID per tick (hundreds of PIDs), and `/proc/<pid>/stat` parsing is tricky because `comm` is in parentheses and may contain spaces. In Bash that loop is usually **slower** than a single `ps` fork. **[DECISION]** start with `ps`; benchmark the `/proc` approach as a later experiment (good learning exercise).
- `comm` is truncated to 15 chars; use `cmdline` only if a full command is needed (privacy: command lines can contain secrets).

### 5.4 JSON building

No `jq` (a dependency and a fork). Build with `printf`. Process names and mount points are untrusted strings, so escape them:

```bash
json_escape() {   # sets REPLY
    local s=$1
    s=${s//\\/\\\\}; s=${s//\"/\\\"}; s=${s//$'\t'/\\t}; s=${s//$'\n'/\\n}
    REPLY=$s
}
```
Control characters beyond these are rare; strip any remaining ones.

### 5.5 Payload (example)

```json
{
  "schema": 1,
  "host_id": "4f1c…machine-id",
  "ts": 1761000000,
  "agent_version": "0.1.0",
  "static": {
    "hostname": "srv01", "distro": "Ubuntu 24.04 LTS", "kernel": "6.8.0-45-generic",
    "cpu_model": "Intel(R) Xeon(R) …", "cores": 8, "ram_total_mb": 15980, "arch": "x86_64"
  },
  "cpu":  { "pct": 12.34 },
  "ram":  { "total_mb": 15980, "used_mb": 4210, "avail_mb": 11770, "pct": 26.35 },
  "disks": [
    { "mount": "/", "device": "/dev/mapper/vg0-root", "fstype": "ext4", "total_kb": 51474912, "used_kb": 20481234, "pct": 40 }
  ],
  "top_cpu": [ { "pid": 1234, "name": "postgres", "cpu": 8.1, "mem": 2.3, "rss_kb": 380000 } ],
  "top_mem": [ ]
}
```

`static` is present only on boot/heartbeat ticks. `ts` is the agent's timestamp; the API should also record receive time (clock skew on hosts happens).

---

## 6. Alerting

**[DECISION]** Where thresholds are evaluated. **Recommendation: in the API.**

| | Agent evaluates | API evaluates (recommended) |
|---|---|---|
| History / audit | none | full |
| Dedup, hysteresis, cooldown | hard in Bash | easy |
| Threshold change | per host, via CLI | per host, via UI |
| Works if API is down | partially (local only) | no, but agent spools samples and API evaluates on arrival |
| Agent complexity | grows | stays a dumb collector |

Rules the API should implement regardless:
- **Consecutive-sample condition** (e.g. CPU > 85% for 3 samples), otherwise every spike alerts.
- **Hysteresis / recovery** (alert at 85, clear at 80) and **cooldown** to avoid flapping.
- **Host-down alert** (no heartbeat for N intervals), which an agent-side design cannot do at all.
- Notification channels (email, webhook, Telegram, ...) **[DECISION]**.

The thresholds in `xhealth.env` are then either (a) pushed to the API on heartbeat as that host's config, or (b) used only for local `xhealth show` colouring, with the API owning the authoritative values. **[DECISION]**

---

## 7. API (ASP.NET) **[DRAFT, to be detailed]**

- ASP.NET Core Web API (.NET 8 LTS or later), EF Core + Npgsql, migrations.
- Auth: per-host API key (hashed at rest) in an `Authorization` header; later, user login for the dashboard.
- Endpoints (proposal):
  - `POST /api/v1/ingest`: agent payload (accepts batches for spool flush)
  - `GET  /api/v1/hosts`, `GET /api/v1/hosts/{id}`
  - `GET  /api/v1/hosts/{id}/metrics?from&to&resolution`
  - `GET  /api/v1/alerts`, alert rules CRUD
  - `GET  /health`
- Idempotent ingest (host_id + ts unique) so spool replays do not duplicate.
- Live dashboard updates: SignalR or SSE **[DECISION]**.
- Validation + payload size limit; rate limiting per key.

## 8. Database (PostgreSQL) **[DRAFT, to be detailed]**

Rough tables: `hosts`, `host_static`, `samples` (cpu/ram per tick), `disk_samples`, `process_samples`, `alert_rules`, `alerts`.

- Time-series growth: 30 s ticks × many hosts = millions of rows quickly. Plan **retention** (raw 7-30 days) and **downsampling** (1 min / 5 min / 1 h rollups), and index on `(host_id, ts)`.
- Options: native declarative partitioning by time, or the TimescaleDB extension **[DECISION]**.
- Process samples are the biggest table; consider storing top-N only on change or at a lower frequency.

## 9. Frontend **[TO BE DEFINED]**

Placeholder. Candidate views: hosts overview (status, last seen, alert state), host detail (static info, CPU/RAM time-series, disks per mount, top processes), alerts list and rules, settings.

---

## 10. Cross-cutting concerns (gaps in the original plan)

- **Security:** TLS between agent and API (reverse proxy), per-host API keys, env file permissions, agent runs as an unprivileged user, no secrets in process args (visible in `ps`).
- **Reliability:** local spool with a size cap when the API is unreachable; timeout on `curl` (`--max-time`) so a tick can never hang past the interval; `flock` (or systemd's single-instance oneshot behavior) so ticks never overlap.
- **Logging:** write to journald via stdout/stderr, no custom log files to rotate.
- **Upgrades:** `install.sh` re-runnable; schema version in payload so API and agents can differ in version.
- **Testing:** `shellcheck`, `bats` for lib functions (feed fake `/proc` files by making the proc root path a variable, e.g. `PROC=${XHEALTH_PROC:-/proc}`), a fork-count benchmark.
- **Portability:** document supported distros; `/proc` formats are stable, but `/etc/os-release` and ARM `cpuinfo` vary. Containers/LXC: `/proc/meminfo` and `/proc/stat` show **host** values unless lxcfs is used.
- **Time:** use UTC everywhere.

## 11. Open decisions (summary)

1. Alert evaluation location (API recommended).
2. Thresholds: env-only vs synced to API.
3. `lscpu` fallback for ARM64 CPU name.
4. Per-core CPU in v1?
5. LVM free-space / thin-pool module in v1?
6. Processes: `ps` vs `/proc` delta.
7. Live updates: SignalR vs SSE.
8. Partitioning vs TimescaleDB.
9. Notification channels.

---

## Appendix A: Corrections applied to the original notes

**Terminology**
- "one-time / multi-time" → **static / dynamic**.
- "lg" → **VG** (volume group); `/prc/stat` → `/proc/stat`.
- "iostat" → **iowait** (`iostat` is a different tool).
- "Acrhitecture" → Architecture; "rpsvilno", "szstemd" etc. → typos in the draft only.
- "treshold" → **threshold**; "env fajl" → env file.
- "json" as storage: the agent sends JSON to the API (and optionally spools it); the database is PostgreSQL.

**Script issues**
- `agent.sh`: leftover `echo $DISTRO` debug; unquoted variables; `$HOSTNAME`-style names collide with Bash special variables; `source /etc/os-release` inside `$(...)` forks a subshell; integer GB division loses precision.
- `ram.sh`: `NR==1` / `NR==3` line-number parsing is fragile (parse by key); `read ... <<< $(awk ...)` is two process launches; the second `awk` for the percentage is replaceable by scaled integer math; "Available" was labelled as "free" in the awk variable (`-v free=$AVAILABLE`), which is misleading since MemFree ≠ MemAvailable; unquoted variables.
- `cpu.sh`: the header comment says TOTAL excludes idle values, but the code (correctly) includes them, so fix the comment; `guest`/`guest_nice` are correctly excluded (already counted in user/nice); `read ... <<< $(awk ...)` replaced by a direct `read < /proc/stat`; `sleep 1` replaced by a state-file delta; no guard for `DELTA_TOTAL == 0`; final `awk` replaced by integer math.
