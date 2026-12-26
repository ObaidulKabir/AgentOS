// Tests of the CLA check: the rules (cla.mjs), the whole flow against an in-memory GitHub
// (main.mjs), and the workflow file's safety rules. Run: node --test .github/cla/*.test.mjs

import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { dirname, join } from "node:path";
import { describe, it } from "node:test";
import { fileURLToPath } from "node:url";
import * as cla from "./cla.mjs";
import { handleEvent } from "./main.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const repoRoot = join(here, "..", "..");
const read = (...parts) => readFile(join(repoRoot, ...parts), "utf8");
const config = JSON.parse(await read(".github", "cla", "config.json"));
const exempt = JSON.parse(await read(".github", "cla", "exempt.json")).accounts;
const urls = cla.links({ serverUrl: "https://github.com", repository: "o/r", defaultBranch: "master", config });

const owner = { login: "ObaidulKabir", id: 94361454, type: "User" };
const alice = { login: "alice", id: 1001, type: "User" };
const bob = { login: "bob", id: 1002, type: "User" };
const sentence = cla.signingSentence(config);

const commit = (sha, author, name = author?.login ?? "Someone") => ({ sha, author, commit: { author: { name } } });
const pullOf = (number, user, sha = `head${number}`) => ({ number, user, state: "open", head: { sha } });
const signed = (account, version = config.claVersion) => ({
  login: account.login,
  id: account.id,
  kind: "individual",
  version,
  signedAt: "2026-12-26T00:00:00.000Z",
});
const storeWith = (...signatures) => ({ schema: 1, signatures });

describe("the signing sentence", () => {
  it("is recognised as written, quoted, in a code block, with other spacing, capitals or no full stop", () => {
    assert.equal(cla.isSigningComment(sentence, config), true);
    assert.equal(cla.isSigningComment(`> ${sentence}`, config), true);
    assert.equal(cla.isSigningComment("```text\n" + sentence + "\n```", config), true);
    assert.equal(cla.isSigningComment(`  ${sentence.toUpperCase().replace(/ /g, "   ")}  `, config), true);
    assert.equal(cla.isSigningComment(sentence.replace(/\.$/, ""), config), true);
  });

  it("is not recognised with another version, extra words, or when it is only mentioned", () => {
    assert.equal(cla.isSigningComment(cla.signingSentence(config, "0.9"), config), false);
    assert.equal(cla.isSigningComment(`${sentence} Not really.`, config), false);
    assert.equal(cla.isSigningComment("Do I need to sign the Contributor Licence Agreement?", config), false);
    assert.equal(cla.isSigningComment("", config), false);
  });
});

describe("who must sign", () => {
  it("passes a pull request from the exempt owner", () => {
    const result = cla.evaluate({ pull: pullOf(1, owner), commits: [commit("a1", owner)], store: cla.emptyStore(), exempt, config });
    assert.equal(result.ok, true);
    assert.deepEqual(result.people.map((p) => p.state), ["exempt"]);
  });

  it("fails a pull request from an outsider who has not signed", () => {
    const result = cla.evaluate({ pull: pullOf(2, alice), commits: [commit("b1", alice)], store: cla.emptyStore(), exempt, config });
    assert.equal(result.ok, false);
    assert.deepEqual(result.missing.map((p) => p.login), ["alice"]);
    assert.equal(cla.statusFor(result).state, "failure");
  });

  it("passes once the outsider has signed the current version, and not with an older one", () => {
    const pull = pullOf(3, alice);
    const commits = [commit("c1", alice)];
    assert.equal(cla.evaluate({ pull, commits, store: storeWith(signed(alice)), exempt, config }).ok, true);
    assert.equal(cla.evaluate({ pull, commits, store: storeWith(signed(alice, "0.1")), exempt, config }).ok, false);
  });

  it("checks every commit author, not only the person who opened the pull request", () => {
    const result = cla.evaluate({
      pull: pullOf(4, alice),
      commits: [commit("d1", alice), commit("d2", bob)],
      store: storeWith(signed(alice)),
      exempt,
      config,
    });
    assert.deepEqual(result.missing.map((p) => p.login), ["bob"]);
  });

  it("checks the person who opened it even when every commit claims to be the owner's", () => {
    // Anyone can put the owner's email in a commit; the signed-in opener still has to sign.
    const result = cla.evaluate({ pull: pullOf(5, alice), commits: [commit("e1", owner)], store: cla.emptyStore(), exempt, config });
    assert.equal(result.ok, false);
    assert.deepEqual(result.missing.map((p) => p.login), ["alice"]);
  });

  it("matches accounts by number, so a renamed account stays signed and a reused name does not", () => {
    const renamed = { ...alice, login: "alice-new" };
    const impostor = { login: "alice", id: 9999, type: "User" };
    const store = storeWith(signed(alice));
    assert.equal(cla.evaluate({ pull: pullOf(6, renamed), commits: [], store, exempt, config }).ok, true);
    assert.equal(cla.evaluate({ pull: pullOf(6, impostor), commits: [], store, exempt, config }).ok, false);
  });

  it("fails a commit whose email is linked to no account, unless an exempt account opened the pull request", () => {
    const unlinked = commit("f1", null, "Agent <agent@example.invalid>");
    const fromAlice = cla.evaluate({ pull: pullOf(7, alice), commits: [unlinked], store: storeWith(signed(alice)), exempt, config });
    assert.equal(fromAlice.ok, false);
    assert.equal(fromAlice.unlinked.length, 1);
    const fromOwner = cla.evaluate({ pull: pullOf(8, owner), commits: [unlinked], store: cla.emptyStore(), exempt, config });
    assert.equal(fromOwner.ok, true);
    assert.equal(fromOwner.vouchedFor.length, 1);
  });

  it("does not exempt bots unless they are on the list", () => {
    const bot = { login: "some-app[bot]", id: 5555, type: "Bot" };
    assert.equal(cla.evaluate({ pull: pullOf(9, bot), commits: [], store: cla.emptyStore(), exempt, config }).ok, false);
  });

  it("fails a pull request too long to list in full", () => {
    const commits = Array.from({ length: cla.MAX_LISTED_COMMITS }, (_, i) => commit(`g${i}`, owner));
    const result = cla.evaluate({ pull: pullOf(10, owner), commits, store: cla.emptyStore(), exempt, config });
    assert.equal(result.ok, false);
    assert.match(cla.statusFor(result).description, /250 commits/);
  });
});

