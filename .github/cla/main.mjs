// Entry point of the CLA check (.github/workflows/cla.yml). It never reads or runs the pull
// request's code: it reads the event GitHub saved, asks the GitHub API about the pull request,
// records signatures on the signature branch, and sets the commit status named in config.json.

import { readFile } from "node:fs/promises";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import * as cla from "./cla.mjs";
import { createGitHub } from "./github.mjs";

const WRITE_ATTEMPTS = 5;

export async function handleEvent({ eventName, event, gh, config, exempt, urls, now = () => new Date(), log = () => {} }) {
  if (eventName === "pull_request_target") {
    return checkPull(event.pull_request);
  }
  if (eventName === "issue_comment") {
    if (event.action !== "created" || !event.issue?.pull_request) {
      return { outcome: "skipped", why: "not a new comment on a pull request" };
    }
    if (!cla.isSigningComment(event.comment?.body ?? "", config)) {
      return { outcome: "skipped", why: "the comment is not the signing sentence" };
    }
    const pull = await gh.getPull(event.issue.number);
    if (pull.state !== "open") return { outcome: "skipped", why: "the pull request is not open" };
    const commits = await gh.listPullCommits(pull.number);
    const signer = event.comment.user;
    const { people } = cla.peopleToCheck(pull, commits);
    if (!people.some((person) => cla.sameAccount({ id: person.id }, signer))) {
      log(`${signer.login} posted the sentence but is not someone this pull request needs a signature from.`);
      return { outcome: "skipped", why: "the commenter does not need to sign this pull request" };
    }
    const recorded = await recordSignature({
      login: signer.login,
      id: signer.id,
      kind: "individual",
      version: config.claVersion,
      signedAt: now().toISOString(),
      pullRequest: pull.number,
      comment: event.comment.html_url,
    });
    log(recorded === "recorded" ? `Recorded the signature of ${signer.login}.` : `${signer.login} had already signed.`);
    return checkPull(pull, commits);
  }
  return { outcome: "skipped", why: `the event ${eventName} is not one the check handles` };

  async function checkPull(pull, knownCommits) {
    try {
      const commits = knownCommits ?? (await gh.listPullCommits(pull.number));
      const stored = await gh.readStore(config.signatures.branch, config.signatures.path);
      const store = stored ? cla.parseStore(stored.text) : cla.emptyStore();
      const result = cla.evaluate({ pull, commits, store, exempt, config });
      const status = cla.statusFor(result);
      await gh.createStatus(pull.head.sha, { ...status, context: config.statusContext, target_url: urls.contributing });
      await updateComment(pull.number, result);
      return { outcome: result.ok ? "passed" : "failed", result };
    } catch (error) {
      // Leave a clear failed status rather than none, then let the workflow run fail too.
      await gh
        .createStatus(pull.head.sha, {
          state: "error",
          description: "The CLA check could not run. See the workflow log.",
          context: config.statusContext,
          target_url: urls.contributing,
        })
        .catch(() => {});
      throw error;
    }
  }

  async function updateComment(number, result) {
    const comments = await gh.listIssueComments(number);
    const mine = comments.find(
      (comment) => comment.user?.login === config.botLogin && comment.body?.includes(config.commentMarker),
    );
    const body = cla.renderComment(result, config, urls);
    // Comment only when something is missing; afterwards keep that one comment up to date.
    if (mine) {
      if (mine.body !== body) await gh.updateComment(mine.id, body);
    } else if (!result.ok) {
      await gh.createComment(number, body);
    }
  }

  async function recordSignature(entry) {
    const { branch, path } = config.signatures;
    for (let attempt = 1; attempt <= WRITE_ATTEMPTS; attempt++) {
      const stored = await gh.readStore(branch, path);
      const store = stored ? cla.parseStore(stored.text) : cla.emptyStore();
      const next = cla.addSignature(store, entry);
      if (next === store) return "already";
      try {
        await gh.writeStore(branch, path, cla.serialiseStore(next), stored?.sha, `Record the CLA signature of ${entry.login}`);
        return "recorded";
      } catch (error) {
        // 409 or 422: someone else wrote the store or started the branch in between. Read again.
        if ((error.status === 409 || error.status === 422) && attempt < WRITE_ATTEMPTS) continue;
        throw error;
      }
    }
    throw new Error("Could not record the signature.");
  }
}

async function main() {
  const here = dirname(fileURLToPath(import.meta.url));
  const config = JSON.parse(await readFile(join(here, "config.json"), "utf8"));
  const exempt = JSON.parse(await readFile(join(here, "exempt.json"), "utf8")).accounts;
  const event = JSON.parse(await readFile(process.env.GITHUB_EVENT_PATH, "utf8"));
  const repository = process.env.GITHUB_REPOSITORY;
  const gh = createGitHub({ token: process.env.GITHUB_TOKEN, repository, apiUrl: process.env.GITHUB_API_URL });
  const urls = cla.links({
    serverUrl: process.env.GITHUB_SERVER_URL ?? "https://github.com",
    repository,
    defaultBranch: event.repository.default_branch,
    config,
  });
  const answer = await handleEvent({ eventName: process.env.GITHUB_EVENT_NAME, event, gh, config, exempt, urls, log: console.log });
  console.log(
    JSON.stringify({
      outcome: answer.outcome,
      why: answer.why,
      stillToSign: answer.result?.missing.map((person) => person.login),
      unmatchedCommits: answer.result?.unlinked.map((commit) => commit.sha.slice(0, 7)),
    }),
  );
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch((error) => {
    console.error(error.message);
    process.exitCode = 1;
  });
}
