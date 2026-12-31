import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { escapeHtml } from "./html.mjs";
import { privacyContact, retentionDays } from "./contact.mjs";
import { serviceOrigin, statsScript, statsTag } from "./services.mjs";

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
let service = null;
try {
  privacyContact(config.contactAddress);
  retentionDays(config.leadRetentionDays);
  service = serviceOrigin(config);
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

// Every page names these icons (AOS-REQ-WEBSITE-LOGO-AND-ICON AC-2), each a file of this site of the right kind and size.
const iconRules = [
  { rel: "icon", type: "image/svg+xml", what: "SVG browser-tab icon" },
  { rel: "icon", type: "image/png", sizes: "32x32", what: "32 px PNG browser-tab icon" },
  { rel: "apple-touch-icon", sizes: "180x180", what: "180 px home-screen icon" },
];
const iconFileProblems = new Map();

function attributesOf(tag) {
  return Object.fromEntries(Array.from(tag.matchAll(/\s([a-z][a-z-]*)="([^"]*)"/gi), ([, name, value]) => [name.toLowerCase(), value]));
}

function iconFileProblem(href, sizes) {
  const key = `${href} ${sizes ?? ""}`;
  if (iconFileProblems.has(key)) return iconFileProblems.get(key);
  let problem = null;
  if (/^([a-z][a-z0-9+.-]*:|\/\/)/i.test(href)) {
    problem = `names an icon from another site: ${href}`;
  } else if (!href.startsWith("/")) {
    problem = `names an icon by a path that is not root-relative: ${href}`;
  } else {
    const file = resolveInternalTarget(href);
    if (!file || !fs.existsSync(file) || !fs.statSync(file).isFile()) {
      problem = `names an icon that is not in the built site: ${href}`;
    } else if (href.endsWith(".svg")) {
      if (!/^\s*<svg\b/.test(fs.readFileSync(file, "utf8"))) problem = `names an icon that is not an SVG drawing: ${href}`;
    } else {
      const bytes = fs.readFileSync(file);
      const isPng = bytes.length >= 24 && bytes.toString("latin1", 1, 4) === "PNG";
      const size = isPng ? `${bytes.readUInt32BE(16)}x${bytes.readUInt32BE(20)}` : null;
      if (!isPng) problem = `names an icon that is not a PNG image: ${href}`;
      else if (sizes && size !== sizes) problem = `names ${href} as ${sizes}, but it is ${size}`;
    }
  }
  iconFileProblems.set(key, problem);
  return problem;
}

function checkIcons(route, html) {
  const tags = Array.from(html.matchAll(/<link\b[^>]*>/gi), ([tag]) => attributesOf(tag))
    .filter((tag) => ["icon", "apple-touch-icon"].includes((tag.rel ?? "").toLowerCase()));
  for (const rule of iconRules) {
    const found = tags.some((tag) => tag.rel.toLowerCase() === rule.rel
      && (!rule.type || tag.type === rule.type) && (!rule.sizes || tag.sizes === rule.sizes));
    if (!found) fail(`${route}: names no ${rule.what}`);
  }
  for (const tag of tags) {
    const problem = tag.href ? iconFileProblem(tag.href, tag.sizes) : "names an icon without an href";
    if (problem) fail(`${route}: ${problem}`);
  }
}

// The header starts with the logo (AC-1): the mark hidden from screen readers, in a link home labelled with the name.
function checkLogo(route, html) {
  const brand = html.match(/<a class="brand" href="\/" aria-label="([^"]*)">([\s\S]*?)<\/a>/);
  const inHeader = brand && html.indexOf(brand[0]) > html.indexOf('<header class="site-header">')
    && html.indexOf(brand[0]) < html.indexOf("</header>");
  if (!inHeader || brand[1] !== escapeHtml(config.productName)
    || !/<svg\b[^>]*class="brand-mark"[^>]*aria-hidden="true"/.test(brand[2])) {
    fail(`${route}: the header must start with the logo: the mark, hidden from screen readers, in a link to / labelled '${config.productName}'`);
  }
}

// Every page tells chat apps and social sites what to show for a link to it (AOS-REQ-LOGO-BEYOND-WEBSITE AC-4): its own
// title, description and address, and a 1200 x 630 PNG picture that this site serves at its own address.
const linkPreviewSize = { width: "1200", height: "630" };
const previewImageProblems = new Map();

function previewImageProblem(url) {
  if (previewImageProblems.has(url)) return previewImageProblems.get(url);
  let problem = null;
  if (!url.startsWith(`${config.domain}/`)) {
    problem = `names a link-preview picture that is not at the site's own address (${config.domain}): ${url}`;
  } else {
    const file = resolveInternalTarget(new URL(url).pathname);
    const bytes = file && fs.existsSync(file) && fs.statSync(file).isFile() ? fs.readFileSync(file) : null;
    const isPng = bytes && bytes.length >= 24 && bytes.toString("latin1", 1, 4) === "PNG";
    const size = isPng ? `${bytes.readUInt32BE(16)}x${bytes.readUInt32BE(20)}` : null;
    const wanted = `${linkPreviewSize.width}x${linkPreviewSize.height}`;
    if (!bytes) problem = `names a link-preview picture that is not in the built site: ${url}`;
    else if (!isPng) problem = `names a link-preview picture that is not a PNG image: ${url}`;
    else if (size !== wanted) problem = `names a link-preview picture of ${size}; it must be ${wanted}: ${url}`;
  }
  previewImageProblems.set(url, problem);
  return problem;
}

function checkLinkPreview(route, html, title, description) {
  const tags = Array.from(html.matchAll(/<meta\b[^>]*>/gi), ([tag]) => attributesOf(tag));
  const valueOf = (key) => {
    const found = tags.filter((tag) => (tag.property ?? tag.name) === key);
    if (found.length !== 1) fail(`${route}: ${found.length ? "names more than one" : "has no"} link-preview tag ${key}`);
    return found.length === 1 ? found[0].content ?? "" : null;
  };
  const expected = {
    "og:type": "website",
    "og:site_name": escapeHtml(config.productName),
    "og:title": title,
    "og:description": description,
    "og:url": escapeHtml(new URL(route, config.domain).toString()),
    "og:image:type": "image/png",
    "og:image:width": linkPreviewSize.width,
    "og:image:height": linkPreviewSize.height,
    "twitter:card": "summary_large_image",
  };
  for (const [key, want] of Object.entries(expected)) {
    const value = valueOf(key);
    if (value !== null && want !== undefined && value !== want) fail(`${route}: link-preview tag ${key} is '${value}'; it must be '${want}'`);
  }
  const alt = valueOf("og:image:alt");
  if (alt !== null && !alt.trim()) fail(`${route}: link-preview tag og:image:alt must describe the picture`);
  const image = valueOf("og:image");
  if (image !== null) {
    const problem = previewImageProblem(image.replace(/&amp;/g, "&"));
    if (problem) fail(`${route}: ${problem}`);
  }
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

  const expectedScript = service ? statsTag(service, route) : "";
  const remainingHtml = expectedScript ? html.replace(expectedScript, "") : html;
  if ((expectedScript && remainingHtml === html) || /<script\b/i.test(remainingHtml)) {
    fail(`${route}: only the configured first-party page counter script is permitted.`);
  }
  const forms = [...html.matchAll(/<form\b[^>]*>/gi)].map(([tag]) => tag);
  const expectedForm = service && route === "/contact/"
    ? `<form method="post" action="${service}/contact" aria-describedby="contact-use">` : null;
  if (expectedForm ? forms.length !== 1 || forms[0] !== expectedForm : forms.length > 0) {
    fail(`${route}: only the configured first-party contact form is permitted.`);
  }

  if (/document\.cookie|Set-Cookie/i.test(html)) {
    fail(`${route}: references cookies.`);
  }

  checkIcons(route, html);
  checkLogo(route, html);
  checkLinkPreview(route, html, titleMatch?.[1], descMatch?.[1]);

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
const builtStats = path.join(distDir, statsScript.slice(1));
const sourceStats = path.join(rootDir, "src", statsScript.slice(1));
if (service && (!fs.existsSync(builtStats) || !fs.readFileSync(builtStats).equals(fs.readFileSync(sourceStats)))
  || !service && fs.existsSync(builtStats)) {
  fail("The built page counter script does not match the website service configuration.");
}

if (errors.length > 0) {
  console.error("Website verification FAILED:");
  for (const err of errors) console.error(`  - ${err}`);
  process.exit(1);
}

console.log(`Website verification PASSED: ${htmlRoutes.size} pages, metadata, sitemap, internal links, logo and icons, link previews, approved scripts and form, and no cookie references.`);
