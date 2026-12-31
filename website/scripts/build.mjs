import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { escapeHtml } from "./html.mjs";
import { downloads, findOnNuGet, getStarted, loadRelease, renderDocs } from "./release.mjs";
import { aolRoute, aolText } from "./aol.mjs";
import { contactDetails, securityReporting } from "./contact.mjs";
import { iconLinks, linkPreview, markSvg, siteFiles } from "./brand.mjs";
import { serviceOrigin, statsScript, statsTag } from "./services.mjs";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const rootDir = path.resolve(__dirname, "..");
const config = JSON.parse(fs.readFileSync(path.join(rootDir, "site.config.json"), "utf8"));

// The header logo: the mark, hidden from screen readers, then the name; the link is announced once, by its label.
const headerMark = markSvg("full", { attributes: 'class="brand-mark" width="36" height="36" aria-hidden="true" focusable="false"' }).trim()
  .replace(/\n/g, "\n        ");
// Set as in the logo: "agent", a bold blue "4", "world".
const nameParts = config.productName.toLowerCase().match(/^(\D*)(\d+)(.*)$/);
const brandName = nameParts
  ? `${escapeHtml(nameParts[1])}<span class="brand-digit">${nameParts[2]}</span>${escapeHtml(nameParts[3])}`
  : escapeHtml(config.productName);
const headIcons = iconLinks().join("\n  ");
const previewImage = new URL(linkPreview.route, config.domain).toString();

// What chat apps and social sites show for a link to the page (AOS-REQ-LOGO-BEYOND-WEBSITE AC-4): its title, description
// and address beside a picture of the mark, which this site serves. X (Twitter) reads the og: tags too.
function linkPreviewTags(page, canonical) {
  return [
    `<meta property="og:type" content="website">`,
    `<meta property="og:site_name" content="${escapeHtml(config.productName)}">`,
    `<meta property="og:title" content="${escapeHtml(page.title)}">`,
    `<meta property="og:description" content="${escapeHtml(page.description)}">`,
    `<meta property="og:url" content="${escapeHtml(canonical)}">`,
    `<meta property="og:image" content="${escapeHtml(previewImage)}">`,
    `<meta property="og:image:type" content="image/png">`,
    `<meta property="og:image:width" content="${linkPreview.width}">`,
    `<meta property="og:image:height" content="${linkPreview.height}">`,
    `<meta property="og:image:alt" content="${escapeHtml(linkPreview.alt)}">`,
    `<meta name="twitter:card" content="summary_large_image">`,
  ].join("\n  ");
}

const navItems = [
  { href: "/", label: "Home" },
  { href: "/how-it-works/", label: "How it works" },
  { href: "/get-started/", label: "Get started" },
  { href: "/documentation/", label: "Documentation" },
  { href: "/download/", label: "Download" },
  { href: "/security/", label: "Security and trust" },
  { href: "/pilot/", label: "Pilot" },
  { href: "/contact/", label: "Contact" },
];

