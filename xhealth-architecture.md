# xhealth: Architecture

> Status: **draft v0.3**. Bash layer is specified and implemented (only `install.sh` remains). Alerting, API (Clean Architecture) and database (including partitioning) are now specified in detail. The frontend is still a placeholder. Open decisions are collected in section 11.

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
│ systemd timer (every N sec)  │                  │ ASP.NET API (Dapper)          │
│        │                     │   HTTPS + JSON   │  ├─ ingest + alert eval.      │
│        ▼                     │ ───────────────► │  ├─ outbox → webhooks         │
│ agent.sh ──► lib/*.sh        │   (API key)      │  └─ REST + SignalR (WS)       │
│        │                     │                  │       │          │            │
│   spool (if API down)        │                  │       ▼          ▼            │
│                              │                  │ PostgreSQL    Frontend        │
│ xhealth CLI (control.sh)     │                  │ (partitioned) dashboard       │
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
    secrets: [pg_password]
    volumes:
      - pgdata:/var/lib/postgresql/data
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U xhealth"]
  api:
    image: xhealth-api:latest
    restart: unless-stopped
    depends_on:
      postgres: { condition: service_healthy }
    environment:
      ConnectionStrings__Postgres: "Host=postgres;Database=xhealth;Username=xhealth"
      Postgres__PasswordFile: /run/secrets/pg_password
      Retention__SamplesDays: "30"
      Retention__ProcessSnapshotsDays: "7"
    secrets: [pg_password]
    ports: ["8080:8080"]          # put a TLS reverse proxy in front
secrets:
  pg_password:
    file: ./secrets/pg_password
volumes:
  pgdata:
```

The API applies its own migrations at startup (DbUp, section 8.6) and maintains partitions (8.3), so the stock `postgres:16` image is enough: no extensions, no init scripts. The API reads the password from `Postgres__PasswordFile` and sets it on the connection string in code (`NpgsqlConnectionStringBuilder`), so it never appears in an environment variable. `GET /health` is meant for the reverse proxy and external monitoring (the runtime image has no `curl`/`wget` for a container healthcheck).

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

**Request body shape.** `agent.sh` currently posts a single object, or a JSON **array** when the spool holds unsent samples. The API accepts both. `host_id` is treated as an opaque string by the API (see 8.1). Proposed agent follow-ups are listed in section 11.

---

## 6. Alerting (API-side)

Alert evaluation runs **exclusively in the ASP.NET API**, keeping the Bash agent a stateless, fork-minimal collector.

- **Threshold source:** configured per host in `/etc/xhealth/xhealth.env` via `xhealth config set <cpu|ram|disk>-alert N` and synced to the API in the `static` block (boot, heartbeat, and after every threshold change). An operator override in the API/UI is possible later and always wins (see 6.1).
- **Evaluation rules:**
  - **Consecutive-sample condition** (e.g. CPU at or above the threshold for 3 consecutive samples) to ignore transient spikes.
  - **Hysteresis & cooldown** (e.g. trigger at 85%, resolve below 80%) to prevent alert flapping.
  - **Host-down detection** when nothing has been received from a host for longer than a configured silence window.
  - **Per-mount disk evaluation** against the `disk` threshold.
- **Delivery channels:** real-time browser push via **SignalR (WebSockets)** to connected dashboard clients, plus outbound **webhook** notifications (email / Telegram later), delivered through a database-backed outbox (see 6.4).

### 6.1 Rule resolution

Rules live in `alert_rules`: one **global** row per metric (`host_id IS NULL`, seeded by migration `0001`) and optional **per-host** rows.

```
rule fields   (consecutive_samples, hysteresis, cooldown_seconds, enabled)  =  hostRule ?? globalRule
threshold     =  hostRule.threshold ?? globalRule.threshold ?? agentReported ?? builtInDefault
```

- `agentReported` is `host_static.agent_{cpu,ram,disk}_alert` (what the agent's env file says).
- Seeded global rows have `threshold = NULL`, so by default **the agent's value wins**. Setting a threshold on a rule is an explicit operator override, and the next heartbeat does not overwrite it. This is why agent-reported values are stored in their own columns instead of in the rule.
- Built-in defaults (used only if the agent never reported): CPU 85, RAM 90, disk 90.
- For `host_down` the `threshold` column means **seconds of silence** (global default 120 s, i.e. 4 missed ticks at 30 s).

### 6.2 State machine

State is kept per `(host_id, metric, subject)` in `alert_state`; `subject` is the mount point for `disk` and `''` for everything else. The logic is a pure function in the Domain layer (`AlertEvaluator`), evaluated for each **newly inserted** sample in timestamp order:

```
value is NULL (e.g. first CPU tick)        -> skip, no state change
sample.ts <= state.last_ts                 -> skip (already evaluated / out of order)

state = ok:
    value >= threshold   -> breach_count += 1,  otherwise breach_count = 0
    breach_count >= consecutive_samples
                         -> OPEN: state = firing, breach_count = 0, create alert row
state = firing:
    peak_value = max(peak_value, value)
    value < threshold - hysteresis
                         -> RESOLVE: state = ok, close alert row
```

Worked example (threshold 85, consecutive 3, hysteresis 5, so clear level is 80):

| Sample | 80 | 86 | 87 | 88 | 84 | 82 | 79 |
|---|---|---|---|---|---|---|---|
| breach_count | 0 | 1 | 2 | 3 -> **OPEN** | (firing) | (firing) | **RESOLVE** |

84 and 82 do not resolve the alert because they are still at or above 80. That is the hysteresis doing its job.

### 6.3 Host-down

- `HostDownWorker` runs every 15 s and calls `CheckHostsDownHandler`: for every enabled host with a `host_status` row whose `last_seen_at` is older than its `host_down` threshold and with no firing `host_down` state, it opens an alert. It uses the **server clock** (`last_seen_at`), not the agent's timestamps.
- Recovery happens during ingest: the first accepted request from a host with a firing `host_down` state resolves it.
- Hosts that have never reported (no `host_status` row) and disabled hosts are never alerted on.
- A host that is down is also shown as offline in the overview (derived from the firing `host_down` state, not stored as a flag).

### 6.4 Notifications

- **Backfill:** a transition caused by a sample older than the backfill window (default 10 min, e.g. a replayed spool) still updates state and history, but its notification is stored as `suppressed`. Nobody needs a page for something that started eight hours ago and ended already.
- **Cooldown:** an opening notification is `suppressed` if the same `(host, metric, subject)` was notified less than `cooldown_seconds` ago (stops flap-open-flap spam).
- **Resolve notifications** are sent only if the opening notification was sent (or is still pending); a resolve for a suppressed opening is also suppressed.
- **Outbox:** transitions write `open_notify` / `resolve_notify = 'pending'` on the `alerts` row **inside the ingest transaction**. `NotificationWorker` claims pending rows (`FOR UPDATE SKIP LOCKED`), calls the channels, and stamps `sent` or retries (max 5 attempts, then `failed`). Ingest latency therefore never depends on a webhook being slow, and nothing is lost on restart.
- **SignalR** pushes (`alertOpened`, `alertResolved`) are sent right after commit, in memory, and are not part of the outbox (a missed push is repaired by the next page load).
- **Disappearing mounts:** if a mount stops appearing in payloads, its `alert_state` is closed and removed after 7 days without samples (housekeeping step of `MaintainPartitionsHandler`).

---

## 7. API (ASP.NET Core, Clean Architecture)

### 7.1 Stack and principles

- **.NET 10 (LTS)**, ASP.NET Core **Minimal APIs**. (The earlier ".NET 8 LTS" target is outdated: .NET 8 left support on 10 Nov 2026; .NET 10 is supported until Nov 2028.)
- **Data access: Dapper + Npgsql only. No EF Core.** SQL is written by hand, schema changes are plain SQL scripts run by **DbUp** (see 8.6).
- **No MediatR, no AutoMapper, no generic repository.** Use cases are plain handler classes that endpoints call directly; ports are small interfaces shaped by what the use cases need, not by tables.
- **Synchronous ingest in v1.** The request is validated, persisted, evaluated and answered in one go. An async, `Channel<T>`-based ingest is **v2** (see 7.9); the code is structured so that it is a change of wiring, not of logic.
- **Time:** inject `TimeProvider` (built into .NET) instead of calling `DateTime.UtcNow`, so the evaluator and handlers are testable. UTC everywhere, `DateTimeOffset` in code, `timestamptz` in the database.

### 7.2 Solution layout and the dependency rule

```
src/
  Xhealth.Domain/            no project references, BCL only
  Xhealth.Application/       -> Domain
  Xhealth.Infrastructure/    -> Application, Domain
  Xhealth.Api/               -> Application, Infrastructure   (Infrastructure only in Program.cs, for DI)
tests/
  Xhealth.Domain.Tests/
  Xhealth.Application.Tests/
  Xhealth.Infrastructure.Tests/   (Testcontainers PostgreSQL)
  Xhealth.Api.Tests/              (WebApplicationFactory + Testcontainers)
```

```
            ┌────────────────────────────┐
            │         Xhealth.Api        │  HTTP, SignalR, auth, workers, composition root
            └──────┬──────────────┬──────┘
                   │ calls        │ wires up (Program.cs only)
                   ▼              ▼
        ┌────────────────┐   ┌──────────────────────┐
        │  Application   │◄──│    Infrastructure    │  implements Application's ports
        │ use cases+ports│   │ Dapper, Npgsql, DbUp │
        └───────┬────────┘   └──────────┬───────────┘
                ▼                       │
        ┌────────────────┐              │
        │     Domain     │◄─────────────┘
        └────────────────┘
        dependencies point inward only
```

Rule of thumb: **source-code dependencies point inward; the flow of a request goes outward and back.** Domain knows nothing. Application defines *what it needs* (interfaces); Infrastructure provides it. Api is the only project that knows about HTTP.

### 7.3 What lives in each project

#### Xhealth.Domain (pure logic, zero IO)

```
Hosts/       Host, HostStatic
Metrics/     Sample, DiskSample, ProcessSnapshot, ProcessInfo
Alerting/    MetricKind, AlertRule, EffectiveRule, AlertState, Alert,
             AlertTransition (Opened | Resolved),
             ThresholdResolver      (hostRule ?? globalRule ?? agent ?? default, see 6.1)
             AlertEvaluator         (the state machine in 6.2)
```

- Immutable `record`s. No attributes from any framework, no `async`, no `DateTime.UtcNow`.
- `AlertEvaluator.Evaluate(state, value, ts, rule)` returns `(newState, transition?)`. It is the heart of the business logic and is unit-tested with table-driven cases (the example in 6.2 is the first test).

#### Xhealth.Application (use cases and ports)

```
Abstractions/   ports (interfaces), see table below
Ingest/         IngestSamplesCommand, IngestSamplesHandler, IngestResult, IngestRules (invariants)
Monitoring/     CheckHostsDownHandler
Notifications/  DispatchPendingNotificationsHandler
Hosts/          ProvisionHostHandler (creates host + API key), GetHostsOverviewQuery, GetHostDetailQuery
Metrics/        GetMetricsQuery (range + bucket -> series)
Alerts/         GetAlertsQuery, alert rule and channel management handlers
Maintenance/    MaintainPartitionsHandler, (v1.1) RollupHandler
Options/        IngestOptions, RetentionOptions, AlertingOptions
```

- Each use case is one class with one public method (`HandleAsync`). Commands and queries are plain records.
- Orchestrates Domain objects and ports; contains **no SQL and no HTTP types**.
- Allowed external dependencies: Domain, `Microsoft.Extensions.Logging.Abstractions`, `Microsoft.Extensions.Options`, BCL.

Ports (all defined in `Application/Abstractions`):

| Port | Implemented in | Purpose |
|---|---|---|
| `IHostRepository` | Infrastructure | find host by key prefix, bind `agent_id`, upsert `host_static`, list hosts |
| `ISampleStore` | Infrastructure | batch-insert samples / disks / process snapshots, returns the timestamps that were actually new |
| `IHostStatusStore` | Infrastructure | monotonic upsert of `host_status`, overview reads, stale-host query |
| `IAlertRuleStore` | Infrastructure | load rules (host + global) |
| `IAlertStateStore` | Infrastructure | load/save `alert_state` for a host, open/close `alerts` rows |
| `IMetricsReader` | Infrastructure | bucketed time-series queries (`date_bin`) |
| `INotificationOutbox` | Infrastructure | claim pending alert notifications, mark sent / failed |
| `INotificationChannel` | Infrastructure | one implementation per kind (`webhook`, later `email`, `telegram`) |
| `IRealtimePublisher` | **Api** | push samples and alert events to SignalR clients |
| `IUnitOfWork` | Infrastructure | begin / commit a transaction shared by the repositories of one scope |
| `IPartitionMaintainer` | Infrastructure | call `ensure_partitions` / `drop_old_partitions`, report default-partition rows |
| `IApiKeyHasher` | Infrastructure | create and verify API keys (SHA-256, constant-time compare) |
| `TimeProvider` | BCL | clock |

#### Xhealth.Infrastructure (everything that touches the outside world)

```
Persistence/
  DatabaseExtensions.cs      NpgsqlDataSource (singleton), Dapper type-map setup
  DbSession.cs / UnitOfWork  scoped connection + transaction shared by the repositories
  Repositories/              HostRepository, SampleStore, HostStatusStore, AlertRuleStore,
                             AlertStateStore, MetricsReader, NotificationOutbox, PartitionMaintainer
                             (SQL as const strings next to the code that uses it)
  Migrations/                0001_init.sql, 0002_timeseries.sql, 0003_partition_functions.sql, ... (embedded resources, DbUp)
  Migrator.cs                runs DbUp under a Postgres advisory lock
Notifications/               WebhookChannel (HttpClient + resilience pipeline), later EmailChannel, TelegramChannel
Security/                    ApiKeyHasher, SecretProtector (ASP.NET Data Protection, for channel secrets)
DependencyInjection.cs       AddInfrastructure(...)
```

- Dapper row types (e.g. `SampleRow` with jsonb as `string`) are `internal` to this project and mapped to Domain types at the repository boundary.
- Owns every NuGet package that talks to something: Npgsql, Dapper, dbup-postgresql, `Microsoft.Extensions.Http.Resilience`.

#### Xhealth.Api (delivery mechanism and composition root)

```
Program.cs                   DI composition, middleware pipeline, endpoint mapping
Endpoints/                   IngestEndpoints, HostsEndpoints, MetricsEndpoints, AlertsEndpoints,
                             ChannelsEndpoints, HealthEndpoints   (one static MapXxx per file)
Contracts/                   request/response DTOs (the wire format), mappers DTO <-> Application records
Auth/                        ApiKeyAuthenticationHandler (agents), dashboard auth (see 11), policies
Realtime/                    MetricsHub, SignalRRealtimePublisher : IRealtimePublisher
Workers/                     HostDownWorker, NotificationWorker, PartitionMaintenanceWorker
Middleware/                  ProblemDetails exception handler, request size limits, rate limiting
```

- Endpoints are thin: authenticate, bind, structurally validate, map to a command, call a handler, map the result to HTTP.
- Workers are hosting concerns: a `BackgroundService` with a `PeriodicTimer` that creates a DI scope and calls an Application handler. **The logic is in the handler, the loop is in the worker.**
- `SignalRRealtimePublisher` lives here (not in Infrastructure) because it needs `IHubContext<MetricsHub>`.

### 7.4 What goes where

| Concern | Layer | Notes |
|---|---|---|
| "Is 91% over the threshold? Is the alert open, resolved or still counting?" | **Domain** | `AlertEvaluator`, pure and unit-tested |
| Which threshold applies to this host and metric | **Domain** | `ThresholdResolver` |
| Order of steps in an ingest, transaction boundary, what happens after commit | **Application** | `IngestSamplesHandler` |
| Business invariants (pct 0-100, `ts` not older than retention or more than 5 min in the future, max samples per request) | **Application** | `IngestRules`; violations are *rejected samples*, not exceptions |
| JSON shape, object-or-array body, required fields, enum parsing | **Api** | structural validation of the wire format |
| HTTP status mapping, ProblemDetails, content negotiation | **Api** | |
| Reading the `Authorization` header, hashing and comparing the key | **Api** (handler) + **Infrastructure** (`IApiKeyHasher`) | header parsing is HTTP, hashing is crypto |
| SQL, `unnest`, `ON CONFLICT`, `date_bin`, jsonb casts | **Infrastructure** | only place SQL exists |
| Partition creation/drop SQL | **Infrastructure** (calls the DB functions) | *when* to run it is Application (`MaintainPartitionsHandler`) |
| Retention periods, backfill window, limits | **Application/Options**, values from config | bound in Api, read by handlers |
| Webhook HTTP call, retries, signing | **Infrastructure** | which alerts to send is Application |
| SignalR hub, group names (`host:{id}`, `overview`), event names | **Api** | port lives in Application |
| `BackgroundService` loops and timers | **Api** | logic in the handler it calls |
| Connection strings, secrets, environment variables | **Api** (configuration), consumed in Infrastructure | |
| DB migrations | **Infrastructure** | triggered from `Program.cs` at startup |

### 7.5 Ingest flow (v1, synchronous)

`POST /api/v1/ingest`, one request per agent tick, or per spool flush.

1. **[Api] Authenticate.** `ApiKeyAuthenticationHandler` parses `Authorization: Bearer xh_<prefix>_<secret>`, loads the host by prefix, compares `SHA-256(secret)` in constant time (`CryptographicOperations.FixedTimeEquals`). Fail -> `401`.
2. **[Api] Bind and validate structure.** Body limit 2 MB. The body may be **one object or an array** of samples; both are accepted. Unparseable JSON or missing required fields -> `400`.
3. **[Api -> Application]** Map DTOs to `IngestSamplesCommand(hostId, agentId, samples[])` and call `IngestSamplesHandler.HandleAsync`.
4. **[Application] Pre-checks.** Host enabled (else `403`). `payload.host_id` is bound to `hosts.agent_id` on first use and must match afterwards (else `403`). Apply `IngestRules` per sample; invalid samples are dropped and counted as `rejected`. Sort the rest by `ts` ascending.
5. **[Application + Infrastructure] One transaction**, started with `pg_advisory_xact_lock(hashtext(host_id))` so two overlapping requests from the same host cannot interleave their alert state updates:
   1. upsert `host_static` (if the batch carries a `static` block; store agent-reported thresholds);
   2. insert samples, disk samples, process snapshots with `ON CONFLICT DO NOTHING ... RETURNING ts`; the returned timestamps are the **new** samples;
   3. monotonic upsert of `host_status` from the newest sample;
   4. load rules and the host's `alert_state`; for each new sample in `ts` order run `AlertEvaluator` per metric (and per mount for disk); also resolve a firing `host_down`;
   5. persist state changes, open/close `alerts` rows with outbox flags (6.4);
   6. commit. Any exception rolls back everything and the response is `500`; the agent keeps the sample in its spool.
6. **[Application] After commit:** publish the newest sample and any transitions through `IRealtimePublisher`. Webhook delivery is **not** done here; the `NotificationWorker` drains the outbox.
7. **[Api]** Respond `200 {"accepted": n, "duplicates": n, "rejected": n}`.

Design notes:

- **Poison-pill avoidance.** `agent.sh` keeps a payload in the spool until it gets a 2xx. If one bad sample made the whole batch fail with `4xx`, the spool would be stuck forever. So invalid *samples* are rejected and reported in a `200`, and only structurally broken requests get `400`. (Agent follow-up: on `400`/`413`/`422` drop the payload instead of spooling it.)
- **Idempotency** comes from the primary keys `(host_id, ts[, mount])`. Replaying a spool is always safe.
- **Evaluation only for new samples** means a replayed batch cannot double-count `breach_count`.
- **Ordering.** Samples older than `alert_state.last_ts` are stored but skipped by the evaluator.

### 7.6 Endpoints and contract

| Method and path | Auth | Purpose |
|---|---|---|
| `POST /api/v1/ingest` | host API key | ingest, see below |
| `GET /api/v1/hosts` | dashboard | overview: one row per host from `host_status` + firing alerts |
| `GET /api/v1/hosts/{id}` | dashboard | static info, latest status, effective thresholds |
| `GET /api/v1/hosts/{id}/metrics?from&to&bucket` | dashboard | bucketed CPU/RAM series (avg + max), per-mount disk series |
| `GET /api/v1/hosts/{id}/processes?at=` | dashboard | process snapshot nearest to `at` (default: latest) |
| `POST /api/v1/hosts` | dashboard (admin) | provision a host; returns the API key **once** |
| `GET /api/v1/alerts?host&state&from&to` | dashboard | alert history |
| `GET/PUT /api/v1/alert-rules`, `GET/POST/PUT/DELETE /api/v1/channels` | dashboard (admin) | rules, webhook/email/Telegram channels |
| `GET /health` | anonymous | `200` if the API is up and the database answers, else `503` |
| `WS /hubs/metrics` | dashboard | SignalR |

Ingest responses:

| Status | Meaning | Agent behaviour |
|---|---|---|
| `200` | processed (some samples may be duplicates or rejected) | clear spool |
| `400` / `413` / `422` | request is structurally invalid or too large | drop payload (follow-up) |
| `401` / `403` | bad key, disabled host, or `host_id` mismatch | spool, log error |
| `429` | rate limit (per host, default 20 requests/min) | spool, retry later |
| `5xx` | server or database problem | spool, retry later |

API keys: `xh_<8 char prefix>_<43 char base64url secret>`. The database stores the prefix (lookup) and `SHA-256(secret)`. The key is shown once at provisioning; the host admin pastes it with `xhealth config set api-key ...`. A fast hash is fine here because the secret is 256 bits of randomness, not a password.

### 7.7 Real-time (SignalR)

- Hub `/hubs/metrics`. Clients join `overview` (all hosts) or `host:{id}` (detail page).
- Server -> client events: `sample` (latest values for a host), `alertOpened`, `alertResolved`, `hostOffline`, `hostOnline`.
- The hub is push-only in v1 (no client-to-server methods besides join/leave group).
- Browsers cannot set headers on WebSockets, so the hub authenticates via the dashboard cookie (same origin) or an `access_token` query parameter.
- A single API instance is assumed in v1. More than one would need a SignalR backplane (this is the legitimate point where Redis would enter).

### 7.8 Background workers

| Worker | Period | Calls | Notes |
|---|---|---|---|
| `HostDownWorker` | 15 s | `CheckHostsDownHandler` | 6.3 |
| `NotificationWorker` | 5 s | `DispatchPendingNotificationsHandler` | drains the outbox, 6.4 |
| `PartitionMaintenanceWorker` | at startup, then every 6 h | `MaintainPartitionsHandler` | 8.3 |
| `RollupWorker` (v1.1) | hourly | `RollupHandler` | 8.7 |

Every worker iteration takes a `pg_try_advisory_lock` for its own key, so running two API instances never doubles the work.

### 7.9 v2: async ingest with `Channel<T>`

The seam is already there: `IngestSamplesHandler` does not know it was called from an HTTP request.

- Add `IIngestQueue` (Application port) with a bounded `Channel<IngestSamplesCommand>` implementation in Infrastructure.
- The endpoint keeps authentication and structural validation, then **enqueues** and returns `202`. An `IngestWorker` reads the channel and calls the unchanged handler, optionally batching several commands per transaction.
- When the channel is full, the endpoint returns `503` with `Retry-After`; the agent already treats non-2xx as "spool and retry".
- Trade-off to document in the code: an in-memory channel loses queued, already-acknowledged data on a crash. Mitigations: small bound, quick drain, or persist before acknowledging.
- The agent only checks for 2xx, so `200 -> 202` needs no agent change.

### 7.10 Testing strategy

| Level | What | How |
|---|---|---|
| Domain | `AlertEvaluator`, `ThresholdResolver` | xUnit, table-driven, no mocks |
| Application | handlers (ingest, host-down, outbox) | fakes for the ports, fixed `FakeTimeProvider` |
| Infrastructure | repositories, partition functions, migrations, outbox claim | Testcontainers PostgreSQL 16, real SQL |
| Api | endpoints, auth, status codes | `WebApplicationFactory` + Testcontainers |
| Contract | agent -> API | feed real `xhealth once` output (committed as a fixture) through the ingest endpoint |

### 7.11 Configuration

`appsettings.json` + environment variables (`Section__Key`), supplied by docker compose:

```
ConnectionStrings__Postgres
Ingest:      MaxBodyBytes=2097152, MaxSamplesPerRequest=1500, FutureToleranceSeconds=300, BackfillWindowMinutes=10
Retention:   SamplesDays=30, DiskSamplesDays=30, ProcessSnapshotsDays=7, PartitionsAheadDays=7
Alerting:    HostDownDefaultSeconds=120, NotificationMaxAttempts=5
RateLimit:   IngestPerMinutePerHost=20
```

---

## 8. Database (PostgreSQL 16)

Full DDL is in **Appendix A** (also shipped as the three migration files `0001`-`0003`). It was run against PostgreSQL 16 and the behaviours described below (idempotent replay, monotonic status upsert, partition pruning, default-partition pitfall, retention drop) were exercised there.

### 8.1 Three kinds of data

| Table | Kind | Partitioned | Written by | Read by | Retention |
|---|---|---|---|---|---|
| `hosts` | inventory | no | provisioning, first ingest (`agent_id`) | auth, everything | forever |
| `host_static` | inventory | no | ingest (`static` block) | host detail, rule resolution | forever |
| `host_status` | current state | no | ingest (monotonic upsert) | overview, host-down check | forever (1 row/host) |
| `alert_rules` | config | no | admin | evaluator | forever |
| `notification_channels` | config | no | admin | notification worker | forever |
| `alert_state` | current state | no | evaluator | evaluator | forever |
| `alerts` | history + outbox | no | evaluator, notification worker | alerts page, worker | 1 year (v1.1 job) |
| `samples` | time-series | **daily** | ingest | charts, evaluator | 30 days |
| `disk_samples` | time-series | **daily** | ingest | disk charts | 30 days |
| `process_snapshots` | time-series | **daily** | ingest | "what was running at 03:00" | 7 days |
| `samples_rollup` (v1.1) | time-series | no | `RollupWorker` | charts beyond 30 days | 1 year |

Key modelling decisions:

- **One row per tick for processes, as `jsonb`** (`top_cpu`, `top_mem`). Nobody joins on individual processes; the UI shows "the top N at time T". It is its own table, not extra columns on `samples`, so chart queries scan narrow rows and so it can have a shorter retention (7 days).
- **`samples` is narrow** (CPU %, RAM %, used/avail MB). Total RAM lives in `host_static`.
- **`host_status` exists so the overview never touches time-series.** One row per host, updated on every ingest, holds the latest CPU/RAM, the latest per-mount snapshot and the latest process lists. The dashboard's home page is one small query. This is what a cache would otherwise be for, which is why Redis is not needed in v1.
- **Two clocks.** `last_seen_at` is the server's clock (used for host-down), `ts` and `last_sample_ts` are the agent's. Never compare them to each other.
- **Idempotency by primary key:** `(host_id, ts)` for `samples` and `process_snapshots`, `(host_id, ts, mount)` for `disk_samples`.
- **Agent identity:** `hosts.id` is the server's own UUID; `hosts.agent_id` is an opaque string (today the machine-id, possibly a generated UUID later) that is bound on the first ingest and must match afterwards.

### 8.2 Alerting tables in short

- `alert_rules`: global defaults (`host_id IS NULL`, seeded) and per-host overrides, unique per `(host_id, metric)` using `NULLS NOT DISTINCT` (PostgreSQL 15+), so there can be only one global rule per metric. A `CHECK` keeps percentage thresholds in 1-100; for `host_down` the threshold is seconds.
- `alert_state`: current state per `(host_id, metric, subject)`: `state`, `breach_count`, `last_ts` (newest evaluated sample), `last_notified_at` (cooldown), `alert_id` (the open alert).
- `alerts`: history, one row per episode (`opened_at`, `resolved_at`, `threshold`, `peak_value`), `backfilled` flag, and the notification outbox columns (`open_notify`, `resolve_notify`, `notify_attempts`) with a partial index that only contains rows still pending, so the worker's polling query stays cheap forever.

### 8.3 Partitioning (native declarative, daily RANGE on `ts`)

**Why partition at all.** At this volume it is not needed for speed (see 8.8); the real payoff is **retention**: deleting a day of data is `DROP TABLE samples_p20261101`, instant and with no bloat, instead of a huge `DELETE` followed by vacuum. It also gives partition pruning for range queries. It is also a good thing to learn properly, which is the other reason it is in v1.

**How it is laid out.**

```
samples                          (parent: no rows of its own, defines columns, PK, partition key)
├── samples_p20261214            FOR VALUES FROM ('2026-12-14 00:00+00') TO ('2026-12-15 00:00+00')
├── samples_p20261215            ...
├── ...                          (7 days ahead are pre-created)
└── samples_default              DEFAULT (safety net)
```

Same for `disk_samples` and `process_snapshots`. Partition names carry their UTC date (`<table>_pYYYYMMDD`); the retention function relies on that.

**Rules that follow from PostgreSQL's design.**

1. **The partition key must be part of every primary key / unique index.** That is why the PKs are `(host_id, ts)`, which are also the idempotency keys. A `UNIQUE (host_id)` or a surrogate `id` PK would not be allowed.
2. **Foreign keys:** a partitioned table may reference a normal table (`-> hosts`). The reverse (a table referencing a partitioned one) is where it gets painful, so nothing references `samples`.
3. **Indexes** created on the parent are created on every partition automatically. The PK index is the only one needed.
4. **Pruning works only if `ts` is compared directly** (`ts >= $1 AND ts < $2`). Wrapping it in a function or cast (`ts::date = ...`) disables pruning and scans every partition. With parameters, PostgreSQL prunes at execution time.
5. Rows are routed by `ts` at insert time; a single `INSERT` can span several partitions.

**Maintenance** (`PartitionMaintenanceWorker` -> `MaintainPartitionsHandler`, at API startup and every 6 h):

```sql
-- yesterday + today + 7 days ahead; yesterday is needed because a replayed spool can cross midnight
SELECT ensure_partitions('samples',           current_date - 1, 9);
SELECT ensure_partitions('disk_samples',      current_date - 1, 9);
SELECT ensure_partitions('process_snapshots', current_date - 1, 9);

-- retention (from config)
SELECT drop_old_partitions('samples',           30);
SELECT drop_old_partitions('disk_samples',      30);
SELECT drop_old_partitions('process_snapshots',  7);
```

- `ensure_partitions(table, from, days)` is idempotent (creates only what is missing) and returns how many it created. Bounds are always UTC midnights: the function pins `timezone = 'UTC'`.
- `drop_old_partitions(table, keep_days)` drops by the date in the name and never touches the `_default` partition.
- The handler logs both counts, and **warns if any `*_default` table is non-empty**.
- Startup runs maintenance **before** the API starts accepting ingest, so the first request always has a partition.
- `Application` validation rejects samples older than the retention period, so a replay can never target a partition that was already dropped.

**The default partition, and its one trap** (verified):

- With a `DEFAULT` partition, an insert for a day that has no partition does not fail, it silently lands in `*_default`.
- But you cannot create a partition whose range already contains rows in the default one: `ERROR: updated partition constraint for default partition "samples_default" would be violated by some row`.
- Fix: move the stray rows out, create the partition, put them back:

```sql
BEGIN;
CREATE TEMP TABLE stray ON COMMIT DROP AS
    SELECT * FROM samples_default WHERE ts >= '2026-12-30' AND ts < '2026-12-31';
DELETE FROM samples_default WHERE ts >= '2026-12-30' AND ts < '2026-12-31';
SELECT ensure_partitions('samples', DATE '2026-12-30', 1);
INSERT INTO samples SELECT * FROM stray;
COMMIT;
```

- The alternative, no default partition, would make such inserts fail with "no partition of relation found" (HTTP 500, the agent spools and retries until maintenance catches up). That is arguably more honest, but it would turn a missed maintenance run into data pressure on the agent's capped spool, so v1 keeps the default partition and treats "default is non-empty" as a warning.

**Daily vs weekly.** At this data volume weekly partitions would be plenty (fewer tables, same retention benefit). Daily is chosen for finer-grained retention and because it makes the mechanics easier to observe while learning. The interval is encoded in the two functions and the naming scheme; changing it later is a migration, not a config switch.

**Other gotchas worth knowing.**

- Autovacuum/autoanalyze process each partition, but **not the partitioned parent**; the parent's own statistics only come from a manual `ANALYZE samples`. Per-partition stats are what the planner uses for pruned queries, so this rarely matters.
- `DROP TABLE <partition>` needs an `ACCESS EXCLUSIVE` lock on the **parent** table as well (PostgreSQL's partitioning docs call this out). It is brief, but it waits for running queries and blocks new ones while it waits. The usual alternative for busy systems is `ALTER TABLE ... DETACH PARTITION ... CONCURRENTLY` followed by a drop (or an archive). Not needed at this scale, but good to know it exists.
- `pg_dump` handles partitioned tables; restores recreate the partitions. Dropped days are simply gone, which is the point.
- pg_partman and TimescaleDB automate all of this; they are worth knowing, but this project deliberately does it natively on a stock `postgres:16` image.

**Things to try while learning** (psql):

```sql
\d+ samples                                     -- partition list and key
EXPLAIN SELECT * FROM samples
 WHERE host_id = '...' AND ts >= current_date AND ts < current_date + 1;   -- "Subplans Removed: N"
SELECT tableoid::regclass, count(*) FROM samples GROUP BY 1;                -- which partition holds what
```

### 8.4 Core queries (Infrastructure, Dapper)

**Batch insert** (arrays as parameters, one round trip, new rows come back):

```sql
INSERT INTO samples (host_id, ts, cpu_pct, ram_pct, ram_used_mb, ram_avail_mb)
SELECT @host_id, t.ts, t.cpu, t.ram, t.used, t.avail
FROM unnest(@ts, @cpu, @ram_pct, @used, @avail) AS t(ts, cpu, ram, used, avail)
ON CONFLICT (host_id, ts) DO NOTHING
RETURNING ts;                       -- only the genuinely new samples
```

`@ts` is a `DateTimeOffset[]` (UTC), `@cpu` a `float?[]` (NULL on the first tick). jsonb arrays are passed as `string[]` and cast in SQL (`unnest(@top_cpu::text[])` ... `t.c::jsonb`), which avoids Npgsql type-mapping friction.

**Monotonic `host_status` upsert** (a replayed old sample must not move "latest" backwards, but should still refresh `last_seen_at`):

```sql
INSERT INTO host_status AS s (host_id, last_seen_at, last_sample_ts, cpu_pct, ram_pct, disks, procs)
VALUES (@host_id, now(), @ts, @cpu, @ram, @disks::jsonb, @procs::jsonb)
ON CONFLICT (host_id) DO UPDATE SET
    last_seen_at   = EXCLUDED.last_seen_at,
    last_sample_ts = GREATEST(s.last_sample_ts, EXCLUDED.last_sample_ts),
    cpu_pct = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.cpu_pct ELSE s.cpu_pct END,
    ram_pct = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.ram_pct ELSE s.ram_pct END,
    disks   = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.disks   ELSE s.disks   END,
    procs   = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.procs   ELSE s.procs   END;
```

**Chart series** (average hides spikes, so always return max too):

```sql
SELECT date_bin(@bucket, ts, TIMESTAMPTZ '2000-01-01') AS bucket,
       avg(cpu_pct) AS cpu_avg, max(cpu_pct) AS cpu_max,
       avg(ram_pct) AS ram_avg, max(ram_pct) AS ram_max
FROM samples
WHERE host_id = @host_id AND ts >= @from AND ts < @to
GROUP BY 1 ORDER BY 1;
```

`@bucket` is a `TimeSpan` (maps to `interval`). The API picks it from the requested range to return roughly 300-400 points:

| Range | Bucket | Points |
|---|---|---|
| up to 1 h | 30 s (raw) | ~120 |
| up to 6 h | 1 min | ~360 |
| up to 24 h | 5 min | ~290 |
| up to 7 d | 30 min | ~336 |
| up to 30 d | 2 h | ~360 |

**Overview** (one row per host, no time-series touched):

```sql
SELECT h.id, h.name, st.hostname, s.last_seen_at, s.cpu_pct, s.ram_pct,
       EXISTS (SELECT 1 FROM alert_state a
               WHERE a.host_id = h.id AND a.metric = 'host_down' AND a.state = 'firing') AS offline,
       (SELECT count(*) FROM alert_state a
         WHERE a.host_id = h.id AND a.state = 'firing' AND a.metric <> 'host_down')      AS firing_alerts
FROM hosts h
LEFT JOIN host_static st ON st.host_id = h.id
LEFT JOIN host_status s  ON s.host_id  = h.id
WHERE h.enabled
ORDER BY h.name;
```

**Notification outbox claim** (safe with several workers):

```sql
SELECT id, host_id, metric, subject, open_notify, resolve_notify
FROM alerts
WHERE open_notify = 'pending' OR resolve_notify = 'pending'
ORDER BY id LIMIT 20
FOR UPDATE SKIP LOCKED;
```

### 8.5 Dapper / Npgsql conventions

- One `NpgsqlDataSource` registered as a **singleton** (it owns the connection pool); repositories get connections from the scoped `DbSession`, never `new NpgsqlConnection(...)`.
- `DefaultTypeMap.MatchNamesWithUnderscores = true` once at startup so `ram_pct` maps to `RamPct`.
- `timestamptz` <-> `DateTimeOffset` with offset 0 (Npgsql rejects non-UTC `DateTime` for `timestamptz`).
- Always pass a `CancellationToken` through `CommandDefinition`.
- No `SELECT *`; list the columns. SQL strings live next to the repository that uses them, as `const string`.
- Parameters, never string concatenation, for anything user-supplied. Identifiers (partition names) never come from user input and are built inside the DB functions with `%I`.

### 8.6 Migrations (DbUp)

- Plain `.sql` files, embedded resources in Infrastructure, executed in name order, recorded in `schemaversions`. **Forward-only: never edit a script that has run anywhere**; add a new one.
- Run at API startup under `pg_advisory_lock`, so two instances starting together do not race. Startup order: migrate -> maintain partitions -> start workers -> accept requests.
- Functions use `CREATE OR REPLACE`, so changing a function is a new script, not an edit.
- Seed data (the four global rules) is part of `0001`.

### 8.7 Retention and rollups

Raw retention is 30 days (7 for process snapshots). For longer charts, `RollupWorker` (**v1.1**) aggregates into a small, **non-partitioned** table:

```sql
-- sketch, not yet implemented or tested
CREATE TABLE samples_rollup (
    host_id  uuid        NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
    size     text        NOT NULL CHECK (size IN ('5m','1h')),
    bucket   timestamptz NOT NULL,
    cpu_avg  real, cpu_max real,
    ram_avg  real NOT NULL, ram_max real NOT NULL,
    n        integer NOT NULL,
    PRIMARY KEY (host_id, size, bucket)
);
```

The rollup runs continuously on recent buckets (hourly), so by the time a raw partition ages out 30 days later its data has long been rolled up. Retention (`drop_old_partitions`) therefore never needs to wait for the rollup.

### 8.8 Sizing (rough estimates, 30 s tick)

| Table | Rows / host / day | Approx. size / host / day |
|---|---|---|
| `samples` | 2,880 | ~0.3 MB |
| `disk_samples` (3 mounts) | 8,640 | ~1.4 MB |
| `process_snapshots` (top 5 + 5) | 2,880 | ~3 MB (jsonb dominates) |

Steady state with 30/30/7 days retention: roughly **75 MB per host**, so about 0.75 GB for ten hosts. That is why partitioning is for retention and learning rather than speed, and why `process_snapshots` has the shortest retention.

---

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
- **API security:** API keys stored as SHA-256 of a 256-bit secret, constant-time comparison, per-host rate limit, 2 MB body limit, TLS terminated at a reverse proxy, channel secrets encrypted with ASP.NET Data Protection, no secrets in logs.
- **Observability:** structured logging (`ILogger`, console/JSON to Docker), `/health` including a database check, counters for ingest accepted/duplicate/rejected and for default-partition rows.
- **Deployment:** a single API instance in v1 (workers and SignalR assume it); advisory locks already make migrations and workers safe if that changes.

---

## 11. Decisions and roadmap

### Decided

| Topic | Decision |
|---|---|
| Alert evaluation | API only; thresholds synced from the agent, operator override wins (6.1) |
| Data access | Dapper + Npgsql only, no EF Core; DbUp for migrations |
| Process data | `jsonb`, one row per tick, own table (`process_snapshots`) |
| Partitioning | native daily RANGE partitions from v1, app-driven maintenance |
| Ingest | synchronous in v1; `Channel<T>` async ingest is v2 (7.9) |
| Caching / Redis | not in v1; `host_status` replaces the "latest state" cache |
| API architecture | Clean Architecture: Domain / Application / Infrastructure / Api (7.2) |
| Notifications | database outbox + `NotificationWorker`; SignalR pushed directly |
| Target runtime | .NET 10 (LTS) |

### Open

1. **Dashboard authentication.** With Dapper-only, the default ASP.NET Identity stores (EF-based) are out. Options: (a) one admin account from configuration plus cookie auth for v1; (b) a `users` table with `PasswordHasher<T>` (works without EF) and cookie auth. SignalR and SPA/same-origin cookies follow from this choice.
2. **Agent follow-ups** (small changes in `agent.sh`, none required for the API to work):
   - always send a JSON array (removes one branch on both sides);
   - on `400`/`413`/`422` drop the payload instead of spooling it (avoids a stuck spool);
   - include the configured tick interval in the `static` block (lets the UI show "expected every 30 s");
   - host identity: keep `/etc/machine-id` or generate a UUID on first run into `/var/lib/xhealth/host.id` (machine-id is meant to stay private to the host).
3. **Notification channels in v1:** webhook only (recommended), with email and Telegram in v1.1?
4. **Migrations:** at API startup (v1, simple) or as a separate one-shot compose service?
5. **Frontend stack** (section 9).
6. From earlier: per-core CPU, inode alerts, LVM thin-pool / VG free-space module.

### Roadmap

| Version | Scope |
|---|---|
| **v1** | ingest, host provisioning + API keys, `host_status` overview, bucketed charts, alert evaluation + host-down, webhook outbox, SignalR, partition maintenance, migrations |
| **v1.1** | `samples_rollup` + `RollupWorker`, email / Telegram channels, alert-rule editing in the UI, `alerts` retention job |
| **v2** | `Channel<T>` async ingest, SignalR backplane (Redis) if more than one API instance, optional per-process CPU deltas in the agent |

---

## Appendix A: database migrations

These files ship in `Xhealth.Infrastructure/Persistence/Migrations/` and are run by DbUp in name order.

### 0001_init.sql: inventory, state, alerting

```sql
-- 0001_init.sql: inventory, state, alerting (non-partitioned tables)

CREATE TABLE hosts (
    id              uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
    name            text        NOT NULL,
    agent_id        text        UNIQUE,                 -- payload.host_id; bound on the first ingest
    api_key_prefix  text        NOT NULL UNIQUE,        -- public part of the key, used for lookup
    api_key_hash    bytea       NOT NULL,               -- SHA-256 of the secret part
    enabled         boolean     NOT NULL DEFAULT true,
    created_at      timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE host_static (
    host_id           uuid        PRIMARY KEY REFERENCES hosts(id) ON DELETE CASCADE,
    hostname          text        NOT NULL,
    distro            text        NOT NULL,
    kernel            text        NOT NULL,
    cpu_model         text        NOT NULL,
    cores             smallint    NOT NULL,
    ram_total_mb      integer     NOT NULL,
    arch              text        NOT NULL,
    agent_version     text        NOT NULL,
    agent_cpu_alert   smallint,                         -- thresholds as reported by the agent's env file
    agent_ram_alert   smallint,
    agent_disk_alert  smallint,
    updated_at        timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE host_status (
    host_id         uuid        PRIMARY KEY REFERENCES hosts(id) ON DELETE CASCADE,
    last_seen_at    timestamptz NOT NULL,               -- server clock: last request received
    last_sample_ts  timestamptz NOT NULL,               -- agent clock: newest sample
    cpu_pct         real,
    ram_pct         real,
    disks           jsonb       NOT NULL DEFAULT '[]',  -- latest per-mount snapshot
    procs           jsonb       NOT NULL DEFAULT '{}'   -- latest top_cpu / top_mem
);

CREATE TABLE alert_rules (
    id                   bigint   GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    host_id              uuid     REFERENCES hosts(id) ON DELETE CASCADE,   -- NULL = global default
    metric               text     NOT NULL CHECK (metric IN ('cpu','ram','disk','host_down')),
    threshold            smallint,                      -- NULL = use agent-reported value; host_down: seconds of silence
    consecutive_samples  smallint NOT NULL DEFAULT 3 CHECK (consecutive_samples >= 1),
    hysteresis           smallint NOT NULL DEFAULT 5 CHECK (hysteresis >= 0),
    cooldown_seconds     integer  NOT NULL DEFAULT 1800 CHECK (cooldown_seconds >= 0),
    enabled              boolean  NOT NULL DEFAULT true,
    UNIQUE NULLS NOT DISTINCT (host_id, metric),
    CHECK (metric = 'host_down' OR threshold IS NULL OR threshold BETWEEN 1 AND 100)
);

INSERT INTO alert_rules (host_id, metric, threshold, consecutive_samples, hysteresis) VALUES
    (NULL, 'cpu',       NULL, 3, 5),
    (NULL, 'ram',       NULL, 3, 5),
    (NULL, 'disk',      NULL, 1, 2),
    (NULL, 'host_down', 120,  1, 0);

CREATE TABLE alerts (
    id                    bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    host_id               uuid        NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
    metric                text        NOT NULL,
    subject               text        NOT NULL DEFAULT '',          -- mount point for disk, '' otherwise
    opened_at             timestamptz NOT NULL,
    resolved_at           timestamptz,
    threshold             real        NOT NULL,
    peak_value            real        NOT NULL,
    backfilled            boolean     NOT NULL DEFAULT false,       -- opened from replayed old samples
    -- notification outbox (drained by the API's NotificationWorker)
    open_notify           text        NOT NULL DEFAULT 'pending'
                          CHECK (open_notify IN ('pending','sent','suppressed','failed')),
    resolve_notify        text        NOT NULL DEFAULT 'none'
                          CHECK (resolve_notify IN ('none','pending','sent','suppressed','failed')),
    notify_attempts       smallint    NOT NULL DEFAULT 0,
    notified_open_at      timestamptz,
    notified_resolved_at  timestamptz
);
CREATE INDEX alerts_host_opened_idx ON alerts (host_id, opened_at DESC);
CREATE INDEX alerts_open_idx        ON alerts (host_id) WHERE resolved_at IS NULL;
CREATE INDEX alerts_outbox_idx      ON alerts (id)      WHERE open_notify = 'pending' OR resolve_notify = 'pending';

CREATE TABLE alert_state (
    host_id           uuid        NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
    metric            text        NOT NULL,
    subject           text        NOT NULL DEFAULT '',
    state             text        NOT NULL DEFAULT 'ok' CHECK (state IN ('ok','firing')),
    breach_count      integer     NOT NULL DEFAULT 0,
    last_ts           timestamptz,                                   -- newest sample already evaluated
    last_notified_at  timestamptz,                                   -- last *opening* notification (cooldown)
    alert_id          bigint      REFERENCES alerts(id),             -- the open alert while state = 'firing'
    PRIMARY KEY (host_id, metric, subject)
);

CREATE TABLE notification_channels (
    id          bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    kind        text        NOT NULL CHECK (kind IN ('webhook','email','telegram')),
    name        text        NOT NULL,
    config      jsonb       NOT NULL,                                -- secrets encrypted by the app (Data Protection)
    enabled     boolean     NOT NULL DEFAULT true,
    created_at  timestamptz NOT NULL DEFAULT now()
);
```

### 0002_timeseries.sql: partitioned time-series tables

```sql
-- 0002_timeseries.sql: partitioned time-series tables (daily RANGE partitions on ts)

CREATE TABLE samples (
    host_id       uuid        NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
    ts            timestamptz NOT NULL,
    cpu_pct       real,                       -- NULL on the agent's first tick (no baseline yet)
    ram_pct       real        NOT NULL,
    ram_used_mb   integer     NOT NULL,
    ram_avail_mb  integer     NOT NULL,
    PRIMARY KEY (host_id, ts)                 -- partition key must be part of the PK; also the idempotency key
) PARTITION BY RANGE (ts);

CREATE TABLE disk_samples (
    host_id   uuid        NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
    ts        timestamptz NOT NULL,
    mount     text        NOT NULL,
    device    text        NOT NULL,
    fstype    text        NOT NULL,
    total_kb  bigint      NOT NULL,
    used_kb   bigint      NOT NULL,
    pct       smallint    NOT NULL,
    PRIMARY KEY (host_id, ts, mount)
) PARTITION BY RANGE (ts);

CREATE TABLE process_snapshots (
    host_id  uuid        NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
    ts       timestamptz NOT NULL,
    top_cpu  jsonb       NOT NULL,
    top_mem  jsonb       NOT NULL,
    PRIMARY KEY (host_id, ts)
) PARTITION BY RANGE (ts);

-- Safety net: a row whose day has no partition lands here instead of failing the insert.
CREATE TABLE samples_default           PARTITION OF samples           DEFAULT;
CREATE TABLE disk_samples_default      PARTITION OF disk_samples      DEFAULT;
CREATE TABLE process_snapshots_default PARTITION OF process_snapshots DEFAULT;
```

### 0003_partition_functions.sql: maintenance helpers

```sql
-- 0003_partition_functions.sql: partition maintenance helpers (called by the API's worker)

-- Create daily partitions for [p_from, p_from + p_days). Returns how many were created.
CREATE OR REPLACE FUNCTION ensure_partitions(p_table regclass, p_from date, p_days integer)
RETURNS integer
LANGUAGE plpgsql
SET timezone = 'UTC'                         -- partition bounds are always UTC midnights
AS $$
DECLARE
    d        date;
    part     text;
    created  integer := 0;
    base     text := (SELECT relname FROM pg_class WHERE oid = p_table);
BEGIN
    FOR d IN SELECT g::date FROM generate_series(p_from, p_from + (p_days - 1), interval '1 day') AS g LOOP
        part := base || '_p' || to_char(d, 'YYYYMMDD');
        IF to_regclass(quote_ident(part)) IS NULL THEN
            EXECUTE format(
                'CREATE TABLE %I PARTITION OF %s FOR VALUES FROM (%L) TO (%L)',
                part, p_table,
                d::timestamp AT TIME ZONE 'UTC',
                (d + 1)::timestamp AT TIME ZONE 'UTC');
            created := created + 1;
        END IF;
    END LOOP;
    RETURN created;
END $$;

-- Drop daily partitions older than p_keep_days (by the date in the partition name). Returns how many were dropped.
CREATE OR REPLACE FUNCTION drop_old_partitions(p_table regclass, p_keep_days integer)
RETURNS integer
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
    rec      record;
    cutoff   date := (now() AT TIME ZONE 'UTC')::date - p_keep_days;
    dropped  integer := 0;
BEGIN
    FOR rec IN
        SELECT c.relname
        FROM pg_inherits i
        JOIN pg_class c ON c.oid = i.inhrelid
        WHERE i.inhparent = p_table
          AND c.relname ~ '_p[0-9]{8}$'                       -- skips the _default partition
          AND to_date(right(c.relname, 8), 'YYYYMMDD') < cutoff
    LOOP
        EXECUTE format('DROP TABLE %I', rec.relname);
        dropped := dropped + 1;
    END LOOP;
    RETURN dropped;
END $$;
```
