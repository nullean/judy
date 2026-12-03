#!/usr/bin/env node
// Launches the native judy binary from the platform package that npm installed for this machine.
"use strict";

const { spawnSync } = require("node:child_process");
const os = require("node:os");

const platform = `${process.platform}-${process.arch}`;
const supported = ["darwin-arm64", "linux-x64", "linux-arm64", "win32-x64", "win32-arm64"];
const exe = process.platform === "win32" ? "judy.exe" : "judy";

function fail(message) {
  process.stderr.write(`judy: ${message}\n`);
  process.exit(1);
}

if (!supported.includes(platform)) {
  fail(`no native build for ${platform}. Supported: ${supported.join(", ")}.`);
}

let binary;
try {
  binary = require.resolve(`@nullean/judy-${platform}/bin/${exe}`);
} catch {
  fail(
    `the @nullean/judy-${platform} package is not installed. ` +
      "Reinstall without --no-optional or --omit=optional. " +
      "On Linux, judy needs glibc; musl (Alpine) is not supported."
  );
}

const result = spawnSync(binary, process.argv.slice(2), { stdio: "inherit" });

if (result.error) fail(`cannot run ${binary}: ${result.error.message}`);
if (result.signal) {
  // Report the signal the way a shell does, so a caller sees the same exit status as for the binary itself.
  process.exit(128 + (os.constants.signals[result.signal] || 0));
}
process.exit(result.status === null ? 1 : result.status);
