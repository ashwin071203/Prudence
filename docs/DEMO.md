# End-to-end demo: the Shopping App

This walkthrough shows every PRUDENCE module on one story. It takes about 15 minutes, and most of that time is spent reading. **Everything in the demo is fictional**: the company, the people, the records and the links. Links end in `.demo.invalid` (a domain reserved for examples) and lead nowhere.

## The story

**Brightcart** is a fictional software company. It has four teams: Payments, Checkout, Mobile and Platform. They are about to release **Checkout v2** of their Shopping App.

- **SHOP-205** (*Payrail sandbox credentials*) is overdue. The payment provider has not sent the sandbox credentials yet.
- **SHOP-210** (*Payrail payment integration*) is **Blocked** by SHOP-205.
- **SHOP-214** (*Saved cards*) depends on SHOP-210, and it is due before the release review.
- **SHOP-218** (*Payment rollout plan*) is High priority and has no owner.
- **SHOP-221** (*Rounding bug*) was reopened.
- On GitHub, the payments pull request has been waiting for review for weeks.
- In Slack, `#payments` discusses the missing credentials, and in Google Drive, the *Payments integration — requirements* document describes the dependency. The team calendar holds stand-ups, a vendor sync and the release review.

The scenario holds about 460 records: 248 Jira issues (190 of them finished history, so the models have something to learn from), about 85 GitHub pull requests and issues, 18 Slack messages, 8 Drive files and the calendar events.

## How the demo stays honest

- The demo is a **separate organization**, *Brightcart — Shopping App (demo)*. Your real organization never receives demo data.
- A banner on every page and a **Demo** badge on each of its integrations mark it as a demo.
- Demo integrations **never contact a real application**. They cannot sync, discover, reconnect or change settings.
- The data goes through the **same pipeline** as real data: normalization, the knowledge graph, event rules, investigations (using the real local model if Ollama runs), model training in the ML service, recommendations and approvals. Nothing downstream is scripted. That is why the numbers you see are whatever the models produce. For example, the deadline risk for SHOP-214 came out low (about 8 %) on the test machine; see *Known limitations*.
- When an approved plan runs, the **real Jira and Google Calendar connector code** sends its requests to an in-process **demo sandbox** instead of the internet. The tasks and events it creates (SHOP-301 onwards) are stored inside PRUDENCE and listed on the demo page.

## Walkthrough

### 0. Open the demo

Sign in to any organization. Then use **Overview → Explore the demo**, or the organization switcher → **Explore the Shopping App demo**, and press **Open the demo**. PRUDENCE creates the demo organization, makes you its Owner and switches you into it. If you already own a demo organization, it reopens that one.

The **Shopping App demo** page then prepares itself, and its steps update by themselves:

| Phase | Typical time on a 16 GB laptop without a GPU |
|---|---|
| Records loaded | about 10 s |
| Correlation (knowledge graph) | about 30 s |
| Event detection and the first investigations queued | a few seconds |
| Model training and estimates | about 3 min |
| Recommendations | a few seconds |

### 1. Demo data loaded → *Integrations*

There are five integrations, each marked *(demo)*. Open **Jira — Brightcart (demo)**. The callout explains what a demo integration can and cannot do. Its sync history shows the "demo" load.

### 2. PRUDENCE correlates the work → *Organization Map*

Open **SHOP-214**. Its profile connects the blocking chain (205 → 210 → 214), the pull request that mentions it, the Slack threads, the requirements document and the meetings. Every link shows which record it came from.

### 3. The blocked payment integration is detected → *Intelligence*

Six events appear: blocked work (twice), a deadline risk, an item without an owner (SHOP-218), reopened work (SHOP-221) and a stale pull request. Each has a score, the factors behind the score and the records it is based on.

### 4. Agents investigate → *Investigations*

High-severity events start investigations automatically. Each investigation lists the agents' steps, the evidence they used, and findings that cite that evidence. With Ollama running, an interpretation by the local model is added. Without Ollama, the investigation says so and reports only the measured findings. On a CPU, each investigation takes one to several minutes.

### 5. Delivery risk is estimated → *Predictions*

Models are trained on the 190 finished issues. Each model shows its validation error next to a simple baseline, and the page shows SHOP-214's deadline risk with its basis.

### 6. Recovery scenarios are compared → *Simulations* (you do this step)

Create a simulation for the Shopping App project. Then add scenarios, for example *unblock SHOP-210 in 3 days*, *add a payments engineer* and *move saved cards to the next release*, and compare their finish dates and on-time probabilities. Simulations only estimate; they change nothing.

### 7. A manager approves a recommendation → *Decisions*

Open the recommendation *Unblock SHOP-210…*. It shows the problem, the likely cause, the evidence, the alternatives and the expected outcome. **Accept** it, then create its **action plan**: owners, dependencies and deadlines that respect working hours and calendar free/busy. **Submit** the plan and **approve** it. Because you are both the author and the approver, PRUDENCE flags it as self-approved.

### 8. Jira tasks and calendar events are created → *Action Center*

**Execute** the approved plan. The Jira connector creates the tasks in the demo sandbox (SHOP-301, …), and the Google Calendar connector books the working session. Every provider call is logged on the plan. The demo page lists the sandbox items.

### 9. Progress is monitored

On the demo page, use **Simulate a change in the demo Jira** to play the team. For example, move SHOP-301 to *Done*, or move SHOP-205 to *Done* to clear the blocker. The change is stored as a demo sync and processed like any other sync: tasks are verified done, the plan completes, events clear, and the recommendation's expected outcome is checked. If you leave a task past its due date instead, monitoring marks the plan *off track* and proposes a recovery recommendation, which again needs approval.

Finally, open **Analytics**. Its KPIs are computed from the demo's history and are labelled as organization aggregates.

## Resetting

Each user owns at most one demo organization, and opening the demo again returns to it. Deleting organizations is not implemented yet, so a demo organization cannot be removed from the app. Switch back to your real organization with the organization switcher. To start over on a local install, drop the database volume (`docker compose down -v`), which deletes **all** data.

## Known limitations

- The `blocked_at_start` prediction feature uses the time PRUDENCE first saw a blocking link. Because the whole history is loaded at once, past items never look blocked, so the model under-weights blocking and SHOP-214's risk comes out low. This is an honest model output. It was not tuned for the demo.
- The simulation step is not seeded: you create the simulation yourself.
- Investigation quality depends on the local model. A 3B model on a CPU is slow, and its interpretation is sometimes shallow. The measured findings do not depend on the model.
- Slack and GitHub are read-only in the demo, as they are outside it: plans write only to Jira, GitHub issues and Google Calendar. The sandbox emulates the Jira, GitHub issue and Calendar write endpoints.
