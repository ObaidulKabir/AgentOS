# The CLA check, for maintainers

Outside contributors sign the contributor licence agreement (CLA) once, before their first pull request is merged. [CONTRIBUTING.md](../../CONTRIBUTING.md#contributor-licence-agreement) is the contributor's side, and [ADR-0059](../../docs/architecture/decisions/0059-open-core.md) §6 is the decision.

## What it does

On every pull request, [`.github/workflows/cla.yml`](../workflows/cla.yml) sets a commit status named **CLA**. It checks two kinds of people:
- the person who opened the pull request;
- the GitHub account of every commit's author.

| Result | When |
|---|---|
| success | Everyone it checks has signed the current version, or is on the exempt list. |
| failure | Someone has not signed, a commit's email is linked to no GitHub account, or the pull request has 250 commits or more (GitHub lists only 250). It also comments once with how to sign, and keeps that one comment up to date. |
| error | The check could not run, for example because the signature store could not be read. See the workflow log. |

A contributor signs by posting the signing sentence from [`config.json`](config.json) as a comment on the pull request. The check then records the signature and sets the status again.

**The workflow run is not the gate.** The run itself always ends green unless something broke, because a run that failed before a signature would stay red afterwards. The gate is the **CLA** status.

## Making the check required

Merging is blocked only once the owner turns this on:
1. Merge this workflow to `master`.
2. In [Actions policies](https://docs.github.com/en/actions/how-tos/administer/control-workflow-execution), allow `pull_request_target` and `issue_comment` for `.github/workflows/cla.yml` only. GitHub blocks `pull_request_target` by default on public repositories; without this policy the run can fail before a job starts.
3. Let it run on one pull request.
4. In the repository settings, add a branch rule or ruleset for `master` that requires the status check named **CLA**.

The status only appears in the settings' list after it has run once.

## The files

| File | What it is |
|---|---|
| `config.json` | The agreement's version, the versions whose signatures count, the signing sentence, and where signatures are stored. |
| `exempt.json` | Accounts that never sign: the owner, and the project's coding agents. |
| `cla.mjs` | The rules, with no network access. |
| `github.mjs` | The GitHub API calls. |
| `main.mjs` | The entry point the workflow runs. |
| `cla.test.mjs` | Tests: the rules, the whole flow against an in-memory GitHub, the workflow's safety rules, and the documents. Run `node --test .github/cla/*.test.mjs`. CI runs them in the `cla-check-tests` job. |

## Changing the exempt list

Edit `exempt.json` in a pull request to `master`. Accounts are matched by their GitHub account number, because a login can be renamed and then taken by someone else. To find an account's number:

```text
gh api users/LOGIN --jq .id
```

The project's coding agents commit under the owner's account today, so they need no entry of their own yet.

A pull request can't exempt itself. The check always reads `exempt.json` and its own code from the default branch, never from the pull request.

## When the agreement's wording is final

The lawyer reviews the texts, then the owner approves them. After that:
1. **In `config.json`:**
   - set `claVersion` to the final version, for example `1.0`;
   - set `acceptedVersions` to `["1.0"]`;
   - set `draft` to `false`.
2. **In both agreements and in CONTRIBUTING.md:**
   - change the version;
   - remove the draft lines and the open points.

The tests fail until the documents match `config.json`.

Signatures of the draft stay in the record, but they no longer count. Everyone signs the final version once.

## Recording a company signature

Keep the signed company agreement privately. Never put it in the repository. Then, on the `cla-signatures` branch, add one entry per covered account to `signatures/cla.json`:

```json
{ "login": "dev-login", "id": 12345, "kind": "company", "company": "Example Ltd", "version": "1.0", "signedAt": "2027-01-15T00:00:00Z", "recordedBy": "ObaidulKabir" }
```

## Where signatures are kept

Signatures are kept on the `cla-signatures` branch, in `signatures/cla.json`. The first signature starts that branch as an orphan branch that holds only this file. The record is public and is never deleted.

The workflow writes to the branch with its own token. If a branch rule or ruleset ever covers every branch, it must let the workflow write to `cla-signatures`.

## Security

**The risk.** `pull_request_target` and `issue_comment` runs get a token that can write, even for pull requests from forks. Running a pull request's code in them could leak that token.

**The safeguards in the workflow:**
- It checks out only `.github/cla`, from the default branch, without keeping the token (`persist-credentials: false`).
- It reads the pull request through the API.
- It puts no value from the event into a shell command.
- It starts with no permissions. The job gets only three: `contents: write` for the store, `pull-requests: write` for the comment, and `statuses: write` for the status.
- Each action is pinned to a full commit.

The tests check each of these.

**Never add a step that checks out, installs or runs anything from the pull request.**

**Faked commit emails.** Anyone can put someone else's email in a commit, so a commit can claim to come from the owner. That is why the person who opened the pull request, who is signed in, is always checked too.

**Commits with an unlinked email.** These are commits whose email is linked to no GitHub account. They pass only when an exempt account opened the pull request. For example, the owner may open a pull request with commits an agent made under its own git identity.

## Known limits

- **Co-authors are not checked.** People named only in `Co-authored-by:` lines are not asked to sign.
- **Signing proves only the account.** It shows that the GitHub account posted the sentence. It does not check who the person is.
- **Long pull requests can't pass.** A pull request with 250 commits or more fails until it is squashed.
