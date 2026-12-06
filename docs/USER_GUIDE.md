# User guide

PRUDENCE reads the applications your organization works in. It builds a connected picture of the work, notices what needs attention, explains why, estimates what happens next and recommends what to do. **It changes nothing in your applications until a person approves a plan.**

The quickest way to learn it is the [Shopping App demo](DEMO.md). Choose **Explore the Shopping App demo** in the organization switcher.

## Roles

| Role | Can |
|---|---|
| **Viewer** | Read everything synchronized in the organization |
| **Analyst** | Viewer, plus see integrations, run investigations and simulations |
| **Manager** | Analyst, plus invite members, manage teams, **approve decisions, execute plans**, curate the knowledge graph, manage events and retrain models |
| **Admin** | Manager, plus manage the organization, members and integrations, configure agents, and read the audit log |
| **Owner** | Same as Admin. The creator of the organization. Owners can grant any role |

Each page shows only what your role allows. A control you cannot use explains why instead of failing.

## Getting started

1. **Create organization** on the home page, or accept an invitation link.
2. Complete the four setup steps (profile, focus areas, colleagues, applications).
3. Invite colleagues from **Administration → Invitations**. Email is not sent yet, so copy the one-time link to them.

## Connecting applications

**Marketplace** lists every connector with its permissions, setup steps and limitations.

| Application | How you connect |
|---|---|
| GitHub, Jira Cloud, Slack, Notion | A token you create in that product. Each connector page lists the minimal permissions |
| Google Drive, Google Calendar | Sign in with Google. Your administrator must first configure a Google OAuth app on the server; until then the connector shows **Needs server setup** |
| MCP server | Its URL and an optional token |
| Anything with a REST or GraphQL API | A custom connector (**Marketplace → Developer**, Admin role) |

After installing: **Test connection** → **Discover resources** → select the projects, repositories or channels to read → **Sync now**. Syncs then run on a schedule, which you can change on the integration's *Sync* tab. **Data Explorer** shows every stored record exactly as the application returned it, with its sync history.

## Understanding the work

- **Organization Map:** people, teams, projects, work items, pull requests, documents and meetings, and the relationships between them (*blocks*, *mentions*, *implements*…). Every relationship shows the record it came from and when it was true. Curators (Manager and above) can merge or split people, reject wrong links and mark facts as outdated. Every correction is audited.
- **Memory:** search across everything that was read. Each result cites its source record.

## Noticing and explaining

- **Intelligence:** events that PRUDENCE detects, such as blocked or overdue work, items without an owner, reopened work, review bottlenecks, unusual intake and failing syncs. Each event has a score, the factors behind the score and its evidence. Acknowledge, resolve or dismiss events, tune rule thresholds and subscribe to notifications.
- **Investigations:** ask a question, or start an investigation from an event. Agents gather evidence with read-only tools, and each finding cites its evidence. If a local model runs, it adds an interpretation that is labelled as such and whose confidence is capped. Investigations are about work, never about evaluating a person.
- **Agents:** the agents, their tools and permissions, model status and run history.

## Anticipating

- **Predictions:** completion-time and deadline-risk estimates, plus work-intake forecasts. Each model shows its validation error against a simple baseline. Without enough history (about 30 finished items), PRUDENCE says so and falls back to measured history.
- **Simulations:** compare "what if" scenarios, such as adding capacity, cutting scope, removing a blocker or adding a delay. A simulation estimates only; it changes nothing. You can download a comparison report.

## Deciding and acting

1. **Decisions:** recommendations with the problem, its likely cause, the evidence, alternatives, consequences and an expected outcome. **Accept**, **modify**, **reject** (with a reason), **defer** or **investigate** each one.
2. An accepted recommendation becomes an **action plan** in the **Action Center**, with tasks, owners, dependencies and suggested deadlines that respect working hours and Google Calendar free/busy.
3. **Submit** the plan, and a Manager **approves** it. Any change to the plan withdraws the approval.
4. **Execute** the plan to create the Jira or GitHub issues and book the calendar time. Every provider call is logged, and retries never create duplicates.
5. **Monitoring:** PRUDENCE reads task status back from Jira and GitHub. Overdue, reopened or stalled tasks mark the plan *off track* and lead to a recovery recommendation, which again needs approval.

**Calendar** shows the bookings that plans made, along with any conflicts.

## Measuring

**Analytics** has 18 organization-level KPIs, each with its definition, sources, data age and whether it is measured or estimated. Click a week to see the records behind it. Save views as dashboards, and export CSV files or an executive summary. No KPI describes an individual person.

## Governing

**Administration:** members and roles, teams, invitations, the audit log (every consequential action, with who, when and from where) and, on the **Platform** tab, worker health, queues, failures and operational alerts.

## What PRUDENCE will not do

- Act without an approved plan, or let an AI model bypass permissions.
- Score or monitor individual employees.
- Invent numbers. When data is missing, a page says so and shows nothing in its place.
- Contact an application from a demo organization.
