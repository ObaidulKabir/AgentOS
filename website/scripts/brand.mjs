// The Agent4World mark (AOS-REQ-WEBSITE-LOGO-AND-ICON): four agents linked around one world, the one at work in amber.
// One set of shapes on a 64-unit square makes every drawing in website/brand/, every icon and picture the site serves,
// and the Windows icon (AOS-REQ-LOGO-BEYOND-WEBSITE).
// Run `node scripts/brand.mjs` to rewrite the kept drawings and pictures after changing the shapes or colours.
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

// A test of whether a point, in mark units, falls inside the shape. Distances are compared squared, and everything
// that does not depend on the point is worked out once, because the renderer asks millions of times.
function coverageTest(shape) {
  switch (shape.type) {
    case "ring": {
      const { cx, cy } = shape;
      const inner = (shape.r - shape.width / 2) ** 2;
      const outer = (shape.r + shape.width / 2) ** 2;
      return (x, y) => {
        const squared = (x - cx) * (x - cx) + (y - cy) * (y - cy);
        return squared >= inner && squared <= outer;
      };
    }
    case "disc": {
      const { cx, cy } = shape;
      const radius = shape.r * shape.r;
      return (x, y) => (x - cx) * (x - cx) + (y - cy) * (y - cy) <= radius;
    }
    case "loop": {
      const half = (shape.width / 2) ** 2;
      const segments = shape.points.map(([ax, ay], index) => {
        const [bx, by] = shape.points[(index + 1) % shape.points.length];
        return { ax, ay, dx: bx - ax, dy: by - ay, inverse: 1 / ((bx - ax) ** 2 + (by - ay) ** 2) };
      });
      return (x, y) => {
        for (const { ax, ay, dx, dy, inverse } of segments) {
          const t = Math.max(0, Math.min(1, ((x - ax) * dx + (y - ay) * dy) * inverse));
          const ex = x - (ax + t * dx);
          const ey = y - (ay + t * dy);
          if (ex * ex + ey * ey <= half) return true;
        }
        return false;
      };
    }
    default:
      throw new Error(`Unknown shape '${shape.type}'.`);
  }
}

// How far from the centre of the 64-unit square the shape reaches.
function shapeReach(shape) {
  const fromCentre = (x, y) => Math.sqrt((x - 32) ** 2 + (y - 32) ** 2);
  switch (shape.type) {
    case "ring":
      return fromCentre(shape.cx, shape.cy) + shape.r + shape.width / 2;
    case "disc":
      return fromCentre(shape.cx, shape.cy) + shape.r;
    case "loop":
      return Math.max(...shape.points.map(([x, y]) => fromCentre(x, y))) + shape.width / 2;
    default:
      throw new Error(`Unknown shape '${shape.type}'.`);
  }
}

const rgb = (hex) => [1, 3, 5].map((start) => parseInt(hex.slice(start, start + 2), 16));

