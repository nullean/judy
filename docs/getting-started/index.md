# Getting started

## Get the binary

judy is a command-line tool, `judy`, built as a native AOT binary (about 13 MB on macOS arm64) with no runtime to install.
Install it as a .NET tool from NuGet:

```sh
dotnet tool install --global Nullean.Judy.Cli
judy --version
```

To build it from a checkout instead, use the .NET 11 SDK:

```sh
dotnet build -c Release src/Nullean.Judy.Cli
export PATH="$PWD/.artifacts/bin/Nullean.Judy.Cli/release:$PATH"
```

On Node.js, `npx @nullean/judy` installs the same binary; see [Use judy from Node.js](node.md).

The rest of these docs assume `judy` is on your `PATH` and need nothing else but a shell.

## Pick a way in

| You have | Start with |
|---|---|
| an Elasticsearch index and you want to be walked through it | [Your first search, with judy guide](guide.md): one question at a time, from nothing to a measured search |
| an Elasticsearch index, data stream or alias (any of them) | [Run judy on your index](elasticsearch.md): a target is a query template, and WANDS is the example data |
| judgements but no cluster, or the output of another search system | [Offline mode](offline.md): score a TREC run file |
| no judgements | [Writing a first set](../llm/synthesize.md), then let [an LLM judge](../llm/index.md) fill the gaps |