const sitePages = (release, contactConfig) => [
  {
    route: "/",
    title: `${config.productName} — Run AI agents your auditors will sign off`,
    description:
      `Run AI agents your auditors will sign off: every model call budgeted, approved and explained. ${config.productName} is self-hosted and Apache-2.0 licensed.`,
    body: `
      <section class="hero">
        <h1>Run AI agents your auditors will sign off</h1>
        <p class="lead"><strong>Every model call budgeted, approved and explained.</strong></p>
        <p class="lead">
          Teams already building with large language models stall before production when agents run without cost limits,
          action approvals, independent quality checks or an audit trail. <strong>${escapeHtml(config.productName)}</strong> runs
          agent applications declared in Agent Objective Language (AOL) and enforces all four through one admission pipeline.
          It is built for .NET teams first, and runs on your own machines or servers under Apache-2.0.
        </p>
        <div class="actions">
          <a class="btn btn-primary" href="/get-started/">Get started</a>
          <a class="btn btn-secondary" href="/contact/">Contact</a>
          <a class="btn btn-secondary" href="/how-it-works/">How it works</a>
        </div>
      </section>

      <section>
        <h2>What it gives you</h2>
        <div class="grid">
          <div class="card">
            <h3>Declarative applications (AOL)</h3>
            <p>Define agents, capabilities, autonomy rules, money and token budgets, collaboration spaces, reactions, and quality contracts in one checked <code>.aol</code> file compiled to a content-addressed <code>.aopkg</code>.</p>
          </div>
          <div class="card">
            <h3>Single admission pipeline</h3>
            <p>Every execution start, model call, MCP/HTTP tool call, delegation, artifact publication, and timer passes through one ordered admission pipeline.</p>
          </div>
          <div class="card">
            <h3>Hard and soft budgets</h3>
            <p>Reserve estimated money and tokens before each call, settle actual usage afterward, switch profiles at soft thresholds, and hard-stop calls that would exceed the cap.</p>
          </div>
          <div class="card">
            <h3>Independent quality gates</h3>
            <p>Run deterministic evaluators first and independent L2 model judges from a separate model family, with bounded revision and journaled verdicts.</p>
          </div>
          <div class="card">
            <h3>Durable recovery &amp; Explain API</h3>
            <p>Journal every step and model call to PostgreSQL 18 so restarts resume without repeating paid calls. Explain why any step acted without exposing raw prompt or answer text.</p>
          </div>
          <div class="card">
            <h3>Self-hosted, Apache-2.0, zero telemetry</h3>
            <p>Runs only on your own machines or servers, with OpenAI-compatible and native Anthropic Messages providers. There is no hosted service, and it sends nothing to its makers.</p>
          </div>
        </div>
      </section>
    `,
  },
  {
    route: "/how-it-works/",
    title: `How it works — ${config.productName}`,
    description:
      "How AOL, the compiler, the kernel admission pipeline, PostgreSQL 18 durability, model/tool gateways, and independent quality gates work together.",
    body: `
      <h1>How it works</h1>
      <p class="lead">
        Applications declare <em>what</em> work must be achieved and under <em>which</em> rules; the kernel enforces admission,
        budgets, quality gates, and durable recovery.
      </p>

      <h2>Execution lifecycle</h2>
      <ol>
        <li><strong>Declare &amp; compile (AOL → <code>.aopkg</code>):</strong> The compiler statically checks types, refinements, capability conformance, acyclic work-item dependencies, autonomy rules (most-restrictive-wins), contracts, and reactions, then lowers to canonical JSON (CSM) and a content-hashed <code>.aopkg</code>.</li>
        <li><strong>Admit every command:</strong> Every state change passes through one ordered pipeline: Envelope → Deduplication → Authentication → Permission → State Validity → Autonomy → Policy → Budget (money &amp; token reserve/settle) → Apply.</li>
        <li><strong>Journal to PostgreSQL 18:</strong> Execution state, ordered events, step journals, model/tool calls, artifact versions, quality verdicts, durable timers, and access records are committed atomically with lease fencing.</li>
        <li><strong>Route through gateways:</strong> Model calls go through OpenAI-compatible or native Anthropic Messages adapters with fallback chains; external tools go through admitted MCP (Streamable HTTP) and HTTP gateways.</li>
        <li><strong>Verify with independent quality gates:</strong> Contracts run deterministic L1 evaluators first and L2 model judges from an independent model family, driving bounded remediation (<code>revise</code>, <code>escalate model</code>, <code>fail</code>).</li>
        <li><strong>Observe &amp; explain:</strong> Stream events over SSE (<code>/v1/executions/{id}/events/stream</code>) and inspect step decisions via the Explain API (<code>/v1/executions/{id}/explanation</code>), which withholds prompt, answer, and tool text.</li>
      </ol>

      <p>Next: <a href="/get-started/">Get started locally</a> or read the <a href="/documentation/">Documentation</a>.</p>
    `,
  },
  {
    route: "/get-started/",
    title: `Get started — ${config.productName}`,
    description:
      "Run an AOL application locally with recorded answers at zero cost, or start the single-machine HTTPS server with Docker Compose.",
    body: `
      <h1>Get started</h1>
      ${getStarted(release, aolText(release, config) && new URL(aolRoute, config.domain).toString())}
      <p>For server setup with Docker Compose, see the <a href="/documentation/">documentation</a>.</p>
    `,
  },
  ...(!release ? [{
    route: "/documentation/",
    title: `Documentation — ${config.productName}`,
    description:
      "Architecture specifications, AOL language guide, single-machine install runbook, system requirements, settings reference, upgrade guide, and support policy.",
    body: `
      <h1>Documentation</h1>
      <p class="lead">
        Documentation is maintained in the repository's <code>docs/</code> folder so it stays aligned with the code on every release.
      </p>

      <p class="notice">No release is configured for this build. Browse the
        <a href="${escapeHtml(config.repositoryUrl)}/tree/master/docs">development documentation on GitHub</a>.</p>
    `,
  }] : renderDocs(release, config.productName)),
  {
    route: "/download/",
    title: `Download — ${config.productName}`,
    description:
      "Distribution channels for the aos CLI (.NET global tool and self-contained binaries) and the self-hosted server container image, with verification steps.",
    body: `
      <h1>Download</h1>
      <p>${escapeHtml(config.productName)} is self-hosted only: you install it on your own machines or servers. There is no hosted
        service to sign up for.</p>
      ${downloads(release, config.repositoryUrl, config.productName)}
    `,
  },
  {
    route: "/security/",
    title: `Security and trust — ${config.productName}`,
    description:
      "How authentication, tenant isolation, secrets, zero-telemetry offline execution, non-root containers, supply-chain signing, and vulnerability reporting work.",
    body: `
      <h1>Security and trust</h1>
      <p class="lead">
        Built for teams whose security reviewers and auditors need concrete, verifiable controls — with no telemetry and no
        unverified claims.
      </p>

      <div class="grid">
        <div class="card">
          <h3>Self-hosted only</h3>
          <p>${escapeHtml(config.productName)} runs on your own machines or servers, so your data and model keys stay with you. There is no hosted ${escapeHtml(config.productName)} service.</p>
        </div>
        <div class="card">
          <h3>Zero telemetry &amp; offline-ready</h3>
          <p>Neither the CLI nor the server image sends data to its makers. Every release is verified on network-isolated runners (<code>--network none</code> / internal-only Docker network).</p>
        </div>
        <div class="card">
          <h3>OIDC bearer tokens &amp; tenant isolation</h3>
          <p>Production API calls require asymmetric-signed OIDC/JWT bearer tokens over HTTPS (ADR-0046). Callers and grants live in PostgreSQL; cross-tenant reads return <code>404</code>.</p>
        </div>
        <div class="card">
          <h3>Non-root container &amp; no baked secrets</h3>
          <p>The server image runs as UID <code>1654</code> (non-root) and reads database passwords and model keys only from runtime environment variables.</p>
        </div>
        <div class="card">
          <h3>Signed releases &amp; SBOMs</h3>
          <p>Every release file and container image carries SHA-256 checksums, CycloneDX SBOMs, keyless Cosign signatures, and GitHub build provenance attestations.</p>
        </div>
      </div>

      <h2>Explain API privacy</h2>
      <p>The Explain API (<code>/v1/executions/{id}/explanation</code>) answers why a step acted as it did (reads, offering choice, admission decisions, gate verdicts) while withholding prompt, answer, and tool text.</p>

      <h2>Report a security vulnerability</h2>
      <p>Report suspected vulnerabilities privately: see ${securityReporting(config.repositoryUrl)}.
        We aim to acknowledge reports within 2 business days. Never report vulnerabilities in public issues or discussions.
        Support window for previous releases: <code>${escapeHtml(config.supportPeriod)}</code>.</p>
    `,
  },
  {
    route: "/pilot/",
    title: `Pilot — ${config.productName}`,
    description:
      "A focused 4–6 week pilot on one real application with pre-agreed AOL quality criteria, your own model keys, and a written final report.",
    body: `
      <h1>Pilot</h1>
      <p class="lead">
        Evaluate ${escapeHtml(config.productName)} on one of your real multi-agent workflows before committing to a wider rollout.
      </p>

      <table>
        <thead>
          <tr><th>Aspect</th><th>Details</th></tr>
        </thead>
        <tbody>
          <tr><td>Length</td><td>4 to 6 weeks</td></tr>
          <tr><td>What you provide</td><td>One real application workflow and your own model provider keys (nothing leaves your control)</td></tr>
          <tr><td>Success criteria</td><td>Written before the pilot starts, expressed as an AOL quality contract where possible</td></tr>
          <tr><td>What you receive</td><td>A written result covering what ran, what it cost, what passed the quality gate, and recommended next steps</td></tr>
          <tr><td>Price and terms</td><td><code>${escapeHtml(config.pilotPrice)}</code></td></tr>
        </tbody>
      </table>

      <div class="actions">
        <a class="btn btn-primary" href="/contact/">Request a pilot conversation</a>
        <a class="btn btn-secondary" href="/security/">Review security answers</a>
      </div>
    `,
  },
  {
    route: "/contact/",
    title: `Contact — ${config.productName}`,
    description:
      "How to reach the team for how-to questions, bug reports, security vulnerabilities, pilots, and privacy requests.",
    body: `
      <h1>Contact</h1>
      <p class="lead">
        Every kind of question has one clear route so nothing is lost.
      </p>

      ${contactDetails(contactConfig)}
    `,
  },
];

