# Discovery questions: choosing how Agent OS is offered

A first sales conversation uses these questions (ADR-0054, `AOS-REQ-SALES-PILOT-KIT` AC-1). The answers choose one of four ways to offer Agent OS: a **local trial**, a **self-hosted single region**, **split planes** or the **hosted service**. The same answers also pick the application for a pilot (see the [pilot offer](pilot-offer.md)).

Ask all seven questions, write the answers in the lead tracker, then apply the rules in [Choosing the offer](#choosing-the-offer) in order. Never write down a model key, a password or customer data during the call.

## The questions

| # | Area | Ask | Listen for | What it decides |
|---|---|---|---|---|
| 1 | Use case | What would the agents do, and what goes wrong today when people or scripts do it? | One process that repeats, with a result someone checks: research briefs, reviews, triage, reports | Whether Agent OS fits, and the first application for a pilot |
| 2 | Models and providers | Which models and providers do you use, or are you allowed to use? Do you hold your own keys? | Named providers, a local model server, an approved-vendor list, "only our Azure tenant" | Which provider adapters are needed; whether the customer can bring their own keys |
| 3 | Approval and limits | What must a person approve, what must be limited (money, tokens, time), and what must be audited? | Approvals before sending or publishing, spending caps, an audit or compliance team | The autonomy rules, budgets and quality contract to write for the pilot |
| 4 | Where data and execution stay | Where must data and execution stay? Any network limits, offline sites or data-residency rules? | "Must not leave our network", a named country or region, air-gapped sites, "a cloud service is fine" | Self-hosted, split planes or hosted |
| 5 | Who operates it | Who would run it, and on what: a laptop, virtual machines, Docker, Kubernetes? Is there a team that runs servers? | An operations or platform team, Docker in use, "nobody here runs servers" | Image and Compose, later Helm, and how much support is needed |
| 6 | Scale | How many executions a day or month, how many at once, and how fast must each finish? | Tens a day or thousands an hour; seconds or overnight | Sizing, and whether one machine is enough for a pilot |
| 7 | Timing and decision | When do you want results, who decides, and what would they need to see? | A date, a named decision maker, a budget cycle | Pilot timing and the success criteria the decision maker will judge |

## Choosing the offer

Apply the rules in this order. The first rule that matches gives the offer, so each set of answers lands on exactly one.

| Order | If the answers say | Offer | Available today? |
|---|---|---|---|
| 1 | They want to see it work before talking about servers or data (question 7: no decision yet, or "we want to try it first") | **Local trial**: the `aos` command and a sample, on their own machine, the same day | Yes: the .NET tool and the self-contained programs |
| 2 | Data and execution must stay inside their network or region, but they would accept management hosted by us (question 4) | **Split planes**: execution on their side, management hosted | Not yet (ADR-0054 phase 3). Offer a self-hosted single-region pilot now and say split planes come later |
| 3 | Data and execution must stay inside their network or region (question 4) | **Self-hosted single region**: the server image and the Compose file, on their machines. If no one there runs servers (question 5), we help run it during the pilot | Yes: the server image and `infra/compose.yaml` ([Run Agent OS on one machine](../operations/single-machine.md)) |
| 4 | Data may leave their network, and they have no one to run servers (questions 4 and 5) | **Hosted service** | Not decided (owner decision 7). Until it exists, offer a self-hosted single-region pilot that we help run |
| 5 | Data may leave their network, and they do run servers | **Self-hosted single region**, which they run | Yes |
| 6 | None of the above is clear | Ask the unclear question again. If it stays unclear, offer the **local trial** | Yes |

Two answers change the offer whatever the rule says:

- **No model they may use is supported** (question 2): say so, and record it as a feature request. Offer only a local trial with a supported provider, for evaluation.
- **Scale beyond one machine** (question 6): a single-region pilot still runs on one machine. Record the scale for sizing after the pilot; Helm and multi-machine set-ups come later (ADR-0054 phase 3).

## Three example customers

These are made-up companies, used to check that each set of answers lands on one offer.

**1. A two-person consultancy that writes market briefs.**
Use case: research briefs for clients. Models: an OpenAI-compatible provider with their own key. Approval: a person reads every brief before it is sent. Data: no residency rule. Operations: nobody runs servers; they use laptops. Scale: about ten briefs a week. Timing: "we'd like to try it this month."
Rule 1 matches, because they want to try it first with no decision yet: **local trial**. Market Brief is the sample to start from.

**2. A regional bank's supplier-risk team.**
Use case: review supplier documents and flag risks. Models: only models served in their own cloud tenant. Approval: every risk rating is approved by an analyst, spending is capped per review, and everything is audited. Data: must not leave the bank's network. Operations: a platform team runs Docker and Kubernetes. Scale: a few hundred reviews a month. Timing: a decision by the head of risk next quarter.
Rule 1 doesn't match: they have a decision maker and a date. Rule 2 doesn't match: management may not be hosted outside the bank. Rule 3 matches, because data must stay inside: **self-hosted single region**, run by their platform team. The pilot runs on the server image with their tenant's models, a quality contract for the risk ratings and a per-review budget.

**3. A hospital group's patient-letter drafting.**
Use case: draft routine letters for staff to review. Models: an approved provider, through their own keys. Approval: staff approve every letter. Data: patient data must stay in the country; the IT team says management may be hosted elsewhere if no patient data leaves. Operations: a small IT team that runs virtual machines. Scale: a few thousand letters a month. Timing: a pilot in six months, decided by the digital board.
Rule 1 doesn't match: there is a date and a deciding board. Rule 2 matches, because patient data must stay in the country but management may be hosted: **split planes**. That isn't offered yet, so the offer is a self-hosted single-region pilot now, with split planes named as the later step.
