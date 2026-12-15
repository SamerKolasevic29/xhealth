# AGENTS.md — xhealth API Implementation Guide

## 1. Project Context & Current State

`xhealth` is a lightweight Linux host monitoring system: a fork-minimal Bash agent collects host metrics and sends JSON payloads to an ASP.NET Core API, which stores them in PostgreSQL 16 (with native daily RANGE partitioning), evaluates alerts, dispatches webhooks via a DB outbox, and pushes live updates over SignalR.

### Already Implemented (DO NOT rewrite from scratch)
- **Bash agent layer** (`agent.sh`, `control.sh`, `lib/*.sh`) is complete. (`install.sh` is out of scope here.)
- **PostgreSQL 16 SQL migrations** (`0001_init.sql`, `0002_timeseries.sql`, `0003_partition_functions.sql`) are ready and must be embedded in `XHealth.Infrastructure/Persistence/Migrations/`.
- **`src/XHealth.Domain/`** is already written by the repository owner.

### First Mandatory Action Before Writing Any Code
1. Inspect `src/XHealth.Domain/` completely to read exact namespaces (`XHealth.Domain.*`), record/enum names, property types, and method signatures (`ThresholdResolver`, `AlertEvaluator`, `AlertTransition`, etc.).
2. Inspect `api/` solution structure, `.csproj` files, installed NuGet packages, and locate the existing SQL migration files (`0001_init.sql`, `0002_timeseries.sql`, `0003_partition_functions.sql`).
3. **Never break or rename existing `XHealth.Domain` types** unless a genuine compilation/spec bug exists (in which case, explain the fix clearly).
4. In `src/XHealth.Api/`, remove default template boilerplate (`Controllers/`, `WeatherForecast.cs`) — this API uses **Minimal APIs** (`Endpoints/*.cs`), not MVC controllers.

---

## 2. Hard Rules & Non-Negotiable Constraints

### Tech Stack
- **Runtime:** .NET 10 (LTS), ASP.NET Core **Minimal APIs**.
- **Database:** PostgreSQL 16 (stock image, no TimescaleDB, no `pg_partman`).
- **Data access:** **Dapper + Npgsql ONLY.**
- **Migrations:** **DbUp** (`dbup-postgresql`) executing plain embedded `.sql` files at startup under `pg_advisory_lock`.
- **Realtime:** ASP.NET Core **SignalR** (`/hubs/metrics`).
- **Resilience:** `Microsoft.Extensions.Http.Resilience` for outbound webhooks.
- **Secrets encryption:** ASP.NET Core Data Protection for `notification_channels.config`.

### Strictly Forbidden
- **NO Entity Framework Core (EF Core)** — not even for auth/Identity.
- **NO MediatR**, **NO AutoMapper**, **NO generic repository pattern**.
- **NO Redis** in v1 (`host_status` serves as the latest-state cache; single API instance assumed).
- **NO `DateTime.UtcNow` / `DateTimeOffset.UtcNow`** anywhere in business logic or handlers — always inject BCL `TimeProvider` and call `timeProvider.GetUtcNow()`.
- **NO `SELECT *`** in SQL queries — always list columns explicitly.
- **NO `new NpgsqlConnection(...)`** inside repositories — always use the scoped `DbSession` backed by a singleton `NpgsqlDataSource`.

### Clean Architecture Dependency Rule
Dependencies point **inward only**:
- `XHealth.Domain` -> BCL only (zero project or NuGet references).
- `XHealth.Application` -> `XHealth.Domain` + `Microsoft.Extensions.Logging.Abstractions`, `Microsoft.Extensions.Options`, `Microsoft.Extensions.DependencyInjection.Abstractions`. **Zero SQL, zero HTTP types.**
- `XHealth.Infrastructure` -> `XHealth.Application`, `XHealth.Domain`. Owns all DB/crypto/webhook NuGet packages (`Npgsql`, `Dapper`, `dbup-postgresql`, `Microsoft.Extensions.Http.Resilience`, `Microsoft.AspNetCore.DataProtection.Abstractions`).
- `XHealth.Api` -> `XHealth.Application`, `XHealth.Infrastructure` (reference `Infrastructure` **ONLY in `Program.cs`** for DI composition and startup migration).

