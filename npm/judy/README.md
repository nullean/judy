# @nullean/judy

judy measures search quality: judgement sets, ranking metrics, an LLM judge and CI gates. This package installs the native
`judy` binary. It needs no .NET runtime.

```sh
npx @nullean/judy --version
npm install --save-dev @nullean/judy   # then use `judy` in package.json scripts
```

The package picks one binary through `optionalDependencies`, as esbuild and Biome do: `@nullean/judy-darwin-arm64`,
`@nullean/judy-linux-x64`, `@nullean/judy-linux-arm64`, `@nullean/judy-win32-x64` and `@nullean/judy-win32-arm64`. Linux
needs glibc. Documentation: https://nullean.github.io/judy
