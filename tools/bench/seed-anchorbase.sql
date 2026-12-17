-- Loads :rows listings straight into an Anchorbase project's records (no audit entries: the benchmark project's
-- audit chain will not verify). :project is the project id (made by new-project.ps1); rows get sequence numbers after the project's head (3).
\timing on
INSERT INTO "Records" ("ProjectId", "Collection", "Id", "DataJson", "Version", "Seq", "Deleted", "UpdatedAt", "UpdatedBy")
SELECT :'project', 'listings', 'l' || g,
       jsonb_build_object(
         'address', g || ' Bench Street',
         'suburb', 'suburb_' || lpad((g % 200)::text, 3, '0'),
         'price', 200000 + (g::bigint * 7919 % 2800000)::int,
         'bedrooms', 1 + g % 6,
         'status', (ARRAY['active', 'sold', 'withdrawn'])[1 + g % 3],
         'listed_on', to_char(date '2020-01-01' + (g % 2000), 'YYYY-MM-DD')),
       1, 3 + g, false, now(), 'bench'
FROM generate_series(1, :rows) AS g;
UPDATE "Projects" SET "LastSeq" = 3 + :rows WHERE "Id" = :'project';
VACUUM ANALYZE "Records";
SELECT count(*) AS records FROM "Records" WHERE "ProjectId" = :'project';