### Naming & Coding Conventions
- Namespace root is **`XHealth.*`** (capital `H`), matching existing `.csproj` files.
- Prefer immutable `sealed record`s for commands, queries, DTOs, and results.
- Use closed discriminated-union records (`abstract record` with `private` constructor + nested `sealed record` cases) for expected business outcomes (e.g., `IngestOutcome`) instead of throwing exceptions for control flow.
- UTC everywhere: `DateTimeOffset` (offset 0) in C# <-> `timestamptz` in PostgreSQL.
- Always pass `CancellationToken` through Dapper `CommandDefinition`.
- Configure `Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;` once at startup.
- Keep Dapper row projection types `internal` to `XHealth.Infrastructure` and map them to Domain/Application records at the repository boundary.
- SQL queries live as `private const string` right next to the repository method that uses them. Never concatenate user input into SQL.

---

## 3. Target Solution Layout

```text
api/
├── src/
│   ├── XHealth.Domain/                  # ALREADY WRITTEN — inspect & reuse
│   ├── XHealth.Application/
│   │   ├── Options/                     # IngestOptions, RetentionOptions, AlertingOptions
│   │   ├── Abstractions/                # Ports (interfaces + projection records)
│   │   ├── Ingest/                      # IngestSamplesCommand, IngestOutcome, IngestRules, IngestSamplesHandler
│   │   ├── Monitoring/                  # CheckHostsDownHandler
│   │   ├── Notifications/               # DispatchPendingNotificationsHandler
│   │   ├── Maintenance/                 # MaintainPartitionsHandler
│   │   ├── Hosts/                       # ProvisionHostHandler, GetHostsOverviewQuery, GetHostDetailQuery
│   │   ├── Metrics/                     # GetMetricsQuery, GetProcessesQuery
│   │   ├── Alerts/                      # GetAlertsQuery, AlertRulesHandlers, ChannelsHandlers
│   │   └── DependencyInjection.cs
│   ├── XHealth.Infrastructure/
│   │   ├── Persistence/
│   │   │   ├── DatabaseExtensions.cs    # Singleton NpgsqlDataSource + PasswordFile support + Dapper setup
│   │   │   ├── DbSession.cs             # Scoped connection/transaction + IUnitOfWork
│   │   │   ├── Migrator.cs              # DbUp under pg_advisory_lock
│   │   │   ├── Migrations/              # Embedded: 0001_init.sql, 0002_timeseries.sql, 0003_partition_functions.sql
│   │   │   └── Repositories/            # HostRepository, SampleStore, HostStatusStore, AlertRuleStore,
│   │   │                                # AlertStateStore, MetricsReader, NotificationOutbox,
│   │   │                                # NotificationChannelStore, PartitionMaintainer
│   │   ├── Notifications/               # WebhookChannel (HttpClient + resilience pipeline)
│   │   ├── Security/                    # ApiKeyHasher (SHA-256 + FixedTimeEquals), SecretProtector (Data Protection)
│   │   └── DependencyInjection.cs
│   └── XHealth.Api/
│       ├── Program.cs                   # Composition root, startup sequence, middleware, endpoint mapping
│       ├── Endpoints/                   # IngestEndpoints, HostsEndpoints, MetricsEndpoints,
│       │                                # AlertsEndpoints, AlertRulesEndpoints, ChannelsEndpoints,
│       │                                # AuthEndpoints, HealthEndpoints
│       ├── Contracts/                   # Wire-format DTOs (snake_case for ingest) + mappers
│       ├── Auth/                        # ApiKeyAuthenticationHandler, Dashboard cookie auth, policies
│       ├── Realtime/                    # MetricsHub, SignalRRealtimePublisher : IRealtimePublisher
│       ├── Workers/                     # HostDownWorker, NotificationWorker, PartitionMaintenanceWorker
│       └── Middleware/                  # ProblemDetails exception handling, rate limiting, body limits
└── tests/
    ├── XHealth.Domain.Tests/
    ├── XHealth.Application.Tests/
    ├── XHealth.Infrastructure.Tests/    # Testcontainers PostgreSQL 16
    └── XHealth.Api.Tests/               # WebApplicationFactory + Testcontainers + contract fixture
```

