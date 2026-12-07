# Errors and surprising numbers

Start with the symptom. Each row says what it usually means and where to read more.

## Exit codes

| You see | It means | Read |
|---|---|---|
| exit 1 | a gate, a required rank or a comparison failed: the search is worse than you said it may be | [In CI](../workflow/ci.md) |
| exit 2 | you called it wrongly or a file is invalid. The message names the problem, for example `--format must be text, md or json.` or `The set has no queries.` | [Commands](../reference/commands.md) |
| exit 3 | a search failed (a cluster that is down, a bad key), or for `status` a cell could not run | [In CI](../workflow/ci.md#exit-codes) |

A failed search is never reported as a low score, so exit 3 means "fix the connection first".

## Numbers that look wrong

| You see | It usually means | What to do |
|---|---|---|
| `success@1` is 0 for the whole set | the ids in the set do not match the ids the target returns (a URL against a path, a trailing slash) | open one result and one rating side by side; see [Judgements](../concepts/judgements.md) |
| `N queries point at pages that are not in the index` (stale) | the rated page is gone or was renamed | fix or remove those queries; they count as misses until then. See [Triage](../workflow/triage.md) |
| a low score and a high `unjudged` share | results nobody rated count as not relevant | `judy triage`, then `judy judge` and `judy review`. See [The score looks wrong](score-looks-wrong.md) |
| `N queries could not be paired` in a comparison | a query failed or is missing on one side, so it is left out of the paired test | rerun the side that failed; see [Compare](../workflow/compare.md) |
| `p = 0.25` and "not distinguishable from noise" | the change is within what chance produces on this many queries | add queries before you believe it either way; see [Did my change help?](did-my-change-help.md) |
| a set runs on fewer targets than you expect | a set runs on the targets its gates name | [Status](../workflow/status.md#which-targets-a-set-runs-on) |
| `grade 0` labels a page that is plainly relevant | the model was wrong, or the intent was unclear | `judy review`, and use [calibration](calibrate-labels.md) to see where it errs |

## If it is none of these

Run `judy triage SET --target T`. It sorts every miss into a cause and prints the command to run next, and it sends no model call.
