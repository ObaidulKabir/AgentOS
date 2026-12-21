# Owner decisions for the first public release

Status: **prepared for the owner, not decided.** These are the open questions from [ADR-0054](../architecture/decisions/0054-how-agent-os-is-distributed.md) and the website work. Each one names what it blocks, the options, the trade-offs, and a recommendation marked as the preparer's view. Only the owner decides. Once a decision is made, record it in DevWeave (AOS-Q-NAME-DOMAIN-POSITIONING and the related items) and update ADR-0054 through a new ADR if it changes a Proposed decision.

| # | Decision | Blocks |
|---|---|---|
| 1 | Public name, domain, first target customer and message | The website, the package and image names, every page's copy |
| 2 | Who owns content, inbox, discussions, leads and security reports | Question routing (AOS-REQ-QUESTION-ROUTING AC-5) |
| 3 | Pilot price and terms; how long the previous release gets security fixes | The pilot page, the release support policy |
| 4 | Website languages | Website scope and translation work |
| 5 | News or pilot sign-up | The privacy notice and what the form stores |
| 6 | Code-signing certificate: phase 1 or phase 2 | The Windows download and the release workflow |
| 7 | Whether a hosted service is planned | The Download page and the "no download for a hosted service" rule |

---

## 1. Public name, domain, first target customer and message

**Why it matters.** The name goes on the NuGet package, the container image, the website and every page of copy. The website cannot start without it.

**What the search found (21–22 December 2026).** The name "Agent OS" and "AgentOS" are used by several unrelated products: an open-source AgentOS framework on GitHub and PyPI, Agno's AgentOS runtime, Infobip's AgentOS page, and a Product Hunt launch. Several trademark filings use similar names, including a US record for "AGENTOS" entered on 5 December 2025 and a UK publication for "MyAgentOS" and "My Agent OS" on 17 April 2026. "Agent OS" is also used as a generic term in technical writing. The search was not a clearance: it does not show who owns each filing or which goods it covers.

**Options.**
- **A. Keep "Agent OS" as the public name.** Lowest cost now. High risk: a crowded name, weak trademark protection, and possible confusion with the existing products above. Needs a trademark attorney's opinion before any domain is bought.
- **B. Choose a distinct public name.** The name must be free as a domain, a NuGet package id and a container image name, and cleared by an attorney. The internal namespace `AgentOS.*` can stay as it is; only the public name changes.
- **C. Keep the name for the first release and rename later.** Avoids a delay now. Renaming after pilots start costs more, and the package ids would change.

**Preparer's view.** B, with a formal clearance before the domain is bought. Option C is a fallback only if the launch cannot wait for a clearance.

**Needed from the owner.** The chosen option; a shortlist of two or three candidate names to check; the first target customer (the design's proposal is organisations already building with LLMs that need cost limits, approvals and an audit trail, .NET teams first); and the one-line message (the design's proposal: "Run AI agents your auditors will sign off: every model call budgeted, approved and explained").

**Next step on my side, once a shortlist exists.** Check each candidate's domain, NuGet id, GitHub organisation and existing trademarks, and write the results up for the attorney. I have not checked any candidate name yet.

---

## 2. Who owns content, inbox, discussions, leads and security reports

**Why it matters.** Question routing needs a named owner for each kind of question, and the lead tracker and security reports must have someone answering them.

**Options.**
- **A. One person owns everything** (content, inbox, discussions, leads, security). Simple; a single point of failure.
- **B. One owner per area, plus a backup for each.** Security reports and leads get a backup so they are never left unanswered.
- **C. Split by function from the start** (for example, a sales lead and a separate security owner). Clearer, but needs more people than the project has yet.

**Preparer's view.** B. Name a primary and a backup for security reports (they carry a deadline) and for sales leads; content and discussions can share one owner.

**Needed from the owner.** The names of the primary and backup for each area, and the response targets they commit to. The design needs a first answer within two business days for security reports; the other targets are the owner's to set.