---

## 4. Layer-by-Layer Specification

### 4.1 `XHealth.Application`

#### Options
- `IngestOptions` (`"Ingest"`): `MaxBodyBytes=2097152`, `MaxSamplesPerRequest=1500`, `FutureToleranceSeconds=300`, `BackfillWindowMinutes=10`.
- `RetentionOptions` (`"Retention"`): `SamplesDays=30`, `DiskSamplesDays=30`, `ProcessSnapshotsDays=7`, `PartitionsAheadDays=7`, `StaleMountStateDays=7`.
- `AlertingOptions` (`"Alerting"`): `HostDownDefaultSeconds=120`, `NotificationMaxAttempts=5`.

#### Ports (`Abstractions/`)
| Interface | Implemented In | Responsibility |
|---|---|---|
| `IUnitOfWork` | Infrastructure | `BeginTransactionAsync`, `AcquireHostLockAsync(Guid hostId)`, `TryAcquireWorkerLockAsync(long key)`, `CommitAsync`, `RollbackAsync` |
| `IApiKeyHasher` | Infrastructure | Generate `xh_<8-char-prefix>_<43-char-base64url-secret>` + SHA-256 hash; verify with `FixedTimeEquals` |
| `IHostRepository` | Infrastructure | `FindByKeyPrefixAsync`, `FindByIdAsync`, `GetEnabledAsync`, `CreateAsync`, `BindAgentIdAsync`, `GetStaticAsync`, `UpsertStaticAsync` |
| `ISampleStore` | Infrastructure | Batch `InsertSamplesAsync` (returns `IReadOnlySet<DateTimeOffset>` of **newly inserted** timestamps), `InsertDiskSamplesAsync`, `InsertProcessSnapshotsAsync` |
| `IHostStatusStore` | Infrastructure | `UpsertMonotonicAsync`, `GetOverviewAsync`, `GetByHostIdAsync`, `GetEnabledHostsWithStatusAsync` |
| `IAlertRuleStore` | Infrastructure | `GetGlobalRulesAsync`, `GetRulesForHostAsync`, `GetAllRulesAsync`, `UpsertRuleAsync` |
| `IAlertStateStore` | Infrastructure | `GetStatesForHostAsync`, `GetStateAsync`, `UpsertStateAsync`, `OpenAlertAsync`, `UpdatePeakValueAsync`, `CloseAlertAsync`, `GetAlertsAsync`, `CleanupStaleMountStatesAsync` |
| `IMetricsReader` | Infrastructure | `GetSeriesAsync` (`date_bin` avg+max), `GetDiskSeriesAsync`, `GetNearestProcessSnapshotAsync` |
| `INotificationOutbox` | Infrastructure | `ClaimPendingAsync` (`FOR UPDATE SKIP LOCKED`), `GetEnabledChannelsAsync`, `MarkSentAsync`, `RecordFailureAsync` |
| `INotificationChannelStore` | Infrastructure | CRUD for `notification_channels` (encrypting/decrypting secrets via `ISecretProtector` in Infrastructure) |
| `INotificationChannel` | Infrastructure | `string Kind { get; }`, `SendAsync(channel, payload, ct)` — v1 implements `"webhook"` |
| `IPartitionMaintainer` | Infrastructure | `EnsurePartitionsAsync`, `DropOldPartitionsAsync`, `CountDefaultPartitionRowsAsync` |
| `IRealtimePublisher` | **Api** | `PublishSampleAsync`, `PublishAlertOpenedAsync`, `PublishAlertResolvedAsync`, `PublishHostOfflineAsync`, `PublishHostOnlineAsync` |

#### Ingest Flow (`IngestSamplesHandler`) — Synchronous v1
1. Validate non-empty batch & `Count <= MaxSamplesPerRequest`.
2. Load host by `HostId`; if missing or `!host.Enabled` -> `HostNotFoundOrDisabled` (`403`).
3. Verify all samples in the batch share one `AgentId`, and if `host.AgentId != null`, it must match -> else `AgentIdMismatch` (`403`).
4. Filter samples with `IngestRules.IsValidSample(...)`:
   - `ts` must be within `[now - SamplesDays, now + FutureToleranceSeconds]`.
   - `CpuPct` is `null` or in `[0, 100]`; `RamPct` in `[0, 100]`; `RamUsedMb >= 0`, `RamAvailMb >= 0`.
   - Each disk has non-empty `Mount` and `Pct` in `[0, 100]`.
   - **Poison-pill rule:** invalid samples are dropped and counted as `rejected` (never fail the whole batch with `400`, otherwise the agent spool gets stuck forever).
