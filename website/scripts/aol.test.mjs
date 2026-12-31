import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { aolText } from "./aol.mjs";
import { getStarted } from "./release.mjs";

const repository = fileURLToPath(new URL("../../", import.meta.url));
const site = { productName: "Agent4World", domain: "https://agent4world.com" };
const guide = "docs/language/aol-guide.md";
const reference = "docs/language/aol-reference.md";

function released(files) {
  return {
    version: "1.2.3", tag: "v1.2.3", commit: "abc123", repositoryUrl: "https://github.com/example/project",
    routes: new Map(Object.keys(files).map((file) => [file, `/documentation/${file.slice("docs/".length, -".md".length)}/`])),
    read: (file) => files[file],
  };
}

test("the page holds both released documents and names the release", () => {
  const text = aolText(released({ [guide]: "# Guide\r\n\r\nLearn it.\r\n", [reference]: "# Reference\n\nLook it up.\n" }), site);
  assert.match(text, /^# AOL for AI agents/);
  assert.ok(text.includes("https://agent4world.com/aol.txt"));
  assert.ok(text.includes("version 1.2.3"));
  assert.ok(text.includes("https://github.com/example/project/tree/abc123/docs/language"));
  assert.ok(text.indexOf("Learn it.") < text.indexOf("Look it up."));
  assert.ok(!text.includes("\r"));
});

test("links stay in the file or get a full address, and code is left alone", () => {
  const code = "```text\n[not a link](other.md)\n```";
  const text = aolText(released({
    [guide]: `# The guide\n\n[a](aol-reference.md) [b](aol-reference.md#key-words) [c](#here) [d](../other.md#x) [e](../../samples/a.aol) [f](https://example.com/)\n\n${code}\n`,
    [reference]: "# The reference\n\n[g](aol-guide.md)\n",
    "docs/other.md": "# Other\n",
  }), site);
  assert.ok(text.includes("[a](#the-reference) [b](#key-words) [c](#here) [d](https://agent4world.com/documentation/other/#x) "
    + "[e](https://github.com/example/project/blob/abc123/samples/a.aol) [f](https://example.com/)"));
  assert.ok(text.includes("[g](#the-guide)"));
  assert.ok(text.includes(code));
});

test("the page claims only what the released guide explains", () => {
  const text = aolText(released({ [guide]: "# Guide\n\n## Data\n\n```text\n## Traits\n```\n", [reference]: "# Reference\n" }), site);
  assert.match(text, /^- \*\*Data\.\*\*/m);
  assert.doesNotMatch(text, /\*\*(Traits|The application|Declaring an outcome contract)\.\*\*/);
});

test("the current guide still has every section the page can name", () => {
  const docs = Object.fromEntries([guide, reference].map((file) => [file, fs.readFileSync(path.join(repository, file), "utf8")]));
  const text = aolText(released(docs), site);
  const source = fs.readFileSync(fileURLToPath(new URL("./aol.mjs", import.meta.url)), "utf8");
  const named = Array.from(source.matchAll(/^ {2}\["([^"]+)", "/gm), (match) => match[1]);
  assert.equal(named.length, 11);
  for (const section of named) assert.ok(text.includes(`- **${section}.** `), `The guide has no section '${section}'.`);
  assert.ok(text.includes("What is not in the compiler yet"));
});

test("without a release or its AOL documents there is no page and no link to it", () => {
  assert.equal(aolText(null, site), null);
  assert.equal(aolText(released({ "docs/README.md": "# Docs\n" }), site), null);
  assert.doesNotMatch(getStarted(null), /aol\.txt/);
});
