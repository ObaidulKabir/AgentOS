# 0054 — How people find and get Agent OS: a website that explains it, a CLI for developers, a container image for servers

| Field | Value |
|---|---|
| Status | Proposed |
| Date | 2026-12-21 |
| Affects | Charter §12.3 (consumption patterns), §12.4 (deployment models), §12.5 if a visual Studio is offered online; Runtime §12.1 (topologies); MVP build plan M6 ("install guide for local and single-region") |
| DevWeave | AOS-ADR-0054-DISTRIBUTION-AND-WEBSITE; licence decision AOS-ADR-LICENCE-APACHE-2 (resolves AOS-Q-LICENCE); requirements AOS-REQ-RELEASE-CHANNELS, AOS-REQ-WEBSITE-FIRST-RELEASE, AOS-REQ-QUESTION-ROUTING, AOS-REQ-SALES-PILOT-KIT; open questions AOS-Q-LICENCE, AOS-Q-NAME-DOMAIN-POSITIONING; builds on AOS-REQ-SINGLE-MACHINE-TOPOLOGY |

## Context

The charter says Agent OS runs as managed SaaS, self-hosted and distributed (Charter §3, §12.4), and Runtime §12.1 lists the shapes it runs in: local, single-region cluster, split planes, multi-region and embedded. Nothing says how a person gets it. Today the only way is to clone the repository and build it with .NET 10:

- `AgentOS.Cli` builds the `aos` command. `aos run --local` runs an application in one process with recorded or real providers and needs no database.
- `AgentOS.Api` builds the server. It reads its settings from `AGENTOS_*` environment variables and needs PostgreSQL, with 24 migrations in `db/migrations`.
- CI builds and tests on every change, but nothing is packaged or released: there is no container file, no release workflow and no website.
- The repository was public with **no licence**, so nobody could legally reuse or redistribute it, whatever channel was chosen. The owner chose Apache-2.0 on 2026-12-22 (see "Licence" below).

The question was whether Agent OS should be a runtime downloaded as an installer from an Agent OS website. Before anyone downloads anything, they have to hear of Agent OS and understand what it does for them; nothing in the design covers that either. The people who would download it need different things:

| Who | What they need | What they run |
|---|---|---|
| Developer writing AOL applications | The `aos` command, the local runtime, the language server | A laptop, Windows, macOS or Linux |
| Organisation running Agent OS itself | The server, its database migrations, a way to upgrade | Servers, containers, Kubernetes |
| Customer of a hosted Agent OS | Nothing to install | A browser, the API, the SDKs |
| Decision maker choosing a platform (CTO, architect, team lead) | What problem it solves, why it is safe to adopt, what it costs, who to talk to | A browser |

One installer can't serve the first three. Servers aren't set up by running a desktop installer, and SaaS customers install nothing. The fourth group installs nothing at all, yet decides whether the other three ever start.

## Decision

An **Agent OS website** is the front door: it is where people learn what Agent OS is, decide whether it fits, read the documentation and reach the downloads or the team (§0 below). The software itself is distributed through **three channels, one for each audience**, all built from the same tagged release. The website links to those channels and holds no copies of its own.

### 0. The website: how people find Agent OS and learn about it

**Who it is for first.** The site, the samples and the articles are written for one first target customer, so the message is sharp: organisations that already build with large language models and now need cost limits, approvals and an audit trail before agents can touch real work; .NET teams first, because .NET is the first host (Charter §12.2), and regulated industries next. The owner confirms or changes this before any page is written. The one-line message follows from it, for example *"Run AI agents your auditors will sign off: every model call budgeted, approved and explained."*

**What it is for, in order:** explain the problem Agent OS solves in one screen; show it working; let a developer get started in minutes; let a decision maker make the case to adopt it; let anyone contact the team.

**Pages:**