5. Sort valid samples by `Ts` ascending.
6. Begin **one transaction** + `AcquireHostLockAsync(host.Id)` (`SELECT pg_advisory_xact_lock(hashtext(@host_id::text))`):
   1. If `host.AgentId == null`, call `BindAgentIdAsync`.
   2. If any sample carries a `Static` block, upsert `host_static` using the latest one (storing agent-reported thresholds in `agent_{cpu,ram,disk}_alert`); otherwise load existing `HostStatic`.
   3. Batch-insert `samples` (`ON CONFLICT (host_id, ts) DO NOTHING RETURNING ts`), `disk_samples`, and `process_snapshots`. Keep `newTimestamps` from `RETURNING ts`.
   4. Monotonic upsert of `host_status` from the newest valid sample (server clock `now` for `last_seen_at`, agent clock for `last_sample_ts`).
   5. Load global + host rules and current `alert_state` rows for this host.
   6. If `(HostDown, "")` is currently `Firing`, close its alert (`suppressResolveNotification: false`), reset state to `Ok`, and mark `hostRecoveredOnline = true`.
   7. Resolve effective rules via `ThresholdResolver.Resolve(...)` for `Cpu`, `Ram`, `Disk`.
   8. For each valid sample whose `Ts` is in `newTimestamps` (strictly skip duplicates so `breach_count` is never double-counted), evaluate `Cpu`, `Ram`, and each `Disk` mount via `AlertEvaluator.Evaluate(...)`:
      - Determine `isBackfill = (now - ts) > BackfillWindowMinutes`.
      - On `Opened`: check cooldown (`now - last_notified_at < cooldown_seconds`). If `isBackfill || inCooldown` -> `open_notify = Suppressed`, else `Pending`. Insert into `alerts`, store `alert_id` and update `last_notified_at` if `Pending`. Collect non-backfill event for SignalR.
      - On `Resolved`: close open alert (`CloseAlertAsync`), suppressing resolve notification if `isBackfill` OR if the alert's `open_notify` was `Suppressed`/`None` (implement this check atomically in SQL). Collect non-backfill event for SignalR.
      - On `null` while `Firing`: `UpdatePeakValueAsync(alertId, value)`.
      - Persist updated `AlertState` and update local dictionary for subsequent samples in the same batch.
   9. Commit transaction (any error rolls back and surfaces `500` so the agent spools and retries).
7. **After commit (best-effort, catch and log exceptions):** publish newest sample, `hostOnline` (if recovered), `alertOpened`, and `alertResolved` via `IRealtimePublisher`.
8. Return `Processed(accepted, duplicates, rejected)`.

