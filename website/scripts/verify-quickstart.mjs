import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { loadRelease, quickstartArgs, quickstartFiles } from "./release.mjs";

const root = fileURLToPath(new URL("../", import.meta.url));
const config = JSON.parse(fs.readFileSync(path.join(root, "site.config.json"), "utf8"));
const release = loadRelease({
  tag: process.env.AOS_RELEASE_TAG,
  metadata: process.env.AOS_RELEASE_METADATA,
  repositoryUrl: config.repositoryUrl,
  cwd: path.resolve(root, ".."),
});
assert(release && process.argv[2], "Select a release and pass the path to its extracted aos executable.");

const aos = path.resolve(process.argv[2]);
const cwd = fs.mkdtempSync(path.join(os.tmpdir(), "aos-quickstart-"));
try {
  const run = (...args) => execFileSync(aos, args, { cwd, encoding: "utf8", timeout: 30_000 });
  const version = run("--version").trim();
  assert.equal(version, release.version, "The downloaded executable must match the selected release.");
  const files = new Map(quickstartFiles(release));
  for (const [file, text] of files) fs.writeFileSync(path.join(cwd, file), text);
  const output = run(...quickstartArgs);
  const answer = files.get("pinned.txt").trim();
  assert(answer && output.includes(answer), "The quickstart did not return the recorded answer.");
  assert(output.includes("Execution.Completed"), "The recorded sample did not complete successfully.");
  console.log(`Recorded quickstart passed using aos ${version}.`);
} finally {
  fs.rmSync(cwd, { recursive: true, force: true });
}
