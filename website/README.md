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

## Owner-decision placeholders

All undecided public settings live in one file, [`site.config.json`](site.config.json), marked `[owner's decision]`:

- `productName`
- `domain` / `domainPlaceholder`
- `contactAddress`
- `pilotPrice`
- `supportPeriod`

Updating those values and adding HTTPS deployment is handled in `AOS-W-WEBSITE-SKELETON` once `AOS-Q-NAME-DOMAIN-POSITIONING` is settled.
