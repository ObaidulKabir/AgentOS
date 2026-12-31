import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import GithubSlugger from "github-slugger";
import MarkdownIt from "markdown-it";
import { escapeHtml } from "./html.mjs";

export const quickstartArgs =
  ["run", "--local", "summarize.aol", "--offering", "pinned-1", "--input", "hello world", "--recording", "pinned.txt"];
const quickstartCommand = `aos ${quickstartArgs.map((arg) => arg.includes(" ") ? `"${arg}"` : arg).join(" ")}`;

export function quickstartFiles(release) {
  return ["summarize.aol", "pinned.txt"].map((file) => [file, release.read(`infra/smoke/${file}`)]);
}

const platforms = [
  ["Windows x64", "win-x64.zip"],
  ["Windows Arm64", "win-arm64.zip"],
  ["macOS Intel", "osx-x64.tar.gz"],
  ["macOS Apple silicon", "osx-arm64.tar.gz"],
  ["Linux x64", "linux-x64.tar.gz"],
  ["Linux Arm64", "linux-arm64.tar.gz"],
];

// The release workflow builds a Windows installer from the same aos.exe as each zip (AOS-REQ-WINDOWS-INSTALLER).
const windowsInstallers = [
  ["Windows x64", "win-x64.msi"],
  ["Windows Arm64", "win-arm64.msi"],
];

const encodePath = (file) => file.split("/").map(encodeURIComponent).join("/");

// The Release workflow pushes the .NET tool to NuGet only when NUGET_API_KEY is set, so a release
// may not be there. NuGet's flat-container index lists every published version of the package: the
// site links NuGet only when the version is listed, and otherwise the .nupkg on the GitHub release.
// Any failure counts as not published, because the GitHub link always works.
export async function findOnNuGet(version, { fetch: fetchImpl = globalThis.fetch, timeoutMs = 10_000 } = {}) {
  try {
    const response = await fetchImpl("https://api.nuget.org/v3-flatcontainer/agentos.cli/index.json", {
      signal: AbortSignal.timeout(timeoutMs),
    });
    if (!response.ok) return false;
    const { versions } = await response.json();
    return Array.isArray(versions) && versions.includes(version.toLowerCase());
  } catch {
    return false;
  }
}

export function loadRelease({ tag, metadata, repositoryUrl, cwd }) {
  if (!tag && !metadata) return null;
  if (!/^v\d+\.\d+\.\d+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$/.test(tag ?? "") || !metadata) {
    throw new Error("A release build needs AOS_RELEASE_TAG (vX.Y.Z or vX.Y.Z-prerelease) and AOS_RELEASE_METADATA.");
  }

  const release = JSON.parse(fs.readFileSync(metadata, "utf8"));
  const releaseUrl = `${repositoryUrl}/releases/tag/${tag}`;
  if (release?.tag_name !== tag || release.draft !== false || release.html_url !== releaseUrl || !Array.isArray(release.assets)) {
    throw new Error(`Metadata must describe a published GitHub release for ${tag} in ${repositoryUrl}.`);
  }

  const version = tag.slice(1);
  const tool = `AgentOS.Cli.${version}.nupkg`;
  const binaries = platforms.map(([label, suffix]) => ({ label, file: `aos-${version}-${suffix}` }));
  const installers = windowsInstallers.map(([label, suffix]) => ({ label, file: `aos-${version}-${suffix}` }));
  const assetUrl = (file) => `${repositoryUrl}/releases/download/${tag}/${encodeURIComponent(file)}`;
  const required = [tool, "SHA256SUMS.txt", "compose.yaml", ...[...installers, ...binaries].map(({ file }) => file)];
  for (const file of required) {
    if (!release.assets.some((asset) => asset?.name === file && asset.state === "uploaded" && asset.browser_download_url === assetUrl(file))) {
      throw new Error(`Release ${tag} is missing the uploaded asset ${file}.`);
    }
  }

  const git = (...args) => execFileSync("git", args, { cwd, encoding: "utf8", maxBuffer: 8 * 1024 * 1024 });
  const commit = git("rev-parse", "--verify", `refs/tags/${tag}^{commit}`).trim();
  const read = (file) => git("show", `${commit}:${file}`);
  const files = git("ls-tree", "-r", "-z", commit, "--", "docs").split("\0").flatMap((entry) => {
    const match = /^100(?:644|755) blob [0-9a-f]+\t(docs\/.+\.md)$/s.exec(entry);
    return match ? [match[1]] : [];
  });
  const routes = new Map(files.map((file) => {
    const stem = file.slice("docs/".length, -".md".length);
    if (stem.split("/").some((part) => !part || /[. ]$|[\\:]/.test(part))) {
      throw new Error(`Unsupported documentation path: ${file}`);
    }
    return [file, `/documentation/${stem === "README" ? "" : stem.endsWith("/README")
      ? `${encodePath(stem.slice(0, -"/README".length))}/`
      : `${encodePath(stem)}/`}`];
  }));
  if (!routes.has("docs/README.md") || new Set(Array.from(routes.values(), (route) => route.toLowerCase())).size !== routes.size) {
    throw new Error("Release documentation must have docs/README.md and unique page paths.");
  }

  return {
    version, tag, commit, releaseUrl, tool, binaries, installers, assetUrl, read, routes,
    image: `ghcr.io/${new URL(repositoryUrl).pathname.split("/")[1].toLowerCase()}/agentos-api:${version}`,
    repositoryUrl,
  };
}

