// The rules of the CLA check, with no network and no file system: main.mjs feeds it what GitHub says.
// Accounts are matched by their GitHub account number (id), which survives a rename; a login is only
// used when an exempt entry has no id.

/** GitHub lists at most 250 commits of a pull request, so a longer one cannot be checked in full. */
export const MAX_LISTED_COMMITS = 250;

export function signingSentence(config, version = config.claVersion) {
  return config.signingSentence.replaceAll("{version}", version);
}

// A pasted sentence may arrive quoted, inside a code block, with other spacing or capitals, or with
// or without the full stop. Anything else in the comment makes it not a signature.
function normalise(text) {
  return String(text)
    .replace(/\r/g, "")
    .split("\n")
    .filter((line) => !/^\s*(```|~~~)/.test(line))
    .map((line) => line.replace(/^\s*(>\s?)+/, ""))
    .join(" ")
    .replace(/`/g, "")
    .replace(/\s+/g, " ")
    .trim()
    .replace(/\.$/, "")
    .toLowerCase();
}

/** True when the comment is the signing sentence for the agreement's current version. */
export function isSigningComment(body, config) {
  return normalise(body) === normalise(signingSentence(config));
}

export function sameAccount(entry, account) {
  if (!entry || !account) return false;
  if (entry.id != null) return account.id != null && Number(entry.id) === Number(account.id);
  return Boolean(entry.login && account.login) && entry.login.toLowerCase() === account.login.toLowerCase();
}

/**
 * Who a pull request needs a signature from: the account that opened it, and the GitHub account of
 * each commit's author. GitHub links a commit to an account by the commit's email, which anyone can
 * set, so the person who opened the pull request (who is signed in) is always checked as well.
 * A commit whose email is linked to no account cannot be matched to anyone.
 */
export function peopleToCheck(pull, commits) {
  const people = new Map();
  const add = (account, reason) => {
    const known = people.get(account.id);
    if (known) known.reasons.push(reason);
    else people.set(account.id, { login: account.login, id: account.id, type: account.type, reasons: [reason] });
  };
  add(pull.user, "opened the pull request");
  const unlinked = [];
  for (const commit of commits) {
    if (commit.author && commit.author.id != null) add(commit.author, `wrote ${shortSha(commit.sha)}`);
    else unlinked.push({ sha: commit.sha, name: commit.commit?.author?.name ?? "unknown" });
  }
  return { people: [...people.values()], unlinked };
}

export function evaluate({ pull, commits, store, exempt, config }) {
  const { people, unlinked } = peopleToCheck(pull, commits);
  const checked = people.map((person) => {
    if (exempt.some((entry) => sameAccount(entry, person))) return { ...person, state: "exempt" };
    const signature = store.signatures.find(
      (entry) => sameAccount({ id: entry.id }, person) && config.acceptedVersions.includes(entry.version),
    );
    return signature ? { ...person, state: "signed", signature } : { ...person, state: "unsigned" };
  });
  // An exempt account (the owner or a coding agent) vouches for commits in its own pull request
  // whose email matches no account, such as commits an agent made under its own git identity.
  const openerExempt = checked.some((person) => person.id === pull.user.id && person.state === "exempt");
  const missing = checked.filter((person) => person.state === "unsigned");
  const unmatched = openerExempt ? [] : unlinked;
  const tooMany = commits.length >= MAX_LISTED_COMMITS;
  return {
    ok: missing.length === 0 && unmatched.length === 0 && !tooMany,
    people: checked,
    missing,
    unlinked: unmatched,
    vouchedFor: openerExempt ? unlinked : [],
    tooMany,
  };
}

export function statusFor(result) {
  if (result.ok) {
    return { state: "success", description: "Everyone in this pull request has signed the CLA or is exempt." };
  }
  const parts = [];
  if (result.tooMany) parts.push(`${MAX_LISTED_COMMITS} commits or more cannot be checked; squash them`);
  const n = result.missing.length;
  if (n > 0) parts.push(`${n} ${n === 1 ? "person has" : "people have"} not signed the CLA`);
  const u = result.unlinked.length;
  if (u > 0) parts.push(`${u} ${u === 1 ? "commit has" : "commits have"} an author email linked to no GitHub account`);
  return { state: "failure", description: truncate(parts.join("; ") + ".", 140) };
}

export function links({ serverUrl, repository, defaultBranch, config }) {
  const blob = `${serverUrl}/${repository}/blob/${defaultBranch}`;
  return {
    individual: `${blob}/${config.documents.individual}`,
    company: `${blob}/${config.documents.company}`,
    contributing: `${blob}/${config.documents.contributing}`,
  };
}

export function renderComment(result, config, urls) {
  const lines = [config.commentMarker];
  if (result.ok) {
    lines.push(
      "**Contributor licence agreement: all signed.**",
      "",
      `Everyone in this pull request has signed the [contributor licence agreement](${urls.individual}) or is exempt. Thank you.`,
    );
    return lines.join("\n");
  }
  lines.push(
    "### Contributor licence agreement",
    "",
    "Thank you for your pull request. Before it can be merged, everyone whose work it contains signs the " +
      `[Agent4World Individual Contributor Licence Agreement](${urls.individual}) once. You keep the copyright ` +
      `in your work; [CONTRIBUTING.md](${urls.contributing}) explains what you agree to.`,
  );
  if (result.missing.length > 0) {
    lines.push(
      "",
      `**Still to sign:** ${result.missing.map((person) => `@${person.login}`).join(", ")}`,
      "",
      "To sign, post this comment on this pull request, from your own account, exactly as written:",
      "",
      "```text",
      signingSentence(config),
      "```",
      "",
      `Contributing as part of your work for a company? See the [company agreement](${urls.company}).`,
    );
  }
  if (result.unlinked.length > 0) {
    const commits = result.unlinked.map((c) => `\`${shortSha(c.sha)}\` (${codeSpan(c.name)})`).join(", ");
    lines.push(
      "",
      `**Commits whose author email is linked to no GitHub account:** ${commits}. ` +
        "Add that email to your GitHub account, or change the commit author to an email your account has " +
        "(`git commit --amend --reset-author`), then push again.",
    );
  }
  if (result.tooMany) {
    lines.push(
      "",
      `**This pull request has ${MAX_LISTED_COMMITS} commits or more.** GitHub lists only the first ` +
        `${MAX_LISTED_COMMITS}, so the rest cannot be checked. Squash the commits, then push again.`,
    );
  }
  const done = result.people.filter((person) => person.state !== "unsigned");
  if (done.length > 0) {
    lines.push("", `Signed or exempt: ${done.map((person) => person.login).join(", ")}.`);
  }
  if (config.draft) {
    lines.push(
      "",
      `> The agreement is a draft (version ${config.claVersion}) that the owner has not approved yet. ` +
        "Outside pull requests are not merged until the final version is published; then the check asks " +
        "you to sign that version.",
    );
  }
  return lines.join("\n");
}

export function emptyStore() {
  return { schema: 1, signatures: [] };
}

export function parseStore(text) {
  const store = JSON.parse(text);
  if (store?.schema !== 1 || !Array.isArray(store.signatures)) {
    throw new Error("The signature store is not in the expected form (schema 1 with a signatures list).");
  }
  return store;
}

export function serialiseStore(store) {
  return JSON.stringify(store, null, 2) + "\n";
}

/** The store with the signature added, or the same store when that account already signed that version. */
export function addSignature(store, entry) {
  const already = store.signatures.some(
    (signature) => sameAccount({ id: signature.id }, entry) && signature.version === entry.version,
  );
  return already ? store : { ...store, signatures: [...store.signatures, entry] };
}

function shortSha(sha) {
  return String(sha).slice(0, 7);
}

// A commit's author name is free text: show it as code so it cannot mention anyone or add links.
function codeSpan(text) {
  const clean = String(text).replace(/[`\r\n]/g, "").trim() || "no name";
  return "`" + truncate(clean, 60) + "`";
}

function truncate(text, max) {
  return text.length <= max ? text : text.slice(0, max - 1) + "…";
}
