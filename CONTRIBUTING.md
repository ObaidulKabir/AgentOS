# Contributing to Agent4World

Thank you for helping. Agent4World is the public name of Agent OS. The code, packages and commands keep the AgentOS names.

## Where to start

- **Questions:** ask in [GitHub Discussions](https://github.com/ObaidulKabir/AgentOS/discussions).
- **Bugs and ideas:** use the [issue forms](https://github.com/ObaidulKabir/AgentOS/issues/new/choose). Look for an existing issue first.
- **Security problems:** report them privately, as [SECURITY.md](SECURITY.md) says. **Never** put a suspected vulnerability in an issue, a discussion or a pull request. They are public.

## Proposing a change

1. **Talk first, unless the change is small.** For anything bigger than a typo or a small fix, open an issue that describes the problem before you write code. Design changes are recorded as decisions in [docs/architecture/decisions](docs/architecture/decisions/README.md), so the issue may lead to one.
2. **Keep each pull request to one change.** Explain what it changes and why, and link the issue.
3. **Build and test.** You need the .NET SDK named in `global.json`.

   ```text
   dotnet build AgentOS.Core.slnf
   dotnet test AgentOS.Core.slnf
   ```

   The website has its own tests (`npm test` in `website/`). [README.md](README.md) says how to run the PostgreSQL tests.
4. **Add tests and documentation** for behaviour you add or change.
5. **Leave out secrets and private data:** no keys, passwords, tokens or customer data in code, tests, commits or pull requests.
6. **Sign the contributor licence agreement**, once, as described next.

## Adding or upgrading a package

Third-party NuGet packages follow [ADR-0061](docs/architecture/decisions/0061-dependency-policy.md). The owner approves each new one.

1. **Set the version in `Directory.Packages.props`**, as one exact version. In the project file, name the package without a version.
2. **Update the lock files** and commit every `packages.lock.json` that changed:

   ```text
   dotnet restore AgentOS.Core.slnf
   ```

   The two DevWeave projects need the private DevWeave repository beside this one. With it, also run `dotnet restore tests/AgentOS.DevWeave.Tests`. Without it, say so in the pull request, and a maintainer does it.
3. **Check the licences**, including those of the packages it brings in. This needs Node.js 22:

   ```text
   node .github/dependencies/check.mjs
   ```

   If a licence isn't allowed, or the package doesn't name one, add an exception to `.github/dependencies/licences.json` and say why. The owner decides.
4. **In the pull request, give the package's name, version, licence and reason.**

**If restore reports a known vulnerability** (NU1901 to NU1904), move to a fixed version. If there is none, ask the owner. Don't silence the warning.

## Contributor licence agreement

Every outside contributor signs a contributor licence agreement (CLA) **once, before their first pull request is merged**. [ADR-0059](docs/architecture/decisions/0059-open-core.md) §6 records this decision.

**What it means for you:**

- **You keep the copyright in your work.** The CLA grants the project owner a licence to use your contribution, and the right to license it under other terms as well.
- **The code everyone receives stays Apache-2.0.** Every version published under the [Apache License, Version 2.0](LICENSE) stays available under it.
- **Why the CLA exists:** the right to license under other terms keeps one option open for the whole code base. If a hosted competitor appears, new versions could move to another licence ([ADR-0059](docs/architecture/decisions/0059-open-core.md) §5).

**The two agreements:**

- [Individual CLA](docs/legal/cla-individual.md), for contributions you make yourself.
- [Company CLA](docs/legal/cla-company.md), for contributions you make as part of your work for a company.

> **Both agreements are drafts.** A lawyer is reviewing the wording, and the owner has not approved it yet. Until the final version is published, outside pull requests are not merged. You can still open one and sign the draft. When the final version is out, the check asks you to sign that version.

### How to sign (individual)

1. Open your pull request.
2. A check named **CLA** looks at the person who opened the pull request and at the author of every commit in it. If someone has not signed, it comments on the pull request with a sentence to post.
3. Post that sentence as a comment on the pull request, exactly as written, from your own account. Each person who has to sign posts it for themselves. For the draft, the sentence is:

   ```text
   I have read the Agent4World Individual Contributor Licence Agreement, version 1.0-draft, and I agree to it.
   ```

4. The check runs again and passes once everyone has signed. Your later pull requests pass without signing again, until the agreement's version changes.

**What is recorded:** your signature is public and stays in this repository, on the [`cla-signatures`](https://github.com/ObaidulKabir/AgentOS/tree/cla-signatures) branch. It holds:
- your GitHub account name and number;
- the date;
- the agreement's version;
- the pull request you signed on.

**When a commit can't be matched to you:** the check finds commit authors by the email in each commit. If your commit email is not linked to your GitHub account, the check cannot tell who wrote the commit. You can either:
- add that email to your GitHub account, or
- change the commit author to an email your account has (`git commit --amend --reset-author`), then push again.

### How to sign for a company

Contributing as part of your job? Your employer may own what you write. If so, a person who can bind the company signs the [company CLA](docs/legal/cla-company.md), which lists the GitHub accounts it covers.

The project has no contact address for this yet. Until it has one, open an issue that names only the company, with no personal details. The owner replies with a private way to send the signed copy. Once it is recorded, the CLA check passes for the accounts the company listed.

### Who does not sign

The project owner does not sign, and neither do the project's coding agents. They are on the exempt list kept in [`.github/cla/exempt.json`](.github/cla/exempt.json).

### For maintainers

[`.github/cla/README.md`](.github/cla/README.md) explains:
- how the check works;
- how to change the exempt list or the agreement's version;
- how to record a company signature;
- how to make the check required.

**Merging is blocked only once the owner makes the check required.** The owner turns this on in the GitHub settings of the `master` branch, by requiring the status check named **CLA**.

## Licence

By contributing, you agree that the project publishes your contribution under the [Apache License, Version 2.0](LICENSE), on the terms of the CLA you signed. The licence does not grant use of the Agent OS or Agent4World names or logo ([NOTICE](NOTICE)).
