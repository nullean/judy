# Use judy from Node.js

The npm package `@nullean/judy` installs the native `judy` binary. It needs no .NET runtime. A small launcher script starts
the binary and passes on its arguments, its output and its exit code.

```sh
npx @nullean/judy --version
```

To use judy in a project, add it as a development dependency and call it from `package.json` scripts:

```sh
npm install --save-dev @nullean/judy
```

```json
{
  "scripts": {
    "search:quality": "judy run search.judgements.yaml --target candidate"
  }
}
```

A [gate](../workflow/ci.md) that fails makes `judy` exit with code 1, so the script fails and the CI job stops.

## How npm picks the binary

The main package lists one binary package for each platform as an optional dependency. npm reads the `os`, `cpu` and `libc`
fields of each one and installs only the one that matches your machine. The launcher finds that package at run time.

```mermaid
flowchart LR
    main["@nullean/judy<br/>launcher"] --> pick{"npm install<br/>matches os, cpu, libc"}
    pick --> a["@nullean/judy-darwin-arm64"]
    pick --> b["@nullean/judy-linux-x64"]
    pick --> c["@nullean/judy-linux-arm64"]
    pick --> d["@nullean/judy-win32-x64"]
    pick --> e["@nullean/judy-win32-arm64"]
```

esbuild and Biome ship their binaries in the same way.

| Platform | Package |
|---|---|
| macOS on Apple silicon | `@nullean/judy-darwin-arm64` |
| Linux x64 with glibc | `@nullean/judy-linux-x64` |
| Linux arm64 with glibc | `@nullean/judy-linux-arm64` |
| Windows x64 | `@nullean/judy-win32-x64` |
| Windows arm64 | `@nullean/judy-win32-arm64` |

Two limits apply. Linux builds need glibc, so Alpine (musl) is not supported. macOS on Intel is not supported either.

## When the binary is missing

The launcher prints `the @nullean/judy-<platform> package is not installed` when npm skipped the binary package. This
happens when you install with `--omit=optional` or `--no-optional`, or when a lock file came from another platform. Install
again without those flags.

## Publishing the packages

A release packs the six packages every time. It publishes them to npm only when the repository variable `NPM_PUBLISH` is
`true`. The owner sets that after creating the `@nullean` scope and setting up trusted publishing for each package.
