# xhealth: Architecture

> Status: **draft v0.2**. Bash layer is specified in detail with all open decisions resolved. API, database and frontend remain in draft status to be detailed next.

---

## 1. Goals

- Lightweight Linux host monitoring: a small Bash agent collects metrics and ships them to an ASP.NET API, which stores them in PostgreSQL and serves a dashboard.
- **Fork-minimal collection.** The agent reads `/proc` and `/sys` directly with Bash builtins. External processes (`awk`, `sed`, `grep`, `cat`, pipes) are avoided wherever a builtin can do the job. Reason: performance, and learning Bash properly.
- Native-feeling CLI: `xhealth` behaves like any installed command (like `htop` or `cmatrix`).

## 2. Terminology

| Term | Meaning |
|---|---|
| **Static params** | Slow-changing host facts: hostname, distro, kernel, CPU model, core count, total RAM, architecture, and host alert thresholds. |
| **Dynamic params** | Values sampled every tick: aggregate CPU %, RAM usage, disk usage per mount, top processes. |
| **Tick** | One run of `agent.sh`, triggered by the systemd timer. |
| **Sample** | The set of dynamic values collected in one tick. |
| **Heartbeat** | A tick that also re-sends static params (and synced `.env` thresholds). |

Static params are sent on agent start/boot, on CLI threshold changes, and then on a slow heartbeat (e.g. every 10–60 min), not on every tick.

## 3. High-level architecture

