# judy

Search relevance judgements, ranking metrics and LLM relevance judging. Point it at a search endpoint or at
Elasticsearch (Query DSL or ES|QL), score a set of judged queries, and compare a baseline with a candidate.

**Status: scaffold.** The repository builds, tests and packs; the relevance features are not written yet. The plan is:

| Piece | What it will do |
|---|---|
| Judgement sets | Graded (0-3) YAML, with TREC qrels and run import and export, and importers for the older JSON and CSV formats |
| Metrics | Success@k, Precision/Recall@k, MRR, nDCG, ERR and Judged@k, overall and per tag |
| Targets | `http` (black box), `dsl`, `esql` and `builder` (your code emits the request), with every request recorded |
| `judy run` / `judy compare` | Scorecards, gates with an exit code, and paired per-query comparison with a significance test |
| LLM judge | EIS, Anthropic and OpenAI-compatible backends, a checked-in cache, and calibration against human labels |

## Develop

```sh
mise run setup   # restore the local .NET tools
mise run test    # build, then run every test project
mise run check   # formatting (curb) and workflow findings (zizmor)
```

The SDK version lives in `global.json`. Libraries target net10.0 and net11.0; the tool and the tests target net11.0.
