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

