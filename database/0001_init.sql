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