function renderPage(page, service) {
  const navLinks = navItems
    .map((item) => {
      const current = item.href === page.route ? ' aria-current="page"' : "";
      return `<a href="${item.href}"${current}>${escapeHtml(item.label)}</a>`;
    })
    .join("\n          ");

  const canonical = new URL(page.route, config.domain).toString();

  return `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>${escapeHtml(page.title)}</title>
  <meta name="description" content="${escapeHtml(page.description)}">
  <link rel="canonical" href="${escapeHtml(canonical)}">
  ${linkPreviewTags(page, canonical)}
  ${headIcons}
  <link rel="stylesheet" href="/styles.css">
  ${service ? statsTag(service, page.route) : ""}
</head>
<body>
  <header class="site-header">
    <div class="container header-inner">
      <a class="brand" href="/" aria-label="${escapeHtml(config.productName)}">
        ${headerMark}
        <span class="brand-name">${brandName}</span>
      </a>
      <nav class="site-nav" aria-label="Primary">
          ${navLinks}
      </nav>
    </div>
  </header>
  <main class="container">
    ${page.body.trim()}
  </main>
  <footer class="site-footer">
    <div class="container footer-inner">
      <span>${escapeHtml(config.productName)} · Licensed under Apache-2.0 · No cookies, no third-party trackers.</span>
      <span><a href="/security/">Security</a> · <a href="/contact/">Contact</a> · <a href="/sitemap.xml">Sitemap</a></span>
    </div>
  </footer>
</body>
</html>
`;
}

