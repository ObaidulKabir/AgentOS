import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { buildSite } from "./build.mjs";
import { findOnNuGet, loadRelease } from "./release.mjs";

const root = fileURLToPath(new URL("../", import.meta.url));
const { repositoryUrl } = JSON.parse(fs.readFileSync(path.join(root, "site.config.json"), "utf8"));
const tag = "v1.2.3-beta.1";
const version = tag.slice(1);
const releaseUrl = `${repositoryUrl}/releases/tag/${tag}`;
const assetUrl = (file) => `${repositoryUrl}/releases/download/${tag}/${file}`;
const files = [
  "compose.yaml", "SHA256SUMS.txt", `AgentOS.Cli.${version}.nupkg`,
  ...["win-x64.zip", "win-arm64.zip", "osx-x64.tar.gz", "osx-arm64.tar.gz", "linux-x64.tar.gz", "linux-arm64.tar.gz"]
    .map((platform) => `aos-${version}-${platform}`),
  ...["win-x64.msi", "win-arm64.msi"].map((platform) => `aos-${version}-${platform}`),
];

function tempDir(t) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "agentos-website-"));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  return dir;
}

function write(cwd, file, content) {
  const target = path.join(cwd, file);
  fs.mkdirSync(path.dirname(target), { recursive: true });
  fs.writeFileSync(target, content);
}

function fixture(t, { projectDocs = false } = {}) {
  const cwd = tempDir(t);
  const git = (...args) => execFileSync("git", ["-c", "user.name=Website Fixture", "-c", "user.email=website@example.invalid", "-c", "core.autocrlf=false", ...args], { cwd, encoding: "utf8" }).trim();
  git("init", "--quiet");
  write(cwd, "docs/README.md", `# Tagged docs

[Guide](guide/Install%20Guide.md#read--install)
[Section](guide/)
[License](../LICENSE)
![Remote image](https://example.invalid/pixel.gif)
<script src="https://example.invalid/tracker.js"></script>
`);
  write(cwd, "docs/guide/README.md", "# Section\n");
  write(cwd, "docs/guide/Install Guide.md", "# Install guide\n\n## Read & install\n\n## Read & install\n\n[Back](../README.md)\n");
  write(cwd, "infra/smoke/summarize.aol", "tagged > AOL\n");
  write(cwd, "infra/smoke/pinned.txt", "tagged & recording\n");
  write(cwd, "LICENSE", "Fixture license\n");
  if (projectDocs) {
    fs.rmSync(path.join(cwd, "docs"), { recursive: true });
    for (const dir of ["docs", "infra/smoke"]) {
      fs.cpSync(path.resolve(root, "..", dir), path.join(cwd, dir), { recursive: true });
    }
  }
  git("add", ".");
  git("commit", "--quiet", "-m", "Released snapshot");
  git("tag", "-a", tag, "-m", "Fixture only");
  const commit = git("rev-parse", "HEAD");
  write(cwd, "docs/README.md", "# Unreleased working tree documentation\n");
  write(cwd, "infra/smoke/pinned.txt", "unreleased recording\n");
  git("add", ".");
  git("commit", "--quiet", "-m", "Development snapshot");

  const metadata = path.join(cwd, "release.json");
  const release = {
    tag_name: tag, draft: false, html_url: releaseUrl,
    assets: files.map((name) => ({ name, state: "uploaded", browser_download_url: assetUrl(name) })),
  };
  const save = (data) => fs.writeFileSync(metadata, JSON.stringify(data));
  save(release);
  return { input: { cwd, tag, repositoryUrl, metadata }, commit, release, save };
}

function check(distDir) {
  const checker = path.join(root, "scripts", "check.mjs");
  return spawnSync(process.execPath, [checker, distDir], { encoding: "utf8" });
}

test("preview does not promise a release or display checkout-dependent commands", (t) => {
  assert.equal(loadRelease({}), null);
  const distDir = tempDir(t);
  buildSite({ release: null, distDir });
  const started = fs.readFileSync(path.join(distDir, "get-started", "index.html"), "utf8");
  assert.match(started, /first published release/);
  assert.doesNotMatch(started, /aos (check|test|run)|git clone/);
  const result = check(distDir);
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /8 pages/);
});

