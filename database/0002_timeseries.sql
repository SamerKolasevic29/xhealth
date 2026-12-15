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