```
 Host (Linux)                                        Server side (docker compose)
┌──────────────────────────────┐                  ┌───────────────────────────────┐
│ systemd timer (every N sec)  │                  │  ASP.NET API  ──►  PostgreSQL │
│        │                     │   HTTPS + JSON   │     │                         │
│        ▼                     │ ───────────────► │     ├─ alert evaluation       │
│ agent.sh ──► lib/*.sh        │   (API key)      │     │   (env thresholds)      │
│        │                     │                  │     └─ REST + SignalR (WS)    │
│   spool (if API down)        │                  │             │                 │
│                              │                  │             ▼                 │
│ xhealth CLI (control.sh)     │                  │        Frontend dashboard     │
└──────────────────────────────┘                  └───────────────────────────────┘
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
    ├── cpu.sh            # aggregate CPU %
    ├── ram.sh            # RAM total, used, available, %
    ├── disk.sh           # mounted filesystem usage (deduplicated)
    └── procs.sh          # top-N processes by CPU and RAM via ps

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

Separate containers in one `docker-compose.yml`: `api` and `postgres`, with a named volume for Postgres data (one process per container, independent upgrades, simpler backups).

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

Subcommands instead of mixed flags:

| Command | Behavior | Notes |
|---|---|---|
| `xhealth start` | `systemctl enable --now xhealth-agent.timer` | Needs sudo. |
| `xhealth stop` | Stops and disables the timer. | Needs sudo. |
| `xhealth remove` | Stops, removes units, symlink, `/opt/xhealth`. Asks before deleting `/etc/xhealth` and `/var/lib/xhealth`. | Needs sudo. |
| `xhealth config set cpu-alert N` | Validates 1–100, writes `XHEALTH_CPU_ALERT` to `.env`, marks heartbeat dirty so API receives updated threshold. | Needs sudo. |
| `xhealth config set ram-alert N` | Validates 1–100, writes `XHEALTH_RAM_ALERT` to `.env`, marks heartbeat dirty. | Needs sudo. |
| `xhealth config set disk-alert N` | Validates 1–100, writes `XHEALTH_DISK_ALERT` to `.env`, marks heartbeat dirty. | Needs sudo. |
| `xhealth config set top-n N` | Number of top processes in payload (`XHEALTH_TOP_N`). | Needs sudo. |
| `xhealth config set interval SECONDS` | Updates `XHEALTH_INTERVAL`, rewrites systemd timer drop-in + `daemon-reload`. | Needs sudo. |
| `xhealth config check` | Validates `.env` file (URL reachable, numbers in range, key present). | |
| `xhealth show` | Live htop-style terminal view reusing `lib/*.sh` and local `.env` thresholds for colouring. | Works unprivileged. |
| `xhealth status` | Timer state, last tick time, last send result, spool size. | Works unprivileged. |
| `xhealth once` | Run one tick now and print the JSON (debug). | Works unprivileged. |

`xhealth show`: hide cursor, redraw with ANSI escapes, `read -rsn1 -t REFRESH key` as both the refresh timer and keypress listener (no `sleep` fork), exit on `q`, restore terminal with `trap ... EXIT`.

### 4.5 Config: `/etc/xhealth/xhealth.env`

Plain `KEY=value` file, loaded by systemd (`EnvironmentFile=`) and sourced by `control.sh`. Managed via `xhealth config set ...`. Thresholds are stored here, used locally by `xhealth show`, and synced to the API on start/heartbeat so the API evaluates alerts against the host's configured values.

```
XHEALTH_API_URL=[https://example.host/api/v1](https://example.host/api/v1)
XHEALTH_API_KEY=...
XHEALTH_INTERVAL=30
XHEALTH_HEARTBEAT=1800
XHEALTH_TOP_N=5
XHEALTH_CPU_ALERT=85
XHEALTH_RAM_ALERT=90
XHEALTH_DISK_ALERT=90
```

Keep permissions strictly `root:xhealth 0640`.

### 4.6 agent.sh flow

```
load config
if heartbeat due or first run or config changed:  collect static (+ thresholds)
collect dynamic: cpu, ram, disk, procs
build JSON (printf, no jq)
POST to API (one curl)
  on failure → append to spool (/var/lib/xhealth/spool, capped)
  on success → flush spool oldest-first
exit
```

`curl` is the one unavoidable network fork per tick.

---

## 5. Metric collection

### 5.1 Fork-minimal rules

| Instead of | Use |
|---|---|
| `X=$(cat file)` | `read -r X < file` |
| `read a b <<< $(awk ...)` | `read -r _ a b ... < /proc/...` |
| `awk`/`bc` for percentages | integer math `$(( ))` with scaling (hundredths of a percent) |
| `X=$(printf ...)` | `printf -v X ...` |
| `grep -c ^processor` | `while read` + `case` loop |
| `date +%s` | `$EPOCHSECONDS` / `$EPOCHREALTIME` (Bash 5) or `printf '%(%s)T'` (4.2+) |
| `uname -m` | `$HOSTTYPE` |
| `sleep 1` | previous sample in `/run/xhealth/cpu.prev` (see 5.3.2) |
| `a \| b` pipelines | redirection `< file`, process substitution `< <(...)`, `mapfile`, here-strings |
| `head -n N` | `mapfile -n N` |

Verification & linting:
```bash
strace -f -c -e trace=execve,clone,clone3,fork,vfork bash agent.sh
shellcheck agent.sh control.sh lib/*.sh
```

### 5.2 Static params (`lib/static.sh`)

```bash
static_collect() {
    local key val

    read -r HOST   < /proc/sys/kernel/hostname
    read -r KERNEL < /proc/sys/kernel/osrelease
    read -r MACHINE_ID < /etc/machine-id

    local PRETTY_NAME
    . /etc/os-release 2>/dev/null || . /usr/lib/os-release
    DISTRO=${PRETTY_NAME:-unknown}

    CORES=0; CPU_MODEL=
    while IFS=: read -r key val; do
        case $key in
            processor*)  CORES=$((CORES + 1)) ;;
            "model name"*|Model*|Hardware*)
                [[ -z $CPU_MODEL ]] && CPU_MODEL=${val# } ;;
        esac
    done < /proc/cpuinfo

    # ARM64 fallback: accept one lscpu fork on the rare static path if /proc/cpuinfo lacks a model name
    if [[ -z $CPU_MODEL ]] && command -v lscpu >/dev/null 2>&1; then
        while IFS=: read -r key val; do
            if [[ $key == "Model name" ]]; then
                CPU_MODEL=${val#"${val%%[![:space:]]*}"}
                break
            fi
        done < <(LC_ALL=C lscpu)
    fi

    local _
    while read -r key val _; do
        [[ $key == MemTotal: ]] && { RAM_TOTAL_KB=$val; break; }
    done < /proc/meminfo
    printf -v RAM_TOTAL_GB '%d.%02d' $((RAM_TOTAL_KB / 1048576)) $(( (RAM_TOTAL_KB % 1048576) * 100 / 1048576 ))

    ARCH=$HOSTTYPE
}
```

### 5.3 Dynamic params

#### 5.3.1 RAM (`lib/ram.sh`)

Parse by key name using `MemAvailable` (not `MemFree`). Zero forks.

```bash
ram_collect() {
    local key val _ total= avail=
    while read -r key val _; do
        case $key in
            MemTotal:)     total=$val ;;
            MemAvailable:) avail=$val; break ;;
        esac
    done < /proc/meminfo

    RAM_TOTAL_MB=$(( total / 1024 ))
    RAM_AVAIL_MB=$(( avail / 1024 ))
    RAM_USED_MB=$((  (total - avail) / 1024 ))

    local hundredths=$(( (total - avail) * 10000 / total ))
    printf -v RAM_PCT '%d.%02d' $((hundredths / 100)) $((hundredths % 100))
}
```

#### 5.3.2 CPU % (`lib/cpu.sh`)

**Scope (v1):** Aggregate system-wide CPU% only (first `cpu` line of `/proc/stat`). Per-core (`cpuN`) metrics are deferred to a future version.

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

#### 5.3.3 Disk (`lib/disk.sh`)

- **Budget:** One `df -PT` fork per tick (`LC_ALL=C df -PT -x tmpfs -x devtmpfs -x squashfs -x overlay -x efivarfs`).
- **Deduplication:** Deduplicate by filesystem device (`declare -A seen`) so bind mounts, btrfs subvolumes, and Docker mounts do not produce duplicate entries or alert noise.
- **LVM:** Mounted logical volumes (`/dev/mapper/vg-lv`) are already reported by `df` without root privileges. Dedicated `lvs`/`vgs` polling (for unallocated VG space or thin-pool metadata) is excluded from v1 to keep the agent unprivileged and fork-minimal.
- **Payload per mount:** `{ "mount", "device", "fstype", "total_kb", "used_kb", "pct" }`.

#### 5.3.4 Processes (`lib/procs.sh`)

- **Approach (v1):** Extract top-N processes via `ps` (two targeted calls with `--sort=-pcpu` and `--sort=-rss`, bounded with `mapfile -t -n "$XHEALTH_TOP_N"`).
- `comm` is placed last so process names containing spaces are preserved intact; `LC_ALL=C` ensures dot-formatted decimal floats regardless of host locale.
- Pure-Bash `/proc/<pid>/stat` delta tracking is deferred as a future experiment.

### 5.4 JSON building

No `jq`. Build with `printf` and escape untrusted strings (mount points, device names, process names):

```bash
json_escape() {   # sets REPLY
    local s=$1
    s=${s//\\/\\\\}; s=${s//\"/\\\"}; s=${s//$'\t'/\\t}; s=${s//$'\n'/\\n}; s=${s//$'\r'/\\r}
    REPLY=$s
}
```

### 5.5 Payload (example)

```json
{
  "schema": 1,
  "host_id": "4f1c…machine-id",
  "ts": 1761000000,
  "agent_version": "0.1.0",
  "static": {
    "hostname": "srv01",
    "distro": "Ubuntu 24.04 LTS",
    "kernel": "6.8.0-45-generic",
    "cpu_model": "Intel(R) Xeon(R) …",
    "cores": 8,
    "ram_total_mb": 15980,
    "arch": "x86_64",
    "thresholds": { "cpu": 85, "ram": 90, "disk": 90 }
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

`static` (including `thresholds` synced from `/etc/xhealth/xhealth.env`) is present on boot/heartbeat ticks and whenever `xhealth config set` updates a threshold.

---

## 6. Alerting (API-side)

Alert evaluation runs **exclusively in the ASP.NET API**, keeping the Bash agent a stateless, fork-minimal collector:

- **Threshold source:** Configured per host in `/etc/xhealth/xhealth.env` via `xhealth config set <cpu|ram|disk>-alert N` and synced to the API on start/heartbeat (with optional UI override in the API later).
- **Evaluation rules:**
  - **Consecutive-sample condition** (e.g. CPU > threshold for 3 consecutive samples) to ignore transient spikes.
  - **Hysteresis & cooldown** (e.g. trigger at 85%, resolve at 80%) to prevent alert flapping.
  - **Host-down detection** when no sample/heartbeat arrives within `N * interval`.
  - **Per-mount disk evaluation** against `disk-alert` threshold.
- **Delivery channels:** Real-time browser push via **SignalR (WebSockets)** to connected dashboard clients, plus outbound **Webhook** (and optional Email/Telegram) notifications configured on the API.

---

## 7. API (ASP.NET) **[DRAFT, to be detailed]**

- ASP.NET Core Web API (.NET 8 LTS or later), EF Core + Npgsql, migrations.
- Auth: per-host API key (hashed at rest) in `Authorization` header; user auth for dashboard.
- Core responsibilities:
  - Ingest samples (`POST /api/v1/ingest`, idempotent on `(host_id, ts)` for spool replays).
  - Persist host thresholds synced from agent heartbeats and evaluate alert state on each ingest + background host-down monitor.
  - Push live samples and alert events to the frontend via **SignalR** (`/hubs/metrics`).
  - Dispatch external alert notifications (Webhook / Email).
- Proposed REST endpoints:
  - `POST /api/v1/ingest`
  - `GET  /api/v1/hosts`, `GET /api/v1/hosts/{id}`
  - `GET  /api/v1/hosts/{id}/metrics?from&to&resolution`
  - `GET  /api/v1/alerts`, alert rules & webhook settings CRUD
  - `GET  /health`

## 8. Database (PostgreSQL) **[DRAFT, to be detailed]**

- Runs on standard `postgres:16` (see 4.3).
- Tables: `hosts`, `host_static` (includes synced thresholds), `samples` (aggregate CPU/RAM per tick), `disk_samples`, `process_samples`, `alert_rules`, `alerts`.
- **Scaling & retention:** Use **native PostgreSQL declarative time-partitioning** (daily/weekly range partitions on `ts`) with composite indexes on `(host_id, ts)`. Retention policy drops expired raw partitions (e.g. after 7–30 days) and keeps downsampled rollups (`1m` / `5m` / `1h`).

## 9. Frontend **[TO BE DEFINED]**

Placeholder. Candidate views:
- Hosts overview (online/offline status, last seen, active alerts, live updates via SignalR).
- Host detail (static specs, aggregate CPU & RAM time-series charts, per-mount disk bars, top CPU/RAM process tables).
- Alerts history & webhook notification settings.

---

## 10. Cross-cutting concerns

- **Security:** TLS between agent and API (reverse proxy), per-host API keys, `/etc/xhealth/xhealth.env` mode `0640` (`root:xhealth`), unprivileged `xhealth` service user, no secrets in CLI args.
- **Reliability:** Local disk spool with size cap when API is unreachable; `--max-time` on `curl` so a tick never hangs past its interval; systemd single-instance `oneshot` preventing overlapping runs.
- **Logging:** journald via stdout/stderr (no custom log rotation needed).
- **Testing:** `shellcheck` on all scripts, `bats` unit tests with mock `/proc` paths (`PROC=${XHEALTH_PROC:-/proc}`), and `strace` fork-count checks.
- **Time:** UTC everywhere.