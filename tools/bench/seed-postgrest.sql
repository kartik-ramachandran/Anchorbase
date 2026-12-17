-- The baseline: what Supabase's data API serves. A plain typed table behind PostgREST, with the same :rows
-- listings, an index on the column we filter by, and an anonymous role PostgREST runs requests as.
\timing on
DROP TABLE IF EXISTS listings;
CREATE TABLE listings (
  id text PRIMARY KEY,
  address text NOT NULL,
  suburb text NOT NULL,
  price integer,
  bedrooms integer,
  status text CHECK (status IN ('active', 'sold', 'withdrawn')),
  listed_on date,
  updated_at timestamptz NOT NULL DEFAULT now()
);
INSERT INTO listings (id, address, suburb, price, bedrooms, status, listed_on)
SELECT 'l' || g, g || ' Bench Street', 'suburb_' || lpad((g % 200)::text, 3, '0'), 200000 + (g::bigint * 7919 % 2800000)::int,
       1 + g % 6, (ARRAY['active', 'sold', 'withdrawn'])[1 + g % 3], date '2020-01-01' + (g % 2000)
FROM generate_series(1, :rows) AS g;
CREATE INDEX listings_suburb_bedrooms ON listings (suburb, bedrooms);
DO $$ BEGIN IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'anon') THEN CREATE ROLE anon NOLOGIN; END IF; END $$;
GRANT USAGE ON SCHEMA public TO anon;
GRANT SELECT, INSERT, UPDATE ON listings TO anon;
VACUUM ANALYZE listings;
SELECT count(*) AS listings FROM listings;
