#!/usr/bin/env bash
# Validates `judy tune --schema` against a real Turbopuffer account. It seeds a namespace it names itself (judy-validation-tune-<epoch>),
# runs a dry run and then a real tune, and checks what the unit tests can only assume:
#   - Turbopuffer accepts branch_from_namespace and a schema change on the branch,
#   - the live namespace's schema is unchanged afterwards (no --apply),
#   - no judy-tune-* branch is left behind,
#   - --apply writes the setting to the live namespace.
# It deletes its own namespace and nothing else. It spends a few cents (a flat $0.032 per branch). Needs TURBOPUFFER_API_KEY and
# TURBOPUFFER_REGION (mise.local.env), curl, jq and a built judy. Runs on bash 3.2.
set -euo pipefail
cd "$(dirname "$0")"
: "${TURBOPUFFER_API_KEY:?set TURBOPUFFER_API_KEY in mise.local.env}" "${TURBOPUFFER_REGION:?set TURBOPUFFER_REGION in mise.local.env}"
JUDY=${JUDY:-$PWD/../../.artifacts/bin/Nullean.Judy.Cli/release/judy}
NS="judy-validation-tune-$(date +%s)"
HOST="https://${TURBOPUFFER_REGION}.turbopuffer.com"
WORK="$(mktemp -d)"

api() { # method path [json body]
  if [ "$#" -ge 3 ]; then
    curl -fsS -X "$1" "$HOST$2" -H "Authorization: Bearer $TURBOPUFFER_API_KEY" -H 'Content-Type: application/json' -d "$3"
  else
    curl -fsS -X "$1" "$HOST$2" -H "Authorization: Bearer $TURBOPUFFER_API_KEY"
  fi
}
cleanup() { api DELETE "/v2/namespaces/$NS" >/dev/null 2>&1 || true; rm -rf "$WORK"; }
trap cleanup EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
stemming() { api GET "/v1/namespaces/$NS/metadata" | jq -r '.schema.title.full_text_search.stemming'; }
branches() { api GET "/v1/namespaces" | jq -r '[.namespaces[].id | select(startswith("judy-tune-"))] | length'; }

echo "== seed $NS"
api POST "/v2/namespaces/$NS" '{
  "upsert_rows": [
    {"id": 1, "title": "red running shoe"},
    {"id": 2, "title": "red dress"},
    {"id": 3, "title": "blue running shoes"},
    {"id": 4, "title": "garden hose"},
    {"id": 5, "title": "shoe rack"},
    {"id": 6, "title": "hose reel"}
  ],
  "schema": {"title": {"type": "string", "full_text_search": {"stemming": false}}}
}' | jq -c .status

cat >"$WORK/judy.yaml" <<YAML
connections:
  live: {backend: turbopuffer, region: "env:TURBOPUFFER_REGION", api_key: "env:TURBOPUFFER_API_KEY"}
targets:
  lexical:
    tpuf: {connection: live, namespace: $NS, file: lexical.json}
    schema_knobs: {title.stemming: [true]}
docs: {id: _id, title: title, text: [title]}
YAML
echo '{"rank_by":["title","BM25","{{query}}"],"limit":"{{size}}","include_attributes":["title"]}' >"$WORK/lexical.json"
# twenty queries that stemming helps (shoes finds "shoe", hoses finds "hose"), so a paired test can tell the gain from noise
{
  echo "name: tune-validation"; echo "k: 5"; echo "queries:"
  for i in $(seq 1 10); do
    echo "  - {id: s$i, q: shoes, ratings: {\"1\": 3, \"3\": 3, \"5\": 3}}"
    echo "  - {id: h$i, q: hoses, ratings: {\"4\": 3, \"6\": 3}}"
  done
} >"$WORK/set.judgements.yaml"
cd "$WORK"

echo "== dry run makes no branch"
"$JUDY" tune set.judgements.yaml --target lexical --schema --dry-run | tee dry.txt
grep -q "1 branches would be made" dry.txt || fail "the dry run did not list the branch"
[ "$(branches)" = "0" ] || fail "the dry run left a branch"

echo "== tune on a branch: the live schema must not change, and the branch must go"
"$JUDY" tune set.judgements.yaml --target lexical --schema --settle-seconds 120 | tee tune.txt
[ "$(stemming)" = "false" ] || fail "the live namespace's stemming changed without --apply"
[ "$(branches)" = "0" ] || fail "a judy-tune-* branch is left behind"
grep -q "title.stemming (now false)" tune.txt || fail "judy did not read the current setting"

echo "== --apply writes the setting to the live namespace"
"$JUDY" tune set.judgements.yaml --target lexical --schema --settle-seconds 120 --apply | tee apply.txt
grep -q "take title.stemming = true" apply.txt || fail "judy did not take stemming, which helps every query in this set"
grep -q "Applied to the live index" apply.txt || fail "judy did not say it applied the setting"
[ "$(stemming)" = "true" ] || fail "--apply did not change the live namespace"
[ "$(branches)" = "0" ] || fail "a judy-tune-* branch is left behind after --apply"
echo "OK"
