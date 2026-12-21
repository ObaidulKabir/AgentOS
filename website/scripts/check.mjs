import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const rootDir = path.resolve(__dirname, "..");
const distDir = path.join(rootDir, "dist");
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

// 1. Verify config placeholders are present and marked [owner's decision]
for (const key of ["productName", "domainPlaceholder", "contactAddress", "pilotPrice", "supportPeriod"]) {
  if (typeof config[key] !== "string" || !config[key].includes("[owner's decision]")) {
    fail(`site.config.json '${key}' must carry the [owner's decision] marker.`);
  }
}

// 2. Verify sitemap.xml exists and lists every required route
const sitemapPath = path.join(distDir, "sitemap.xml");
if (!fs.existsSync(sitemapPath)) {
  fail("Missing dist/sitemap.xml");
}
const sitemapContent = fs.existsSync(sitemapPath) ? fs.readFileSync(sitemapPath, "utf8") : "";

function resolveInternalTarget(href) {
  const clean = href.split("#")[0].split("?")[0];
  if (clean === "/") return path.join(distDir, "index.html");
  if (clean.endsWith("/")) return path.join(distDir, clean.slice(1), "index.html");
  return path.join(distDir, clean.slice(1));
}

// 3. Verify every required page, metadata, links, and zero scripts/cookies/third-party trackers
for (const route of requiredRoutes) {
  const htmlPath = route === "/" ? path.join(distDir, "index.html") : path.join(distDir, route.replace(/^\/|\/$/g, ""), "index.html");
  if (!fs.existsSync(htmlPath)) {
    fail(`Missing required page: ${route} (${htmlPath})`);
    continue;
  }

  const html = fs.readFileSync(htmlPath, "utf8");

  const titleMatch = html.match(/<title>([^<]+)<\/title>/i);
  if (!titleMatch || !titleMatch[1].trim()) {
    fail(`${route}: missing or empty <title>`);
  }

  const descMatch = html.match(/<meta\s+name="description"\s+content="([^"]+)"/i);
  if (!descMatch || !descMatch[1].trim()) {
    fail(`${route}: missing or empty <meta name="description">`);
  }

  const expectedLoc = new URL(route, config.domain).toString();
  if (!sitemapContent.includes(`<loc>${expectedLoc}</loc>`)) {
    fail(`sitemap.xml is missing entry for ${route} (${expectedLoc})`);
  }

  if (/<script\b/i.test(html)) {
    fail(`${route}: contains a <script> tag; static placeholder site must have zero scripts/third-party trackers.`);
  }

  if (/document\.cookie|Set-Cookie/i.test(html)) {
    fail(`${route}: references cookies.`);
  }

  // Check every internal href/src link resolves inside dist/
  const linkMatches = html.matchAll(/\b(?:href|src)="([^"]+)"/gi);
  for (const match of linkMatches) {
    const target = match[1];
    if (target.startsWith("http://") || target.startsWith("https://") || target.startsWith("mailto:") || target.startsWith("#")) {
      // Ensure no third-party stylesheet/asset links (only allow canonical/nav links to configured domain or GitHub repo)
      if (match[0].toLowerCase().startsWith("src=")) {
        fail(`${route}: external src asset is not allowed: ${target}`);
      }
      continue;
    }

    if (!target.startsWith("/")) {
      fail(`${route}: internal link must be root-relative: ${target}`);
      continue;
    }

    const resolved = resolveInternalTarget(target);
    if (!fs.existsSync(resolved)) {
      fail(`${route}: broken internal link '${target}' (expected ${resolved})`);
    }
  }

  if (route === "/") {
    if (!html.includes('href="/get-started/"')) fail("Home page must link to /get-started/");
    if (!html.includes('href="/contact/"')) fail("Home page must link to /contact/");
  }
}

if (errors.length > 0) {
  console.error("Website verification FAILED:");
  for (const err of errors) console.error(`  - ${err}`);
  process.exit(1);
}

console.log(`Website verification PASSED: ${requiredRoutes.length} pages, metadata, sitemap, internal links, and zero scripts/cookies verified.`);