test("one annotated release controls docs, the copied sample, and download links", (t) => {
  const { input, commit } = fixture(t);
  const release = loadRelease(input);
  assert.equal(release.commit, commit);
  const distDir = tempDir(t);
  buildSite({ release, distDir });

  const read = (...parts) => fs.readFileSync(path.join(distDir, ...parts), "utf8");
  const docs = read("documentation", "index.html");
  assert.match(docs, /Tagged docs/);
  assert.doesNotMatch(docs, /Unreleased|<script\b|<img\b/);
  assert.ok(docs.includes('href="/documentation/guide/Install%20Guide/#read--install"'));
  assert.ok(docs.includes('href="/documentation/guide/"'));
  assert.ok(docs.includes(`${repositoryUrl}/blob/${commit}/LICENSE`));
  const guide = read("documentation", "guide", "Install Guide", "index.html");
  assert.ok(guide.includes('id="read--install"'));
  assert.ok(guide.includes('id="read--install-1"'));
  assert.ok(guide.includes('href="/documentation/"'));

  const started = read("get-started", "index.html");
  assert.ok(started.includes("tagged &gt; AOL"));
  assert.ok(started.includes("tagged &amp; recording"));
  assert.ok(started.includes("aos run --local summarize.aol --offering pinned-1 --input &quot;hello world&quot; --recording pinned.txt"));
  assert.ok(started.includes(assetUrl(`AgentOS.Cli.${version}.nupkg`)));
  assert.doesNotMatch(started, /unreleased|--recording infra\/|git clone|aos mcp/);
  const download = read("download", "index.html");
  assert.ok(download.includes(releaseUrl));
  // Not on NuGet (the default): no nuget.org link or plain install line, only the .nupkg from GitHub.
  assert.doesNotMatch(download, /nuget\.org/);
  assert.match(download, /This version is not on NuGet/);
  assert.doesNotMatch(started, new RegExp(`--version ${version.replace(/\./g, "\\.")}</code>`));
  assert.ok(download.includes(`ghcr.io/obaidulkabir/agentos-api:${version}`));
  // The server starts from the release's source archive with the published image, named as Compose expects.
  const server = download.slice(download.indexOf('id="server"'), download.indexOf("Verify before running"));
  assert.ok(server.includes(`href="${repositoryUrl}/archive/refs/tags/${tag}.zip"`));
  assert.ok(server.includes(`docker tag ghcr.io/obaidulkabir/agentos-api:${version} agentos-api:local`));
  assert.ok(server.includes("docker compose -f infra/compose.yaml up --no-build -d"));
  assert.doesNotMatch(server, /--build\b|Run Agent OS on one machine/);
  for (const file of files) assert.ok(download.includes(assetUrl(file)), file);
  const installers = download.slice(download.indexOf('id="windows-installer"'), download.indexOf(".NET 10 tool"));
  for (const platform of ["win-x64", "win-arm64"]) {
    assert.ok(installers.includes(`href="${assetUrl(`aos-${version}-${platform}.msi`)}"`), `${platform} installer link`);
  }
  assert.match(installers, /Windows installer/);
  assert.match(installers, /SHA256SUMS\.txt/);
  // The installed product is named as the installer names it, and says how to remove it (AOS-REQ-RUNTIME-INSTALLER-NAME-AND-UNINSTALL AC-4).
  assert.match(installers, /<strong>Agent4World Runtime<\/strong>/);
  assert.match(installers, /Uninstall Agent4World Runtime/);
  assert.ok(started.includes('href="/download/#windows-installer"'));
  assert.equal(fs.readdirSync(distDir, { recursive: true }).some((file) => files.includes(path.basename(file))), false);
  assert.ok(read("sitemap.xml").includes("/documentation/guide/Install%20Guide/"));

  const passed = check(distDir);
  assert.equal(passed.status, 0, passed.stderr);
  assert.match(passed.stdout, /10 pages/);
  write(distDir, "documentation/guide/Install Guide/index.html", guide.replace("</article>", '<a href="/missing/">broken</a></article>'));
  const failed = check(distDir);
  assert.equal(failed.status, 1);
  assert.match(failed.stderr, /Install%20Guide\/: broken internal link '\/missing\/'/);

  buildSite({ release: null, distDir });
  assert.equal(fs.existsSync(path.join(distDir, "documentation", "guide")), false);
});

