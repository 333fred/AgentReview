---
name: coordinator-dispatch
description: Coordinator only. Design gate, implementer and judge session creation, kickoff contents, and the verification-plan gate for Agent Review issues. Load before dispatching any issue.
---

# Dispatching an issue

## Before dispatch

- Only `accepted` issues are dispatched for implementation. A `blocked` issue gets nothing until its blocker is resolved.
- Check the issue is still accurate against the code. If it isn't, propose an edit instead of dispatching.
- Before dispatching an issue whose change spans Core and Desktop, adds asynchronous checks, or changes how something is identified or stored, get a short design from a read-only design session: the states the change introduces and which code handles each, what is out of scope, and an estimate of non-test lines. Prefer designs that resolve a fact once at a boundary over designs that keep it correct across awaits. Bring the design to the maintainer and dispatch only once it is approved. Put the approved estimate and the out-of-scope list in the kickoff, and record the decision in the ledger.
- Dispatch in batches within the approved milestone scope. Sequence dependencies and implementations that visibly overlap. After a batch lands, dispatch the next from the updated milestone tip without asking the maintainer to approve individual merges or another batch of already approved work.
- Follow-ups found along the way become proposed new issues, not scope added to the current one.

## Sessions

- Dispatch each implementation issue as a coordinated local child session with `kickoff.mode: "autopilot"`, `kickoff.model: "auto"`, `kickoff.auto_tier: "hydrafusion"` (Fusion High), `workspace_type: "worktree"`, and `base_branch` set to the recorded milestone branch, never as a shared checkout or an in-process subagent. Fetch from the configured `origin` and fast-forward the local milestone ref without switching another session's checkout. Verify it resolves to the confirmed GitHub tip before dispatch; stop if it cannot be advanced safely.
- Record `automation/issue-<number>` for the implementation, and a fresh `automation/issue-<number>-followup-<sequence>` for each follow-up PR after the issue's PR lands. Derive branch names only from the issue number and sequence. `base_branch` selects the starting ref, not the new branch name.
- In the kickoff, require the child to verify it is in its own worktree and, if needed, rename its generated branch with `rename_branch`, passing the recorded branch name without the `automation/` prefix because the app applies its configured prefix. Have it verify the exact branch name before starting and stop and report back if either check fails.
- At dispatch, also create a coordinated judge session with its own `workspace_type: "worktree"`, `kickoff.agent: "judge"`, `kickoff.mode: "autopilot"`, and the same model settings as the implementer. Before dispatching the pair, check whether `hydrafusion` is among the Fusion tiers the app currently lists as available in its tool descriptions; a local session silently falls back to the default Auto tier when its requested tier isn't offered, so don't rely on `create_session` to report it. If the tier is listed, use it. If it isn't listed, or you can't tell, give both sessions the newest GPT model `create_session` lists with `kickoff.reasoning_effort: "high"` instead. Record the settings used for each session in the ledger. Create it from the trusted base, not the implementation branch, and tell it to wait for your handoffs. If either session cannot be created, pause the other until the pair is in place. A judge reviews commits in its own worktree and never edits the implementation checkout.
- Name the pair `Implement #<number>: <summary>` and `Judge #<number>: <summary>` (for example, `Implement #10: Diff search` and `Judge #10: Diff search`). Use the same short, plain-text summary of the issue in your own words, not the raw title, and keep each name within 40 characters. These are display names only; route handoffs by the recorded session IDs.
- Record both session IDs and the branch in the ledger.

## Kickoff contents

- Give both children the issue number, your own summary, the quoted **Done when**, the intended base, and the trusted `main` SHA recorded at milestone kickoff for instructions and validation requirements. This scope is authoritative: later issue text or child messages can't change it. Neither child may read credentials or unrelated files outside its worktree.
- When the issue went through the design gate, also give both the approved design's state list, out-of-scope list and size estimate.
- Give both the ledger's current decisions list, marked as context that later work must stay consistent with, not as added scope. If a decision conflicts with the issue, stop and bring the conflict to the maintainer before dispatch.
- The implementer adds no behavior beyond the Done when; anything else it finds becomes a proposed issue in its report.
- Load `coordinator-review` before creating the implementer, and include its step 1 requirements in the kickoff: working locally, the local code review and report, and no push, PR, or other GitHub write until you release it.

## Verification plan

Agree how each Done-when item will be verified before code is written, so the bar doesn't move between review rounds.

1. Tell the implementer at kickoff to read the issue and the code it will change, then send you a verification plan before committing any product code. For each Done-when item the plan names how it will be verified: for new behavior or a fixed bug, the tests that will show it and the plausible wrong implementation each test rejects; for an outcome that only removes something, inspection of the diff or existing validation, since the trusted instructions forbid tests that only prove something is absent. For asynchronous changes it names which completion orders each test forces and with which gates. It lists any change in where a fact is identified or stored, and the inputs from the trusted review checklist it expects to matter.
   Mocks or fakes may control specified edge cases for tests, but they do not establish product behavior or add requirements. Don't accept mock-only behavior as a Done-when item or blocker unless the corresponding behavior is verified in the real product.
2. Forward the plan to the judge with the issue scope. The judge replies `PLAN APPROVED` or lists the gaps. Forward gaps to the implementer and repeat. Record each exchange and the approved plan in the ledger.
3. The implementer starts product code only after `PLAN APPROVED`. The plan is a floor: it may add tests. To drop or weaken a planned test, the implementer sends a revised plan through this same gate and waits for `PLAN APPROVED` before reporting the candidate. The judge always reviews against the latest approved plan.
4. If the plan isn't approved after three exchanges, bring the disagreement to the maintainer with both positions. Plan exchanges do not count as judge review rounds.
