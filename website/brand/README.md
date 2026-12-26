# The Agent4World mark

Four agents linked around one world; the one on the right, in amber, is at work. The owner chose this mark on 2026-12-26 (`AOS-REQ-WEBSITE-LOGO-AND-ICON`).

| File | Use it |
| --- | --- |
| `agent4world-mark.svg` | The full mark on white or light backgrounds, at 36 px and larger. |
| `agent4world-mark-on-dark.svg` | The full mark on dark backgrounds, such as `#0a355c`, at 36 px and larger. |
| `agent4world-mark-small.svg` | Below 36 px on light backgrounds, such as a browser tab at 16 or 32 px. |
| `agent4world-mark-small-on-dark.svg` | Below 36 px on dark backgrounds. |

The small mark leaves out the links between the agents and draws the ring and the agents heavier, so it still reads at 16 px. Never shrink the full mark below 36 px: its links blur into the ring.

## Colours

| Colour | Hex | Where |
| --- | --- | --- |
| Blue | `#0f4c81` | The ring, the links and three agents on light backgrounds; the site's accent colour. 8.9:1 against white. |
| Amber | `#c9741a` | The agent at work, on every background. 3.5:1 against white and 3.6:1 against dark blue. |
| Dark blue | `#0a355c` | The background of the home-screen icon and of dark panels. |
| White | `#ffffff` | The ring, the links and three agents on dark backgrounds. |

Keep one agent amber and on the right. Do not recolour the mark, stretch it, rotate it, outline it or add shadows.

## Space around it

Keep clear space of at least a quarter of the mark's width on every side. Where the name sits beside it, as in the site header, the gap between the mark and the name is also a quarter of the mark's width. The name is set in the site's own font: "agent", a bold blue "4", "world".

## Changing the mark

The shapes and colours live in one place, [`../scripts/brand.mjs`](../scripts/brand.mjs). It makes these drawings and the icons the site serves: `favicon.svg` (the small mark, white in a dark tab strip), `favicon-32.png` and the 180 px `apple-touch-icon.png` (the full mark in white on dark blue). After changing it, run this from `website/`:

```bash
node scripts/brand.mjs
```

It rewrites the drawings in this folder. `npm test` fails while they differ from the shapes. The icons are made again from the same shapes each time the site is built, so they are never stored in the repository.
