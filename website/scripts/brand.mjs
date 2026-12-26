// The Agent4World mark (AOS-REQ-WEBSITE-LOGO-AND-ICON): four agents linked around one world, the one at work in amber.
// One set of shapes on a 64-unit square makes every drawing in website/brand/ and every icon the site serves.
// Run `node scripts/brand.mjs` to rewrite website/brand/ after changing the shapes or colours.
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import zlib from "node:zlib";

export const colors = Object.freeze({
  blue: "#0f4c81",
  amber: "#c9741a",
  darkBlue: "#0a355c",
  white: "#ffffff",
  text: "#111827",
});

// The four agents sit on the ring at the top, right, bottom and left; the one on the right is at work.
const agents = [[32, 11], [53, 32], [32, 53], [11, 32]];
const atWork = 1;

export const marks = Object.freeze({
  // The full mark: the ring, the links between the four agents, and the agents. For 36 px and larger.
  full: { ring: { r: 21, width: 5 }, link: { width: 3 }, agentRadius: 6.5 },
  // The small mark: the ring and the agents only, drawn heavier so they hold at 16 and 32 px.
  small: { ring: { r: 21, width: 6.5 }, link: null, agentRadius: 8.5 },
});

export const smallestFullMarkPx = 36;

const onLight = { line: colors.blue, agent: colors.blue, atWork: colors.amber };
const onDark = { line: colors.white, agent: colors.white, atWork: colors.amber };

function shapes(markName, palette) {
  const mark = marks[markName];
  if (!mark) throw new Error(`Unknown mark '${markName}'.`);
  const list = [{ type: "ring", cx: 32, cy: 32, r: mark.ring.r, width: mark.ring.width, color: palette.line }];
  if (mark.link) list.push({ type: "loop", points: agents, width: mark.link.width, color: palette.line });
  agents.forEach(([cx, cy], index) => list.push({
    type: "disc", cx, cy, r: mark.agentRadius, color: index === atWork ? palette.atWork : palette.agent,
  }));
  return list;
}

// With `themed`, the blue parts take the classes l (lines) and a (agents) so a stylesheet can recolour them; amber stays.
function svgShape(shape, themed = false) {
  const lineColor = themed ? ' class="l"' : ` stroke="${shape.color}"`;
  const agentColor = themed && shape.color === colors.blue ? ' class="a"' : ` fill="${shape.color}"`;
  switch (shape.type) {
    case "ring":
      return `<circle cx="${shape.cx}" cy="${shape.cy}" r="${shape.r}" fill="none"${lineColor} stroke-width="${shape.width}"/>`;
    case "loop":
      return `<path d="M${shape.points.map(([x, y]) => `${x} ${y}`).join(" L")} Z" fill="none"${lineColor} stroke-width="${shape.width}" stroke-linejoin="round"/>`;
    case "disc":
      return `<circle cx="${shape.cx}" cy="${shape.cy}" r="${shape.r}"${agentColor}/>`;
    default:
      throw new Error(`Unknown shape '${shape.type}'.`);
  }
}

// A drawing of a mark. `attributes` go on the <svg> element as written, such as a class or aria-hidden.
export function markSvg(markName, { dark = false, title = null, attributes = "" } = {}) {
  const body = shapes(markName, dark ? onDark : onLight).map((shape) => `  ${svgShape(shape)}`).join("\n");
  const label = title ? ` role="img" aria-label="${title}"` : "";
  const heading = title ? `  <title>${title}</title>\n` : "";
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"${label}${attributes ? ` ${attributes}` : ""}>\n${heading}${body}\n</svg>\n`;
}

