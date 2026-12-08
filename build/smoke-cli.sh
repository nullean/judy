#!/usr/bin/env bash
# Smoke-tests an installed judy: copies the offline example to a temporary folder, then runs, compares and gates it.
# Usage: build/smoke-cli.sh <command that runs judy>...
#   build/smoke-cli.sh ./tool/judy
#   build/smoke-cli.sh dotnet dnx Nullean.Judy.Cli@1.2.3 --add-source ./feed --yes
# Runs on bash 3.2 (macOS) and Git Bash (Windows).
set -euo pipefail

if [ "$#" -eq 0 ]; then
  echo "usage: $0 <command that runs judy>..." >&2
  exit 2
fi

root="$(cd "$(dirname "$0")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cp "$root"/examples/offline/* "$work"/
cd "$work"

fail() { echo "SMOKE FAILED: $*" >&2; exit 1; }

# Runs judy with the given arguments; sets $out and $code.
run() {
  set +e
  out="$("$@" 2>&1)"
  code=$?
  set -e
  printf '$ %s\n%s\n[exit %s]\n' "$*" "$out" "$code"
}

# dnx reads --version as its own option (the package version), so only the installed tool can answer it.
if [ "$1" != "dotnet" ]; then
  run "$@" --version
  [ "$code" -eq 0 ] || fail "--version should exit 0"
  [ -n "$out" ] || fail "--version should print a version"
fi

run "$@" run fruit.judgements.yaml --target baseline --no-explain
case "$out" in *"ndcg@5"*) ;; *) fail "run should print a scorecard with ndcg@5" ;; esac
[ -e fruit.baseline.results.yaml ] || fail "run should write a results file"

run "$@" run fruit.judgements.yaml --target candidate
[ "$code" -eq 0 ] || fail "the candidate meets its gate, so run should exit 0"
case "$out" in *"in plain words"*) ;; *) fail "run should add the in plain words block" ;; esac

run "$@" compare fruit.baseline.results.yaml fruit.candidate.results.yaml
[ "$code" -eq 0 ] || fail "compare should exit 0"
case "$out" in *"3 better, 0 same, 0 worse"*) ;; *) fail "compare should report three better queries" ;; esac

# A baseline that falls short of the gate fails with exit code 1.
cat > gated.yaml <<'EOF_SET'
name: fruit
k: 5
gates:
  baseline: {ndcg@5: 0.99}
EOF_SET
sed -n '/^queries:/,$p' fruit.judgements.yaml >> gated.yaml
run "$@" run gated.yaml --target baseline
[ "$code" -eq 1 ] || fail "a breached gate should exit 1"
case "$out" in *"FAIL"*) ;; *) fail "a breached gate should print FAIL" ;; esac

# A query whose first relevant result ranks beyond its required rank fails the run with exit code 1.
# In baseline.run the first relevant result of q1 sits at rank 2.
cat > ranked.yaml <<'EOF_SET'
name: fruit
k: 5
queries:
  - {q: yellow fruit, id: q1, required_rank: 1, ratings: {/banana: 3, /lemon: 2}}
EOF_SET
run "$@" run ranked.yaml --target baseline --no-explain
[ "$code" -eq 1 ] || fail "a query that misses its required rank should exit 1"
case "$out" in *"required ranks: 1 of 1 queries missed"*) ;; *) fail "a missed required rank should be listed" ;; esac

# A required rank beyond k is an invalid set, so run exits 2 before it searches.
cat > deep.yaml <<'EOF_SET'
name: fruit
k: 2
required_rank: 5
queries:
  - {q: yellow fruit, id: q1, ratings: {/banana: 3}}
EOF_SET
run "$@" run deep.yaml --target baseline
[ "$code" -eq 2 ] || fail "a required rank beyond k should exit 2"
case "$out" in *"but k is 2"*) ;; *) fail "a required rank beyond k should name k" ;; esac

# A query with nothing judged relevant is not checked, and is not a miss.
cat > unjudged.yaml <<'EOF_SET'
name: fruit
k: 5
required_rank: 3
queries:
  - {q: yellow fruit, id: q1, ratings: {/banana: 3, /lemon: 2}}
  - {q: nothing judged, id: q9, ratings: {}}
EOF_SET
run "$@" run unjudged.yaml --target baseline --no-explain
[ "$code" -eq 0 ] || fail "an unjudged query should not fail the run"
case "$out" in *"not checked: nothing is judged relevant"*) ;; *) fail "an unjudged query should be reported as not checked" ;; esac

# A filtered run writes a partial results file, leaves the full one as it was and checks no gates.
cp fruit.baseline.results.yaml full.before
run "$@" run fruit.judgements.yaml --target baseline --query q1 --no-explain
[ "$code" -eq 0 ] || fail "a filtered run that meets its required ranks should exit 0"
[ -e fruit.baseline.partial.results.yaml ] || fail "a filtered run should write a partial results file"
cmp -s full.before fruit.baseline.results.yaml || fail "a filtered run must not change the full results file"
case "$(cat fruit.baseline.partial.results.yaml)" in *"filtered: true"*) ;; *) fail "the partial results file should say it is filtered" ;; esac
run "$@" run gated.yaml --target baseline --tag words:2
[ "$code" -eq 0 ] || fail "a filtered run should not check the gates"
case "$out" in *"gates hold for the whole set"*) ;; *) fail "a filtered run should say that gates are not checked" ;; esac
run "$@" run ranked.yaml --target baseline --query q1 --no-explain
[ "$code" -eq 1 ] || fail "a filtered run should still check required ranks"

# --failed runs only what failed; a results file without failures runs nothing.
run "$@" run ranked.yaml --target baseline --no-explain
run "$@" run ranked.yaml --target baseline --failed ranked.baseline.results.yaml --no-explain
[ "$code" -eq 1 ] || fail "--failed should rerun the query that missed its required rank"
[ -e ranked.baseline.partial.results.yaml ] || fail "--failed should write a partial results file"
run "$@" run fruit.judgements.yaml --target candidate --failed fruit.candidate.results.yaml
[ "$code" -eq 0 ] || fail "--failed with no failures should exit 0"
case "$out" in *"no failed queries in fruit.candidate.results.yaml"*) ;; *) fail "--failed with no failures should say so" ;; esac

# An unknown id, an unknown tag and a mode tag are usage errors.
run "$@" run fruit.judgements.yaml --target baseline --query nosuchquery
[ "$code" -eq 2 ] || fail "an unknown query id should exit 2"
case "$out" in *"nosuchquery"*) ;; *) fail "an unknown query id should be named" ;; esac
run "$@" run fruit.judgements.yaml --target baseline --tag mode:lexical
[ "$code" -eq 2 ] || fail "a mode tag should exit 2"

# why needs an index to ask: a run-file target exits 2 and says so, before any cluster call.
run "$@" why fruit.judgements.yaml --target baseline --query q1
[ "$code" -eq 2 ] || fail "why on a run-file target should exit 2"
case "$out" in *"judy why works on dsl and builder targets"*) ;; *) fail "why should say which targets it works on" ;; esac

# Grade recorded answers, with no model: q1 recalls half of its relevant pages, and q2 cites a page outside its context.
cat > answers.set.yaml <<'EOF_SET'
name: fruit
k: 5
gates:
  candidate: {recall: 0.6, citations: 0.9, ndcg@5: 0.99}
queries:
  - {q: yellow fruit, id: q1, must_include: [it is yellow], ratings: {/banana: 3, /lemon: 2, /apple: 0}}
  - {q: red fruit, id: q2, ratings: {/apple: 3, /cherry: 3}}
  - {q: moon fruit, id: q3, answerable: false}
EOF_SET
cat > answers.candidate.answers.yaml <<'EOF_ANS'
set: fruit
target: candidate
model: example-1
answers:
  - {query: q1, answer: Bananas are yellow., citations: [/banana], context: [{id: /banana}]}
  - {query: q2, answer: Apples and cherries., citations: [/apple, /plum], context: [{id: /apple}, {id: /cherry}]}
  - {query: q3, answer: There is no moon fruit., context: []}
EOF_ANS
run "$@" grade answers.set.yaml --answers answers.candidate.answers.yaml --no-llm
[ "$code" -eq 1 ] || fail "grade should exit 1 when a gate on an answer metric is breached"
case "$out" in *"FAIL citations 0.500 < 0.900"*) ;; *) fail "grade should print the breached citations gate" ;; esac
case "$out" in *"ok   recall 0.750 >= 0.600"*) ;; *) fail "grade should print the recall gate that passed" ;; esac
case "$out" in *"red fruit: /plum"*) ;; *) fail "grade should name the citation that is not in the context" ;; esac
case "$out" in *"ndcg"*) fail "grade must not check ranking gates" ;; esac
[ -e answers.set.candidate.grade.results.yaml ] || fail "grade should write a grade results file"
# the same set runs as before: run ignores the gates on answer metrics
run "$@" run answers.set.yaml --target candidate --no-explain
[ "$code" -eq 0 ] || fail "run should ignore gates on answer metrics"
case "$out" in *"recall 0."*|*"citations"*) fail "run must not print answer gates" ;; esac
# the answers file is found beside the set when exactly one fits
cp answers.candidate.answers.yaml answers.set.candidate.answers.yaml
run "$@" grade answers.set.yaml --query q1 --format json --no-llm
[ "$code" -eq 0 ] || fail "a filtered grade should exit 0"
case "$out" in *'"model": "example-1"'*) ;; *) fail "grade should infer the answers file and print json" ;; esac
[ -e answers.set.candidate.partial.grade.results.yaml ] || fail "a filtered grade should write a partial file"
# the LLM grader counts its calls and sends nothing with --dry-run: q1 has one fact and q3 one question
run "$@" grade answers.set.yaml --dry-run --provider openai --model smoke-model
[ "$code" -eq 0 ] || fail "a grade dry run should exit 0"
case "$out" in *"2 facts, claims, questions, answers and citations need a grade, which takes up to 2 calls to smoke-model. Nothing was sent."*) ;; *) fail "a grade dry run should count the calls" ;; esac
[ ! -e answers.set.grades.yaml ] || fail "a grade dry run must write no grades file"
# a missing answer is an error: exit 3
cat > answers.missing.answers.yaml <<'EOF_ANS'
target: candidate
answers:
  - {query: q1, answer: Bananas., context: [{id: /banana}]}
EOF_ANS
run "$@" grade answers.set.yaml --answers answers.missing.answers.yaml --no-llm
[ "$code" -eq 3 ] || fail "a missing answer should exit 3"
case "$out" in *"no answer recorded"*) ;; *) fail "a missing answer should be listed" ;; esac
# an invalid answers file is a usage error
printf 'target: candidate\nanswers:\n  - {query: q1}\n' > answers.bad.answers.yaml
run "$@" grade answers.set.yaml --answers answers.bad.answers.yaml --no-llm
[ "$code" -eq 2 ] || fail "an invalid answers file should exit 2"

run "$@" run fruit.judgements.yaml --target nosuchtarget
[ "$code" -eq 2 ] || fail "an unknown target should exit 2"

echo "smoke ok"
