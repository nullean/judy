# judy

Measure, judge and improve your Elasticsearch search.

judy scores your search against queries that people have rated. It asks an LLM to rate the results nobody has rated, and it
tests every change before you ship it. This package is the `judy` command-line tool, a native AOT binary for Linux, Windows
and macOS (arm64), with a portable fallback for other platforms.

```sh
dotnet tool install --global Nullean.Judy.Cli
judy --help
```

Documentation: https://judy.nullean.net/. Source and issues: https://github.com/nullean/judy.
