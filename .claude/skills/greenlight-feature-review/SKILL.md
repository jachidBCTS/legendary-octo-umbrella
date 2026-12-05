---
name: greenlight-feature-review
description: Reviews a Greenlight (SchoolFlow) feature or the whole app from the users' side — real school situations, each role's experience, what happens when things go wrong, the school year, admin workload — with security and data privacy kept in mind throughout — and reports gaps, ideas and questions in plain language. Use when the owner asks for a feature review, "what am I missing", "what am I not thinking of", or a second opinion on how a feature works for staff. Not a full security audit (Anti-Gravity does that, see docs/REVIEW.md) and not a code bug hunt.
---

# Greenlight feature review

The owner is a school IT admin, not a developer, and reads the report on a phone. They want someone to point out
what they are **not thinking of**: situations the feature does not handle, steps that confuse people, work that
stays manual. This is a review only: **change no code, run no tests, push nothing.**

**Security and data privacy stay in mind the whole time**: look at who can see what, what a feature exposes, and
whether a suggestion would weaken a rule. But don't do a line-by-line security audit of the code: Anti-Gravity
does the big security review daily with `docs/REVIEW.md`. Code quality and bug hunting are `/code-review`'s job.
If you happen to notice a real bug, mention it in one line at the end and say it was not the focus.

## 1. Pick the scope

- The owner names an area ("travel requests", "approvals", "the builder", "go-live"): review that area.
- "Whole app": a broad, lighter pass. Take a few points from each main area instead of going deep on any of them.
- Nothing named: ask once, giving 3–4 likely areas as choices.

## 2. Learn what already exists (keep reading small)

Suggesting something Greenlight already does wastes the owner's time. Before you write anything:

- Read **only** the sections of `docs/NOTES.md` you need, found with grep (e.g. `grep -n -i "away\|delegat" docs/NOTES.md`).
  Always check "Open items" (parked ideas, waiting on the owner, known gaps) and the **"Feature reviews"** log
  (what earlier reviews raised and what the owner decided). Don't raise a declined item again unless something
  has changed, and then say what changed.
- Skim `docs/QUEUE.md` (open items, and the Done list for the topic).
- Look at the pages for the area under `src/SchoolFlow.Web/Pages/` (main ones: `Start`, `Requests/*` (Detail,
  Revise, Memo, Print), `Approvals`, `Notifications`, `Away`, `Reports`, `Builder/*`, `Chains`, `Admin/*` (Calendar,
  Teams, Departments, Locations, Rates, Letterheads, GoLive, SystemCheck, ViewAs, Settings)). Read the page markup
  to see what a person actually sees; open the code behind it only to confirm a behaviour.
- For a workflow, also look at its template under `deploy/` or `.claude/skills/greenlight-form-designer/examples/`.
- Optional, only if the owner asks to "see it": run the app (see CLAUDE.md) and look at it as each role.

## 3. Think it through

Go through these lenses and keep what is **specific and likely** in this school. Leave out generic advice.

- **Real school situations:** an approver is out sick, on leave, or the request is waiting on them over a break;
  someone leaves or changes role while requests are open; staff who work at two schools or in two departments;
  substitutes and new hires (are they in the staff list yet?); several people sending the same request (a whole team going to one conference).
- **Each role in turn:** the person submitting, each approver, whoever does the task, the help desk tech, the admin,
  the owner. For each: how do they find out it's their turn, what do they see, where could they get stuck or give
  up, and what do they do on a phone between classes?
- **When things go wrong:** submitted by mistake or to the wrong place, a change needed after approval, cancelled
  trip, nobody acts on it, rejected and resubmitted, a Freshservice ticket closed or reopened outside Greenlight,
  a person with no email or manager on file.
- **The school year:** first week rush, end of year and summer (who approves in July?), the board meeting cycle,
  budget deadlines and fiscal year rollover, rate changes (per diem rates are set yearly), testing windows, snow days.
- **Admin workload:** what the owner or admins have to keep up by hand (teams, rates, departments, locations,
  starting lists); what happens when that goes out of date; the jobs at go-live and after it.
- **Finding and reporting:** can people find an old request, show a principal "everything this year", answer an
  auditor or a board question? Exports and print.
- **Security and privacy, from the users' side:** who can see this request, its attachments and its messages,
  and should they? Student information (only the ID is stored, access per person; see NOTES "Student information"
  and "Who sees which students"). What goes out in emails, PDFs, exports, the network folder and Freshservice
  tickets, and who receives them. What happens to someone's access when they change role or leave. Mistakes like
  sending to the wrong person or attaching the wrong file. Test data and real data at go-live. Records kept for
  seven years.
- **What similar tools usually have** that Greenlight doesn't, only where it would help here.

**Every suggestion must keep the security and privacy rules** (CLAUDE.md "Rules that matter", `docs/REVIEW.md`):
if an idea would show more data, add a recipient or loosen access, say so in the item and suggest the safe version.
Stay within the owner's decisions: **no AI in workflows**, everything stays in house, forms are admin-only (flows
can be changed by staff), and their UI taste (fold-outs, tight spacing, ⓘ tips, suggestions under the box).
Never include real people's names or emails; use roles ("the principal", "a teacher").

## 4. Report

Plain language, no code words (say "the request page", not `Detail.cshtml`). Number the items straight through
the three groups so the owner can reply "queue 2, 5 and 7":

```
**Feature review: <area>** (<what was looked at, one line>)

**Gaps** (likely to cause a problem; tag privacy or security ones 🔒)
1. <Situation> → <what happens today> → <suggestion>.

**Ideas** (nice to have)
4. ...

**Questions for you** (decisions only you can make)
7. ...
```

- At most ~12 items in total, the most useful first. One or two lines each. No item that only matters in theory.
- Mark guesses: "not checked in the app" when you went by the code or notes only.
- End with one line: "Reply with the numbers to add to the queue."

## 5. After the owner answers

- Items they pick: add to `docs/QUEUE.md` as numbered queue items (the CLAUDE.md queue rules apply: reply
  "Added as #N" plus the open list, don't start them).
- Record the review in the **"Feature reviews"** log in `docs/NOTES.md`: date, area, one line per item with what
  was decided (queued as #N / declined / later). Keep it short; this is what stops the next review repeating itself.
- Notes-only change: push to the work branch, no PR.
