import { execFile } from "node:child_process";
import fs from "node:fs";
import { createServer } from "node:http";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { fileURLToPath } from "node:url";
import { escapeHtml } from "../scripts/html.mjs";

const mailbox = /^[a-z0-9._%+][a-z0-9._%+-]*@[a-z0-9.-]+\.[a-z]{2,}$/i;
const host = /^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,62}$/i;
const maxBytes = 64 * 1024;
const fields = {
  "/contact": ["name", "email", "message"],
  "/page-view": ["page", "referrer"],
};

async function readForm(req, keys) {
  if (!/^application\/x-www-form-urlencoded(?:\s*;\s*charset=utf-8)?$/i.test(req.headers["content-type"] ?? "")) {
    return { status: 415 };
  }
  if (Number(req.headers["content-length"]) > maxBytes) return { status: 413 };
  const chunks = [];
  let bytes = 0;
  for await (const chunk of req.iterator({ destroyOnReturn: false })) {
    bytes += chunk.length;
    if (bytes > maxBytes) return { status: 413 };
    chunks.push(chunk);
  }
  const data = new URLSearchParams(Buffer.concat(chunks).toString("utf8"));
  if (data.size !== keys.length || keys.some((key) => data.getAll(key).length !== 1)) return { status: 400 };
  return { data: Object.fromEntries(keys.map((key) => [key, data.get(key)])) };
}

export function routesFromSitemap(xml, siteOrigin) {
  const routes = new Set();
  for (const [, loc] of xml.matchAll(/<loc>([^<]+)<\/loc>/g)) {
    const url = new URL(loc);
    if (url.origin !== siteOrigin || url.search || url.hash) throw new Error("Unexpected URL in website sitemap.");
    if (url.pathname.endsWith("/")) routes.add(url.pathname);
  }
  if (!routes.has("/") || !routes.has("/contact/")) throw new Error("Use the sitemap from the deployed site build.");
  return routes;
}

export function openCounts(filename) {
  const db = new DatabaseSync(filename);
  db.exec(`CREATE TABLE IF NOT EXISTS page_views (
    day TEXT NOT NULL, page TEXT NOT NULL, referrer TEXT NOT NULL, count INTEGER NOT NULL,
    PRIMARY KEY (day, page, referrer)
  ) STRICT`);
  const increment = db.prepare(`INSERT INTO page_views (day, page, referrer, count) VALUES (?, ?, ?, 1)
    ON CONFLICT (day, page, referrer) DO UPDATE SET count = count + 1`);
  const exists = db.prepare("SELECT 1 FROM page_views WHERE day = ? AND page = ? AND referrer = ?");
  const total = db.prepare("SELECT count(*) AS n FROM page_views WHERE day = ? AND page = ?");
  return {
    record(day, page, referrer) {
      // Bound the number of untrusted referrer labels per page/day. Keep counting overflow anonymously.
      if (referrer && !exists.get(day, page, referrer) && total.get(day, page).n >= 100) referrer = "(other)";
      increment.run(day, page, referrer);
    },
    close: () => db.close(),
  };
}