export function renderDocs(release, productName = "Agent4World") {
  const md = new MarkdownIt({ html: false });
  md.renderer.rules.image = (tokens, index) => escapeHtml(tokens[index].content);
  const headingText = (token) => token.children
    .filter(({ type }) => ["text", "code_inline", "image"].includes(type))
    .map(({ content }) => content).join("");
  md.core.ruler.push("tagged-links-and-headings", (state) => {
    const slugger = new GithubSlugger();
    for (const [index, token] of state.tokens.entries()) {
      const next = state.tokens[index + 1];
      if (token.type === "heading_open" && next?.type === "inline") {
        token.attrSet("id", slugger.slug(headingText(next)));
      }

      for (const child of token.children ?? []) {
        if (child.type === "link_open") child.attrSet("href", resolveLink(release, state.env.file, child.attrGet("href")));
      }
    }
  });

  return Array.from(release.routes, ([file, route]) => {
    const markdown = release.read(file);
    const env = { file };
    const tokens = md.parse(markdown, env);
    const h1 = tokens.findIndex((token) => token.type === "heading_open" && token.tag === "h1");
    const title = (h1 < 0 ? "" : headingText(tokens[h1 + 1])) || path.posix.basename(file, ".md");
    return {
      route,
      title,
      description: `${title} — ${productName} ${release.tag} documentation.`,
      body: `<p class="notice">Documentation for <a href="${escapeHtml(release.releaseUrl)}">${release.tag}</a> · <a href="/documentation/">Documentation index</a></p>
        <article>${md.renderer.render(tokens, md.options, env)}</article>`,
    };
  });
}