describe("the comment and the status", () => {
  it("tell an outsider how to sign, with the exact sentence, the agreements and the draft notice", () => {
    const result = cla.evaluate({ pull: pullOf(11, alice), commits: [commit("h1", alice)], store: cla.emptyStore(), exempt, config });
    const body = cla.renderComment(result, config, urls);
    assert.ok(body.startsWith(config.commentMarker));
    assert.ok(body.includes("@alice"));
    assert.ok(body.includes(sentence));
    assert.ok(body.includes(urls.individual) && body.includes(urls.company) && body.includes(urls.contributing));
    assert.equal(body.includes("draft"), config.draft === true);
    assert.ok(cla.statusFor(result).description.length <= 140);
  });

  it("show a commit author's free-text name as code, so it cannot mention anyone or add a link", () => {
    const result = cla.evaluate({
      pull: pullOf(12, alice),
      commits: [commit("i1", null, "@everyone [click](https://example.invalid) `x`")],
      store: storeWith(signed(alice)),
      exempt,
      config,
    });
    const body = cla.renderComment(result, config, urls);
    assert.ok(body.includes("`@everyone [click](https://example.invalid) x`"));
  });
});

describe("the signature store", () => {
  it("adds a signature once per account and version", () => {
    const one = cla.addSignature(cla.emptyStore(), signed(alice));
    assert.equal(one.signatures.length, 1);
    assert.equal(cla.addSignature(one, signed(alice)), one);
    assert.equal(cla.addSignature(one, signed(alice, "1.0")).signatures.length, 2);
  });

  it("refuses a store in another form", () => {
    assert.throws(() => cla.parseStore('{"signatures": {}}'));
    assert.deepEqual(cla.parseStore(cla.serialiseStore(cla.emptyStore())), cla.emptyStore());
  });
});

