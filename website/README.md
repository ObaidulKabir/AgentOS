# Agent4World website

The public website of Agent4World, the public name of Agent OS (the code, packages and commands keep the AgentOS names), served at <https://agent4world.com>. It is a static site with zero cookies and zero third-party scripts (`AOS-W-WEBSITE-BUILD-WITH-PLACEHOLDERS`, `AOS-W-WEBSITE-SKELETON`, ADR-0054). The optional contact relay and page counter run separately on a business-controlled host. It is in English only, and it has no news or pilot sign-up: the Contact page is the way in.

## Build and verify

```bash
cd website
npm ci
npm test
npm run build
npm run check
```

The default preview writes eight pages, `styles.css`, the three icons, the link-preview picture `social-card.png`, `sitemap.xml`, and `robots.txt` to `website/dist/` without a release or network access at build time. `npm run check` verifies all generated pages, metadata, sitemap entries, links, images, and that only the configured first-party form and script are present.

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

The Contact page follows ADR-0054. Sales and pilot inquiries go through the Talk to us form when connected; private security reports and privacy requests are separate routes. The approved privacy address and inbox is `hello@agent4world.com`.

### Deploy the optional form and page counter

The static site stays on GitHub Pages. `websiteServiceOrigin: null` ships no form or analytics script. To enable them:

1. Provision a business-controlled HTTPS subdomain (for example `forms.agent4world.com`) and proxy it to the service on `127.0.0.1:8787`. Use a service account, exclude request bodies, cookie headers and visitor data from proxy access logs, and disable cookie-based edge features. Keep the port private. The service checks the browser's `Origin` header against the configured site and caps outgoing mail separately because automated clients can send their own headers.
2. Set `AOS_WEBSITE_SENDMAIL` to the absolute path of a sendmail-compatible **SMTP submission client that does not keep a local spool**, such as `msmtp`. Configure it outside the repository to use authenticated TLS and your business mail account. Set `AOS_WEBSITE_FROM` to a verified business sender on that account. The application uses `contactAddress` as the fixed recipient and does not store submissions. Do not configure recipient overrides, request logging, or a retained copy in the relay.
3. Give `AOS_WEBSITE_COUNTS_DB` a private, persistent SQLite file path, separate from the lead tracker; give `AOS_WEBSITE_SITEMAP` an absolute path to the build's `sitemap.xml`. Refresh it and restart the service when publishing a changed sitemap so newly added pages count. Run `node --experimental-sqlite service/server.mjs` in `website/` under the service account. `PORT` can override `8787`.
4. Once the service is ready, set `websiteServiceOrigin` to the HTTPS subdomain origin in `site.config.json`, build, check and deploy. Submit a synthetic inquiry on the deployed site and confirm it arrives in the inbox and displays a confirmation. With a clean browser profile, visit every page in the deployed sitemap and check storage and network logs for cookies and third-party requests. Confirm the counts increase for the tested pages and that a test visit from an external site increments its referrer hostname. Verify both steps before announcing availability. Set `websiteServiceOrigin` back to `null` and redeploy if either integration needs to be disabled.

The counter stores only day (UTC), published page path, referring hostname if present, and count. It neither records full referrer URLs nor tries to identify people or count unique visitors. Internal, missing, or invalid referrers have an empty label; overflow labels roll up into `(other)`. Operators can query `page_views` directly from the private database, for example `SELECT page, referrer, SUM(count) AS views FROM page_views GROUP BY page, referrer;`.

### Separate lead tracker rollout

The relay does not write to the lead tracker. The owner approved 30-day lead retention; do not activate tracker intake until routing owners are assigned and the integration, matching privacy notice, and purge schedule are in place. On the private tracker host, use Node 22 and a SQLite database in a persistent directory writable only by the operator account. Set `AOS_LEADS_DB` to its absolute path **outside the repository and public site**. At tracker rollout, set `leadRetentionDays` in `site.config.json` to 30. `null` prevents the tracker from opening.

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
- `contactAddress`: `hello@agent4world.com`

Not activated yet:

- `websiteServiceOrigin`: `null` until the form and counter backend is ready
- `leadRetentionDays`: `null` until the separate tracker rollout (30 days approved)

Still marked `[owner's decision]`:

- `pilotPrice`
- `supportPeriod`

`npm run check` fails if `productName` is empty or still marked, or if `domain` is not an `https` origin.
