# Agent OS Website (Placeholder Build)

Static website built with zero external runtime dependencies, zero cookies, and zero third-party scripts (`AOS-W-WEBSITE-BUILD-WITH-PLACEHOLDERS`, ADR-0054).

## Build and verify

```bash
cd website
npm run build
npm run check
```

`npm run build` generates all 8 pages, `styles.css`, `sitemap.xml`, and `robots.txt` into `website/dist/`.
`npm run check` verifies all required pages, `<title>` and `<meta name="description">`, `sitemap.xml` entries, every internal link, and that zero `<script>` tags or cookies exist in the output.

## Owner-decision placeholders

All undecided public settings live in one file, [`site.config.json`](site.config.json), marked `[owner's decision]`:

- `productName`
- `domain` / `domainPlaceholder`
- `contactAddress`
- `pilotPrice`
- `supportPeriod`

Updating those values and adding HTTPS deployment is handled in `AOS-W-WEBSITE-SKELETON` once `AOS-Q-NAME-DOMAIN-POSITIONING` is settled.
