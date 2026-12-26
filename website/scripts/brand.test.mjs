import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import zlib from "node:zlib";
import { brandFiles, colors, contrast, encodePng, iconFiles, icons, renderPixels, smallestFullMarkPx } from "./brand.mjs";
import { buildSite } from "./build.mjs";

const root = fileURLToPath(new URL("../", import.meta.url));
const { productName } = JSON.parse(fs.readFileSync(path.join(root, "site.config.json"), "utf8"));

function tempDir(t) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "agentos-brand-"));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  return dir;
}

function check(distDir) {
  return spawnSync(process.execPath, [path.join(root, "scripts", "check.mjs"), distDir], { encoding: "utf8" });
}

// Reads back an 8-bit RGBA PNG written without row filters, as encodePng writes it.
function decodePng(bytes) {
  assert.deepEqual([...bytes.subarray(0, 8)], [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
  const width = bytes.readUInt32BE(16);
  const height = bytes.readUInt32BE(20);
  const data = [];
  for (let at = 8; at < bytes.length;) {
    const length = bytes.readUInt32BE(at);
    if (bytes.toString("ascii", at + 4, at + 8) === "IDAT") data.push(bytes.subarray(at + 8, at + 8 + length));
    at += length + 12;
  }
  const rows = zlib.inflateSync(Buffer.concat(data));
  const pixel = (x, y) => {
    const at = y * (width * 4 + 1) + 1 + x * 4;
    return [...rows.subarray(at, at + 4)];
  };
  return { width, height, pixel };
}

const opaque = (hex) => [...[1, 3, 5].map((start) => parseInt(hex.slice(start, start + 2), 16)), 255];
const clear = [0, 0, 0, 0];
// Mark units are 64 to the side; a pixel of a size-pixel icon covers 64 / size units.
const at = (icon, size, x, y) => icon.pixel(Math.floor((x * size) / 64), Math.floor((y * size) / 64));

test("the drawings kept in website/brand/ are the ones the shapes make", () => {
  for (const [name, content] of Object.entries(brandFiles())) {
    const kept = fs.readFileSync(path.join(root, "brand", name), "utf8").replace(/\r\n/g, "\n");
    assert.equal(kept, content, `brand/${name} is out of date: run node scripts/brand.mjs`);
  }
  const note = fs.readFileSync(path.join(root, "brand", "README.md"), "utf8");
  for (const fact of [colors.blue, colors.amber, colors.darkBlue, `${smallestFullMarkPx} px`, "a quarter of the mark's width"]) {
    assert.ok(note.includes(fact), `brand/README.md must give ${fact}`);
  }
});

test("the tab icons are the small mark: the ring and four agents, one amber, with no links between them", () => {
  const files = iconFiles();
  for (const size of [16, 32]) {
    const icon = decodePng(encodePng(renderPixels("small", { size }), size));
    assert.equal(icon.width, size);
    assert.deepEqual(at(icon, size, 32, 11), opaque(colors.blue), `${size} px: the top agent is blue`);
    assert.deepEqual(at(icon, size, 53, 32), opaque(colors.amber), `${size} px: the agent at work is amber`);
    assert.deepEqual(at(icon, size, 42.5, 21.5), clear, `${size} px: nothing links the agents`);
    assert.deepEqual(at(icon, size, 32, 32), clear, `${size} px: the middle is empty`);
  }
  const full = decodePng(encodePng(renderPixels("full", { size: 64 }), 64));
  assert.deepEqual(at(full, 64, 42.5, 21.5), opaque(colors.blue), "the full mark links the agents");

  const png32 = decodePng(files[icons.png32]);
  assert.equal(png32.width, 32);
  assert.equal(png32.height, 32);
  assert.deepEqual(at(png32, 32, 53, 32), opaque(colors.amber));
  assert.deepEqual(at(png32, 32, 42.5, 21.5), clear);

  const svg = files[icons.svg];
  assert.match(svg, /^<svg\b/);
  assert.doesNotMatch(svg, /<path\b/, "the SVG tab icon draws no links");
  assert.equal((svg.match(/<circle\b[^>]*\br="8\.5"/g) ?? []).length, 4, "the SVG tab icon draws four agents");
  assert.match(svg, /fill="#c9741a"/);
  assert.match(svg, /prefers-color-scheme: dark/);
});

test("the home-screen icon is the full mark in white on an opaque dark blue square", () => {
  const icon = decodePng(iconFiles()[icons.appleTouch]);
  assert.equal(icon.width, 180);
  assert.equal(icon.height, 180);
  for (const [x, y] of [[0, 0], [179, 0], [0, 179], [179, 179], [90, 90]]) {
    assert.deepEqual(icon.pixel(x, y), opaque(colors.darkBlue), `pixel ${x},${y} is the background`);
  }
  const scale = 128 / 64;
  const spot = (x, y) => icon.pixel(Math.floor(26 + x * scale), Math.floor(26 + y * scale));
  assert.deepEqual(spot(32, 11), opaque(colors.white));
  assert.deepEqual(spot(53, 32), opaque(colors.amber));
  assert.deepEqual(spot(42.5, 21.5), opaque(colors.white), "the links between the agents show");
});

test("icons come out the same on every run", () => {
  const first = encodePng(renderPixels("small", { size: 32 }), 32);
  const second = encodePng(renderPixels("small", { size: 32 }), 32);
  assert.ok(first.equals(second));
});

test("the mark and the name are easy to read against the header", () => {
  const header = "#ffffff";
  assert.ok(contrast(colors.blue, header) >= 3, "the blue parts of the mark");
  assert.ok(contrast(colors.amber, header) >= 3, "the agent at work");
  assert.ok(contrast(colors.text, header) >= 4.5, "the name");
  assert.ok(contrast(colors.blue, header) >= 4.5, "the blue 4 in the name");
  assert.ok(contrast(colors.amber, colors.darkBlue) >= 3, "the agent at work on dark blue");
  assert.ok(contrast(colors.white, colors.darkBlue) >= 3, "the white mark on dark blue");
  assert.ok(Math.abs(contrast("#000000", "#ffffff") - 21) < 1e-9);
});

test("every page shows the logo in its header and names the site's own icons", (t) => {
  const distDir = tempDir(t);
  buildSite({ release: null, distDir });
  const pages = fs.readdirSync(distDir, { recursive: true }).filter((file) => file.endsWith(".html"));
  assert.equal(pages.length, 8);
  for (const page of pages) {
    const html = fs.readFileSync(path.join(distDir, page), "utf8");
    const header = html.slice(html.indexOf('<header class="site-header">'), html.indexOf("</header>"));
    assert.match(header, new RegExp(`<a class="brand" href="/" aria-label="${productName}">\\s*<svg [^>]*class="brand-mark"[^>]*aria-hidden="true"`), page);
    assert.match(header, /<span class="brand-name">agent<span class="brand-digit">4<\/span>world<\/span>/, page);
    assert.ok(html.includes('<link rel="icon" href="/favicon.svg" type="image/svg+xml">'), page);
    assert.ok(html.includes('<link rel="icon" href="/favicon-32.png" type="image/png" sizes="32x32">'), page);
    assert.ok(html.includes('<link rel="apple-touch-icon" href="/apple-touch-icon.png" sizes="180x180">'), page);
  }
  for (const route of Object.values(icons)) assert.ok(fs.existsSync(path.join(distDir, route.slice(1))), route);

  const passed = check(distDir);
  assert.equal(passed.status, 0, passed.stderr);
  assert.match(passed.stdout, /logo and icons/);
});

test("the site check fails when an icon is missing, comes from another site, or the logo is gone", (t) => {
  const distDir = tempDir(t);
  buildSite({ release: null, distDir });
  const home = path.join(distDir, "index.html");
  const html = fs.readFileSync(home, "utf8");

  fs.rmSync(path.join(distDir, "favicon-32.png"));
  let result = check(distDir);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /names an icon that is not in the built site: \/favicon-32\.png/);
  fs.writeFileSync(path.join(distDir, "favicon-32.png"), iconFiles()[icons.appleTouch]);
  result = check(distDir);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /names \/favicon-32\.png as 32x32, but it is 180x180/);
  fs.writeFileSync(path.join(distDir, "favicon-32.png"), iconFiles()[icons.png32]);

  fs.writeFileSync(home, html.replace('href="/apple-touch-icon.png"', 'href="https://example.invalid/touch.png"'));
  result = check(distDir);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /\/: names an icon from another site: https:\/\/example\.invalid\/touch\.png/);

  fs.writeFileSync(home, html.replace(/\s*<link rel="icon" href="\/favicon\.svg" type="image\/svg\+xml">/, ""));
  result = check(distDir);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /\/: names no SVG browser-tab icon/);

  fs.writeFileSync(home, html.replace(' aria-hidden="true" focusable="false"', ""));
  result = check(distDir);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /\/: the header must start with the logo/);

  fs.writeFileSync(home, html);
  assert.equal(check(distDir).status, 0);
});
