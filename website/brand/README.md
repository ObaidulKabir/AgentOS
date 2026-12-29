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

## Pictures to upload, and the Windows icon

These show the mark alone, in white with the amber agent, on dark blue (`AOS-REQ-LOGO-BEYOND-WEBSITE`). They carry no words: GitHub and chat apps show the name and description beside them.

| File | Size | Where it goes |
| --- | --- | --- |
| `agent4world-social-preview.png` | 1280 × 640 | The repository's link preview. On GitHub, open the repository's **Settings**, then **General**; under **Social preview**, choose **Edit**, then **Upload an image**. |
| `agent4world-avatar.png` | 500 × 500 | A profile picture, such as a GitHub organization's or a social media account's. GitHub shows it in a circle; the mark stays inside it. |
| [`../../installer/windows/Agent4World.ico`](../../installer/windows/Agent4World.ico) | 16 to 256 px | The icon of `aos.exe` for Windows, the installer's Start menu shortcut and its entry in Windows' installed-apps list. The small mark up to 32 px, the full mark above, on a dark blue rounded square. The Windows builds read it from there. |

Uploading is done by hand by the repository's owner; nothing here changes GitHub settings.

## Changing the mark

The shapes and colours live in one place, [`../scripts/brand.mjs`](../scripts/brand.mjs). It makes these drawings and pictures, the Windows icon, and the icons and picture the site serves: `favicon.svg` (the small mark, white in a dark tab strip), `favicon-32.png`, the 180 px `apple-touch-icon.png` (the full mark in white on dark blue) and the 1200 × 630 `social-card.png` that link previews of every page show. After changing it, run this from `website/`:

```bash
node scripts/brand.mjs
```

It rewrites the drawings and pictures in this folder and the Windows icon. `npm test` fails while any of them differs from what the shapes draw; pictures are compared pixel by pixel. The site's icons and link-preview picture are made again from the same shapes each time the site is built, so they are never stored in the repository.
