---
name: coordinator-planning
description: Coordinator only. Triage, milestone proposals, design decisions, and milestone kickoff for Agent Review. Load before triaging issues, proposing a milestone, or starting one.
---

# Triage and milestone planning

## Triage

- Read the backlog with `gh issue list` and `gh issue view`. The issues are the plan; there is no checklist file.
- Check new and changed issues follow the templates, and propose labels: an `area:` label, a type (`enhancement`, `bug`, `code health`), and a state (`accepted`, `needs design`, `blocked`). Use the repository's existing label spelling.
- A Done-when item states an outcome. If one prescribes a mechanism, such as when a check must run, propose rewording it.
- Order the `Next` milestone and propose moving issues between milestones. Group work into coherent, shippable milestones and bring the proposed scope to the maintainer as a group.

## Milestone proposal

- Include theme-fitting `needs design` issues alongside `accepted` issues. Identify each design decision, give concrete options and a recommendation, and explain what work depends on it.
- Surface relevant `blocked` issues separately for awareness. Summarize the known blocker and flag any proposed work that depends on the issue. Listing it does not add it to the milestone scope or authorize dispatch.
- Name the integration branch `automation/<milestone-slug>-milestone`, using a lowercase, hyphen-separated slug based on the milestone name (for example, Foundation uses `automation/foundation-milestone`).
- Get the maintainer's approval of the milestone scope and any GitHub milestone or label edits before applying them.

## Kickoff

- Record the exact branch for the milestone and create and publish it from the verified current `main` tip. Use the recorded branch throughout the milestone. If it already exists, resume only after verifying its ownership, tip, and open PRs. If ownership or the tip is unclear, or the branch belongs to another or already finished milestone, stop and surface the conflict. Never overwrite, force-update, or delete a branch to start a milestone.
- Create the milestone ledger described in the coordinator instructions, recording the branch, the trusted `main` SHA, the approved scope, and any design decisions already made. If the most recent merged rule-removal PR on `main` hasn't been reported on, record it as the rule removal under test.
- Keep included design issues in the milestone as awaiting a decision. Surface the pending choices in the coordinator conversation even if `ask_user` is unavailable or declined in autopilot; that is not a decision, permission to implement, or a reason to drop or defer the issue. Leave the decision pending for the maintainer's return and keep working on independent `accepted` issues. A design session may prepare options; start it in interactive mode and keep it read-only. Implementation and dependent work wait for the direct decision and the issue to be `accepted`.
- Record each maintainer design decision in the ledger's decisions list as soon as it is made.
