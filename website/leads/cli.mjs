import fs from "node:fs";
import path from "node:path";
import { openLeads } from "./store.mjs";

async function readSubmission() {
  const chunks = [];
  let bytes = 0;
  for await (const chunk of process.stdin) {
    bytes += chunk.length;
    if (bytes > 128 * 1024) throw new Error("Submission is too large.");
    chunks.push(chunk);
  }
  try {
    return JSON.parse(Buffer.concat(chunks).toString("utf8"));
  } catch {
    throw new Error("Expected one JSON submission on standard input.");
  }
}

async function main(args) {
  const [command, id, state] = args;
  if (!((command === "record" && args.length === 2) ||
        (command === "state" && args.length === 3) ||
        (["list", "purge"].includes(command) && args.length === 1))) {
    throw new Error("Use record <delivery-id>, list, state <delivery-id> <new|contacted|closed>, or purge.");
  }
  const filename = process.env.AOS_LEADS_DB;
  if (!filename || !path.isAbsolute(filename)) throw new Error("Set AOS_LEADS_DB to an absolute, private database path.");
  process.umask(0o077);
  const { leadRetentionDays } = JSON.parse(fs.readFileSync(new URL("../site.config.json", import.meta.url), "utf8"));
  const submission = command === "record" ? await readSubmission() : null;
  const leads = openLeads(filename, leadRetentionDays);
  try {
    switch (command) {
      case "record":
        console.log(leads.record(id, submission) ? "Recorded." : "Already recorded.");
        break;
      case "list":
        console.log(JSON.stringify(leads.list(), null, 2));
        break;
      case "state":
        if (!leads.setState(id, state)) throw new Error("No active lead has that delivery ID.");
        break;
      case "purge":
        console.log(`Deleted ${leads.purge()} expired lead record(s).`);
        break;
    }
  } finally {
    leads.close();
  }
}

try {
  await main(process.argv.slice(2));
} catch (error) {
  console.error(error.message);
  process.exitCode = 1;
}
