import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { copyFileSync, mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { createInterface } from "node:readline";

const [executable, sample, ...extra] = process.argv.slice(2);
if (!executable || !sample || extra.length) {
  throw new Error("Usage: node verify-aol-mcp.mjs <path-to-aos> <sample.aol>");
}

const expectedTools = [
  "aol_check", "aol_explain_error", "aol_format", "aol_list_samples", "aol_list_sections",
  "aol_read_sample", "aol_read_section", "aol_search", "aol_test",
];
const workspace = mkdtempSync(path.join(tmpdir(), "aos-mcp-release-"));
let server;
let closed;
let timeout;
let stderr = "";
let stage = "start the artifact";

try {
  const file = path.basename(sample);
  copyFileSync(sample, path.join(workspace, file));
  server = spawn(path.resolve(executable), ["mcp"], { cwd: workspace, stdio: ["pipe", "pipe", "pipe"] });
  closed = once(server, "close");
  const lines = createInterface({ input: server.stdout, crlfDelay: Infinity });
  const replies = lines[Symbol.asyncIterator]();
  server.stderr.setEncoding("utf8").on("data", (chunk) => { stderr = (stderr + chunk).slice(-4096); });

  const deadline = new Promise((_, reject) => {
    timeout = setTimeout(() => reject(new Error(`Timed out while trying to ${stage}`)), 30_000);
    server.stdin.on("error", reject);
  });
  const exited = closed.then(([code, signal]) => {
    throw new Error(`aos closed stdout while trying to ${stage} (exit=${code}, signal=${signal})`);
  });

  function send(message) {
    server.stdin.write(`${JSON.stringify({ jsonrpc: "2.0", ...message })}\n`);
  }

  async function request(id, method, params) {
    stage = method;
    send({ id, method, params });
    for (;;) {
      const { done, value } = await Promise.race([replies.next(), exited, deadline]);
      assert.equal(done, false, `Missing response for ${method}`);
      const reply = JSON.parse(value);
      assert.equal(reply.jsonrpc, "2.0", `Non-protocol output during ${method}`);
      if (reply.id === undefined && typeof reply.method === "string") continue;
      assert.equal(reply.id, id, `Unexpected response during ${method}`);
      assert.equal(reply.error, undefined, JSON.stringify(reply.error));
      return reply.result;
    }
  }

  const protocolVersion = "2025-11-25";
  const initialized = await request(1, "initialize", {
    protocolVersion, capabilities: {}, clientInfo: { name: "aos-release-check", version: "1.0.0" },
  });
  assert.equal(initialized.protocolVersion, protocolVersion);
  assert.equal(initialized.serverInfo.name, "aos");
  assert.ok(initialized.serverInfo.version, "Missing server version");
  send({ method: "notifications/initialized" });

  const { tools } = await request(2, "tools/list", {});
  assert.deepEqual(tools.map(({ name }) => name).sort(), expectedTools);

  const reference = await request(3, "tools/call", {
    name: "aol_read_section", arguments: { document: "reference", section: "keywords" },
  });
  assert.notEqual(reference.isError, true, JSON.stringify(reference.content));
  assert.equal(reference.structuredContent.aosVersion, initialized.serverInfo.version);
  assert.match(reference.structuredContent.text, /^## Keywords\b/m);

  const check = await request(4, "tools/call", { name: "aol_check", arguments: { path: file } });
  assert.notEqual(check.isError, true, JSON.stringify(check.content));
  // Only what this check is about: a later version may add fields to the reply.
  assert.equal(check.structuredContent.passed, true);
  assert.deepEqual(check.structuredContent.diagnostics, []);

  stage = "shut down on EOF";
  server.stdin.end();
  const [code, signal] = await Promise.race([closed, deadline]);
  assert.equal(signal, null);
  assert.equal(code, 0);
  console.log(`aos ${initialized.serverInfo.version}: discovered ${tools.length} MCP tools, read the reference, and checked ${file} over stdio.`);
} catch (error) {
  if (stderr) console.error(stderr.trimEnd());
  throw error;
} finally {
  clearTimeout(timeout);
  if (server && server.exitCode === null && server.signalCode === null) server.kill();
  await closed?.catch(() => {});
  rmSync(workspace, { recursive: true, force: true });
}
