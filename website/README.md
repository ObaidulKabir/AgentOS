# Agent4World website

The public website of Agent4World, the public name of Agent OS (the code, packages and commands keep the AgentOS names), served at <https://agent4world.com>. It is a static site built with zero external runtime dependencies, zero cookies, and zero third-party scripts (`AOS-W-WEBSITE-BUILD-WITH-PLACEHOLDERS`, `AOS-W-WEBSITE-SKELETON`, ADR-0054). It is in English only, and it has no news or pilot sign-up: the Contact page is the way in.

## Build and verify

```bash
cd website
npm ci
npm test
npm run build
npm run check
```

The default preview writes eight pages, `styles.css`, the three icons, the link-preview picture `social-card.png`, `sitemap.xml`, and `robots.txt` to `website/dist/` without a release or network access at build time. `npm run check` verifies all generated pages, their metadata, sitemap entries, internal links, the logo and icons, the link-preview tags, and the absence of scripts and external assets.

## Logo and icons

Every page's header starts with the Agent4World mark and the name, and every page names three icons: `favicon.svg` and `favicon-32.png` for the browser tab, and the 180 px `apple-touch-icon.png` for phone home screens. The build draws them from the shapes in `scripts/brand.mjs`, so they are not stored in the repository. The check fails when a page names an icon the built site does not have, or one from another site.

Every page also has link-preview tags, so chat apps and social sites show its title, description and address beside a 1200 × 630 picture of the mark, which the build draws and the site serves at `/social-card.png`. The check fails when a page lacks a tag, names a different title, description or address, or names a picture that is missing, the wrong size or on another site. The drawings, colours, sizes and clear space are in [`brand/README.md`](brand/README.md). Tests use temporary repositories and release metadata; they do not publish or download anything.

## Build for a published release

From `website/`, select a published release (including a prerelease, if intended). Fetch the tag from GitHub instead of relying on the current checkout:

```bash
export AOS_RELEASE_TAG=v1.0.0  # replace with the published tag
export AOS_RELEASE_METADATA="$(mktemp)"
git fetch origin "refs/tags/$AOS_RELEASE_TAG:refs/tags/$AOS_RELEASE_TAG"
gh api "repos/ObaidulKabir/AgentOS/releases/tags/$AOS_RELEASE_TAG" > "$AOS_RELEASE_METADATA"
npm run build
npm run check
rm "$AOS_RELEASE_METADATA"
unset AOS_RELEASE_TAG AOS_RELEASE_METADATA
```

The tag supplies the Markdown documentation and recorded CLI sample. The build rejects unpublished or mismatched release metadata and missing release assets. Download links point to the original GitHub release assets, the matching NuGet version (when published there), and the versioned GHCR image. The site does not copy release assets or embed remote images or scripts.

A build for a release also writes `/aol.txt`: the release's AOL guide and reference in one plain-text file, with a summary of what AOL can do, so an AI agent needs only that address. Get started links to it. `scripts/aol.mjs` names the guide sections in that summary, and a test fails when one of them is renamed or removed.

Run **Website → Run workflow** with the published tag to verify the site and run its recorded sample from the released Linux binary in an empty directory with networking disabled. The Release workflow starts this run itself, on `master`, once it has published a release: its `update-website` job runs the workflow with the new tag, because a release created with the repository’s `GITHUB_TOKEN` does not trigger a second workflow on its own. A release that a person publishes triggers the job directly. Once publishing is on (below), each of these paths deploys the site after the check passes.

## Publish to agent4world.com

The Website workflow's `deploy` job publishes `dist/` to GitHub Pages: after every push to `master` that changes the site, after each published release (started by the Release workflow, or by the release itself when a person publishes it), and after a manual run on `master`. It builds with the newest published release (excluding prereleases), so the Documentation and Download pages follow that release; with no release yet it publishes the preview site. The job does nothing until the repository variable `WEBSITE_DEPLOY` is `true`.

To switch it on, once (an owner or admin of the repository):