export function buildSite({ release, distDir, contactConfig = config }) {
  const service = serviceOrigin(contactConfig);
  const pages = sitePages(release, contactConfig);
  fs.rmSync(distDir, { recursive: true, force: true });
  fs.mkdirSync(distDir, { recursive: true });
  fs.copyFileSync(path.join(rootDir, "src", "styles.css"), path.join(distDir, "styles.css"));
  if (service) {
    fs.copyFileSync(path.join(rootDir, "src", statsScript.slice(1)), path.join(distDir, statsScript.slice(1)));
  }
  for (const [route, content] of Object.entries(siteFiles())) fs.writeFileSync(path.join(distDir, route.slice(1)), content);

  for (const page of pages) {
    const outDir = path.join(distDir, decodeURIComponent(page.route).slice(1));
    fs.mkdirSync(outDir, { recursive: true });
    fs.writeFileSync(path.join(outDir, "index.html"), renderPage(page, service), "utf8");
  }

  const aol = aolText(release, config);
  if (aol) fs.writeFileSync(path.join(distDir, aolRoute.slice(1)), aol, "utf8");

  const sitemapEntries = pages
    .map((page) => `  <url><loc>${escapeHtml(new URL(page.route, config.domain).toString())}</loc></url>`)
    .join("\n");

  const sitemap = `<?xml version="1.0" encoding="UTF-8"?>
<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
${sitemapEntries}
</urlset>
`;
  fs.writeFileSync(path.join(distDir, "sitemap.xml"), sitemap, "utf8");

  const robots = `User-agent: *\nAllow: /\nSitemap: ${new URL("/sitemap.xml", config.domain).toString()}\n`;
  fs.writeFileSync(path.join(distDir, "robots.txt"), robots, "utf8");

  console.log(`Built ${pages.length} static pages + sitemap.xml into ${distDir}`);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const release = loadRelease({
    tag: process.env.AOS_RELEASE_TAG,
    metadata: process.env.AOS_RELEASE_METADATA,
    repositoryUrl: config.repositoryUrl,
    cwd: path.dirname(rootDir),
  });
  if (release) {
    release.onNuGet = await findOnNuGet(release.version);
    console.log(`AgentOS.Cli ${release.version} ${release.onNuGet ? "is" : "is not"} on NuGet.`);
  }
  buildSite({ distDir: path.join(rootDir, "dist"), release });
}
