# Shared helpers for the scenarios. Source it; do not run it. bash 3.2 safe.
# Needs: judy on PATH or JUDY=path, TURBOPUFFER_API_KEY, TURBOPUFFER_REGION, ANTHROPIC_API_KEY,
# and the loaded WANDS namespace (default judy-wands; see validation/turbopuffer).
set -u
JUDY="${JUDY:-judy}"
NAMESPACE="${SCENARIO_NAMESPACE:-judy-wands}"
WORK="${SCENARIO_WORKDIR:-${TMPDIR:-/tmp}/judy-scenarios}"
SET=search

say() { printf '\n== %s\n' "$*"; }
fail() { printf 'FAIL: %s\n' "$*" >&2; exit 1; }
# expect_code N cmd...: run, print output, fail unless the exit code is N
expect_code() {
  want="$1"; shift
  out="$("$@" 2>&1)"; got=$?
  printf '%s\n' "$out"
  [ "$got" -eq "$want" ] || fail "'$*' exited $got, expected $want"
  LAST_OUT="$out"
}
expect_in() { printf '%s' "$LAST_OUT" | grep -Eq "$1" || fail "output does not match /$1/"; }
# ndcg_of: the ndcg@10 mean of a fresh run
ndcg_of() { "$JUDY" run "$SET.judgements.yaml" --target lexical --no-explain 2>&1 | awk '/ndcg@10/ {print $2; exit}'; }
gt() { awk -v a="$1" -v b="$2" 'BEGIN { exit !(a > b) }'; }

# typed:meant. A person types the start of a word; vanilla BM25 matches whole words, so it finds little.
PREFIX_QUERIES='bookc:bookcase
wooden bed fr:wooden bed frame
sectio:sectional
kids tabl:kids table
ottom:ottoman
night st:night stand
cabin:cabinet
shelv:shelving
coffee tab:coffee table
dinin:dining
sofa sl:sofa sleeper
patio um:patio umbrella'

workspace() {
  if [ -f "$WORK/judy.yaml" ]; then cd "$WORK" || exit 1; return; fi
  rm -rf "$WORK"; mkdir -p "$WORK"; cd "$WORK" || exit 1
  say "init a project for namespace $NAMESPACE"
  "$JUDY" init "$NAMESPACE" --backend turbopuffer >/dev/null || fail "judy init"
  [ -f judy.yaml ] || fail "no judy.yaml"
}
