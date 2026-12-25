import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { escapeHtml } from "./html.mjs";
import { privacyContact, retentionDays } from "./contact.mjs";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const rootDir = path.resolve(__dirname, "..");
const distDir = process.argv[2] ? path.resolve(process.argv[2]) : path.join(rootDir, "dist");
const config = JSON.parse(fs.readFileSync(path.join(rootDir, "site.config.json"), "utf8"));

const requiredRoutes = [
  "/",
  "/how-it-works/",
  "/get-started/",
  "/documentation/",
  "/download/",
  "/security/",
  "/pilot/",
  "/contact/",
];

const errors = [];
function fail(msg) {
  errors.push(msg);
}

// 1. Verify public settings: each is a decided value or carries the [owner's decision] marker, never empty.
for (const key of ["productName", "pilotPrice", "supportPeriod"]) {
  if (typeof config[key] !== "string" || !config[key].trim()) {
    fail(`site.config.json '${key}' must be a decided value or the [owner's decision] marker.`);
  }
}
if (typeof config.productName === "string" && config.productName.includes("[owner's decision]")) {
  fail("site.config.json 'productName' is decided (AOS-Q-NAME-DOMAIN-POSITIONING) and must not carry the marker.");
}
let siteUrl = null;
try {
  siteUrl = new URL(config.domain);
} catch {
  // Reported below.
}
if (!siteUrl || siteUrl.protocol !== "https:" || siteUrl.pathname !== "/" || siteUrl.search || siteUrl.hash
  || siteUrl.hostname.endsWith(".invalid") || `${siteUrl.origin}` !== config.domain) {
  fail("site.config.json 'domain' must be the site's https origin, such as https://agent4world.com, with no path or trailing slash.");
}
try {
  privacyContact(config.contactAddress);
  retentionDays(config.leadRetentionDays);
} catch (error) {
  fail(error.message);
}

// 2. Verify sitemap.xml exists and lists every required route
const sitemapPath = path.join(distDir, "sitemap.xml");
if (!fs.existsSync(sitemapPath)) {
  fail("Missing dist/sitemap.xml");
}
const sitemapContent = fs.existsSync(sitemapPath) ? fs.readFileSync(sitemapPath, "utf8") : "";

function resolveInternalTarget(href) {
  const clean = decodeURIComponent(new URL(href, config.domain).pathname);
  const resolved = path.resolve(distDir, clean.slice(1), clean.endsWith("/") ? "index.html" : "");
  return resolved.startsWith(`${distDir}${path.sep}`) ? resolved : null;
}

// Include every generated page, even ones that were not in the original site navigation.
const htmlFiles = fs.existsSync(distDir) ? fs.readdirSync(distDir, { recursive: true })
  .filter((file) => file.endsWith(".html")) : [];
const htmlRoutes = new Map(htmlFiles.map((file) => {
  const urlPath = file.split(path.sep).map(encodeURIComponent).join("/");
  return [`/${urlPath.replace(/(^|\/)index\.html$/, "$1")}`, path.join(distDir, file)];
}));

for (const route of requiredRoutes) {
  if (!htmlRoutes.has(route)) fail(`Missing required page: ${route}`);
}

const sitemapLocations = new Set(Array.from(sitemapContent.matchAll(/<loc>(.*?)<\/loc>/g), (match) => match[1]));
for (const [route, htmlPath] of htmlRoutes) {
  const html = fs.readFileSync(htmlPath, "utf8");

  const titleMatch = html.match(/<title>([^<]+)<\/title>/i);
  if (!titleMatch || !titleMatch[1].trim()) {
    fail(`${route}: missing or empty <title>`);
  }

  const descMatch = html.match(/<meta\s+name="description"\s+content="([^"]+)"/i);
  if (!descMatch || !descMatch[1].trim()) {
    fail(`${route}: missing or empty <meta name="description">`);
  }

  const expectedLoc = escapeHtml(new URL(route, config.domain).toString());
  if (!sitemapLocations.delete(expectedLoc)) {
    fail(`sitemap.xml is missing entry for ${route} (${expectedLoc})`);
  }

  if (/<script\b/i.test(html)) {
    fail(`${route}: contains a <script> tag; static placeholder site must have zero scripts/third-party trackers.`);
  }

  if (/document\.cookie|Set-Cookie/i.test(html)) {
    fail(`${route}: references cookies.`);
  }

  // Only actual HTML attributes matter; Markdown code examples can contain links as text.
  const linkMatches = html.matchAll(/<[a-z][^>]*?\s(href|src)="([^"]+)"/gi);
  for (const match of linkMatches) {
    const [, attr, target] = match;
    if (/^(https?:\/\/|mailto:|#|\/\/)/i.test(target)) {
      if (attr.toLowerCase() === "src" || /^<link\b/i.test(match[0]) && !/^<link rel="canonical" /i.test(match[0])) {
        fail(`${route}: external asset is not allowed: ${target}`);
      }
      continue;
    }

    if (!target.startsWith("/")) {
      fail(`${route}: internal link must be root-relative: ${target}`);
      continue;
    }

    try {
      const resolved = resolveInternalTarget(target);
      if (!resolved || !fs.existsSync(resolved)) fail(`${route}: broken internal link '${target}'`);
    } catch {
      fail(`${route}: malformed internal link '${target}'`);
    }
  }

  if (route === "/") {
    if (!html.includes('href="/get-started/"')) fail("Home page must link to /get-started/");
    if (!html.includes('href="/contact/"')) fail("Home page must link to /contact/");
  }
}

for (const loc of sitemapLocations) fail(`sitemap.xml lists an unbuilt page: ${loc}`);

if (errors.length > 0) {
  console.error("Website verification FAILED:");
  for (const err of errors) console.error(`  - ${err}`);
  process.exit(1);
}

console.log(`Website verification PASSED: ${htmlRoutes.size} pages, metadata, sitemap, internal links, and zero scripts/cookies verified.`);
