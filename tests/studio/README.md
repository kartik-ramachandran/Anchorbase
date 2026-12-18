# Studio browser tests

These tests open the studio in headless Chromium and click through it. Each one checks a feature from start to
finish: change sets, editing before approval, two-person approvals, bulk decisions and the keyboard, policies, the
kill switch, key pausing, undo, and agent activity. Every view is also opened on a desktop and a phone width.

They run against a live server. Each test makes its own project and deletes it afterwards.

```sh
# A server to test (any database will do):
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5390 \
  Anchorbase__AdminKey=some-long-random-key dotnet run --project src/Anchorbase.Api

# The tests:
cd tests/studio
npm install
npx playwright@1.57.0 install chromium     # once; or set CHROME to a Chromium you have
ANCHORBASE_URL=http://127.0.0.1:5390 ANCHORBASE_ADMIN_KEY=some-long-random-key npm test
```

CI runs them on every push (the `studio-browser` job in `.github/workflows/ci.yml`).