1. Register `agent4world.com`. The domain and the hosting account belong to the business, with more than one person able to sign in (ADR-0054).
2. In the repository, **Settings → Pages → Build and deployment → Source: GitHub Actions**.
3. At the registrar, point the domain at GitHub Pages:
   - `A` records for `@`: `185.199.108.153`, `185.199.109.153`, `185.199.110.153`, `185.199.111.153`
   - `AAAA` records for `@`: `2606:50c0:8000::153`, `2606:50c0:8001::153`, `2606:50c0:8002::153`, `2606:50c0:8003::153`
   - a `CNAME` record for `www`: `obaidulkabir.github.io`
4. In your GitHub account settings, **Pages → Add a domain**, and verify `agent4world.com` with the `TXT` record GitHub shows. This stops anyone else from serving a site at the domain.
5. Back in **Settings → Pages**, set **Custom domain** to `agent4world.com`, and tick **Enforce HTTPS** once GitHub has issued the certificate.
6. In **Settings → Secrets and variables → Actions → Variables**, add `WEBSITE_DEPLOY` with the value `true`.
7. Run **Website → Run workflow** on `master`. Give the newest published release tag to verify it first, or leave the tag empty while there is no release.

Then check that every page in `https://agent4world.com/sitemap.xml` answers `200` over HTTPS. Links in the site start at the domain's root, so the site works at `agent4world.com`, not at the repository's `github.io` address. If the repository moves to a GitHub organisation, repeat steps 2 and 5 to 7 there, and point the `www` record at the organisation's `github.io` address.

## Contact routing and lead tracker

The Contact page follows ADR-0054. Sales and pilot inquiries go through the Talk to us form when it is connected; private security reports and privacy requests are separate routes. No public form is enabled by this change.

On the private contact-service host, use Node 22 and one SQLite database in a persistent directory writable only by the contact-service/operator account. Set `AOS_LEADS_DB` to its absolute path **outside the repository and public site**. Set `leadRetentionDays` in `site.config.json` to the owner's approved number of days and use that same config for the website build and tracker. `null` shows an undecided notice and prevents the tracker from opening. Set `contactAddress` to the privacy contact in the notice.

After authenticating a delivery from the sales/pilot form, the contact-service adapter runs `npm run --silent leads -- record <delivery-id>` and writes a JSON object with `name`, `email` and `message` to standard input. Pass the provider's stable per-request ID as a process argument. On exit zero, the lead was stored or was already present; retry the same ID on failure. The tracker stores those three submitted fields, the delivery ID, when it was first received, and the lead's state (initially `new`). It does not record delivery headers, IP addresses, or analytics. Other forms must not use this adapter. Inbox delivery is configured separately with the contact service.

For staff, `npm run --silent leads -- list` prints active leads to a private terminal, and `npm run --silent leads -- state <delivery-id> contacted` updates a lead (`new`, `contacted`, or `closed`). Do not send list output to logs.

Schedule the purge on that host as the same service account, for example with an hourly user crontab entry (replace the paths):

```cron
0 * * * * AOS_LEADS_DB=/var/lib/agentos-private/leads.sqlite /usr/bin/node --experimental-sqlite /opt/agentos/website/leads/cli.mjs purge
```

Expired records are hidden immediately and deleted at the next purge. Make sure backups and the provider's retry window respect the stated retention period. Before opening the form, run the purge and submit a synthetic inquiry through the chosen provider to verify delivery and tracker integration.

## Owner-decision placeholders

All public settings live in one file, [`site.config.json`](site.config.json). Decided:

- `productName`: Agent4World, and `domain`: `https://agent4world.com` (AOS-Q-NAME-DOMAIN-POSITIONING)

Still marked `[owner's decision]`:

- `contactAddress`
- `leadRetentionDays` (`null` until approved)
- `pilotPrice`
- `supportPeriod`

`npm run check` fails if `productName` is empty or still marked, or if `domain` is not an `https` origin.
