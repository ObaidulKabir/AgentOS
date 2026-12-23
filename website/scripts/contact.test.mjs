import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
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