export function createWebsiteService({ siteOrigin, routes, sendMail, counts, now = () => new Date() }) {
  const ownHost = new URL(siteOrigin).hostname;
  let mailWindow = -1;
  let sentInWindow = 0;
  let sending = 0;
  return createServer({ headersTimeout: 10_000, requestTimeout: 15_000 }, async (req, res) => {
    res.setHeader("Cache-Control", "no-store");
    res.setHeader("X-Content-Type-Options", "nosniff");
    res.setHeader("Content-Security-Policy", "default-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'");
    const reply = (status, message) => {
      if (!req.complete) {
        res.setHeader("Connection", "close");
        req.resume();
      }
      res.writeHead(status, message ? { "Content-Type": "text/html; charset=utf-8" } : {});
      res.end(message ? `<!doctype html><html lang="en"><meta charset="utf-8"><title>Contact</title>
        <main><h1>${escapeHtml(message)}</h1><p><a href="${escapeHtml(siteOrigin)}/contact/#talk-to-us">Back to Contact</a></p></main></html>` : "");
    };

    try {
      const endpoint = req.url;
      if (!Object.hasOwn(fields, endpoint)) return reply(404);
      if (req.method !== "POST") return reply(405);
      if (req.headers.origin !== siteOrigin) return reply(403);
      if (endpoint === "/page-view") res.setHeader("Access-Control-Allow-Origin", siteOrigin);
      const { data, status } = await readForm(req, fields[endpoint]);
      if (!data) return reply(status, endpoint === "/contact" ? "Check your name, email and message and try again." : null);

      if (endpoint === "/page-view") {
        if (!routes.has(data.page)) return reply(400);
        const label = data.referrer.toLowerCase();
        const external = label.length <= 253 && host.test(label) && label !== ownHost && !label.endsWith(`.${ownHost}`);
        const referrer = external ? label : "";
        counts.record(now().toISOString().slice(0, 10), data.page, referrer);
        return reply(204);
      }

      const name = data.name.trim();
      const email = data.email.trim();
      const message = data.message.trim();
      if (!name || name.length > 120 || email.length > 254 || !mailbox.test(email) || !message || message.length > 4000) {
        return reply(400, "Check your name, email and message and try again.");
      }
      // Fixed-window limits cap outgoing mail without storing IPs or visitor identifiers.
      const minute = Math.floor(now().getTime() / 60_000);
      if (minute !== mailWindow) {
        mailWindow = minute;
        sentInWindow = 0;
      }
      if (sentInWindow >= 10 || sending >= 2) {
        res.setHeader("Retry-After", "60");
        return reply(429, "Too many requests right now. Please try again in a minute.");
      }
      sentInWindow++;
      sending++;
      try {
        await sendMail({ name, email, message });
      } finally {
        sending--;
      }
      return reply(200, "Thank you. Your message was sent.");
    } catch {
      return reply(503, req.url === "/contact" ? "We could not confirm delivery. Please try again later." : null);
    }
  });
}

export function makeMailSender({ program, from, to }) {
  const valid = (value) => typeof value === "string" && value === value.trim() && mailbox.test(value);
  if (!program || !path.isAbsolute(program) || !valid(from) || !valid(to)) {
    throw new Error("Set AOS_WEBSITE_SENDMAIL to an absolute path, and use valid sender and inbox addresses.");
  }
  return ({ name, email, message }) => new Promise((resolve, reject) => {
    const content = Buffer.from(`Name: ${name}\nEmail: ${email}\n\n${message}`, "utf8").toString("base64");
    const mail = [
      `From: ${from}`, `To: ${to}`, `Reply-To: ${email}`, "Subject: Agent4World website inquiry",
      "MIME-Version: 1.0", "Content-Type: text/plain; charset=UTF-8", "Content-Transfer-Encoding: base64",
      "", ...content.match(/.{1,76}/g), "",
    ].join("\r\n");
    const child = execFile(program, ["-i", "-f", from, to], { timeout: 10_000 }, (error) => error ? reject(error) : resolve());
    child.stdin.on("error", reject);
    child.stdin.end(mail);
  });
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const config = JSON.parse(fs.readFileSync(new URL("../site.config.json", import.meta.url), "utf8"));
  const sitemap = process.env.AOS_WEBSITE_SITEMAP;
  const countsFile = process.env.AOS_WEBSITE_COUNTS_DB;
  if (!sitemap || !path.isAbsolute(sitemap) || !countsFile || !path.isAbsolute(countsFile)) {
    throw new Error("Set AOS_WEBSITE_SITEMAP and AOS_WEBSITE_COUNTS_DB to absolute paths.");
  }
  const routes = routesFromSitemap(fs.readFileSync(sitemap, "utf8"), config.domain);
  const sendMail = makeMailSender({
    program: process.env.AOS_WEBSITE_SENDMAIL, from: process.env.AOS_WEBSITE_FROM, to: config.contactAddress,
  });
  process.umask(0o077);
  const counts = openCounts(countsFile);
  const server = createWebsiteService({ siteOrigin: config.domain, routes, sendMail, counts });
  server.on("close", counts.close);
  server.listen(Number(process.env.PORT ?? 8787), "127.0.0.1");
}