| Page | For | Holds |
|---|---|---|
| Home | Everyone | What Agent OS is in one sentence, the problem (agents that run without budgets, approvals or an audit trail), what it gives instead (governed, budgeted, explainable multi-agent applications), one short example, and two buttons: *Get started* and *Talk to us* |
| How it works | Architects, developers | The AOL language, the kernel and admission pipeline, budgets, quality gates, ModelLattice model choice, written for readers and drawn from this repository's architecture documents |
| Use cases and samples | Decision makers, developers | The repository's samples (Market Brief, Translator, Supplier Risk Review) as stories: the business problem, the AOL application, a recorded run, the cost |
| Get started | Developers | Install the `aos` command (§1), run a sample with recorded answers at no cost, then with a real provider |
| Documentation | Developers, operators | The AOL guide, the install guide (local and single-region), the API reference and the decision records, built from `docs/` on every release so the site never drifts from the code |
| Download | Developers, operators | Links to the current GitHub Release, NuGet package and container image (§1, §2), with checksums and release notes |
| Security and trust | Decision makers, security reviewers | How data, keys and model calls are governed, what is sent where (nothing to the makers by default), how to report a vulnerability |
| Pricing or editions | Decision makers | The Apache-2.0 licence (free to use, including commercially), and support or hosted plans once they exist; until then, a plain statement of what is free |
| Contact | Everyone | A short contact form and an email address for questions, pilots and support |
| Compared with | Evaluators, search visitors | Factual, dated comparisons with the frameworks people weigh against Agent OS (for example Microsoft Agent Framework, LangGraph, CrewAI): what each does, where Agent OS differs (governance, budgets, explanation), and when another tool is the better choice |
| Pilot | Decision makers | What a pilot includes, how long it takes, what the customer provides and what they get at the end (see "Reaching the team" below) |
| Blog or changelog | Returning visitors | Releases and what changed, short technical write-ups |

**How people will find it.** No single channel is enough, so each is chosen for an audience and costs little:

- **Search:** every page has a clear title and description, the documentation is plain HTML that search engines can read, and the site has a sitemap. People searching for "governed AI agents", "agent budget limits" or "multi-agent runtime .NET" should land on a page that answers that exact question.
- **Where developers already look:** the GitHub repository (with a README that links to the site), the NuGet package page, the container registry page, and the Visual Studio Code marketplace once the language server has an extension. Each one links back to the site.
- **Content that teaches:** short articles and talks on problems people have now (runaway agent costs, approvals for agent actions, choosing models by measured quality), each ending in a sample they can run.
- **Communities:** .NET and AI developer forums, conference talks and meetups, and a discussion space (GitHub Discussions to start) where questions are answered in public.
- **ModelLattice:** ModelLattice is how Agent OS chooses models (Charter §3). Its public site and Agent OS's site link to each other, so people who find one find the other.
- **AI assistants:** developers increasingly ask an AI assistant which tool to use. The site publishes an `llms.txt` file that points to plain-text versions of the key pages, the README and documentation state plainly what Agent OS is and isn't, and the samples run as written, so an assistant that reads them describes Agent OS correctly. If Agent OS later exposes an agent-facing interface (the planned A2A gateway, or an MCP server), it is listed in the matching public registry; today Agent OS only calls MCP tools and has nothing to list.
- **Direct outreach for pilots:** the team approaches a small number of organisations that need governed agents, using the samples and the trust page. This is a sales activity, not something the site does by itself.

**How it is built and run:**

- **A static site** (pages generated at build time, no server code), hosted on a static host with HTTPS and a content delivery network. It is cheap, fast and has almost nothing to attack.
- **Kept in its own repository**, built by CI. The documentation pages are generated from this repository's `docs/` at each release tag.
- **The contact form** sends to the team through a form service or one small function. It asks only for name, email and message, and says how the details are used. It is protected from spam without a CAPTCHA puzzle where possible.
- **Visitor statistics without tracking people:** a cookie-less, privacy-respecting counter of page views and where visitors came from, so it is clear which channels work. No advertising trackers, and no cookie banner needed. This matches the "no phoning home" rule for the software.
- **Owned by the business, not by one person:** the domain name, the hosting account and the contact inbox belong to the organisation, with more than one person able to sign in.

**How it is judged.** One chain of numbers, reviewed monthly, shows which channels work, without tracking anyone: visitors and where they came from (site statistics), Get started readers, downloads (counts the release host, NuGet and the registry publish), questions in Discussions, contact requests, discovery calls, pilots, and customers. A channel that brings visitors but no next steps is cut.

**What it doesn't do yet:** no accounts, no sign-in and no payments. Those come with a hosted service (§3) and need their own security design.

### Reaching the team: questions, sales and pilots