// An in-memory GitHub with the calls main.mjs makes, keeping what they did.
function fakeGitHub() {
  const state = { pulls: new Map(), commits: new Map(), comments: [], statuses: [], store: null, nextId: 1, conflicts: 0, writes: [] };
  const conflict = () => Object.assign(new Error("conflict"), { status: 409 });
  return {
    state,
    addPull(pull, commits) {
      state.pulls.set(pull.number, pull);
      state.commits.set(pull.number, commits);
    },
    getPull: async (number) => state.pulls.get(number),
    listPullCommits: async (number) => state.commits.get(number),
    listIssueComments: async (number) => state.comments.filter((c) => c.issue === number),
    createComment: async (issue, body) => {
      state.comments.push({ id: state.nextId++, issue, user: { login: "github-actions[bot]" }, body });
    },
    updateComment: async (id, body) => {
      state.comments.find((c) => c.id === id).body = body;
    },
    createStatus: async (sha, status) => {
      state.statuses.push({ sha, ...status });
    },
    readStore: async () => (state.store ? { ...state.store } : null),
    writeStore: async (branch, path, text, sha) => {
      if (state.conflicts > 0) {
        // Someone else signs in between: the store changes under us.
        state.conflicts--;
        const other = cla.addSignature(state.store ? cla.parseStore(state.store.text) : cla.emptyStore(), signed(bob));
        state.store = { text: cla.serialiseStore(other), sha: `s${state.nextId++}` };
        throw conflict();
      }
      if ((state.store?.sha ?? null) !== (sha ?? null)) throw conflict();
      state.writes.push({ branch, path });
      state.store = { text, sha: `s${state.nextId++}` };
    },
  };
}

const opened = (pull) => ({ eventName: "pull_request_target", event: { action: "opened", pull_request: pull } });
const commented = (number, user, body) => ({
  eventName: "issue_comment",
  event: {
    action: "created",
    issue: { number, pull_request: { url: "x" } },
    comment: { body, user, html_url: `https://github.com/o/r/pull/${number}#issuecomment-1` },
  },
});
const run = (gh, args) =>
  handleEvent({ ...args, gh, config, exempt, urls, now: () => new Date("2026-12-26T10:00:00Z") });
const lastStatus = (gh) => gh.state.statuses.at(-1);

describe("the whole check against an in-memory GitHub", () => {
  it("fails and comments for an outsider, passes after they sign, and passes their next pull request at once", async () => {
    const gh = fakeGitHub();
    const first = pullOf(20, alice, "sha20");
    gh.addPull(first, [commit("j1", alice)]);

    const before = await run(gh, opened(first));
    assert.equal(before.outcome, "failed");
    assert.deepEqual(lastStatus(gh), {
      sha: "sha20",
      state: "failure",
      description: "1 person has not signed the CLA.",
      context: "CLA",
      target_url: urls.contributing,
    });
    assert.equal(gh.state.comments.length, 1);
    assert.ok(gh.state.comments[0].body.includes(sentence));

    // A new push runs the check again: the same comment is kept, not a second one.
    await run(gh, { eventName: "pull_request_target", event: { action: "synchronize", pull_request: first } });
    assert.equal(gh.state.comments.length, 1);

    const after = await run(gh, commented(20, alice, sentence));
    assert.equal(after.outcome, "passed");
    assert.equal(lastStatus(gh).state, "success");
    assert.equal(lastStatus(gh).sha, "sha20");
    assert.equal(gh.state.comments.length, 1);
    assert.match(gh.state.comments[0].body, /all signed/);

    const record = cla.parseStore(gh.state.store.text).signatures;
    assert.deepEqual(record, [
      {
        login: "alice",
        id: 1001,
        kind: "individual",
        version: config.claVersion,
        signedAt: "2026-12-26T10:00:00.000Z",
        pullRequest: 20,
        comment: "https://github.com/o/r/pull/20#issuecomment-1",
      },
    ]);
    assert.deepEqual(gh.state.writes, [{ branch: "cla-signatures", path: "signatures/cla.json" }]);

    const later = pullOf(21, alice, "sha21");
    gh.addPull(later, [commit("k1", alice)]);
    assert.equal((await run(gh, opened(later))).outcome, "passed");
    assert.equal(lastStatus(gh).state, "success");
    assert.equal(gh.state.comments.filter((c) => c.issue === 21).length, 0);
  });

  it("passes the owner's pull request without a comment", async () => {
    const gh = fakeGitHub();
    const pull = pullOf(22, owner);
    gh.addPull(pull, [commit("l1", owner)]);
    assert.equal((await run(gh, opened(pull))).outcome, "passed");
    assert.equal(lastStatus(gh).state, "success");
    assert.equal(gh.state.comments.length, 0);
  });

  it("records nothing when someone who does not need to sign posts the sentence", async () => {
    const gh = fakeGitHub();
    gh.addPull(pullOf(23, alice), [commit("m1", alice)]);
    const answer = await run(gh, commented(23, bob, sentence));
    assert.equal(answer.outcome, "skipped");
    assert.equal(gh.state.store, null);
  });

  it("ignores other comments and comments on issues", async () => {
    const gh = fakeGitHub();
    gh.addPull(pullOf(24, alice), [commit("n1", alice)]);
    assert.equal((await run(gh, commented(24, alice, "Looks good to me"))).outcome, "skipped");
    const onIssue = commented(24, alice, sentence);
    delete onIssue.event.issue.pull_request;
    assert.equal((await run(gh, onIssue)).outcome, "skipped");
    assert.equal(gh.state.statuses.length, 0);
  });

  it("keeps a signature written by someone else at the same time", async () => {
    const gh = fakeGitHub();
    gh.addPull(pullOf(25, alice), [commit("o1", alice)]);
    gh.state.conflicts = 1;
    assert.equal((await run(gh, commented(25, alice, sentence))).outcome, "passed");
    const logins = cla.parseStore(gh.state.store.text).signatures.map((s) => s.login).sort();
    assert.deepEqual(logins, ["alice", "bob"]);
  });

  it("sets an error status when the store cannot be read, rather than no status", async () => {
    const gh = fakeGitHub();
    const pull = pullOf(26, alice, "sha26");
    gh.addPull(pull, [commit("p1", alice)]);
    gh.state.store = { text: "not json", sha: "s0" };
    await assert.rejects(run(gh, opened(pull)));
    assert.equal(lastStatus(gh).state, "error");
  });
});

