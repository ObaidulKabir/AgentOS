import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
import { buildSite } from "./build.mjs";
import { contactDetails } from "./contact.mjs";

const config = JSON.parse(fs.readFileSync(new URL("../site.config.json", import.meta.url), "utf8"));

test("the built Contact and Security pages show the ADR-0054 routes and response targets", (t) => {
  const distDir = fs.mkdtempSync(path.join(os.tmpdir(), "agentos-contact-"));
  t.after(() => fs.rmSync(distDir, { recursive: true, force: true }));
  buildSite({ release: null, distDir });
  const contact = fs.readFileSync(path.join(distDir, "contact/index.html"), "utf8");
  const security = fs.readFileSync(path.join(distDir, "security/index.html"), "utf8");
  const rows = [...contact.matchAll(/<tr>(.*?)<\/tr>/gs)].map((match) => match[1]);
  for (const [label, url, target] of [
    ["General usage", config.discussionsUrl, "2 business days"],
    ["Bug report", config.issuesUrl, "2 business days"],
    ["Pilot, pricing", "#talk-to-us", "1 business day"],
    ["Security vulnerability", `${config.repositoryUrl}/security/advisories/new`, "Acknowledged in 2 business days"],
    ["Privacy or data", "#privacy", "As the law requires"],
  ]) {
    const row = rows.find((value) => value.includes(label));
    assert.ok(row?.includes(`href="${url}"`) && row.includes(target), label);
  }
  const policyLink = `href="${config.repositoryUrl}/blob/master/SECURITY.md"`;
  assert.ok(contact.includes(policyLink));
  assert.ok(security.includes(policyLink));
  assert.ok(security.includes(`${config.repositoryUrl}/security/advisories/new`));
  assert.match(contact, /id="talk-to-us"[\s\S]*form is not open yet/);
  assert.match(contact, /id="privacy"/);
  assert.doesNotMatch(contact, /<form\b|<script\b/);
});

test("the privacy notice reflects the configured contact and retention period", () => {
  const draft = contactDetails({ ...config, leadRetentionDays: null, contactAddress: "[owner's decision]" });
  assert.match(draft, /retention period is not yet set/);
  assert.match(draft, /privacy contact address has not been set/);
  const configured = contactDetails({ ...config, leadRetentionDays: 30, contactAddress: "privacy+site@example.invalid" });
  assert.match(configured, /deleted after 30 days/);
  assert.match(configured, /mailto:privacy%2Bsite@example\.invalid/);
  assert.throws(() => contactDetails({ ...config, leadRetentionDays: "30" }), /positive whole number/);
});

test("the opt-in build adds only the three-field form and first-party counter", (t) => {
  const buildRoot = fs.mkdtempSync(path.join(os.tmpdir(), "agentos-opt-in-"));
  t.after(() => fs.rmSync(buildRoot, { recursive: true, force: true }));
  const distDir = path.join(buildRoot, "dist");
  const contactConfig = { ...config, websiteServiceOrigin: "https://forms.agent4world.com" };
  buildSite({ release: null, distDir, contactConfig });
  const contact = fs.readFileSync(path.join(distDir, "contact/index.html"), "utf8");
  assert.match(contact, /<form method="post" action="https:\/\/forms\.agent4world\.com\/contact"/);
  const form = contact.match(/<form\b[\s\S]+?<\/form>/)[0];
  assert.deepEqual([...form.matchAll(/\bname="([^"]+)"/g)].map(([, field]) => field), ["name", "email", "message"]);
  assert.match(contact, /does not keep a copy/);
  const pages = fs.readdirSync(distDir, { recursive: true }).filter((entry) => entry.endsWith("index.html"));
  for (const file of pages) {
    const route = `/${file.replaceAll(path.sep, "/").replace(/index\.html$/, "")}`;
    const html = fs.readFileSync(path.join(distDir, file), "utf8");
    const scripts = html.match(/<script\b.*?<\/script>/g);
    assert.deepEqual(scripts, [`<script defer src="/page-stats.js" data-endpoint="https://forms.agent4world.com/page-view" data-page="${route}"></script>`]);
    if (route !== "/contact/") assert.doesNotMatch(html, /<form\b/);
  }
  assert.throws(() => contactDetails({ ...contactConfig, websiteServiceOrigin: "https://outside.test" }), /subdomain/);
  assert.throws(() => contactDetails({ ...contactConfig, contactAddress: "[owner's decision]" }), /Set contactAddress/);

  fs.writeFileSync(path.join(buildRoot, "site.config.json"), JSON.stringify(contactConfig));
  for (const [dir, files] of [["scripts", ["check.mjs", "contact.mjs", "html.mjs", "services.mjs"]], ["src", ["page-stats.js"]]]) {
    fs.mkdirSync(path.join(buildRoot, dir));
    for (const file of files) fs.copyFileSync(new URL(`../${dir}/${file}`, import.meta.url), path.join(buildRoot, dir, file));
  }
  const check = () => spawnSync(process.execPath, [path.join(buildRoot, "scripts/check.mjs")], { encoding: "utf8" });
  const good = check();
  assert.equal(good.status, 0, good.stderr);
  fs.appendFileSync(path.join(distDir, "index.html"), '<script src="https://outside.test/tracker.js"></script>');
  const bad = check();
  assert.equal(bad.status, 1, bad.stdout);
  assert.match(bad.stderr, /only the configured first-party page counter script/);
});

test("page statistics send only the canonical path and the external referring hostname", () => {
  const script = fs.readFileSync(new URL("../src/page-stats.js", import.meta.url), "utf8");
  const calls = [];
  for (const referrer of [
    "https://search.example/results?private=term#fragment",
    "https://agent4world.com/private-page/?identifier=123",
    "",
  ]) {
    runInNewContext(script, {
      URL, URLSearchParams, location: { origin: config.domain },
      document: { referrer, currentScript: { dataset: { endpoint: "https://forms.agent4world.com/page-view", page: "/contact/" } } },
      fetch: (endpoint, options) => {
        calls.push({ endpoint, ...options, body: Object.fromEntries(options.body) });
        return Promise.resolve();
      },
    });
  }
  assert.deepEqual(calls.map(({ body }) => body), [
    { page: "/contact/", referrer: "search.example" },
    { page: "/contact/", referrer: "" },
    { page: "/contact/", referrer: "" },
  ]);
  assert.ok(calls.every(({ credentials, referrerPolicy }) => credentials === "omit" && referrerPolicy === "no-referrer"));
});