Every question has one place to go, one owner and a stated response time, so nothing is lost in a personal inbox:

| Question | Where it goes | Who answers | Target first answer |
|---|---|---|---|
| How do I…? Is this a bug? | GitHub Discussions and Issues, with templates that ask for version, platform and steps | Maintainers, in public, so the next person finds the answer | 2 business days |
| Can Agent OS do this for us? Pilot, pricing, partnership | *Talk to us* form on the site | The named sales owner | 1 business day |
| Security vulnerability | `SECURITY.md` in the repository and GitHub's private vulnerability reporting; a security address on the trust page | The named security owner, never in public first | Acknowledged in 2 business days |
| Privacy or data request about the website | The contact address in the privacy notice | The owner | As the law requires |
| Paid support (once offered) | As the support contract says | Support | As the contract says |

- **One record of every lead,** a small CRM or, to start, one shared tracker, holding only what the person sent and the conversation's state. It is kept for a period the privacy notice states, and deleted after it.
- **A frequently-asked-questions page** grows from questions asked more than twice.

**Discovery call.** A first sales conversation follows a short list of questions, and the answers choose the way Agent OS is offered:

| Question | Why it matters |
|---|---|
| What would the agents do, and what goes wrong today? | Fit, and the first application for a pilot |
| Which models and providers do you use or allow? | Provider adapters, ModelLattice, keys |
| What must be approved, limited or audited? | Autonomy rules, budgets, quality contracts |
| Where must data and execution stay? Any network limits, offline sites? | Self-hosted, split planes or hosted |
| Who would run it, and on what (Kubernetes, VMs, a laptop)? | Image, Compose or Helm, and support needs |
| How many executions, how fast? | Sizing |
| When, and who decides? | Pilot timing |

| If the answers say | Offer |
|---|---|
| "We want to try it first" | Local: the `aos` command and a sample, the same day |
| Data and execution must stay inside | Self-hosted single region (image and Compose) |
| Data stays inside, but management may be hosted | Split planes, once offered (phase 3) |
| No team to run servers | The hosted service, if chosen; until then a supported self-hosted pilot |

**Pilot offer.** A fixed pilot, about four to six weeks, on one of the customer's real applications. Its success criteria are written before it starts, as an AOL quality contract where possible, so the pilot is judged the way Agent OS judges work. The customer uses their own model keys, nothing leaves their control, and the pilot ends with a written result: what ran, what it cost, what passed, and what would come next. Price and terms are the owner's decision.

**Sales kit**, kept with the website so it never drifts: a one-page brief, the MVP's scripted demo recorded as a short video, answers to a standard security questionnaire, the architecture overview, and the comparison pages.

### The software: three channels

#### 1. Developers: the `aos` command

- **As a .NET tool:** `dotnet tool install --global AgentOS.Cli`, published to NuGet. This is the simplest channel for people who already have .NET.
- **As a single self-contained program** for Windows (x64, Arm64), macOS (Arm64, x64) and Linux (x64, Arm64), which needs no .NET installed. It is attached to each GitHub Release with checksums.
- **Package managers come later:** winget, Homebrew and a Windows installer (MSI) wrap the same programs. Add them once people ask for them, not before.
- **It includes:** the compiler and checker, `aos run --local`, and the language server for editors. A Visual Studio Code extension that uses the language server is published to its marketplace in phase 2, which is also a place people find Agent OS.

#### 2. Self-hosted servers: a container image

The image itself, a Compose file that starts it with PostgreSQL, HTTPS, a development identity provider, health and readiness endpoints, and a runbook from a clean machine to the demo are already an approved requirement, AOS-REQ-SINGLE-MACHINE-TOPOLOGY, which has no work item yet. This decision adds how that image is released and what operators are told about it.

