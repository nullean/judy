# Scenarios

Four scripts that run judy end to end against a Turbopuffer namespace loaded with [WANDS](../validation/wands). Each one
asserts the numbers and exit codes of one stage of the lifecycle:

| Stage | Proves |
|---|---|
| `01-bootstrap` | A vanilla request misses the queries a person actually types, and judy shows the score. |
| `02-llm-loop` | A model proposes requests, judy measures them, and one beats the starter on held-out queries. |
| `03-battle-harden` | A committed snapshot passes a good request and fails (exit 1) a request that got worse. |
| `04-diagnose` | `issues` and `why` explain a result you did not expect. |

```sh
export TURBOPUFFER_API_KEY=... TURBOPUFFER_REGION=... ANTHROPIC_API_KEY=...
JUDY=path/to/judy scenarios/run.sh        # all four, in order
mise run scenarios -- 02                  # one stage (and what it needs before it)
```

The stages share the work folder `$SCENARIO_WORKDIR` (default `$TMPDIR/judy-scenarios`). The namespace is read only; set
`SCENARIO_NAMESPACE` to use another. A run labels a few hundred documents with the LLM judge, which costs a few cents.
The model's proposals vary between runs, so stage 2 can fail on a bad draw: run it again before you suspect a bug.

## Recording

Each stage has a [reel](https://mpdreamz.github.io/reel) script beside it (`bootstrap.reel`, `llm-loop.reel`, `battle-harden.reel`,
`diagnose.reel`). Run `scenarios/run.sh` first so the work folder exists. The scripts restore the stage's starting state
themselves, inside `Hide ... Show`. The reel shell does not inherit your environment, so record a copy whose first hidden line
sources your Turbopuffer settings (`set -a; . /path/to/mise.local.env; set +a`). `Set WaitTimeout 300s` covers the model calls.
The scripts write `docs/media/NN-name.mp4` and `.gif`; the landing page also uses a `.jpg` poster per video (the last frame,
`ffmpeg -sseof -1 -i NN.mp4 -frames:v 1 NN.jpg`). `reel check` validates a script without recording.
