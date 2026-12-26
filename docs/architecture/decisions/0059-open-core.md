# 0059 — Agent4World stays open source; paid add-ons come later, in their own repository, and plug into the core

| Field | Value |
|---|---|
| Status | Accepted (2026-12-26). The owner accepted it on 2026-12-26, with a contributor licence agreement for outside contributions (§6) and a first release that doesn't wait for the Windows installer (§3). Not built |
| Date | 2026-12-26 |
| Affects | ADR-0054 "Licence" (how the business earns) and §1 (when the Windows installer comes); `docs/README.md` "Licence"; the website's Download and Security pages |
| DevWeave | Accepted in Studio on 2026-12-26 (plan version 2.0): the decision item AOS-ADR-0059-OPEN-CORE, and a revision of AOS-ADR-LICENCE-APACHE-2. Follow-ups are in plan version 2.1 as AOS-REQ-CONTRIBUTOR-AGREEMENT, AOS-REQ-WINDOWS-INSTALLER and AOS-REQ-WEBSITE-FREE-AND-PAID |

## Context

On 26 December 2026 the owner asked whether to make the source code private and give users only a downloadable installer, or to keep Agent4World open source.

What is true today:

- **The code is already public.** The repository has been public since 28 November 2026 and licensed under Apache-2.0 since 22 December 2026 (ADR-0054). Anyone who copied it since then may keep using, changing and sharing that version under Apache-2.0. Making the repository private stops later versions only.
- **Few people have looked yet.** In the 14 days to 26 December, 2 people viewed the repository's pages, nobody forked or starred it, and GitHub counted 287 unique clones, most of them likely the project's own build machines and coding agents.
- **Users can already get it without the source.** ADR-0054 ships the `aos` command as a self-contained program for six platforms and the server as a container image. A Windows installer (MSI) was left for later, "once people ask for them". The owner is now asking.
- **Being readable is part of the product.** The message is "Run AI agents your auditors will sign off". Security reviewers and auditors trust what they can read, and closed-source vendors to regulated customers usually end up showing their code under an NDA anyway.
- **Closed source costs more on GitHub.** For a private repository on the free plan, GitHub Pages can't host the website, build machines are paid (with Windows and macOS several times the Linux price), and GitHub's build-provenance attestations are not available.
- **Closed .NET code is not hidden.** A .NET program can be turned back into readable source with free tools. A private repository stops casual copying, not a determined reader.
- **The open risk.** Apache-2.0 lets anyone, including a large cloud provider, run Agent4World as a paid service without paying its makers (ADR-0054 already names this).

## Decision

Agent4World stays open source under Apache-2.0. The business earns from pilots and support first, and later from paid add-ons that live in a separate private repository and plug into the open core without changing it. This is often called *open core*.

### 1. What the open core is

Everything in this repository today, and everything one team needs to run governed agents safely on its own machines, stays open:

- the AOL language, compiler, checker and language server;
- the kernel, admission pipeline, budgets, quality engine, approvals and questions, sandbox, providers and tool gateway;
- the API server, the `aos` command, the SDKs, the container image and the Compose file;
- the documentation and the samples.

**Rule: safety is never a paid feature.** Anything needed to keep a single deployment safe, correct or auditable belongs to the core: limits, approvals, isolation, the audit trail and its explanations. A paid add-on may make these easier to run at scale, never possible only for those who pay.

### 2. What paid add-ons are, and how they plug in

Add-ons are for larger organisations running many teams. Possible examples, which the owner chooses when customers ask: single sign-on with directory sync beyond plain OpenID Connect, ready-made compliance evidence reports, audit-log export to security tools, an admin console for many teams, and long-term support builds.

- **Separate repository, separate licence.** Add-ons are built in a private repository under a commercial licence and given to paying customers as signed packages and installers.
- **They plug in through the core's own extension points:** its ports and adapters, host-language extensions and `.aopkg` packages. An add-on never forks or patches the core.
- **The core never knows an add-on by name.** When an add-on needs a new extension point, that point is added to the core as a documented, open interface that anyone may use. The core stays complete and useful on its own.
- **None are built before a paying customer asks for one.**

### 3. Users get installers, not source

Open source doesn't mean users build it themselves. Each release keeps ADR-0054's downloads: the self-contained `aos` programs with checksums and signatures, the .NET tool package, the server image and the Compose file. The website's Download page links to them.