- **One container image** for the server (`AgentOS.Api`), published to a container registry (GitHub Container Registry to start) and tagged with the release version.
- **Migrations run as their own one-shot command** in the same image, so an upgrade is: run the migrations, then replace the server.
- **A Docker Compose file** for a single machine (server plus PostgreSQL) comes with the release. A Helm chart for Kubernetes follows when a self-hosted customer needs one.
- **Settings stay environment variables**, as today. Secrets come from the platform's secret store and are never baked into the image.
- **Health endpoints:** the server answers a liveness and a readiness check, which Compose, Kubernetes and load balancers need. It has neither today; they are AC-4 of AOS-REQ-SINGLE-MACHINE-TOPOLOGY.
- **Everything it needs is stated:** each release lists its system requirements (operating systems and CPU types, the PostgreSQL major version, memory) and every setting. The runtime design needs object storage (Runtime §12.1), which the server has no setting for yet; until it does, the release says it is not used, and the Compose file adds an S3-compatible store when it is.
- **Upgrades and rollback:** migrations only move forward. The upgrade guide says to back up the database first; a rollback is restoring that backup and the previous image. Release notes name every migration.
- **Which versions are supported:** the newest release gets fixes; the previous one gets security fixes for a period the owner sets. This is published with the first release.
- **Offline and private sites:** the image and programs download nothing when they start, and the image can be copied to a private registry, so Agent OS runs where there is no internet access.

#### 3. Hosted service: no download

- Managed SaaS is a service people sign up for, so it has no installer.
- When, and whether, to run it is a business decision for later. This decision only makes sure the same image could be what the hosted service runs.

#### Shared rules for every release

- **One version number for all channels, made by CI from a git tag:** the .NET tool, the programs, the image and the Compose file are always built from the same commit.
- **Every release is installed before it is announced:** CI installs the released programs and image on clean machines and runs a sample, which is the MVP's "clean install" check (MVP plan §2) done on the real downloads.
- **Proof of origin:** every download has a checksum and a list of what it contains (an SBOM). The programs and the image are signed. The Windows program needs a code-signing certificate, or Windows warns people when they run it; that certificate is a yearly cost.
- **No phoning home:** Agent OS sends nothing to its makers by default, including no usage data and no update check. An update check, if wanted, is a separate decision and is off unless turned on.
- **The website** (an "Agent OS site") has a download page that links to the GitHub Release, the NuGet package and the image, with the install guide. It holds no copies of its own, so there is only one place to publish and verify.

### In what order

| Phase | When | Delivers |
|---|---|---|
| 1 | With MVP milestone M6 | Positioning and first target customer agreed. A first website: Home, How it works, Get started, Documentation, Download, Security, Pilot, Contact. Question routing, `SECURITY.md`, issue and discussion templates, a lead tracker, the discovery questions and the pilot offer. Server health endpoints, system requirements, upgrade and support policy. Release workflow from tags; .NET tool; self-contained programs on GitHub Releases; server image; Compose file; install guide for local and single-region (already an M6 deliverable) |
| 2 | When there are outside users | Use cases, comparison pages, blog or changelog, `llms.txt` and visitor statistics on the site, with the monthly review of the numbers; frequently-asked questions; sales kit; Visual Studio Code extension; GitHub Discussions; first articles and talks; signed Windows program; winget and Homebrew |
| 3 | If a hosted service is chosen | SaaS sign-up; Helm chart; split-plane packaging (Runtime §12.1) |

### Licence

The owner chose the **Apache License, Version 2.0** on 2026-12-22 (AOS-Q-LICENCE, answered). The repository holds `LICENSE` (the official text) and a `NOTICE` file, and every package built from it declares `Apache-2.0`.

- **Why it fits:** the first target customer's legal teams approve Apache-2.0 quickly; it grants a patent licence as well as copyright; and it lets anyone build on Agent OS, including commercially.
- **How the business earns:** from what the licence doesn't give away: pilots, support, and later enterprise features or services. [ADR-0059](0059-open-core.md) sets out how: an open core, with paid add-ons in their own repository. No hosted service is planned (AOS-Q-HOSTED-SERVICE, answered 2026-12-26).
- **What it doesn't protect:** anyone, including a large cloud provider, may offer Agent OS as a service. The answer is to be the best place to run it, not a licence restriction.
- **The name is not licensed:** section 6 of the licence grants no right to the Agent OS name or logo. Registering the name as a trademark is the owner's follow-up.
- **Contributions:** outside contributors sign a contributor licence agreement before their first pull request is merged ([ADR-0059](0059-open-core.md) §6). The code everyone receives stays Apache-2.0.

## Alternatives considered