test("the project documentation and sample build from a repository snapshot", (t) => {
  const { input } = fixture(t, { projectDocs: true });
  const distDir = tempDir(t);
  buildSite({ release: loadRelease(input), distDir });
  const result = check(distDir);
  assert.equal(result.status, 0, result.stderr);
  // With the project's docs, the server steps link the single-machine runbook, and check found the page.
  const download = fs.readFileSync(path.join(distDir, "download", "index.html"), "utf8");
  assert.ok(download.includes('href="/documentation/operations/single-machine/"'));
  const started = fs.readFileSync(path.join(distDir, "get-started", "index.html"), "utf8");
  assert.match(started, /href="\/documentation\/language\/aol-guide\/#use-aol-in-cursor-or-claude-code"/);
  assert.match(started, /\.cursor\/mcp\.json.*Tools &amp; MCP/);
  assert.match(started, /Claude Code:.*\.mcp\.json.*\/mcp/);
  assert.match(started, /aol_read_section.*aol_check/s);
  assert.match(started, /Upgrading <code>aos<\/code> updates the bundled rules/);
});

test("a version listed on NuGet gets the NuGet link and install line as well as the .nupkg", (t) => {
  const { input } = fixture(t);
  const distDir = tempDir(t);
  buildSite({ release: { ...loadRelease(input), onNuGet: true }, distDir });
  const read = (...parts) => fs.readFileSync(path.join(distDir, ...parts), "utf8");
  const download = read("download", "index.html");
  assert.ok(download.includes(`https://www.nuget.org/packages/AgentOS.Cli/${version}`));
  assert.ok(download.includes(assetUrl(`AgentOS.Cli.${version}.nupkg`)));
  assert.doesNotMatch(download, /not on NuGet/);
  const started = read("get-started", "index.html");
  assert.ok(started.includes(`dotnet tool install --global AgentOS.Cli --version ${version}</code>`));
  assert.ok(started.includes(`dotnet tool install --global AgentOS.Cli --version ${version} --add-source ./packages`));
});

test("findOnNuGet reads NuGet's version index, and anything else counts as not published", async () => {
  const answer = (status, body) => async (url) => {
    assert.equal(url, "https://api.nuget.org/v3-flatcontainer/agentos.cli/index.json");
    return { ok: status === 200, status, json: async () => body };
  };
  assert.equal(await findOnNuGet("0.1.0", { fetch: answer(200, { versions: ["0.0.9", "0.1.0"] }) }), true);
  assert.equal(await findOnNuGet("1.2.3-Beta.1", { fetch: answer(200, { versions: ["1.2.3-beta.1"] }) }), true);
  assert.equal(await findOnNuGet("0.1.0", { fetch: answer(200, { versions: ["0.0.9"] }) }), false);
  assert.equal(await findOnNuGet("0.1.0", { fetch: answer(404, null) }), false);
  assert.equal(await findOnNuGet("0.1.0", { fetch: answer(200, { unexpected: true }) }), false);
  assert.equal(await findOnNuGet("0.1.0", { fetch: async () => { throw new Error("offline"); } }), false);
});

test("release mode rejects incomplete input or metadata that would create dead or inconsistent links", (t) => {
  const { input, release, save } = fixture(t);
  assert.throws(() => loadRelease({ ...input, metadata: "" }), /needs AOS_RELEASE_TAG/);
  assert.throws(() => loadRelease({ ...input, tag: "../master" }), /needs AOS_RELEASE_TAG/);
  for (const invalid of [{ draft: true }, { tag_name: "v2.0.0" }, { html_url: "https://example.invalid/release" }]) {
    save({ ...release, ...invalid });
    assert.throws(() => loadRelease(input), /must describe a published GitHub release/);
  }
  save({ ...release, assets: release.assets.filter(({ name }) => name !== "SHA256SUMS.txt") });
  assert.throws(() => loadRelease(input), /missing the uploaded asset SHA256SUMS\.txt/);
  for (const platform of ["win-x64", "win-arm64"]) {
    const installer = `aos-${version}-${platform}.msi`;
    save({ ...release, assets: release.assets.filter(({ name }) => name !== installer) });
    assert.throws(() => loadRelease(input), new RegExp(`missing the uploaded asset ${installer.replace(/\./g, "\\.")}`));
  }
  save({ ...release, assets: release.assets.map((asset) => asset.name === "compose.yaml"
    ? { ...asset, browser_download_url: "https://example.invalid/compose.yaml" } : asset) });
  assert.throws(() => loadRelease(input), /missing the uploaded asset compose\.yaml/);
});
