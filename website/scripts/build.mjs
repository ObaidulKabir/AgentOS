import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const rootDir = path.resolve(__dirname, "..");
const distDir = path.join(rootDir, "dist");
const config = JSON.parse(fs.readFileSync(path.join(rootDir, "site.config.json"), "utf8"));

function escapeHtml(value) {
  return String(value)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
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

const pages = [
  {
    route: "/",
    title: `${config.productName} — Governed, budgeted, explainable AI agents`,
    description:
      "Run multi-agent applications declared in AOL with one kernel admission pipeline, reserve/commit budgets, independent quality gates, and durable PostgreSQL execution.",
    body: `
      <section class="hero">
        <h1>Governed, budgeted, and explainable multi-agent applications</h1>
        <p class="lead">
          <strong>${escapeHtml(config.productName)}</strong> is an operating-system layer for AI agent applications declared in
          Agent Objective Language (AOL). Teams building with LLMs stall before production when agents run without cost limits,
          action approvals, independent quality checks, or an audit trail. ${escapeHtml(config.productName)} enforces all four
          through one kernel admission pipeline — locally or self-hosted under Apache-2.0.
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
            <p>Runs locally or in your own infrastructure with OpenAI-compatible and native Anthropic Messages providers. Sends nothing to its makers.</p>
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
      <p class="lead">
        Try ${escapeHtml(config.productName)} locally with recorded answers at zero model cost, or run the single-machine
        server with PostgreSQL 18 and HTTPS.
      </p>

      <h2>1. Local trial with the <code>aos</code> CLI</h2>
      <p>Install the CLI from the <a href="/download/">Download</a> page (as a .NET 10 global tool or a self-contained binary), then check, test, and run a sample with recorded answers:</p>
      <pre><code>aos check samples/MarketBrief/MarketBrief.aol
aos test samples/MarketBrief/MarketBrief.aol
aos run --local infra/smoke/summarize.aol \\
  --offering pinned-1 \\
  --input "hello world" \\
  --recording infra/smoke/pinned.txt</code></pre>
      <p>Recorded runs make zero outbound network calls and cost nothing.</p>

      <h2>2. Single-machine server (Docker Compose + HTTPS)</h2>
      <p>Start PostgreSQL 18, run the one-shot <code>migrate</code> command, start the development OIDC identity provider, and run the Market Brief demo over HTTPS:</p>
      <pre><code>export POSTGRES_PASSWORD=choose-one
docker compose -f infra/compose.yaml -f infra/compose.demo.yaml up --build -d api
docker compose -f infra/compose.yaml -f infra/compose.demo.yaml run --rm demo</code></pre>
      <p>Full step-by-step instructions are in <a href="/documentation/">Documentation</a> (<code>docs/operations/single-machine.md</code>).</p>
    `,
  },
  {
    route: "/documentation/",
    title: `Documentation — ${config.productName}`,
    description:
      "Architecture specifications, AOL language guide, single-machine install runbook, system requirements, settings reference, upgrade guide, and support policy.",
    body: `
      <h1>Documentation</h1>
      <p class="lead">
        Documentation is maintained in the repository's <code>docs/</code> folder so it stays aligned with the code on every release.
      </p>

      <div class="notice">
        <strong>Release-tag HTML generation:</strong> Automated HTML documentation generation from <code>docs/</code> at each release tag is wired in <code>AOS-W-WEBSITE-DOCS-AND-DOWNLOAD</code>. Until the first tagged release, browse the documents in the <a href="${escapeHtml(config.repositoryUrl)}/tree/master/docs">repository <code>docs/</code> directory</a>.
      </div>

      <table>
        <thead>
          <tr><th>Area</th><th>Repository path</th><th>What it covers</th></tr>
        </thead>
        <tbody>
          <tr><td>AOL language guide</td><td><code>docs/language/aol-guide.md</code></td><td>Types, agents, capabilities, autonomy, budgets, contracts, reactions, and tests</td></tr>
          <tr><td>Single-machine runbook</td><td><code>docs/operations/single-machine.md</code></td><td>Docker Compose + PostgreSQL 18 + HTTPS + development OIDC Market Brief demo</td></tr>
          <tr><td>System requirements</td><td><code>docs/operations/system-requirements.md</code></td><td>Supported OSes, CPU architectures, PostgreSQL 18, memory, and offline operation</td></tr>
          <tr><td>Settings reference</td><td><code>docs/operations/settings-reference.md</code></td><td>Every <code>AGENTOS_*</code>, ASP.NET Core, and Compose environment variable</td></tr>
          <tr><td>Upgrade and rollback</td><td><code>docs/operations/upgrade-and-rollback.md</code></td><td>Forward-only upgrades with <code>pg_dump</code>, one-shot <code>migrate</code>, and <code>pg_restore</code> rollback</td></tr>
          <tr><td>Support policy</td><td><code>docs/operations/support-policy.md</code></td><td>Release tracks and security-fix window (previous release window: ${escapeHtml(config.supportPeriod)})</td></tr>
          <tr><td>Architecture &amp; ADRs</td><td><code>docs/architecture/</code></td><td>Charter, Domain Model, AOL, Runtime, Context OS, Resource &amp; Quality, and ADRs</td></tr>
        </tbody>
      </table>
    `,
  },
  {
    route: "/download/",
    title: `Download — ${config.productName}`,
    description:
      "Distribution channels for the aos CLI (.NET global tool and self-contained binaries) and the self-hosted server container image, with verification steps.",
    body: `
      <h1>Download</h1>
      <p class="lead">
        Every tagged release builds all three channels from the same commit with the same version number, SHA-256 checksums,
        CycloneDX SBOMs, and keyless Cosign signatures.
      </p>

      <div class="notice">
        <strong>First public release pending:</strong> Release links and checksums will be populated automatically when the first version tag is published. Domain placeholder: <code>${escapeHtml(config.domainPlaceholder)}</code>.
      </div>

      <table>
        <thead>
          <tr><th>Channel</th><th>Audience</th><th>How you get it</th></tr>
        </thead>
        <tbody>
          <tr><td>.NET 10 global tool</td><td>Developers with .NET 10</td><td><code>dotnet tool install --global AgentOS.Cli</code></td></tr>
          <tr><td>Self-contained <code>aos</code> binaries</td><td>Developers without .NET</td><td>GitHub Releases archives for <code>win-x64</code>, <code>win-arm64</code>, <code>osx-arm64</code>, <code>osx-x64</code>, <code>linux-x64</code>, <code>linux-arm64</code></td></tr>
          <tr><td>Server container image</td><td>Self-hosted operators</td><td>GitHub Container Registry (<code>linux/amd64</code>, <code>linux/arm64</code>) + <code>infra/compose.yaml</code></td></tr>
        </tbody>
      </table>

      <h2>Verify before you run</h2>
      <p>Every release publishes <code>SHA256SUMS.txt</code>, <code>*.cdx.json</code> CycloneDX SBOMs, <code>*.sigstore.json</code> keyless Cosign bundles, and GitHub build provenance attestations. See the <a href="/security/">Security and trust</a> page for full details.</p>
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
      <p>Report suspected vulnerabilities privately following <code>SECURITY.md</code> in the repository — never in public issues or discussions. Support window for previous releases: <code>${escapeHtml(config.supportPeriod)}</code>.</p>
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

      <table>
        <thead>
          <tr><th>Question</th><th>Where it goes</th></tr>
        </thead>
        <tbody>
          <tr><td>How do I…? General usage</td><td><a href="${escapeHtml(config.discussionsUrl)}">GitHub Discussions</a></td></tr>
          <tr><td>Bug report or feature request</td><td><a href="${escapeHtml(config.issuesUrl)}">GitHub Issues</a></td></tr>
          <tr><td>Security vulnerability</td><td>Private vulnerability reporting via <code>SECURITY.md</code> in the <a href="${escapeHtml(config.repositoryUrl)}">repository</a></td></tr>
          <tr><td>Pilot, pricing, or partnership</td><td>Contact address: <code>${escapeHtml(config.contactAddress)}</code></td></tr>
          <tr><td>Privacy or data request</td><td>Contact address: <code>${escapeHtml(config.contactAddress)}</code></td></tr>
        </tbody>
      </table>

      <div class="notice">
        <strong>Contact form:</strong> The privacy-preserving contact form (name, email, and message only, delivered to the shared inbox) is added in <code>AOS-W-WEBSITE-CONTACT-AND-STATS</code> once the owner supplies the inbox and form service. This site sets no cookies and loads no third-party trackers.
      </div>
    `,
  },
];

function renderPage(page) {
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
  <link rel="stylesheet" href="/styles.css">
</head>
<body>
  <header class="site-header">
    <div class="container header-inner">
      <a class="brand" href="/">${escapeHtml(config.productName)}</a>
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

fs.rmSync(distDir, { recursive: true, force: true });
fs.mkdirSync(distDir, { recursive: true });
fs.copyFileSync(path.join(rootDir, "src", "styles.css"), path.join(distDir, "styles.css"));

for (const page of pages) {
  const outDir = page.route === "/" ? distDir : path.join(distDir, page.route.replace(/^\/|\/$/g, ""));
  fs.mkdirSync(outDir, { recursive: true });
  fs.writeFileSync(path.join(outDir, "index.html"), renderPage(page), "utf8");
}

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