const workflow = await read(".github", "workflows", "cla.yml");

describe("the workflow file", () => {

  it("pins every action to a full commit", () => {
    const uses = [...workflow.matchAll(/^\s*(?:-\s*)?uses:\s*(\S+)/gm)].map((m) => m[1]);
    assert.ok(uses.length > 0);
    for (const action of uses) assert.match(action, /^[\w.-]+\/[\w.-]+@[0-9a-f]{40}$/);
  });

  it("checks out only the default branch, without keeping the token", () => {
    assert.match(workflow, /ref: \$\{\{ github\.event\.repository\.default_branch \}\}/);
    assert.match(workflow, /persist-credentials: false/);
    assert.doesNotMatch(workflow, /pull_request\.head|head_ref|merge_commit_sha|refs\/pull\//);
  });

  it("puts no event value into a shell command", () => {
    const lines = workflow.split("\n");
    for (let i = 0; i < lines.length; i++) {
      const start = lines[i].match(/^(\s*)(?:-\s*)?run:(.*)$/);
      if (!start) continue;
      const indent = start[1].length;
      const block = [start[2]];
      for (let j = i + 1; j < lines.length && (lines[j].trim() === "" || lines[j].search(/\S/) > indent); j++) {
        block.push(lines[j]);
      }
      assert.doesNotMatch(block.join("\n"), /\$\{\{/);
    }
  });

  it("starts with no permissions and gives the job only the three it needs", () => {
    assert.match(workflow, /^permissions: \{\}$/m);
    const granted = [...workflow.matchAll(/^\s+([\w-]+): (read|write)\b/gm)].map((m) => `${m[1]}: ${m[2]}`).sort();
    assert.deepEqual(granted, ["contents: write", "pull-requests: write", "statuses: write"]);
  });
});

describe("the documents", () => {
  it("README links the contributing guide, which explains the CLA and how to sign", async () => {
    assert.match(await read("README.md"), /\(CONTRIBUTING\.md\)/);
    const guide = await read("CONTRIBUTING.md");
    for (const text of ["## Contributor licence agreement", "once, before their first pull request is merged", "stays Apache-2.0", sentence, "SECURITY.md", "docs/legal/cla-individual.md", "docs/legal/cla-company.md"]) {
      assert.ok(guide.includes(text), `CONTRIBUTING.md should contain: ${text}`);
    }
  });

  it("both agreements carry the current version, the draft line and the required clauses", async () => {
    for (const name of ["cla-individual.md", "cla-company.md"]) {
      const text = await read("docs", "legal", name);
      assert.ok(text.includes(`**Version ${config.claVersion}**`), `${name}: version`);
      assert.equal(/\bDRAFT\b/.test(text), config.draft === true, `${name}: draft line`);
      assert.match(text, /keeps? the copyright/i, `${name}: the contributor keeps the copyright`);
      for (const clause of ["terms other than the Apache License, Version 2.0", "patent", "perpetual", "irrevocable", "Apache Software Foundation"]) {
        assert.ok(text.includes(clause), `${name} should contain: ${clause}`);
      }
    }
    assert.ok((await read("docs", "legal", "cla-individual.md")).includes(sentence));
    assert.match(await read("docs", "legal", "cla-company.md"), /authority to bind the Company/);
  });

  it("the exempt list names accounts by number", () => {
    for (const entry of exempt) {
      assert.equal(typeof entry.id, "number");
      assert.ok(entry.login && entry.why);
    }
  });
});