#### Background Handlers
- **`CheckHostsDownHandler`** (lock key `700001`): runs in transaction with `TryAcquireWorkerLockAsync`. Loads enabled hosts with a `host_status` row (hosts that never reported are skipped). Compares **server clock** `(now - last_seen_at)` against resolved `HostDown` threshold (default 120s). If breached and not already `Firing`, opens `host_down` alert (respecting cooldown), upserts `alert_state`, commits, then pushes `hostOffline` + `alertOpened` via SignalR.
- **`DispatchPendingNotificationsHandler`**: in transaction, calls `ClaimPendingAsync(20)` (`FOR UPDATE SKIP LOCKED`), loads enabled channels, dispatches `opened` and/or `resolved` payloads to matching `INotificationChannel`s. Marks `sent` on success; on exception increments `notify_attempts` and flips status to `failed` once `>= NotificationMaxAttempts`.
- **`MaintainPartitionsHandler`** (lock key `700002`): runs in transaction with `TryAcquireWorkerLockAsync`. Computes `fromDate = todayUtc.AddDays(-1)` and `days = PartitionsAheadDays + 2`. For `samples`, `disk_samples`, `process_snapshots`: calls `ensure_partitions`, `drop_old_partitions` (with table's retention), and `CountDefaultPartitionRowsAsync` (log warning if `> 0`). Calls `CleanupStaleMountStatesAsync(StaleMountStateDays)` to close & remove `alert_state` for mounts silent > 7 days.

#### Bucket Auto-Selection (`GetMetricsQuery.PickBucket`)
- `<= 1h` -> `30s`
- `<= 6h` -> `1m`
- `<= 24h` -> `5m`
- `<= 7d` -> `30m`
- `> 7d` -> `2h`

---

### 4.2 `XHealth.Infrastructure`

#### Database Setup & Password File
- Read `ConnectionStrings:Postgres` and optional `Postgres:PasswordFile` (e.g., `/run/secrets/pg_password`).
- Build connection string via `NpgsqlConnectionStringBuilder` (if `PasswordFile` exists and is readable, trim and assign `builder.Password`), so the DB password never lives in an environment variable.
- Register `NpgsqlDataSource` as **Singleton** (`NpgsqlDataSourceBuilder(cs).Build()`).
- Register `DbSession` as **Scoped** (implements `IUnitOfWork` and exposes `GetConnectionAsync(ct)` + `Transaction` for repositories).

#### Migrations (`Migrator.cs`)
- Mark `Persistence/Migrations/*.sql` as `<EmbeddedResource>` in `XHealth.Infrastructure.csproj`.
- Acquire `pg_advisory_lock` (fixed `long` key, e.g. `700_000`) on a dedicated connection before running `DeployChanges.To.PostgresqlDatabase(...)` with DbUp, and release in `finally`.
- Migrations are forward-only; never alter existing SQL scripts.

#### Critical SQL Patterns (PostgreSQL 16 + Dapper)
1. **Batch `samples` insert (`ISampleStore`):**
   ```sql
   INSERT INTO samples (host_id, ts, cpu_pct, ram_pct, ram_used_mb, ram_avail_mb)
   SELECT @host_id, t.ts, t.cpu, t.ram, t.used, t.avail
   FROM unnest(@ts, @cpu, @ram_pct, @used, @avail) AS t(ts, cpu, ram, used, avail)
   ON CONFLICT (host_id, ts) DO NOTHING
   RETURNING ts;
   ```
   Use the same `unnest` pattern for `disk_samples` (`ON CONFLICT (host_id, ts, mount) DO NOTHING`) and `process_snapshots` (pass `string[]` for `top_cpu`/`top_mem` and cast `::jsonb` inside SQL).
2. **Monotonic `host_status` upsert (`IHostStatusStore`):**
   ```sql
   INSERT INTO host_status AS s (host_id, last_seen_at, last_sample_ts, cpu_pct, ram_pct, disks, procs)
   VALUES (@host_id, @last_seen_at, @ts, @cpu, @ram, @disks::jsonb, @procs::jsonb)
   ON CONFLICT (host_id) DO UPDATE SET
       last_seen_at   = EXCLUDED.last_seen_at,
       last_sample_ts = GREATEST(s.last_sample_ts, EXCLUDED.last_sample_ts),
       cpu_pct = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.cpu_pct ELSE s.cpu_pct END,
       ram_pct = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.ram_pct ELSE s.ram_pct END,
       disks   = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.disks   ELSE s.disks   END,
       procs   = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.procs   ELSE s.procs   END;
   ```
3. **Close alert resolve notification rule (`IAlertStateStore.CloseAlertAsync`):**
   ```sql
   UPDATE alerts
   SET resolved_at = @resolved_at,
       resolve_notify = CASE
           WHEN @suppress OR open_notify IN ('suppressed', 'none') THEN 'suppressed'
           ELSE 'pending'
       END
   WHERE id = @alert_id AND resolved_at IS NULL;
   ```
4. **Overview query (`IHostStatusStore.GetOverviewAsync`):**
   ```sql
   SELECT h.id, h.name, st.hostname, s.last_seen_at, s.cpu_pct, s.ram_pct,
          EXISTS (SELECT 1 FROM alert_state a
                  WHERE a.host_id = h.id AND a.metric = 'host_down' AND a.state = 'firing') AS offline,
          (SELECT count(*)::int FROM alert_state a
            WHERE a.host_id = h.id AND a.state = 'firing' AND a.metric <> 'host_down')      AS firing_alerts
   FROM hosts h
   LEFT JOIN host_static st ON st.host_id = h.id
   LEFT JOIN host_status s  ON s.host_id  = h.id
   WHERE h.enabled
   ORDER BY h.name;
   ```
5. **Chart series (`IMetricsReader.GetSeriesAsync`):**
   Compare `ts >= @from AND ts < @to` directly (never wrap `ts` in a cast/function, or partition pruning breaks):
   ```sql
   SELECT date_bin(@bucket, ts, TIMESTAMPTZ '2000-01-01') AS bucket,
          avg(cpu_pct) AS cpu_avg, max(cpu_pct) AS cpu_max,
          avg(ram_pct) AS ram_avg, max(ram_pct) AS ram_max
   FROM samples
   WHERE host_id = @host_id AND ts >= @from AND ts < @to
   GROUP BY 1 ORDER BY 1;
   ```
6. **Outbox claim (`INotificationOutbox.ClaimPendingAsync`):**
   ```sql
   SELECT a.id AS alert_id, a.host_id, h.name AS host_name, a.metric, a.subject,
          a.opened_at, a.resolved_at, a.threshold, a.peak_value,
          a.open_notify, a.resolve_notify, a.notify_attempts
   FROM alerts a
   JOIN hosts h ON h.id = a.host_id
   WHERE a.open_notify = 'pending' OR a.resolve_notify = 'pending'
   ORDER BY a.id
   LIMIT @batch_size
   FOR UPDATE OF a SKIP LOCKED;
   ```
7. **Default partition row count (`IPartitionMaintainer`):**
   Allowlist `tableName` strictly to `"samples"`, `"disk_samples"`, `"process_snapshots"` before querying `SELECT count(*) FROM <tableName>_default;` (never interpolate unvalidated strings).

#### Security & Notifications
- **`ApiKeyHasher`**: generates 8-char alphanumeric/base64url prefix + 32 random bytes base64url-encoded (43 chars) secret -> `xh_<prefix>_<secret>`. Stores `SHA256.HashData(Encoding.UTF8.GetBytes(secret))`. Verifies with `CryptographicOperations.FixedTimeEquals`.
- **`SecretProtector`**: wraps `IDataProtector` (`purpose: "XHealth.NotificationChannels.v1"`) to protect/unprotect channel secrets (e.g., webhook auth headers/signing secret).
- **`WebhookChannel`**: `INotificationChannel` with `Kind => "webhook"`. Uses named `HttpClient` configured with `AddStandardResilienceHandler()`. Sends JSON `POST` to configured URL, supports optional custom header / HMAC-SHA256 signature if present in channel config. Never log secrets.

---

### 4.3 `XHealth.Api`

#### Mandatory Startup Sequence (`Program.cs`)
1. Build app & configure `DefaultTypeMap.MatchNamesWithUnderscores = true`.
2. Run DbUp `Migrator.MigrateAsync(...)` (under advisory lock).
3. Run `MaintainPartitionsHandler.HandleAsync(...)` **before** accepting HTTP requests so today's partitions always exist on the first tick.
4. Start background workers (`HostDownWorker` 15s, `NotificationWorker` 5s, `PartitionMaintenanceWorker` 6h) and start Kestrel (`app.RunAsync()`).

#### Authentication & Authorization
- **Agent auth (`"AgentApiKey"` scheme):** `ApiKeyAuthenticationHandler` parses `Authorization: Bearer xh_<prefix>_<secret>`, queries `IHostRepository.FindByKeyPrefixAsync(prefix)`, verifies secret with `IApiKeyHasher.Verify(...)`, sets `Claim("host_id", host.Id.ToString())`. Missing/invalid -> `401`.
- **Dashboard auth (v1 — Cookie auth, NO EF Core):** single admin account configured under `DashboardAuth:Username` and `DashboardAuth:Password` (or PBKDF2 hash) with `POST /api/v1/auth/login` and `POST /api/v1/auth/logout` issuing an `HttpOnly`, `SameSite=Lax` cookie. SignalR hub `/hubs/metrics` accepts the same dashboard cookie (or `access_token` query param if needed later).
- Define explicit authorization policies: `"AgentPolicy"` and `"DashboardPolicy"`.

#### Endpoints & Wire Contract
| Method & Path | Policy | Notes |
|---|---|---|
| `POST /api/v1/ingest` | `AgentPolicy` | Rate-limited (20 req/min per `host_id`), 2 MB body limit. Accepts **single JSON object OR JSON array** (inspect `JsonDocument` root `ValueKind`). Maps to `200 {"accepted","duplicates","rejected"}`, `400`, `401`, `403`, `413`, `429`. |
| `POST /api/v1/auth/login`, `/logout` | anonymous / dashboard | Cookie login/logout for dashboard |
| `GET /api/v1/hosts` | `DashboardPolicy` | Overview list (`HostOverviewItem[]`) |
| `GET /api/v1/hosts/{id}` | `DashboardPolicy` | Static info, latest status, effective thresholds (`404` if not found) |
| `POST /api/v1/hosts` | `DashboardPolicy` | Provision host; returns `201` with API key **once** |
| `GET /api/v1/hosts/{id}/metrics?from&to&bucket` | `DashboardPolicy` | Bucketed CPU/RAM + disk series |
| `GET /api/v1/hosts/{id}/processes?at=` | `DashboardPolicy` | Nearest process snapshot (default: latest) |
| `GET /api/v1/alerts?host&state&from&to` | `DashboardPolicy` | Alert history |
| `GET/PUT /api/v1/alert-rules` | `DashboardPolicy` | View and upsert global / per-host alert rules |
| `GET/POST/PUT/DELETE /api/v1/channels` | `DashboardPolicy` | Manage notification channels |
| `GET /health` | anonymous | Executes `SELECT 1` on PostgreSQL -> `200 {"status":"healthy"}` or `503` |
| `WS /hubs/metrics` | `DashboardPolicy` | SignalR hub |

#### Exact Agent Ingest JSON Payload Shape (`Contracts/IngestContracts.cs`)
The agent (`agent.sh`) sends snake_case JSON with Unix epoch seconds (`ts`):
```json
{
  "schema": 1,
  "host_id": "4f1c...machine-id",
  "ts": 1761000000,
  "agent_version": "0.1.0",
  "static": {
    "hostname": "srv01",
    "distro": "Ubuntu 24.04 LTS",
    "kernel": "6.8.0-45-generic",
    "cpu_model": "Intel(R) Xeon(R) ...",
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
- `cpu.pct` can be `null` (first tick).
- `static` is optional (present on boot/heartbeat/threshold change).
- `ts` is Unix seconds (`long`) -> convert with `DateTimeOffset.FromUnixTimeSeconds(dto.Ts)`.
- Request body can be either a single object `{ ... }` or an array `[ { ... }, { ... } ]`.

#### SignalR (`Realtime/`)
- `MetricsHub`: client methods `JoinOverview()`, `LeaveOverview()`, `JoinHost(Guid hostId)`, `LeaveHost(Guid hostId)` mapping to groups `"overview"` and `"host:{hostId}"`.
- `SignalRRealtimePublisher : IRealtimePublisher`: uses `IHubContext<MetricsHub>` to push server->client events:
  - `sample` -> groups `"overview"` and `"host:{id}"`
  - `alertOpened`, `alertResolved`, `hostOffline`, `hostOnline` -> groups `"overview"` and `"host:{id}"`

#### Background Workers (`Workers/`)
Each worker is a thin `BackgroundService` using `PeriodicTimer` + `IServiceScopeFactory.CreateAsyncScope()`. Catch and log exceptions per iteration so one transient DB hiccup never kills the worker loop:
- `HostDownWorker` (15 s) -> `CheckHostsDownHandler`
- `NotificationWorker` (5 s) -> `DispatchPendingNotificationsHandler`
- `PartitionMaintenanceWorker` (6 h) -> `MaintainPartitionsHandler`

---

## 5. Configuration (`appsettings.json`)

```json
{
  "ConnectionStrings": {
    "Postgres": "Host=localhost;Port=5432;Database=xhealth;Username=xhealth"
  },
  "Postgres": {
    "PasswordFile": ""
  },
  "Ingest": {
    "MaxBodyBytes": 2097152,
    "MaxSamplesPerRequest": 1500,
    "FutureToleranceSeconds": 300,
    "BackfillWindowMinutes": 10
  },
  "Retention": {
    "SamplesDays": 30,
    "DiskSamplesDays": 30,
    "ProcessSnapshotsDays": 7,
    "PartitionsAheadDays": 7,
    "StaleMountStateDays": 7
  },
  "Alerting": {
    "HostDownDefaultSeconds": 120,
    "NotificationMaxAttempts": 5
  },
  "RateLimit": {
    "IngestPerMinutePerHost": 20
  },
  "DashboardAuth": {
    "Username": "admin",
    "Password": "change-me-in-env"
  }
}
```

---

## 6. Execution Plan (Work Bottom-to-Top, Verify Every Phase)

Complete each phase cleanly and run `dotnet build` / `dotnet test` before moving to the next:

- **Phase 1 — Inspect & `XHealth.Domain.Tests`**
  - Read all files in `src/XHealth.Domain/` and existing SQL migrations.
  - Create `tests/XHealth.Domain.Tests` (xUnit) and add table-driven tests for `AlertEvaluator` (including the hysteresis sequence `80, 86, 87, 88, 84, 82, 79`, null values, out-of-order `ts`, disabled rules) and `ThresholdResolver` priority chain.
  - Verify: `dotnet test tests/XHealth.Domain.Tests`.

- **Phase 2 — `XHealth.Application` + `XHealth.Application.Tests`**
  - Implement `Options/`, `Abstractions/`, `Ingest/`, `Monitoring/`, `Notifications/`, `Maintenance/`, `Hosts/`, `Metrics/`, `Alerts/`, and `DependencyInjection.cs`.
  - Create `tests/XHealth.Application.Tests` using in-memory fakes for ports and `FakeTimeProvider` (`Microsoft.Extensions.TimeProvider.Testing`). Test: ingest idempotency (duplicates skipped by evaluator), poison-pill rejection, backfill suppression, cooldown suppression, host-down detection & recovery on ingest, outbox retry/failure limit, bucket selection.
  - Verify: `dotnet test tests/XHealth.Application.Tests`.

- **Phase 3 — `XHealth.Infrastructure` + `XHealth.Infrastructure.Tests`**
  - Embed `0001_init.sql`, `0002_timeseries.sql`, `0003_partition_functions.sql` in `Persistence/Migrations/`.
  - Implement `DatabaseExtensions`, `DbSession`/`IUnitOfWork`, `Migrator`, all repositories, `ApiKeyHasher`, `SecretProtector`, `WebhookChannel`, and `DependencyInjection.cs`.
  - Create `tests/XHealth.Infrastructure.Tests` using `Testcontainers.PostgreSql` (`postgres:16`). Test: DbUp migrations idempotency, partition creation/drop/default-warning, `unnest` batch insert + `RETURNING ts` idempotency, monotonic `host_status` upsert (older sample does not rewind CPU/RAM), `date_bin` queries, `FOR UPDATE SKIP LOCKED` outbox claim.
  - Verify: `dotnet test tests/XHealth.Infrastructure.Tests`.

- **Phase 4 — `XHealth.Api` + `XHealth.Api.Tests`**
  - Remove template `Controllers/` and `WeatherForecast.cs`.
  - Implement `Contracts/`, `Auth/`, `Realtime/`, `Workers/`, `Middleware/`, `Endpoints/`, and `Program.cs` (with exact startup order: migrate -> maintain partitions -> run).
  - Create `tests/XHealth.Api.Tests` using `WebApplicationFactory` + `Testcontainers.PostgreSql`. Test: provisioning -> API key auth (401/403/200), single-object AND array ingest payload (using a real agent JSON fixture), duplicate replay, poison-pill sample in array, rate limit (429), `/health` (200), dashboard overview & metrics endpoints.
  - Verify: `dotnet test` across the entire solution passes with zero warnings/errors.