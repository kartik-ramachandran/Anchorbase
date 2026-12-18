-- The baseline: what Supabase's data API serves. A plain typed table behind PostgREST, with the same :rows
-- invoices, an index on the column we filter by, and an anonymous role PostgREST runs requests as.
\timing on
DROP TABLE IF EXISTS invoices;
CREATE TABLE invoices (
  id text PRIMARY KEY,
  customer text NOT NULL,
  region text NOT NULL,
  amount integer,
  lines integer,
  status text CHECK (status IN ('open', 'paid', 'void')),
  issued_on date,
  updated_at timestamptz NOT NULL DEFAULT now()
);
INSERT INTO invoices (id, customer, region, amount, lines, status, issued_on)
SELECT 'l' || g, g || ' Bench Customer', 'region_' || lpad((g % 200)::text, 3, '0'), 200000 + (g::bigint * 7919 % 2800000)::int,
       1 + g % 6, (ARRAY['open', 'paid', 'void'])[1 + g % 3], date '2020-01-01' + (g % 2000)
FROM generate_series(1, :rows) AS g;
CREATE INDEX invoices_region_lines ON invoices (region, lines);
DO $$ BEGIN IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'anon') THEN CREATE ROLE anon NOLOGIN; END IF; END $$;
GRANT USAGE ON SCHEMA public TO anon;
GRANT SELECT, INSERT, UPDATE ON invoices TO anon;
VACUUM ANALYZE invoices;
SELECT count(*) AS invoices FROM invoices;
