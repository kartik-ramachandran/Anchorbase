#!/usr/bin/env bash
# The 60-second demo: an agent asks to 10x a customer's credit limit, a person says no, and then someone goes around them both.
# Run it with: docker compose run --rm demo          (add -e FAST=1 to skip the pauses)
# Each run makes a new project, so run it as often as you like.
set -euo pipefail

api=${ANCHORBASE_URL:-http://localhost:5310}
studio=${ANCHORBASE_STUDIO:-$api}
admin=${ANCHORBASE_ADMIN_KEY:-dev-admin-key}
db=${DATABASE_URL:-postgres://anchorbase:anchorbase-dev@127.0.0.1:5433/anchorbase}

bold=$'\e[1m' dim=$'\e[2m' red=$'\e[31m' green=$'\e[32m' yellow=$'\e[33m' cyan=$'\e[36m' off=$'\e[0m'
pause() { [[ -n "${FAST:-}" ]] || sleep "${1:-3}"; }
step() { pause; printf '\n%s%s%s\n' "$bold$cyan" "$1" "$off"; pause 1; }
say() { printf '  %s\n' "$1"; }

# call METHOD PATH KEY [JSON]: the response body. Fails on an HTTP error unless it is one the demo expects.
call() {
  local body
  if ! body=$(curl -sS --fail-with-body -X "$1" "$api$2" -H "Authorization: Bearer $3" -H 'Content-Type: application/json' ${4:+--data "$4"}); then
    printf '\n%sThe demo could not go on:%s %s %s answered: %s\n' "$red" "$off" "$1" "$2" "$body" >&2
    return 1
  fi
  printf '%s' "$body"
}

# mcp TOOL ARGUMENTS: calls a tool the way an AI agent does, and returns its answer.
mcp() {
  jq -nc --arg t "$1" --argjson a "$2" '{jsonrpc:"2.0",id:1,method:"tools/call",params:{name:$t,arguments:$a}}' |
    curl -sS --fail-with-body "$api/mcp" -H "Authorization: Bearer $agent" -H 'Content-Type: application/json' \
      -H 'Accept: application/json, text/event-stream' --data @- |
    sed -n 's/^data: //p' | jq -r '.result.content[0].text'
}

dollars() { jq -r '.data.credit_limit' | sed -E ':a; s/([0-9])([0-9]{3})(,|$)/\1,\2\3/; ta; s/^/$/'; }

# ------------------------------------------------------------------------------------------------ Getting ready
printf '%sAnchorbase: let AI agents change your business data, safely.%s\n' "$bold" "$off"
for i in $(seq 60); do
  curl -sf "$api/health" >/dev/null 2>&1 && break
  [[ $i == 1 ]] && say "${dim}Waiting for Anchorbase to start…$off"
  [[ $i == 60 ]] && { say "${red}Nothing is answering at $api. Start it with: docker compose up -d$off"; exit 1; }
  sleep 1
done

created=$(call POST /v1/projects "$admin" '{"name":"Billing demo"}')
project=$(jq -r .project.id <<<"$created")
owner=$(jq -r .ownerKey.secret <<<"$created")
p=/v1/projects/$project
rows=$p/collections/customers/records

call POST "$p/packs/billing/install" "$owner" >/dev/null
call POST "$rows" "$owner" '{"id":"CUS-118","data":{"name":"Harbour Foods Ltd","country":"NZ","segment":"mid_market","credit_limit":5000,"currency":"NZD","status":"active"}}' >/dev/null
agent=$(call POST "$p/keys" "$owner" '{"name":"billing agent","kind":"agent","role":"billing/billing-assistant"}' | jq -r .secret)

# ------------------------------------------------------------------------------------------------ The story
step '1. Harbour Foods has a $5,000 credit limit. An AI agent wants to make it $50,000.'
say "${dim}submit_change(CUS-118, credit_limit: 50000)$off"
answer=$(mcp submit_change '{"collection":"customers","operation":"update","id":"CUS-118","data":{"credit_limit":50000},"reason":"The customer asked for a higher limit before a large order"}')
proposal=$(jq -r .proposal.id <<<"$answer")
say "Agent was told:    $yellow$(jq -r .status <<<"$answer")$off"
say "Credit limit:      $(call GET "$rows/CUS-118" "$owner" | dollars)"

step '2. The agent tries to approve its own change.'
refused=$(curl -sS -X POST "$api$p/proposals/$proposal/approve" -H "Authorization: Bearer $agent" -H 'Content-Type: application/json' --data '{}')
say "Refused:           $red$(jq -r .message <<<"$refused")$off"

step '3. A person looks, and says no.'
call POST "$p/proposals/$proposal/reject" "$owner" '{"note":"Only three months of payment history"}' >/dev/null
say "Rejected:          Only three months of payment history"
say "Credit limit:      $(call GET "$rows/CUS-118" "$owner" | dollars)"
say "Agent, and why:    $(mcp list_my_proposals '{}' | jq -r 'if type=="array" then .[0] else .proposals[0] end | "\(.status): \(.decisionNote)"')"

step '4. So someone with the database password goes around everyone.'
sql="UPDATE \"Records\" SET \"DataJson\" = jsonb_set(\"DataJson\", '{credit_limit}', '50000') WHERE \"ProjectId\" = '$project' AND \"Id\" = 'CUS-118'"
say "${dim}psql: UPDATE … SET credit_limit = 50000 WHERE id = 'CUS-118'$off"
# Each project has a database of its own (ab_<project id>_…) when the server may create databases; else the shared one.
own=$(psql -tA "$db" -c "SELECT datname FROM pg_database WHERE datname LIKE 'ab_${project#prj_}_%' LIMIT 1")
target=$db
[[ -n "$own" ]] && target="${db%/*}/$own"
psql -q "$target" -c "$sql"
say "Now the limit is:  $red$(call GET "$rows/CUS-118" "$owner" | dollars)$off   No approval. No log entry. It worked."

step '5. Anchorbase checks every row against its audit log.'
check=$(call GET "$p/audit/verify" "$owner")
if [[ $(jq -r .valid <<<"$check") == true ]]; then
  say "${red}It found nothing. That should not happen.$off"
  exit 1
fi
jq -r '.rows.problems[] | "\(.collection)/\(.id)|\(.problem)"' <<<"$check" | while IFS='|' read -r row problem; do
  say "${red}${bold}CAUGHT$off  $row: $problem"
done

pause
printf '\n%sSee it yourself:%s open %s/app?key and paste this key, then look at Audit log.\n' "$bold$green" "$off" "$studio"
say "$owner"
printf '\n%sLet your own agent try:%s\n' "$bold$green" "$off"
say "claude mcp add --transport http anchorbase $studio/mcp --header \"Authorization: Bearer $agent\""