// Draws a mark, centred, into a picture of `width` by `height` pixels (`size` for a square).
// The mark's 64-unit square is `markSize` pixels, by default the picture less `padding` on each side.
// `background` fills the picture, with corners rounded by `cornerRadius` pixels; without one the picture is transparent.
// Each pixel averages 8 x 8 samples (4 x 4 above 64 px), so edges are smooth and the result is the same on every run.
export function renderPixels(markName, {
  size, width = size, height = size, padding = 0, markSize = Math.min(width, height) - 2 * padding,
  dark = false, background = null, cornerRadius = 0,
}) {
  // Topmost shape first, each with a ready-made coverage test.
  const list = shapes(markName, dark ? onDark : onLight).reverse();
  const tests = list.map(coverageTest);
  const paints = list.map((shape) => rgb(shape.color));
  const back = background ? rgb(background) : null;
  const scale = 64 / markSize;
  const left = (width - markSize) / 2;
  const top = (height - markSize) / 2;
  const samples = Math.max(width, height) > 64 ? 4 : 8;
  // Nothing of the mark lies further than `reach` from its centre.
  const centreX = left + markSize / 2;
  const centreY = top + markSize / 2;
  const reach = Math.max(...list.map(shapeReach)) / scale;
  const inTile = (x, y) => {
    if (cornerRadius <= 0) return true;
    const nearestX = Math.min(Math.max(x, cornerRadius), width - cornerRadius);
    const nearestY = Math.min(Math.max(y, cornerRadius), height - cornerRadius);
    return (x - nearestX) ** 2 + (y - nearestY) ** 2 <= cornerRadius ** 2;
  };
  const backPixel = back ? Buffer.from([...back, 255]) : null;
  const pixels = Buffer.alloc(width * height * 4);
  for (let py = 0; py < height; py++) {
    for (let px = 0; px < width; px++) {
      // Pixels clear of the mark and of the rounded corners are plain background.
      const nearestX = Math.min(Math.max(centreX, px), px + 1);
      const nearestY = Math.min(Math.max(centreY, py), py + 1);
      const nearMark = (nearestX - centreX) ** 2 + (nearestY - centreY) ** 2 <= reach ** 2;
      const nearCorner = cornerRadius > 0 && (px < cornerRadius || px + 1 > width - cornerRadius)
        && (py < cornerRadius || py + 1 > height - cornerRadius);
      const at = (py * width + px) * 4;
      if (!nearMark && !nearCorner) {
        if (backPixel) backPixel.copy(pixels, at);
        continue;
      }
      let red = 0;
      let green = 0;
      let blue = 0;
      let alpha = 0;
      for (let sy = 0; sy < samples; sy++) {
        for (let sx = 0; sx < samples; sx++) {
          const pictureX = px + (sx + 0.5) / samples;
          const pictureY = py + (sy + 0.5) / samples;
          let paint = null;
          if (nearMark) {
            const x = (pictureX - left) * scale;
            const y = (pictureY - top) * scale;
            for (let index = 0; index < tests.length; index++) {
              if (tests[index](x, y)) {
                paint = paints[index];
                break;
              }
            }
          }
          if (!paint && back && inTile(pictureX, pictureY)) paint = back;
          if (!paint) continue;
          red += paint[0];
          green += paint[1];
          blue += paint[2];
          alpha += 1;
        }
      }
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

// An 8-bit RGBA PNG of `pixels`, `width` by `height` pixels.
export function encodePng(pixels, width, height = width) {
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width, 0);
  header.writeUInt32BE(height, 4);
  header.set([8, 6, 0, 0, 0], 8);
  const rows = Buffer.alloc(height * (width * 4 + 1));
  for (let y = 0; y < height; y++) pixels.copy(rows, y * (width * 4 + 1) + 1, y * width * 4, (y + 1) * width * 4);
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

// Pictures of the mark alone, in white on dark blue, for link previews and GitHub (AOS-REQ-LOGO-BEYOND-WEBSITE).
// Previews show the page's title and description beside the picture, so it carries no words.
export const pictures = Object.freeze({
  linkPreview: { width: 1200, height: 630, markSize: 380 },
  githubSocialPreview: { width: 1280, height: 640, markSize: 390 },
  // GitHub shows avatars in a circle: the mark stays well inside it.
  avatar: { width: 500, height: 500, markSize: 380 },
});

export function renderPicture({ width, height, markSize }) {
  return encodePng(renderPixels("full", { width, height, markSize, dark: true, background: colors.darkBlue }), width, height);
}

// The link-preview picture the site serves, and how every page names it.
export const linkPreview = Object.freeze({ route: "/social-card.png", ...pictures.linkPreview,
  alt: "The Agent4World mark: four agents linked around one world, one of them in amber" });

let renderedLinkPreview = null;

export function siteFiles() {
  renderedLinkPreview ??= renderPicture(pictures.linkPreview);
  return { ...iconFiles(), [linkPreview.route]: renderedLinkPreview };
}

// The Windows icon: the mark in white, the agent at work in amber, on a dark blue rounded square, so it reads on light
// and dark Start menus. The small mark up to 32 px, the full mark above.
export const windowsIconSizes = Object.freeze([16, 24, 32, 48, 64, 128, 256]);

export function windowsIconImage(size) {
  return renderPixels(size <= 32 ? "small" : "full", {
    size, markSize: size * (size <= 32 ? 0.92 : 0.8), dark: true, background: colors.darkBlue, cornerRadius: size * 0.2,
  });
}

// A 32-bit bitmap entry of an icon file: bottom-up rows of blue, green, red and alpha, then an all-clear mask.
function iconBitmap(pixels, size) {
  const header = Buffer.alloc(40);
  header.writeUInt32LE(40, 0);
  header.writeInt32LE(size, 4);
  header.writeInt32LE(size * 2, 8);
  header.writeUInt16LE(1, 12);
  header.writeUInt16LE(32, 14);
  const colour = Buffer.alloc(size * size * 4);
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      const from = (y * size + x) * 4;
      const to = ((size - 1 - y) * size + x) * 4;
      colour.set([pixels[from + 2], pixels[from + 1], pixels[from], pixels[from + 3]], to);
    }
  }
  const mask = Buffer.alloc(Math.ceil(size / 32) * 4 * size);
  return Buffer.concat([header, colour, mask]);
}

// A Windows .ico file with one entry per size: bitmaps, and a PNG for 256 px as Windows expects.
export function encodeIco(sizes = windowsIconSizes) {
  const images = sizes.map((size) => {
    const pixels = windowsIconImage(size);
    return { size, data: size >= 256 ? encodePng(pixels, size) : iconBitmap(pixels, size) };
  });
  const directory = Buffer.alloc(6 + 16 * images.length);
  directory.writeUInt16LE(0, 0);
  directory.writeUInt16LE(1, 2);
  directory.writeUInt16LE(images.length, 4);
  let offset = directory.length;
  images.forEach(({ size, data }, index) => {
    const entry = 6 + index * 16;
    directory.writeUInt8(size >= 256 ? 0 : size, entry);
    directory.writeUInt8(size >= 256 ? 0 : size, entry + 1);
    directory.writeUInt16LE(1, entry + 4);
    directory.writeUInt16LE(32, entry + 6);
    directory.writeUInt32LE(data.length, entry + 8);
    directory.writeUInt32LE(offset, entry + 12);
    offset += data.length;
  });
  return Buffer.concat([directory, ...images.map(({ data }) => data)]);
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

// Pictures kept in the repository because people upload them or other builds read them, by path from the repository root.
export const keptPictures = Object.freeze({
  githubSocialPreview: "website/brand/agent4world-social-preview.png",
  avatar: "website/brand/agent4world-avatar.png",
  windowsIcon: "installer/windows/Agent4World.ico",
});

export function keptPictureFiles() {
  return {
    [keptPictures.githubSocialPreview]: renderPicture(pictures.githubSocialPreview),
    [keptPictures.avatar]: renderPicture(pictures.avatar),
    [keptPictures.windowsIcon]: encodeIco(),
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
  const repositoryRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");
  const files = {
    ...Object.fromEntries(Object.entries(brandFiles()).map(([name, content]) => [`website/brand/${name}`, content])),
    ...keptPictureFiles(),
  };
  for (const [file, content] of Object.entries(files)) {
    fs.mkdirSync(path.dirname(path.join(repositoryRoot, file)), { recursive: true });
    fs.writeFileSync(path.join(repositoryRoot, file), content);
    console.log(`Wrote ${file}`);
  }
}
