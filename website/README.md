# Agent OS Website

Static website built with zero external runtime dependencies, zero cookies, and zero third-party scripts (`AOS-W-WEBSITE-BUILD-WITH-PLACEHOLDERS`, ADR-0054).

## Build and verify

```bash
cd website
npm ci
npm test
npm run build
npm run check
```

The default preview writes eight pages, `styles.css`, `sitemap.xml`, and `robots.txt` to `website/dist/` without a release or network access at build time. `npm run check` verifies all generated pages, their metadata, sitemap entries, internal links, and the absence of scripts and external assets. Tests use temporary repositories and release metadata; they do not publish or download anything.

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

Run **Website → Run workflow** with the published tag to verify the site and run its recorded sample from the released Linux binary in an empty directory with networking disabled. Release publications can also trigger this job, but a release created by the repository’s `GITHUB_TOKEN` does not trigger a second workflow; use the manual run for those releases. Neither path deploys the site.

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

All undecided public settings live in one file, [`site.config.json`](site.config.json), marked `[owner's decision]`:

- `productName`
- `domain` / `domainPlaceholder`
- `contactAddress`
- `leadRetentionDays` (`null` until approved)
- `pilotPrice`
- `supportPeriod`

Updating those values and adding HTTPS deployment is handled in `AOS-W-WEBSITE-SKELETON` once `AOS-Q-NAME-DOMAIN-POSITIONING` is settled.