This decision brings the **Windows installer** forward from ADR-0054's phase 2. It is an MSI that wraps the same `aos.exe`, adds it to the PATH and the Start menu, and appears in Windows' list of apps to uninstall. It is built and checked by the release workflow like every other download, and signed with a code-signing certificate so Windows doesn't warn people when they run it. macOS and Linux packages follow when users ask for them.

**The first release doesn't wait for the installer.** It goes out with the downloads above, and the signed MSI comes in a later release once it is built and the certificate is bought.

### 4. What protects the business instead of a closed licence

- **The name.** Apache-2.0 grants no right to the Agent4World name or logo (section 6). Registering the name as a trademark means a copy run by someone else can't call itself Agent4World.
- **Being the best place to get it:** the people who know it best, pilots that end in a written result, support with stated response times, and signed releases from one verified source.

### 5. When to look at this again

If a competitor offers Agent4World's core as a hosted service and wins customers from it, the owner may move *new* versions to a source-available licence that forbids that, such as the Functional Source License, through a new ADR. Versions already released stay Apache-2.0. Because outside contributions come under a contributor licence agreement (§6), such a change can cover the whole code base, not only the owner's own code.

### 6. How outside contributions are accepted

Every outside contributor signs a **contributor licence agreement (CLA)** once, before their first pull request is merged. It has an individual version and a company version.

- The contributor keeps the copyright in their work and gives the owner a licence to use it, including the right to release it under other licences. This keeps §5 possible for the whole code base.
- The code everyone receives is still Apache-2.0. The CLA adds nothing to what users have to accept.
- It is checked automatically on every pull request. A pull request from someone who hasn't signed isn't merged.
- The owner's own changes, and changes made for the owner by the project's coding agents, need no CLA.

A *sign-off rule* (the Developer Certificate of Origin) was the simpler choice, but it would leave outside code under Apache-2.0 for good. Some contributors won't sign a CLA; that is the accepted cost.

## Alternatives considered

- **Closed source with installers only.** This was the owner's first idea. It doesn't take back the Apache-2.0 copies already made. It makes security reviews harder for the customers the product is aimed at, and it costs more on GitHub (website hosting, paid build machines, no attestations). It also needs a separate public place for the website and downloads, and .NET code can be read back anyway.
- **Fully open, with nothing ever paid for.** This is the simplest, but the only income is services, and there is nothing to sell to larger organisations beyond more of the owner's time.
- **Source-available now (Business Source License, Functional Source License).** This protects against a hosted competitor, but it isn't open source by the usual definition. Legal teams approve it more slowly, and it puts off contributors. No such competitor exists yet, so it stays the fallback in §5.
- **Dual licence (AGPL plus a commercial licence).** Many regulated legal teams forbid AGPL software, and they are the customers the product is aimed at.

## Consequences

- **Easier:**
  - Nothing has to change today, and the code stays readable for the auditors the product is sold to.
  - The website, build machines and provenance attestations stay free on GitHub.
  - Users get signed downloads and, with the MSI, a normal Windows install.
- **Harder:**
  - Every new feature has to be placed on one side of the core-or-add-on line, against the "safety is never paid" rule.
  - Add-ons will need their own repository, builds, commercial licence and a way to deliver them to customers.
  - The code-signing certificate is a yearly cost.
  - Some outside contributors won't sign a CLA, and every outside pull request has to be checked for one before it is merged.
- **Follow-up work:**
  1. Add a short, plain statement of what is free and what will be paid to the website. This could be a line on Download and Security, or the "Pricing or editions" page ADR-0054 planned.
  2. Build the Windows installer (MSI) in the release workflow, installed and checked on a clean Windows machine like the other downloads, and signed once the certificate is bought.
  3. Publish the first release, so the Download page has something to download. It doesn't wait for the MSI.
  4. Before the first outside contribution is merged: write the CLA (individual and company versions, with a lawyer's review), add a contributing guide that explains it, and check it automatically on every pull request.
  5. Register the Agent4World trademark.
  6. When the first add-on is designed, list the core extension points it uses, and add any missing ones to the core as open interfaces first.
  7. Record this decision in DevWeave: a decision item, and a revision of AOS-ADR-LICENCE-APACHE-2.
- **Open questions for the owner:**
  - **The code-signing certificate:** which kind to buy, and when.
  - **Add-ons:** which ones, at what price, and the commercial licence's terms, written with a lawyer, once a customer asks.