// The browser-tab icon: the small mark, in white when the browser shows a dark tab strip.
export function faviconSvg() {
  const body = shapes("small", onLight).map((shape) => `  ${svgShape(shape, true)}`).join("\n");
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">
  <style>.l{stroke:${colors.blue}}.a{fill:${colors.blue}}@media (prefers-color-scheme: dark){.l{stroke:${colors.white}}.a{fill:${colors.white}}}</style>
${body}
</svg>
`;
}

function covers(shape, x, y) {
  switch (shape.type) {
    case "ring":
      return Math.abs(Math.hypot(x - shape.cx, y - shape.cy) - shape.r) <= shape.width / 2;
    case "disc":
      return Math.hypot(x - shape.cx, y - shape.cy) <= shape.r;
    case "loop":
      return shape.points.some(([ax, ay], index) => {
        const [bx, by] = shape.points[(index + 1) % shape.points.length];
        const dx = bx - ax;
        const dy = by - ay;
        const t = Math.max(0, Math.min(1, ((x - ax) * dx + (y - ay) * dy) / (dx * dx + dy * dy)));
        return Math.hypot(x - (ax + t * dx), y - (ay + t * dy)) <= shape.width / 2;
      });
    default:
      throw new Error(`Unknown shape '${shape.type}'.`);
  }
}

const rgb = (hex) => [1, 3, 5].map((start) => parseInt(hex.slice(start, start + 2), 16));

// Draws a mark into a square of `size` pixels, `padding` pixels in from each edge, over `background` (none: transparent).
// Each pixel averages 8 x 8 samples (4 x 4 above 64 px), so edges are smooth and the result is the same on every run.
export function renderPixels(markName, { size, padding = 0, dark = false, background = null }) {
  const list = shapes(markName, dark ? onDark : onLight).map((shape) => ({ ...shape, rgb: rgb(shape.color) })).reverse();
  const back = background ? rgb(background) : null;
  const scale = 64 / (size - 2 * padding);
  const samples = size > 64 ? 4 : 8;
  const pixels = Buffer.alloc(size * size * 4);
  for (let py = 0; py < size; py++) {
    for (let px = 0; px < size; px++) {
      let red = 0;
      let green = 0;
      let blue = 0;
      let alpha = 0;
      for (let sy = 0; sy < samples; sy++) {
        for (let sx = 0; sx < samples; sx++) {
          const x = (px + (sx + 0.5) / samples - padding) * scale;
          const y = (py + (sy + 0.5) / samples - padding) * scale;
          const top = list.find((shape) => covers(shape, x, y));
          const paint = top ? top.rgb : back;
          if (!paint) continue;
          red += paint[0];
          green += paint[1];
          blue += paint[2];
          alpha += 1;
        }
      }
      const at = (py * size + px) * 4;
      if (alpha === 0) continue;
      pixels[at] = Math.round(red / alpha);
      pixels[at + 1] = Math.round(green / alpha);
      pixels[at + 2] = Math.round(blue / alpha);
      pixels[at + 3] = Math.round((alpha / (samples * samples)) * 255);
    }
  }
  return pixels;
}

const crcTable = Array.from({ length: 256 }, (_, n) => {
  let c = n;
  for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
  return c >>> 0;
});

function crc32(buffer) {
  let c = 0xffffffff;
  for (const byte of buffer) c = crcTable[(c ^ byte) & 0xff] ^ (c >>> 8);
  return (c ^ 0xffffffff) >>> 0;
}

function chunk(type, data) {
  const length = Buffer.alloc(4);
  length.writeUInt32BE(data.length);
  const body = Buffer.concat([Buffer.from(type, "ascii"), data]);
  const crc = Buffer.alloc(4);
  crc.writeUInt32BE(crc32(body));
  return Buffer.concat([length, body, crc]);
}

// An 8-bit RGBA PNG of `pixels`, a square of `size` pixels.
export function encodePng(pixels, size) {
  const header = Buffer.alloc(13);
  header.writeUInt32BE(size, 0);
  header.writeUInt32BE(size, 4);
  header.set([8, 6, 0, 0, 0], 8);
  const rows = Buffer.alloc(size * (size * 4 + 1));
  for (let y = 0; y < size; y++) pixels.copy(rows, y * (size * 4 + 1) + 1, y * size * 4, (y + 1) * size * 4);
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk("IHDR", header),
    chunk("IDAT", zlib.deflateSync(rows, { level: 9 })),
    chunk("IEND", Buffer.alloc(0)),
  ]);
}

// The icons every page names, by the path the site serves them at.
export const icons = Object.freeze({
  svg: "/favicon.svg",
  png32: "/favicon-32.png",
  appleTouch: "/apple-touch-icon.png",
});

let renderedIcons = null;

export function iconFiles() {
  renderedIcons ??= {
    [icons.svg]: faviconSvg(),
    [icons.png32]: encodePng(renderPixels("small", { size: 32 }), 32),
    // Phones put home-screen icons on their own rounded tile and fill transparent corners, so this one is opaque.
    [icons.appleTouch]: encodePng(renderPixels("full", { size: 180, padding: 26, dark: true, background: colors.darkBlue }), 180),
  };
  return renderedIcons;
}

export function iconLinks() {
  // The PNG names its size, so browsers that can show the SVG choose it instead.
  return [
    `<link rel="icon" href="${icons.png32}" type="image/png" sizes="32x32">`,
    `<link rel="icon" href="${icons.svg}" type="image/svg+xml">`,
    `<link rel="apple-touch-icon" href="${icons.appleTouch}" sizes="180x180">`,
  ];
}

// The drawings kept in website/brand/, by file name.
export function brandFiles() {
  return {
    "agent4world-mark.svg": markSvg("full", { title: "Agent4World" }),
    "agent4world-mark-on-dark.svg": markSvg("full", { dark: true, title: "Agent4World" }),
    "agent4world-mark-small.svg": markSvg("small", { title: "Agent4World" }),
    "agent4world-mark-small-on-dark.svg": markSvg("small", { dark: true, title: "Agent4World" }),
  };
}

// WCAG contrast ratio between two #rrggbb colours.
export function contrast(first, second) {
  const luminance = (hex) => {
    const [r, g, b] = rgb(hex).map((value) => {
      const channel = value / 255;
      return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
    });
    return 0.2126 * r + 0.7152 * g + 0.0722 * b;
  };
  const [light, dark] = [luminance(first), luminance(second)].sort((a, b) => b - a);
  return (light + 0.05) / (dark + 0.05);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const brandDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "brand");
  fs.mkdirSync(brandDir, { recursive: true });
  for (const [name, content] of Object.entries(brandFiles())) {
    fs.writeFileSync(path.join(brandDir, name), content, "utf8");
    console.log(`Wrote brand/${name}`);
  }
}
