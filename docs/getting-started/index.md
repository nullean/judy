# Getting started

## Get the binary

judy is a command-line tool, `judy`, built as a native AOT binary (about 13 MB on macOS arm64) with no runtime to install.
Install it from the channel you already use:

```sh
brew install nullean/tap/judy                 # macOS (Apple silicon) and Linux
npm install -g @nullean/judy                  # any OS; once: npx @nullean/judy version
dotnet tool install -g Nullean.Judy.Cli       # any OS; once: dotnet dnx Nullean.Judy.Cli --yes -- version
judy version
```

Debian, Ubuntu, Fedora and RHEL packages and plain archives (with `SHA256SUMS`) are on the
[releases page](https://github.com/nullean/judy/releases/latest). The macOS binary is signed and notarized.

To build it from a checkout instead, use the .NET 11 SDK:

```sh
dotnet build -c Release src/Nullean.Judy.Cli
export PATH="$PWD/.artifacts/bin/Nullean.Judy.Cli/release:$PATH"
```

On Node.js, see [Use judy from Node.js](node.md).

The rest of these docs assume `judy` is on your `PATH` and need nothing else but a shell.

## Pick a way in

| You have | Start with |
|---|---|
| an Elasticsearch index and you want to be walked through it | [Your first search, with judy guide](guide.md): one question at a time, from nothing to a measured search |
| an Elasticsearch index, data stream or alias (any of them) | [Run judy on your index](elasticsearch.md): a target is a query template, and WANDS is the example data |
| judgements but no cluster, or the output of another search system | [Offline mode](offline.md): score a TREC run file |
| no judgements | [Writing a first set](../llm/synthesize.md), then let [an LLM judge](../llm/index.md) fill the gaps |
