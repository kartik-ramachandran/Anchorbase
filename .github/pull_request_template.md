## What this changes

<!-- One or two sentences. Link the issue it closes: Closes #123 -->

## Why

## How it was tested

- [ ] `dotnet test` on SQLite
- [ ] `dotnet test` on PostgreSQL (`ANCHORBASE_TEST_PG` set), if it touches the database
- [ ] `node --check` on changed studio scripts, if any

## Checklist

- [ ] Data changes go through the one write path (permissions, approval if needed, the audit log). Nothing writes rows around it.
- [ ] New behaviour has a test.
- [ ] New settings are in the README's Configuration table, and in `deploy/helm/anchorbase/values.yaml` if a deployment needs them.
- [ ] Docs say what it does, in plain words.
- [ ] No keys, passwords or real data in the diff.
