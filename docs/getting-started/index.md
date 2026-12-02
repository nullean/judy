# Getting started

## Get the binary

judy is a command-line tool, `judy`, built as a native AOT binary (about 9 MB on macOS arm64) with no runtime to install. It
is not published to NuGet yet. Until the first release, build it from a checkout with the .NET 11 SDK:

```sh
dotnet build -c Release src/Nullean.Judy.Cli
export PATH="$PWD/.artifacts/bin/Nullean.Judy.Cli/release:$PATH"
judy --version
```

```text
0.1.0-alpha.0.8+c7179d34441799f1ae04e815ef67129bc98246f6
```

The rest of these docs assume `judy` is on your `PATH` and need nothing else but a shell.

## Sixty seconds, no cluster

A *judgement set* says which results are good for which query. A *target* is whatever answers the queries. The simplest
target is a TREC run file from an earlier system, so you can try everything without Elasticsearch. Make a folder and write
four files:

```sh
cat > fruit.judgements.yaml <<'EOF'
name: fruit
k: 5
gates:
  candidate: {ndcg@5: 0.9}
queries:
  - {id: q1, q: yellow fruit, ratings: {/banana: 3, /lemon: 2, /apple: 0}}
  - {id: q2, q: red fruit,    ratings: {/apple: 3, /cherry: 3, /banana: 0}}
  - {id: q3, q: citrus,       ratings: {/lemon: 3, /orange: 3}}
EOF
cat > baseline.run <<'EOF'
q1 Q0 /apple 1 9 base
q1 Q0 /lemon 2 8 base
q1 Q0 /banana 3 7 base
q2 Q0 /banana 1 9 base
q2 Q0 /apple 2 8 base
q2 Q0 /cherry 3 7 base
q3 Q0 /lemon 1 9 base
q3 Q0 /apple 2 8 base
EOF
cat > candidate.run <<'EOF'
q1 Q0 /banana 1 9 cand
q1 Q0 /lemon 2 8 cand
q2 Q0 /apple 1 9 cand
q2 Q0 /cherry 2 8 cand
q3 Q0 /lemon 1 9 cand
q3 Q0 /orange 2 8 cand
EOF
cat > judy.yaml <<'EOF'
targets:
  baseline:  {run: {file: baseline.run}}
  candidate: {run: {file: candidate.run}}
EOF
```

Grades run from 0 (irrelevant) to 3 (perfect). A run file's query ids (`q1`) are matched to the set's `id`s: leave the ids out
and judy keys the queries by their text, so nothing matches. Score the baseline:

```text
$ judy run fruit.judgements.yaml --target baseline
ran 3 queries against baseline in 0.0s
set fruit  target baseline  labels human
queries 3 (3 scorable)

all
  success@1  0.333
  success@3  1.000
  mrr@5      0.667
  ndcg@5     0.638
  recall@5   0.833
  err@5      0.573
  judged@5   0.467
…
wrote fruit.baseline.results.yaml
```

Then the candidate. The set holds a gate for it (`ndcg@5` of at least 0.9):

```text
$ judy run fruit.judgements.yaml --target candidate
…
gates
  ok   ndcg@5 1.000 >= 0.900
```

When a gate fails, judy says which one and exits with code 1:

```text
gates
  FAIL ndcg@5 0.638 < 0.800
  FAIL success@1 0.333 < 0.500
```

Compare the two results files:

```text
$ judy compare fruit.baseline.results.yaml fruit.candidate.results.yaml
ndcg@5: baseline -> candidate over 3 paired queries
  mean 0.638 -> 1.000  (+0.362)
  3 better, 0 same, 0 worse   p = 0.25 (not distinguishable from noise)

most improved
   +0.394  0.606 -> 1.000  yellow fruit
   +0.387  0.613 -> 1.000  citrus
   +0.307  0.693 -> 1.000  red fruit
```

All three queries improved, and judy still says three queries cannot prove it. That is the point of the paired test.

## Next

Run it on [real data against Elasticsearch](elasticsearch.md), or read how [judgement sets](../concepts/judgements.md) and
[targets](../concepts/targets.md) work.