export function resolveLink(release, from, href) {
  if (!href || href.startsWith("#") || /^[a-z][a-z0-9+.-]*:|^\/\//i.test(href)) return href;
  const [, file, suffix] = /^([^?#]*)(.*)$/.exec(href);
  if (!file) return `${release.routes.get(from)}${suffix}`;
  let decoded;
  try {
    decoded = decodeURIComponent(file);
  } catch {
    return "#";
  }
  const target = path.posix.resolve("/", path.posix.dirname(from), decoded).slice(1);
  const route = release.routes.get(target) ?? release.routes.get(`${target}/README.md`);
  return route ? `${route}${suffix}` : `${release.repositoryUrl}/blob/${release.commit}/${encodePath(target)}${suffix}`;
}

export function getStarted(release, aolAddress = null) {
  if (!release) return `<p class="notice">The no-clone quickstart will be available after the first published release. See <a href="/download/">Download</a> for release status.</p>`;
  const { version, tag, tool, assetUrl, onNuGet } = release;
  const fromNuGet = onNuGet
    ? `<p>If you have the .NET 10 SDK, install the pinned tool from NuGet:</p>
    <pre><code>dotnet tool install --global AgentOS.Cli --version ${version}</code></pre>
    <p>Or download <a href="${escapeHtml(assetUrl(tool))}">${tool}</a> into an empty <code>packages</code> directory,
      then install it from there:</p>`
    : `<p>If you have the .NET 10 SDK, download <a href="${escapeHtml(assetUrl(tool))}">${tool}</a> into an empty <code>packages</code>
      directory, then install it from there. This version is not on NuGet.</p>`;
  const guideFile = "docs/language/aol-guide.md";
  const guide = release.routes.get(guideFile);
  // Only surface setup when the selected release ships the documented server.
  const mcp = guide && /^## Use AOL in Cursor or Claude Code[ \t]*\r?$/m.test(release.read(guideFile)) ? `
    <h2>3. Connect AOL to Cursor or Claude Code</h2>
    <p>Install Node.js and use the <a href="${escapeHtml(guide)}#use-aol-in-cursor-or-claude-code">AOL guide's MCP setup</a>
      to save a launcher in your project root. It runs <code>aos mcp</code> from that directory, so file checks use your project.</p>
    <ul>
      <li><strong>Cursor:</strong> add the server to <code>.cursor/mcp.json</code> and check for <code>aos</code> and its tools in <strong>Tools &amp; MCP</strong>.</li>
      <li><strong>Claude Code:</strong> add the server to <code>.mcp.json</code>, approve it for the project, and check that <code>aos</code> is connected in <code>/mcp</code>.</li>
    </ul>
    <p>Ask the agent to read the reference's <code>keywords</code> section using <code>aol_read_section</code> and check <code>summarize.aol</code> using
      <code>aol_check</code>. Upgrading <code>aos</code> updates the bundled rules; restart the MCP connection after an upgrade.</p>` : "";
  const forAgents = aolAddress ? `
    <h2 id="ai-agents">Give AOL to an AI agent</h2>
    <p>This one address has the whole language as plain text, for ${tag}: what AOL can do, the guide, the grammar and every error code.</p>
    <p><a href="${escapeHtml(new URL(aolAddress).pathname)}">${escapeHtml(aolAddress)}</a></p>` : "";
  return `
    <h2>1. Install <code>aos</code> ${version}</h2>
    <p>On Windows, the simplest way is the <a href="/download/#windows-installer">Windows installer</a>: it puts <code>aos</code> on
      your PATH for you.</p>
    <p>On any platform, you can instead download and extract your platform's <a href="/download/#binaries">self-contained archive</a>. Add the extracted directory to
      your PATH, or replace <code>aos</code> below with the path to the executable.</p>
    ${fromNuGet}
    <pre><code>dotnet tool install --global AgentOS.Cli --version ${version} --add-source ./packages</code></pre>
    <p>Run <code>aos --version</code> and check that it reports ${version}.</p>
    <h2>2. Run the recorded sample</h2>
    <p>In an empty directory, save these two files from ${tag}. No repository clone, model account, or API key is needed.</p>
    ${quickstartFiles(release).map(([file, text]) => `<h3><code>${file}</code></h3>\n    <pre><code>${escapeHtml(text)}</code></pre>`).join("\n    ")}
    <pre><code>${escapeHtml(quickstartCommand)}</code></pre>
    <p>The output includes the recorded answer and <code>Execution.Completed</code>. No model calls are sent or billed.</p>${mcp}${forAgents}`;
}

export function downloads(release, repositoryUrl, productName = "Agent4World") {
  if (!release) return `<p class="notice">No release is configured for this build. Check <a href="${escapeHtml(repositoryUrl)}/releases">GitHub Releases</a> for published versions.</p>`;
  const { tag, version, assetUrl, releaseUrl, tool, binaries, installers, image, onNuGet, routes } = release;
  const link = (file) => escapeHtml(assetUrl(file));
  const nuget = onNuGet
    ? `<a href="https://www.nuget.org/packages/AgentOS.Cli/${version}">AgentOS.Cli ${version} on NuGet</a>, or
      <a href="${link(tool)}">download the .nupkg from GitHub</a>.`
    : `This version is not on NuGet: <a href="${link(tool)}">download the .nupkg from GitHub</a> and install it from there.`;
  // compose.yaml mounts files kept beside it in the repository's infra folder, so the server starts
  // from the release's source archive with the published image, not from the Compose file alone.
  const sourceArchive = `${repositoryUrl}/archive/refs/tags/${tag}.zip`;
  const runbook = routes?.get("docs/operations/single-machine.md");
  return `
    <p class="lead">Install from <a href="${escapeHtml(releaseUrl)}">${escapeHtml(productName)} ${tag} on GitHub Releases</a>.</p>
    <h2 id="windows-installer">Windows installer</h2>
    <p>The installer, <strong>Agent4World Runtime</strong>, puts <code>aos</code> on your PATH, adds a Start menu folder, and
      upgrades an earlier version in place. To remove it, open <strong>Uninstall Agent4World Runtime</strong> in that Start menu
      folder, or uninstall <strong>Agent4World Runtime</strong> from Windows' installed apps.</p>
    <ul>${installers.map(({ label, file }) => `<li><a href="${link(file)}">${label} installer (.msi)</a></li>`).join("")}</ul>
    <p>Its checksum is in SHA256SUMS.txt (below). The <a href="${escapeHtml(releaseUrl)}">release notes</a> say whether this
      release's installer is signed; Windows may warn before running an unsigned one.</p>
    <h2>.NET 10 tool</h2>
    <p>${nuget} See <a href="/get-started/">Get started</a> for installation.</p>
    <h2 id="binaries">Self-contained programs</h2>
    <ul>${binaries.map(({ label, file }) => `<li><a href="${link(file)}">${label}</a></li>`).join("")}</ul>
    <h2 id="server">Server</h2>
    <p>The server runs with Docker Compose and the published image, so nothing is built. The Compose file uses files kept
      beside it in the repository's <code>infra</code> folder, so start from this release's source code, not the Compose file alone.</p>
    <ol>
      <li><a href="${escapeHtml(sourceArchive)}">Download the source code of ${tag}</a> (.zip), extract it, and open a terminal
        in the extracted folder.</li>
      <li>Pull <a href="${escapeHtml(repositoryUrl)}/pkgs/container/agentos-api">the image from GitHub Container Registry</a>
        (Linux x64 or Arm64) and give it the name the Compose file uses:
        <pre><code>docker pull ${escapeHtml(image)}
docker tag ${escapeHtml(image)} agentos-api:local</code></pre></li>
      <li>Choose a database password, then start the server without building. In PowerShell:
        <pre><code>$env:POSTGRES_PASSWORD = "choose-one"
docker compose -f infra/compose.yaml up --no-build -d</code></pre>
        On macOS or Linux, set it with <code>export POSTGRES_PASSWORD=choose-one</code>.</li>
    </ol>
    <p>The server answers HTTPS on port 8443 of this machine. It refuses every request except <code>/health</code> until you mount
      an issuers file and an access file${runbook ? `: <a href="${escapeHtml(runbook)}">Run Agent OS on one machine</a> explains
      them and adds a demo with a development identity provider` : ""}. The release also attaches
      <a href="${link("compose.yaml")}">the Compose file</a>, so you can check it against SHA256SUMS.txt.</p>
    <h2>Verify before running</h2>
    <p><a href="${link("SHA256SUMS.txt")}">Download SHA256SUMS.txt</a> for the packages, programs, Compose file and image digest.
      The <a href="${escapeHtml(releaseUrl)}#how-to-verify">release verification instructions</a> cover checksums, signatures, and SBOMs.</p>`;
}
