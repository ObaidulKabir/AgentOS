import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { once } from "node:events";
import { test } from "node:test";
import { DatabaseSync } from "node:sqlite";
import { createWebsiteService, openCounts, routesFromSitemap } from "./server.mjs";

const siteOrigin = "https://agent4world.test";
const routes = routesFromSitemap(`<loc>${siteOrigin}/</loc><loc>${siteOrigin}/contact/</loc>
  <loc>${siteOrigin}/llms.txt</loc>`, siteOrigin);

async function fixture(t) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "agentos-website-service-"));
  const dbPath = path.join(dir, "counts.sqlite");
  const counts = openCounts(dbPath);
  const deliveries = [];
  let rejectMail = false;
  const server = createWebsiteService({
    siteOrigin, routes, counts, now: () => new Date("2026-09-25T01:02:00Z"),
    sendMail: async (data) => {
      if (rejectMail) throw new Error("transport failure");
      deliveries.push(data);
    },
  }).listen(0, "127.0.0.1");
  await once(server, "listening");
  t.after(async () => {
    await new Promise((resolve) => server.close(resolve));
    counts.close();
    fs.rmSync(dir, { recursive: true, force: true });
  });
  return {
    deliveries, counts, failMail: () => { rejectMail = true; },
    post: (endpoint, data, origin = siteOrigin) => fetch(`http://127.0.0.1:${server.address().port}${endpoint}`, {
      method: "POST",
      headers: { Origin: origin },
      body: new URLSearchParams(data),
    }),
    stored: () => {
      const read = new DatabaseSync(dbPath, { readOnly: true });
      try {
        return read.prepare("SELECT * FROM page_views ORDER BY page, referrer").all()
          .map((row) => ({ ...row }));
      } finally {
        read.close();
      }
    },
  };
}

test("mail is sent with the three fields only; confirmation follows successful delivery", async (t) => {
  const { post, deliveries, failMail, stored } = await fixture(t);
  const submission = { name: "Synthetic Sender", email: "sender@example.test", message: "Hello\n\tWorld" };
  const response = await post("/contact", submission);
  assert.equal(response.status, 200);
  assert.match(await response.text(), /Thank you\. Your message was sent\./);
  assert.equal(response.headers.get("set-cookie"), null);
  assert.equal(response.headers.get("cache-control"), "no-store");
  assert.deepEqual(deliveries, [submission]);
  assert.deepEqual(stored(), []);

  failMail();
  const unavailable = await post("/contact", submission);
  assert.equal(unavailable.status, 503);
  assert.doesNotMatch(await unavailable.text(), /Your message was sent|transport failure|Synthetic Sender/);
});

test("the public relay rejects wrong origins and invalid input, and bounds outgoing mail", async (t) => {
  const { post, deliveries } = await fixture(t);
  const data = { name: "Sender", email: "sender@example.test", message: "Hello" };
  assert.equal((await post("/contact", data, "https://elsewhere.test")).status, 403);
  assert.equal((await post("/contact", { ...data, extra: "unexpected" })).status, 400);
  assert.equal((await post("/contact", { ...data, email: "s@example.test\r\nbad" })).status, 400);
  assert.equal((await post("/contact", { ...data, message: "x".repeat(65_536) })).status, 413);
  for (let i = 0; i < 10; i++) assert.equal((await post("/contact", data)).status, 200);
  assert.equal((await post("/contact", data)).status, 429);
  assert.equal(deliveries.length, 10);
});

test("page views count only published pages and retain daily aggregates without cookies", async (t) => {
  const { post, stored } = await fixture(t);
  assert.equal((await post("/page-view", { page: "/missing/", referrer: "" })).status, 400);
  assert.equal((await post("/page-view", { page: "/", referrer: "" }, "null")).status, 403);
  const view = await post("/page-view", { page: "/", referrer: "Search.example" });
  assert.equal(view.status, 204);
  assert.equal(view.headers.get("access-control-allow-origin"), siteOrigin);
  assert.equal(view.headers.get("set-cookie"), null);
  assert.equal((await post("/page-view", { page: "/", referrer: "search.example" })).status, 204);
  assert.equal((await post("/page-view", { page: "/contact/", referrer: "agent4world.test" })).status, 204);
  assert.deepEqual(stored(), [
    { day: "2026-09-25", page: "/", referrer: "search.example", count: 2 },
    { day: "2026-09-25", page: "/contact/", referrer: "", count: 1 },
  ]);
});

test("high-cardinality referrers are grouped instead of growing the database unbounded per page/day", async (t) => {
  const { counts, stored } = await fixture(t);
  for (let i = 0; i < 105; i++) counts.record("2026-09-25", "/", `site${i}.test`);
  const records = stored();
  assert.equal(records.length, 101);
  assert.equal(records.find((row) => row.referrer === "(other)").count, 5);
  assert.equal(records.reduce((sum, row) => sum + row.count, 0), 105);
});