---

## 3. Pilot price and terms; security-fix period

**Why it matters.** The pilot page cannot be published without a price and terms, and the release support policy (AOS-REQ-RELEASE-CHANNELS AC-6) needs the fix period.

**Pilot options.**
- **A. Fixed fee for a short pilot** (for example, four to six weeks), payment in advance. Simple to sell and easy to explain.
- **B. Free pilot with a paid conversion.** Lowers the barrier, but the customer's commitment is weaker and the cost of support is ours.
- **C. Fixed fee with a success-linked part.** Aligns the price with the outcome, but success criteria must be agreed in advance and can be disputed.

**Preparer's view.** A, with the price left to the owner until three discovery conversations have been held, so the price reflects real scope.

**Security-fix period options.** 6 months, 12 months, or the latest minor version only.

**Preparer's view.** 12 months for the latest release line, because pilots often run longer than six months.

**Needed from the owner.** The price and terms; the fix period.

---

## 4. Website languages

**Options.**
- **A. English only at launch.** The target market is reached in English; the cost of translation is avoided.
- **B. English and Bangla at launch.** Serves local markets from the start, but doubles the copy to keep in step.
- **C. English first, and Bangla when there is demand.** Adds Bangla pages after the first pilots show a need.

**Preparer's view.** C. The site is in English; the repository's structure should allow more languages later without a rewrite.

**Needed from the owner.** The choice; and whether the first pilots are expected to need Bangla.

---

## 5. News or pilot sign-up

**Why it matters.** A sign-up stores email addresses and needs its own privacy notice. The contact form already stores a name, an address and a message, so a privacy notice is needed either way (AOS-W-WEBSITE-CONTACT-AND-STATS AC-5).

**Options.**
- **A. Contact form only.** No mailing list. Requests are answered one at a time.
- **B. A news sign-up.** Gives a way to reach people who are not ready to contact us; needs consent, unsubscribe and a retention rule.
- **C. A pilot sign-up.** Narrower than news, and the contact form can already do this.

**Preparer's view.** A at launch. The contact form covers pilot requests, and a mailing list can wait until there is content to send regularly.

**Needed from the owner.** The choice. If B is chosen, the owner names the tool that holds the addresses and the retention period.

---

## 6. Code-signing certificate: phase 1 or phase 2

**Why it matters.** Unsigned Windows programs trigger a warning when downloaded. The release workflow's signing step (AOS-REQ-RELEASE-CHANNELS AC-2) depends on this decision.

**Options.**
- **A. Buy the certificate for phase 1.** Windows users see no warning. The owner pays up front.
- **B. Buy it in phase 2.** Phase 1 publishes only the .NET tool and the server image, and the Windows programs go out after the certificate arrives.
- **C. Phase 1 with unsigned Windows programs and a published warning.** Cheapest; first-time Windows users may be put off.

**Preparer's view.** B. Pilots can use the server image and the .NET tool; Windows programs can wait for the certificate.

**Needed from the owner.** The choice, and the budget for the certificate if A is chosen.

---

## 7. Whether a hosted service is planned

**Why it matters.** The Download page and the statement "no download for a hosted service" depend on it. The architecture is self-hosted today.

**Options.**
- **A. No hosted service is planned.** The website says the product is self-hosted only.
- **B. A hosted service is planned later.** The website says so without a date, and no promise is made.
- **C. A hosted service is planned soon.** Needs its own architecture and cost decisions before it is offered.

**Preparer's view.** A for the first release, stated plainly on the Security and trust page, so pilots know where their data is held.

**Needed from the owner.** The choice, and a sentence the website can use.

---

## What happens after the owner decides

1. The owner records each decision in DevWeave or in a reply to this document.
2. A decision that changes a Proposed item in ADR-0054 goes into a new ADR, not an edit to the old one.
3. The affected work items are updated: the website items wait for decisions 1, 2, 5 and 7; the release items wait for 3 and 6.