- **One downloadable installer from the website for everything.** It is familiar for desktop software, but it doesn't fit servers, which are set up with containers and automation, or SaaS. It would also need its own update mechanism, and a code-signing certificate before it could be published at all.
- **Source only: clone and build.** This costs nothing, but it requires .NET and the repository from every user, and gives operators no versioned, verified artifact to deploy.
- **SaaS only.** It is simplest for customers, but the charter requires self-hosted and on-premises deployment (Charter §12.4), and data-residency customers can't use it.
- **No website: the GitHub repository is the only home.** It costs nothing and developers would still find it, but decision makers rarely read a repository, there is nowhere to explain the security story or take a contact, and search engines rank a focused site above a README.
- **A hosted website builder (drag-and-drop) instead of a static site.** It is quicker to start, but the documentation can't be generated from the repository, so it drifts from the code, and the content is locked into one vendor.
- **Hosting copies of the downloads on the website.** This gives one branded place, but two places to publish and keep in step, and a second place an attacker could swap a file. Linking to the release keeps a single verified source.

## Consequences

- **Easier:** people who have never heard of Agent OS have somewhere to learn about it and a way to reach the team. A developer can install Agent OS with one command and no clone, and an operator can deploy and upgrade a known version. The MVP "clean install" exit criterion gets an artifact to test against.
- **Harder:** the website needs someone to keep its content current and answer what arrives through the contact form; the documentation must be written for outside readers, not only for the team. Every release has to build and sign for six platforms and a container image, and the signing keys and certificate must be kept safe.
- **Follow-up work, once this decision is accepted:**
  1. ~~Choose and add a licence (owner).~~ Done 2026-12-22: Apache-2.0. Still to do: register the name as a trademark, and decide how outside contributions are signed off.
  2. Make `AgentOS.Cli` packable as a .NET tool and as self-contained single-file programs.
  3. Build AOS-REQ-SINGLE-MACHINE-TOPOLOGY (container file, Compose, HTTPS, health endpoints, runbook), adding a migration command to the image.
  4. Add a release workflow triggered by version tags, publishing to NuGet, GitHub Releases and the container registry, with checksums, SBOMs and signatures.
  5. Write the install guide (M6).
  6. Build the first website (phase 1 pages), with documentation generated from `docs/` and a privacy-respecting contact form.
  7. Plan the first articles and samples to publish, and where to share them.
  8. Publish system requirements, the upgrade guide and the support policy.
  9. Set up question routing: `SECURITY.md` with private vulnerability reporting, issue and discussion templates, the contact form's destination and the lead tracker.
  10. Write the discovery questions, the pilot offer and the sales kit.
- **Open questions for the owner:**
  - The first target customer and the one-line message (see the website section).
  - The product's public name and the website's domain name, used for the package, image and site.
  - Who writes and answers for the website: its content, the contact inbox and the discussion space; and who owns sales leads and security reports.
  - Pilot price and terms, and how long the previous release gets security fixes.
  - The website's language or languages: English first, and whether Bangla or others follow for local markets.
  - Whether the site should offer a sign-up for news or pilots, which means keeping people's email addresses and a privacy notice.
  - Whether to buy a code-signing certificate in phase 1 or phase 2.
  - Whether a hosted service is planned at all.

## Review — 21 December 2026

The first draft covered only downloads and a website. It was reviewed from five points of view, and each finding is now part of the decision above.

| View | What was missing | What changed |
|---|---|---|
| Sales | A way from interest to a contract: no pilot offer, no lead handling, nothing for a sales conversation | Pilot page and offer; discovery questions that choose the deployment; one lead tracker; a sales kit |
| Marketing | Who the site speaks to and what it says; how to tell which channels work; the comparisons people search for | First target customer and message, confirmed by the owner; comparison pages; a monthly chain of numbers with no tracking |
| Deployment | What an operator needs to run it safely: health checks, requirements, upgrade and rollback, support period, offline use; and a check that releases really install | Health endpoints (missing today); published requirements, upgrade guide and support policy; object storage stated; offline-ready image; every release installed on clean machines first |
| Client questions | Where each kind of question goes and who answers; there is no security policy today | A routing table with owners and response times; `SECURITY.md` and private vulnerability reporting; templates; a frequently-asked-questions page |
| Discovery | Two meanings were only half covered: how people discover Agent OS (AI assistants and registries were missing), and how the team discovers a client's needs | `llms.txt` and plain, accurate docs for AI assistants; registries when there is something to list; the discovery call |
