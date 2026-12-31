import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { spawnSync } from "node:child_process";
import { DatabaseSync } from "node:sqlite";
import { test } from "node:test";
import { openLeads } from "./store.mjs";

const request = {
  name: "Test Visitor", email: "test@example.invalid", message: "Interested in a pilot.",
  ip: "192.0.2.1", referrer: "https://example.invalid", userAgent: "not stored",
};

function tempDir(t) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "agentos-leads-"));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  return dir;
}

test("the tracker refuses to collect leads until retention is set", (t) => {
  const filename = path.join(tempDir(t), "leads.sqlite");
  assert.throws(() => openLeads(filename, null), /Set the lead retention period/);
  assert.throws(() => openLeads(filename, 0), /positive whole number/);
  assert.equal(fs.existsSync(filename), false);
});

test("the tracker stores only submitted details and workflow metadata, and deletes expired records", (t) => {
  const filename = path.join(tempDir(t), "leads.sqlite");
  const day = 86_400_000;
  let time = Date.UTC(2026, 0, 1);
  const leads = openLeads(filename, 7, { now: () => time });
  try {
    assert.throws(() => leads.record("invalid", { ...request, email: "missing-address" }), /Invalid email/);
    assert.throws(() => leads.record("invalid", { ...request, message: "a".repeat(16_385) }), /Invalid message/);
    assert.equal(leads.record("form:old", request), true);
    const { name, email, message } = request;
    assert.deepEqual({ ...leads.list()[0] }, { id: "form:old", name, email, message, state: "new", receivedAt: time });
    assert.equal(leads.setState("form:old", "contacted"), true);
    assert.throws(() => leads.setState("form:old", "unknown"), /State must be/);
    time += 6 * day;
    assert.equal(leads.record("form:old", { ...request, message: "Retry must not overwrite." }), false);
    assert.equal(leads.list()[0].message, message);
    assert.equal(leads.list()[0].state, "contacted");
    assert.equal(leads.record("form:recent", request), true);
    assert.equal(leads.purge(), 0);

    time += day;
    assert.deepEqual(leads.list().map(({ id }) => id), ["form:recent"]);
    assert.equal(leads.setState("form:old", "closed"), false);
    assert.equal(leads.purge(), 1);
    assert.equal(leads.purge(), 0);
  } finally {
    leads.close();
  }
  const db = new DatabaseSync(filename, { readOnly: true });
  try {
    assert.deepEqual(db.prepare("SELECT delivery_id FROM leads").all().map(({ delivery_id }) => delivery_id), ["form:recent"]);
  } finally {
    db.close();
  }
});

test("a contact-service delivery can be recorded and operated across separate invocations", (t) => {
  const cwd = tempDir(t);
  fs.cpSync(new URL(".", import.meta.url), path.join(cwd, "leads"), { recursive: true });
  fs.mkdirSync(path.join(cwd, "scripts"));
  for (const file of ["contact.mjs", "html.mjs", "services.mjs"]) {
    fs.copyFileSync(new URL(`../scripts/${file}`, import.meta.url), path.join(cwd, "scripts", file));
  }
  fs.writeFileSync(path.join(cwd, "site.config.json"), '{"leadRetentionDays":7}');
  const env = { ...process.env, AOS_LEADS_DB: path.join(cwd, "leads.sqlite") };
  const run = (args, input = "") => {
    const result = spawnSync(process.execPath, ["--experimental-sqlite", "leads/cli.mjs", ...args], { cwd, env, input, encoding: "utf8" });
    assert.equal(result.status, 0, result.stderr);
    return result.stdout.trim();
  };
  assert.equal(run(["record", "form:request"], JSON.stringify(request)), "Recorded.");
  assert.equal(run(["record", "form:request"], JSON.stringify(request)), "Already recorded.");
  run(["state", "form:request", "closed"]);
  const [lead, ...others] = JSON.parse(run(["list"]));
  assert.equal(lead.state, "closed");
  assert.equal(lead.email, request.email);
  assert.equal(others.length, 0);
  assert.equal(run(["purge"]), "Deleted 0 expired lead record(s).");
});
