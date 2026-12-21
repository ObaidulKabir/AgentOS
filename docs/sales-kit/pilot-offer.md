# The Agent OS pilot offer

A fixed pilot on one of the customer's real applications, judged by criteria agreed before it starts (ADR-0054, `AOS-REQ-SALES-PILOT-KIT` AC-2). The [discovery questions](discovery-questions.md) choose how it runs: as a local trial, or self-hosted in a single region.

> **Owner's decision, not yet made:** the price, the payment terms and the contract terms (support during the pilot, liability, confidentiality, and what happens to the pilot set-up afterwards). They are marked **[owner's decision]** below and must be filled in before this offer is sent. See [owner decision 3](../delivery/owner-decisions.md#3-pilot-price-and-terms-security-fix-period).

## Length

Four to six weeks from the kick-off call, agreed per pilot within that range. The pilot ends on the agreed date with the final report, whether or not every success criterion was met.

| Week | What happens |
|---|---|
| 1 | Kick-off. Agree the application, write the success criteria and the quality contract, set budgets and approval rules, set up Agent OS |
| 2 to 4 (or 5) | The application runs on real work. A weekly review of what ran, what it cost and what passed |
| Last week | Final run against the success criteria, and the final report |

## What the customer provides

- **One real application:** one process they run today, chosen from discovery question 1, with sample inputs they are allowed to use.
- **Their own model keys,** for providers Agent OS supports. Keys stay with the customer: they set them in their own environment, and we never ask for them by email, chat or form.
- **A person who checks results,** and the decision maker from discovery question 7, at the kick-off and the final review.
- **Where it runs:** their own machine for a local trial, or a machine they run for a self-hosted single region (see [system requirements](../operations/system-requirements.md)).

## Success criteria, written before the pilot starts

At the kick-off, the customer and we write down what success means, and both agree to them before any real work runs. They are written as an AOL quality contract where possible, so Agent OS checks each result the same way every time. Examples:

- Every finding in a report cites a source.
- Every result a person must approve is approved before it is used.
- No execution spends more than its budget.
- At least an agreed share of results are accepted by the checking person without changes.

Criteria are not changed during the pilot. If one turns out to be wrong, the change and its reason are written in the final report.

## What the customer receives at the end

A written final report holding:

1. **What ran:** each execution, its application version and the package it ran from, and the work items it did.
2. **What it cost:** model spend per execution and in total, from Agent OS's own cost records, with the budgets that applied.
3. **What passed:** each success criterion, met or not met, with the evidence: gate verdicts and the person's approvals.
4. **Next steps:** what would come next. Either a recommended deployment from the discovery rules, with its limits stated, or why we recommend not going further.

The customer keeps their application, their quality contract and the report. Everything ran under their own keys, and nothing left their control.

## Price and terms

| Item | Value |
|---|---|
| Price | **[owner's decision]** |
| Payment terms | **[owner's decision]** |
| Support during the pilot (response times, channels) | **[owner's decision]** |
| Confidentiality and data handling | **[owner's decision]** |
| What happens to the pilot set-up afterwards | **[owner's decision]** |
