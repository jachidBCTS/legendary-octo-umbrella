# SchoolFlow / Greenlight — detailed developer notes

The full design notes moved out of CLAUDE.md (Nov 22, 2026) to keep every session light. Read the section you need with a search (grep) rather than the whole file.

## How the pieces fit

- **Definition JSON** (`WorkflowDefinition`): `trigger`, `form.fields[]`, `flow.nodes[]/edges[]`.
  Stored as `Workflow.DraftJson` (being edited) and `PublishedJson` (what runs). Each run keeps the
  definition it started with, so edits never change a request in flight. **Since Nov 19, 2026 that
  snapshot is shared**: `RunDefinitions` (one row per distinct definition, unique SHA-256 `Hash`) and
  `WorkflowRun.DefinitionId`. `WorkflowRun.DefinitionJson` is **not a column**: `DefinitionStore`
  (singleton, in-memory, definitions are immutable) fills it after loading — call
  `DefinitionStore.FillAsync(db, run(s))` wherever a run is read and its definition used (reading it
  unfilled throws, on purpose). New runs get `DefinitionId` in `RunService.StartAsync` (`IdForAsync`).
  `DefinitionStore.MoveLegacy` runs on every start and moves runs that still have their own copy (old
  column "DefinitionJson", now `LegacyDefinitionJson`, emptied) — a one-time cost after the upgrade
  (6,000 runs ≈ 5 s). Retention deletes definitions no run uses (after a day's grace) and `Forget`s them.
  Migration `ShareRunDefinitions` (also indexes `Runs.CreatedAt`, `ApprovalTasks.DecidedBy`).
- **Formulas are evaluated on the server only.** The browser posts current answers to
  `/api/forms/evaluate` and renders what comes back; submit re-runs the same `FormEvaluator`.
  Do not add a JavaScript copy of the formula engine — one source of truth was a deliberate choice.
- **Rule maker** (queue #13, Nov 24, 2026; owner wanted the logic area less technical): `wwwroot/js/builder-rules.js`.
  Every logic box (show when, required when, validation rules, Decision, Continue when, Only start when) is
  "When [all/any] of: [field] [test] [value]"; Calculated fields get "Result: Add up / Same as / Subtract /
  Multiply / Divide / Days between / School days between" (+ round to cents). It only WRITES formula text in
  fixed shapes and READS those shapes back (no evaluation in JS); anything else shows under the folded
  "Advanced: edit as a formula" box, which is the real formula field (smoke test uses it). Opening a
  field never rewrites its formula; only an edit in the simple editor does. Fields offered come from
  `ruleSubjects()` in builder.js (kind per field type; lookups/people only "filled in / empty").
- **`WorkflowEngine`** is persistence-free: it advances a `RunState` until it finishes, fails, or
  waits (approval / ticket event). `RunService` (Web) loads, saves, creates approval tasks and
  notifications. All run state changes go through `RunService`.
- **Concurrency**: `WorkflowRun.Version` is an optimistic concurrency token. Two people deciding
  at once → the second gets a "someone else acted" message. Keep `run.Version++` on every save.
- **Approval chain state** lives in the run context under the reserved name `chain`
  (`{ node, index, steps[] }`). "All must approve" is handled in `RunService.DecideAsync`
  (collects `ApprovalTask.ApprovedBy`), not in the engine.
- **Notifications** are rows in `Notifications`; `EmailOutboxWorker` sends pending ones through
  `IEmailSender` (Graph) with retries. Notifications are added to the same `SaveChanges` as the
  change that caused them.
- **Drafts** ("save and finish later"): `FormDraft` rows hold the raw, unvalidated answers per
  owner. Opening one feeds them to the form as `initialValues`, so they are re-normalised by
  `FormEvaluator` like any other input; submit deletes the draft. Autosave only starts after the
  person has pressed *Save for later* once (never create a draft they did not ask for).
- **Attachments**: the `Attachments` table describes each upload; the bytes are a file in
  `App_Data/uploads` (owner chose a folder on the web server over the database) named by a random
  `StoredName`. A file is "pending" (`RunId` null, usable only by its uploader on that workflow) until
  submit claims it for the run *before the first step executes*. `FormEvaluator` only accepts IDs in
  the caller's pending set and takes name/size from the server. The run context gets a reserved
  `attachments` list; a Create ticket step with `attachFiles=true` sends them with a second call
  (`AttachFilesAsync`), and a failure there is a timeline **warning**, never a failed run — keep it
  that way while that Freshservice call is unverified. Downloads go through `FilesController`
  (`/files/{publicId}`), always as attachments.
- **Send back / resubmit**: `ApprovalAction.Return` sets the run to `RunStatus.ChangesRequested`
  (task status `Returned`). `RunService.ResubmitAsync` re-validates through `FormEvaluator`, replaces
  the answers in the run context and calls `WorkflowEngine.ReenterApprovalAsync`, which re-enters the
  *same* node (a chain keeps its `index`, so earlier approvals stand). `WithdrawAsync` (requester
  only, while waiting) and `CommentAsync` (`RunComments`, the discussion thread) also live there.
- **Change tracking and approval restarts (Nov 17, 2026)**: `RunService.Changes` diffs answers on
  resubmit (and when a task that was *Done* before is completed again) and stores how changed answers
  read before in the reserved context name `_previous` (key → display text; student data never
  stored); the timeline says "(adjusted: …)", the Detail page shows an `.edit-badge`, and Revise/task
  pages get `previousDisplay` so `form-runtime.js` shows "Was: …". `ResubmitGuard` (Core) decides
  whether earlier approvals still count: a **currency** field (or calculated currency) went up, or a
  name read by a condition or an *earlier* approval step's settings changed (the step being returned
  to is excluded — it re-works its approvers itself). An approver can also tick "ask every approver
  again" (`_restart`). Then `ReenterApprovalAsync(..., restartApprovals: true)` clears
  `approvals/approval/chain` and runs again from Start (or from the first approval node if a ticket
  exists, so no second ticket). Approval records now carry `node`.
- **Task send-back / passing on**: `RunService.ReturnTaskAsync` goes back to the latest *Done* task
  step (engine `ReturnToTaskAsync`; steps between run again; the note is prepended to the task's
  instructions, and the task is prefilled from the context) or, if none, to the requester
  (`ChangesRequested`; resubmit re-asks the task). Completing a task rebuilds the `attachments`
  list from the form and every task (`AllFiles`, as resubmit does); when the task was *Done* before,
  files no longer referenced are deleted (rows, then files after the save). A task's usable files
  include every file already on the request, whoever uploaded it, so a stand-in or admin redoing it
  keeps the original receipts. `ForwardAsync`: an assignee hands over their own place, a stand-in
  the place of the person they cover (others on an "all must approve" step stay); an
  owner/admin/escalation replaces everyone; never the requester; `Auth:AllowedDomains`
  applies; chain record and stand-ins updated; audit `approval.forwarded`/`task.forwarded`.
- **People suggestions**: `/api/people?q=` (`PeopleController`, 2+ characters, 20 results, allowed
  domains only). Any `<input data-people>` gets a list **under the box** from `common.js` (one shared
  `ul.people-pop` combobox listbox, Up/Down/Enter/Escape; not a `<datalist>`, which browsers draw beside
  the box — owner, Nov 19, 2026). `data-people="multi"` completes the last of several addresses;
  `data-people-add="<textarea id>"` appends to a list.
- **Owner's UI preferences (Nov 19, 2026):** fold-out (accordion) sections wherever it makes sense, tight
  spacing, and instructions behind an ⓘ next to their heading or label rather than as paragraphs.
  **Tips**: `SF.tip(content)` / `SF.tipify(root)` in `common.js`; Razor pages mark instruction paragraphs
  with `data-tip` (`data-tip="page"` = beside the page title), scripts' `.b-help`/`.sf-help` are converted
  automatically (a MutationObserver catches screens drawn later; `.no-tip` keeps a live hint as text).
  Status messages, errors and empty states stay visible — only instructions become tips. Home: form groups
  are `details[data-fold]` (folds remembered per device), recent requests in the right column (`.home-grid`).
  Departments are folded cards like Teams.
- **Starting lists**: Admin → Departments "Add departments from the staff list" (`IStaffDirectory.DepartmentsAsync`,
  DISTINCT Department; added **switched off** until an admin sets the final approver — owner's choice).
- **Locations come from the ticket form (owner, Nov 20, 2026):** the owner's Freshservice *Locations table* is
  out of date and must not be used; the list that routing uses is the choices of the ticket form's **Location**
  custom dropdown (~85 names). `LocationSync.RunAsync` reads `TicketFieldsAsync`, picks the field by label/name
  (`Freshservice:LocationField`, default "Location"; a custom field with choices before a default one), adds new
  choices (`Location.TicketChoice`, migration `LocationTicketChoice`; name not editable here), switches off
  **everything** not in the list (hand-added, old-table rows, duplicates such as staff-side "Delta Program-RIH"),
  never deletes, and leaves a listed location an admin switched off alone. The "Add the district's locations"
  button was removed (it re-added staff-side names); `StartingLocations` is kept but unused by pages. Districts
  are set by hand per row (no reliable name match to the staff list).
- **Testing mode (owner, Nov 20, 2026):** the site is not live yet; only the owner tests it, and test data may be
  cleared. At go-live the owner will say so, and existing requests etc. are to be scrapped (help them then).
- **Read-only fields, districts, staff field (Nov 19, 2026):** `FieldDef.ReadOnly` (any answer-holding type
  except calculated/perdiem; `IsReadOnly`, `[JsonIgnore]`): `FormEvaluator` **never uses the browser's value** —
  it takes `locked` (answers already on the request: resubmit, revise evaluate, task re-do, student restore) or
  else the field's `Default`; the checker warns if there is no default; never copied (`FormCopy`). Browser:
  `lockField` (readOnly/disabled, "Filled in for you"), and the server's value is applied on every evaluation.
  `Location.District` (migration `AddLocationDistrict`; Admin → Locations column — the list is edited in one go and saved
  with one button, owner Nov 20, 2026: `form[data-batch]` in `common.js` marks changed rows, counts them in a sticky
  `.save-bar`, warns before leaving; `OnPostSaveAsync` is all-or-nothing and only checks *new* names for clashes). Location and staff fields
  may set `District` (fixed code) or `DistrictField` (another field: a district question — full names map to codes
  via `Students:Match:Districts`, `SchoolCalendar.DistrictAliases` — or a location/staff answer). Checked on the
  server (`PlaceDistricts`, `FormEvaluator.WantedDistrict`); `/api/locations` returns `district` + `districts`
  aliases so `form-runtime.js` narrows the list. `FieldTypes.Staff`: browser sends an email; `StaffLookup.ForAsync`
  (singleton, 2-min cache, also looks up the submitter so `default: submitter.email` works) gives `StaffDirectory`;
  stored `{ email, name, title, location, department, district }` (several places joined with ", "); search
  `/api/staff?q=&district=`. Allowed in tasks too. In text a staff answer reads as the name; in settings that name
  people (approvers, assignees, notify to, escalate to, due notify, ticket requester/CC, requester lookup) the engine
  uses `Template.RenderAddresses` (`Values.ToAddressText`), so `{{requester}}` gives the email. Resubmit compares staff
  answers by email; never copied from someone else's request; the builder preview checks the staff list too.
- **Categories (Nov 19, 2026):** `Categories` table (`WorkflowCategory`, Admin → Categories: add, rename — renames
  every workflow's `Category` —, order, remove → "Other"). `Workflow.Category` stays a name. Filled once from
  existing workflows on start (`Categories.EnsureFromWorkflows`). Builder Settings picks from the list; Home
  orders groups by it.
- **Letterhead (Nov 19, 2026; library since Dec 4, queue #72):** see "Dec 4, 2026 batch" below. Shown on Start, Revise,
  the builder preview, the Print page and memos. Not versioned, not exported.
- **Confirmations (Nov 19, 2026):** `SF.toast` is a large green/red bar at the top; `SF.toastAfterLoad` carries one
  to the next page (submit, resubmit, task done). `.flash.ok/.bad` have an icon and stand out.
- **Zip download**: `GET /files/run/{id}/zip` (`FilesController.Zip`, built in a temp file, names
  de-duplicated); shown on Detail when a request has 2+ files. Builder: `duplicateNode`, `undo()`
  with `remember()` before every structural change (30 snapshots of `state.def`).
- **Journey / "train stop" track (Nov 18, 2026)**: `Services/Journey.cs`. `Journey.Build` walks the
  flow from Start (conditions and set-variables evaluated against the context; after the current
  step a condition reading something not yet answered takes "true"; people steps follow
  "approved"/"next") and returns `JourneyStop`s: Submitted, every approval/task (an
  `approval_chain` expands into its steps from `context.chain`; not reached yet = one stop),
  help-desk steps, then Completed / Not approved / Cancelled. States come from the `ApprovalTasks`
  rows (latest per node). Read-only — it never changes a run. The current stop shows whose desk
  (`Journey.WaitingOn`: team named in the step's setting + people, stand-ins, "all must approve"
  progress). `WaitAge.Of` = school days since the step was reached: fresh 0–1, aging 2–3 or due
  within 2 days, delayed 4+/escalated/overdue. Lists (`/Requests`, Home, `/Approvals`) use
  `Journey.CurrentStopsAsync` + `_CurrentStop.cshtml`. Tile pictures: `Ui.WorkflowIcon` (whole-word
  match on name/category). Animations (track check draw-in, current-stop pulse, bell ring, clock
  tick, tile tilt) are all off under `prefers-reduced-motion` and `html.a11y`. `.table.stack` is
  `display: table` on wide screens (the general `.stack` grid class had broken column alignment).
- **GSA per diem (Nov 18, 2026)**: field type `perdiem` (`FieldDef.PerDiem` = {zip, from, to} field
  keys). Owner's choices: destination by **ZIP code**; hotel rate **capped** at the GSA limit (district
  rule: the conference hotel may exceed it — `conference_hotel` tick box, documents then required);
  first/last day meals **75%**; GSA unreachable → **standard rate, flagged** (timeline warning + "Standard
  rate used" on the answer). The web app pre-fetches (`PerDiemService.DirectoryForAsync`, cached 24 h,
  failures 2 min, 8 s timeout) so `FormEvaluator` stays network-free; `PerDiemDirectory.Quote` builds
  the stored value {zip, city, county, state, meals, first_last_day, lodging = highest monthly limit over
  the nights, fiscal_year (Oct–Sep), standard, source gsa/simulated/fallback, note}. Source:
  `GsaPerDiemClient` (`Gsa:ApiKey`, `GET v2/rates/zip/{zip}/year/{fy}`) when a key is set, else
  `SimulatedPerDiemSource` in Development, else none (fallback with "not set up"). Fallback amounts are
  rates `gsa_standard_meals`/`gsa_standard_lodging` (seeded 68/110, cannot be removed). The fiscal year always comes
  from the travel dates. **A year GSA has not published yet** (rates come out each August; owner noticed Nov 20, 2026):
  `DirectoryForAsync` tries earlier years down to the current one (not after an outage — `LookupAsync` returns
  `Failed`), stores `PerDiemArea.RatesYear` → answer `rates_year` + a "for reference" note; 404/400 from GSA = "none";
  "none" is cached 4 h. `SimulatedPerDiemSource` follows the same publishing schedule. **Business office rule (owner,
  Nov 20, 2026): such a request cannot be submitted when the rates are needed** — `FormEvaluator.CheckPerDiem`: a per
  diem field that is required (`required` / `requiredWhen`) errors when its answer has `rates_year`; the Travel template's
  `gsa` field has `requiredWhen` = meals or lodging nights claimed. An outage still uses the standard rate, flagged. Only mileage is
  district-kept now; the old `meal_*` rates are no longer seeded. **Not verified against the real GSA
  API** (the reply shape in `GsaPerDiemClient.Parse` follows GSA's documentation; this workspace cannot
  reach api.gsa.gov). An existing site keeps its old Travel workflow until the new one is imported.
- **International per diem (queue #41, Dec 1, 2026):** GSA's API is continental US only. Foreign rates (State Dept
  Office of Allowances, DSSR 925, new each month on the 1st) live in `ForeignPerDiemRate` (one row per season), replaced
  as a whole by an admin's upload on Admin → Rates (`ForeignPerDiemFile`: .xlsx/.csv/.xml, columns found by heading —
  country, post/location, season start/end, lodging, M&IE or meals+incidentals, effective date; fewer than 20 countries
  is refused; setting `foreignPerDiem.uploaded`; audited). `ForeignPerDiemStore` caches the table 1 h. A per diem field's
  optional `perDiem.place` (text field, `suggest: "foreign_place"` → `GET api/perdiem/places?q=`) wins over the ZIP when
  answered: `PerDiemDirectory.QuoteForeign` → same keys as GSA (meals = highest M&IE over the travel days, 75% first/last,
  lodging = highest season over the nights, `country`, `source: "state"`, `rates_effective`); a city not listed → the
  country's "[Other]" row; unknown place / nothing uploaded → `source: "not_found"`, an error when the field is required.
  Travel template: `dest_where` radio (In the US / Outside the US, not required so old drafts work), `dest_place`.
  Development seeds 8 made-up places (`SeedData.EnsureExampleForeignRates`). Alaska/Hawaii/territories (DTMO rates) are
  not covered: they still go by ZIP through GSA. Automatic monthly fetch: see the next item.
- **International per diem, automatic (queues #45/#46, Dec 1, 2026 batch 3):** checked from this session (it could reach
  allowances.state.gov): `per_diem_action.asp` is an HTML page; with no country it says "No data found"; a POST of
  `MenuHide=1&CountryCode=0000` ("*All Locations*" in the Country list on `per_diem.asp`; a GET with the same values does
  not work) returns every row (~450 KB, 1,083 rows = 1,034 places in 228 countries on Dec 1, 2026), headings Country Name,
  Post Name, Season Begin, Season End, Maximum Lodging Rate, M & IE Rate, Maximum Per Diem Rate, Footnote, Effective Date,
  and "Publication Date: 12/01/2026". `ForeignPerDiemFile.ParseHtml` reads table rows (3+ cells; menus come first, so the
  heading search now looks at the first 100 rows); uploads accept .html/.htm (the page saved with Ctrl+S).
  `Services/StateDeptPerDiem.cs`: `StateDeptPerDiemClient` (singleton, 60 s, 20 MB cap; `ForeignPerDiem:Url`,
  `ForeignPerDiem:AutoUpdate` — default on, off in Development), `ForeignPerDiemUpdater` (fewer than 20 countries or no
  table = error, nothing changed; stores the publication date in setting `foreignPerDiem.published`; if the page still
  shows last month's publication and that one is already loaded, nothing changes — "not published yet"; audited
  `rate.foreign_fetched`), `ForeignPerDiemWorker` (every 6 h, first after 5 min; job light "International per diem rates";
  fetches only when the rates in use were loaded before this month, or are last month's publication). A manual upload
  this month counts as up to date. Admin → Rates: **Update now** button; steps reworded as the backup. System check:
  light "State Department per diem rates (international)" reads the page (nothing saved) and shows when the rates in use
  were last updated: amber if before this month, red if the page cannot be read and the rates are old. Verified live
  from this session (Update now loaded 1,034 places; the check was green). Test fixture: a trimmed copy of the real page
  (`tests/SchoolFlow.Tests/Fixtures/state-perdiem-sample.html`). Not verified: reaching it from the school's server
  (needs `allowances.state.gov` allowed outbound; deploy guide, step 1 and 6).
  **Fix (Dec 1, 2026, after PR #6):** on the live site (SQL Server, retry on failure) "Update now", the monthly job and the
  #41 upload all failed: a hand-started transaction is refused by SQL Server's retrying execution strategy.
  `ForeignPerDiemStore.ReplaceAsync` now runs inside `Database.CreateExecutionStrategy()`; test
  `ReplacingTheRates_WorksOnARetryingDatabaseConnection` reproduces it on SQLite. Rule: any future transaction must
  do the same.
- **Request title (queue #44, Dec 1, 2026):** optional, every form, no automatic title (owner's choices). `WorkflowRun.Title`
  (120), sent by the form page as `_title` next to the answers (never a field key; drafts keep it in their values; "start
  from a previous request" does not copy it), set on submit and resubmit (`CleanTitle`). `WorkflowRun.Label` =
  "Title (Form #id)" or "Form #id" is used for email subjects and the email card's Request row; lists, the request page and
  printout show it; flow steps can use `run.title`.
- **Travel import file** (Dec 1, 2026): `.claude/skills/greenlight-form-designer/examples/work-related-travel.json` (the update package's `templates/Request for Work Related Travel (import in Workflows).json`) is the
  current travel template for a site that already has an older travel form (import → new draft → publish, retire the old
  one). A test keeps it equal to `SeedData.Travel`: regenerate it whenever the template changes.
- **Performance (Nov 19, 2026, measured with ~6,000 runs / 7,500 approvals / 18,000 notifications):** every
  page 4–14 ms, Reports 40 ms, CSV export of 5,000 runs 0.43 s (was 1.2 s), ≤ 9 queries a page. Keep:
  list pages read `WorkflowRun.ListColumns` (no answers); department/location lists are cached 30 s in
  `SchoolCalendar` (`InvalidateLists` from the admin pages' `OnPageHandlerExecuted`); student lookups by
  number are cached 2 min (`CachedStudentRoster`, wraps the SQL roster only; searches are not cached);
  exports key parsed definitions by `DefinitionId`. Install script sets Preload Enabled and a 3 a.m.
  recycle instead of every 29 h.
- **Approval follow-up**: `ApprovalTask` carries `RemindDays`/`EscalateDays`/`EscalateTo` copied
  from the node config, `StandIns` (from `Delegations`, applied when the task is created and when a
  delegation is added) and `Escalated`. Who may decide = `ApprovalTask.CanBeDecidedBy`. A stand-in's
  approval counts as the person they stand in for. `FollowUpWorker` runs
  `RunService.FollowUpApprovalsAsync` hourly (reminders capped at 5) and `CheckWaitingTicketsAsync`
  every 15 minutes (live Freshservice only; the safety net for missed webhooks). All day counts are
  **school days** (`SchoolCalendar`, `ClosedDays` table), and the same closed days reach formulas
  through `Scope.ClosedDays`.
- **Export / reports / print**: `RequestExport.ToCsv` (cells starting with `= + - @` are prefixed
  with `'` — keep that guard), `Pages/Reports`, `Pages/Requests/Print` (inherits `DetailModel`;
  do not redeclare `OnGetAsync` there — two matching handlers crash the page).
- **Layout fields**: `section`, `page`, `worksheet` and `break` hold no answer — test with
  `FieldTypes.IsLayout`, not `== Section`. `break` (Nov 19, 2026) ends the grid row so the next field
  starts on a new line; `format: "line"` also draws a thin rule (CSS `.sf-break`). The builder's
  "Add a field" list is grouped (`FIELD_GROUPS` in `builder.js`, `<details class="pal-group">`). A `page` field starts a new page; paging is entirely in `form-runtime.js`
  (`pageOf`, `showPage`, `nextPage`): the server still evaluates the whole form, and *Next* just
  asks the server and refuses to move while the current page has errors.
- **Worksheet** (`FieldTypes.Worksheet`, layout-only): `FieldDef.Rows` (`WorksheetRow`: number,
  item, description with `{field_key}` placeholders, cost field key). It only *arranges* ordinary
  fields of the same form — values, formulas and checks stay on those fields, so `FormEvaluator`
  is untouched. `form-runtime.js` builds held fields "compact" (`buildField(field, true)`, named by
  `aria-label`) and `buildWorksheet` places them. `FormDefinition.Style = "paper"` is CSS only
  (`.sf-paper`; answers sit close above their underline — padding 2px, no min-height — while
  accessibility mode restores boxed inputs). Intro lines that all start with `•` render as a notice list.
- **Who builds what (owner, Nov 17, 2026): forms are admin-only; flows can be changed by staff.**
  `AccessService.CanEditForm` (= admin) gates creating, duplicating, importing, deleting and
  switching on/off workflows and any change to the form, trigger, name/description/category/colour, owners or
  audience. `CanManage` = admin **or listed owner** (the Builder role is no longer required, and on
  its own grants nothing). An owner who is not an admin gets the Flow, Preview and a read-only
  Settings tab; `BuilderController.FormRule` compares the saved form/meta against a snapshot taken
  before the save and refuses any difference; restoring a version as an owner copies only its flow.
  `/Builder` and `BuilderController` are `[Authorize]` (any signed-in person) — ownership is
  checked per workflow, and things a person may not touch are 404.
- **External code review (Nov 17, 2026)** — fixed: team check reads only "who" settings
  (`WorkflowEngine.PeopleSettings`/`TeamsNamedBy`); resubmit re-routes from Start when nothing with
  an effect has happened yet (`RouteFromStartIfUntouched`) and rebuilds an approval chain, keeping
  earlier approvals only if their steps are unchanged; overdue-notice recipients can open the
  request; follow-up reads only actionable items, in pages; resubmit deletes files taken off the
  form; defaults ordered after the fields they read; student data **and anything computed from it**
  (`StudentData.KeysOf`) hidden from people without access and refused by the checker in any
  message/instruction/ticket text; others' requests offered for copying only when Completed and
  without email/phone/approval-chain answers; `Auth:AllowedDomains` (`DomainPolicy`) for
  requester-typed approvers and stand-ins; Freshservice list lookups cached 15 min; per-person
  limit of 1200 `/api` calls a minute (limiter runs **after** authentication — school networks share
  one address); 1 MB cap on answer bodies; 250-field cap; sign-out is a POST page; `/Builder` refused
  to people who neither build nor own a workflow. Not done, by decision: limiting builders'
  notification recipients to district domains (outside notifications were requested). Follow-up:
  people who must sign in to act (approvers, task assignees, escalation) must be district addresses
  when `AllowedDomains` is set — `WorkflowEngine.ResolveActingPeople` fails the step otherwise, and
  `DistrictAddresses.Check` flags the form answer that chose them; "Send notification" and
  overdue-notice recipients are deliberately not limited.
- **Server scripts** live in `deploy/` (Install, Update, database, reset). The CI IIS job runs
  `Update-SchoolFlow.ps1` against the live test site, including a locked file (must exit non-zero
  and leave `app_offline.htm`) and a re-run (must keep `appsettings.json` and come back up).
- **Owner's direction (Nov 17, 2026): everything stays in house.** Business office staff have no
  Freshservice accounts and will not get them. Only technology-type workflows go to the help desk,
  and those are built **only by administrators**: `WorkflowDefinition.UsesHelpDesk()` (ticket
  trigger, `fs_*`/`wait_ticket` steps, `lookup` fields) is refused for non-admins on save, publish,
  create, duplicate and import (`BuilderController.HelpDeskRule`), and the builder hides those
  parts from them. Do not route a non-IT process through Freshservice.
- **Task step** (`NodeTypes.Task`): someone fills in fields part-way through. `NodeDef.Fields` are
  ordinary `FieldDef`s (types in `FieldTypes.InTask`) evaluated by `FormEvaluator` with the run
  context as ambient values, so their formulas can use the request's answers. The run waits in
  `RunStatus.WaitingTask` (use `RunStatus.IsWaitingOnPeople` wherever approvals and tasks are
  treated alike) with an `ApprovalTask` of `Kind = "task"`, so inbox, reminders, escalation,
  stand-ins and admin-on-behalf (audited) all apply. `RunService.CompleteTaskAsync` →
  `WorkflowEngine.ResumeWithTaskAsync` copies **only the step's own field keys** into the context
  (keys must be unique across the form and all tasks; `task` is reserved). Files uploaded in a task
  go through `/api/attachments` with `taskId`. Browser: `task.js` mounts the same `form-runtime.js`.
- **Due dates**: any approval/task/chain step may set `dueDate` (a formula giving a date, worked
  out when the step is reached; a bad result is a timeline warning, never a failed run) and
  `dueNotify` (people/teams told if it is late). Stored on `ApprovalTask.DueOn/DueNotify`.
  `FollowUpApprovalsAsync` sends one "due soon" heads-up `DueSoonDays` (3) calendar days before to
  whoever owes it, and one "overdue" notice on the day to them and to `DueNotify`. Calendar days,
  not school days (the owner's rule is "within 3 weeks of the travel").
- **Teams** (`Teams` table, Admin → Teams): steps name a team as `[Team name]` in any "who"
  setting (approvers, task assignees, notify to, escalate to); `WorkflowEngine.ResolvePeople`
  expands it when the step is reached, so waiting items keep the people they were sent to. A
  missing or empty team fails the run with a message that says where to fix it (retry afterwards).
  To prevent that, `TeamCheck.IssuesAsync` adds an error for every `[Team]` that is missing or
  empty when a workflow is saved or published, so it cannot be published until the team has people.
  Starter teams: `SeedData.StarterTeams` (Transportation + the six travel teams). Admin → Teams shows
  each team folded (`details.team-card`); the one just saved reopens (`TempData["OpenTeam"]`).
- **Field Trip template** (workflow 4): no help desk (owner, Nov 17). After the approval chain, if
  `bus_needed`, a task for `[Transportation]` (bus company, pick-up time, confirmation, final cost
  defaulting to the quote); then the organiser is told. Seeds as a draft on a real site.
- **Travel template** (`SeedData.Travel`, workflow 5): the owner's paper "Request for Work Related
  Travel" form, the first of the "templates needing a specific interface". No Freshservice.
  Route: department head (approval chain) → central office administrator (team chosen by district)
  → Business Administrator → Superintendent → business office task (budget account, PO, and for
  $150 or more the Board's decision and date; team chosen by district) → employee told → employee's
  "After the trip" task (actual cost, receipts, PD report; no recurring reminders, due 21 days after
  `to_date`, the district's business office told if late) → business office
  reconciles → done. Board "Not approved" ends it as rejected. On a real site the six teams
  (`SeedData.StarterTeams`) are empty and the rates are 0, so it seeds as an unpublished draft; in
  Development they hold the example people. Defaults (today, name, "1 room") are applied when the
  form opens, not on submit.
- **Rates** (`Rates` table, Admin → Rates): admin-kept amounts exposed to *form* formulas as the
  reserved name `rates` (`rates.mileage`), supplied with the ambient values by
  `SchoolCalendar.RatesAsync` (cached 60 s; `InvalidateRates` on change). A fixed rate on a form is
  a calculated field (`"formula": "rates.mileage"`), so the browser cannot set it, and a submitted
  request keeps the amounts it was submitted with. A new site seeds the travel rates at 0 and the
  form's rules refuse to cost anything with a 0 rate. Changes are audited.
- **Student information** (owner's rule: at most student ID, first name, last name, school,
  grade, academy; access by a per-person flag an admin sets). **The roster is read live from the
  owner's SQL Server** (owner, Nov 18, 2026; the CSV import and the `Students` table were removed —
  migration `RemoveStudentRoster`): `IStudentRoster` (`Services/Students.cs`) — `SqlServerStudentRoster`
  (`Students:ConnectionString`, `Students:View`, `Students:Columns:{StudentId,FirstName,LastName,School,
  Grade,Academy,District}` — the owner's view is `ThingsOfBergen.dbo.ActiveStudents` with StudentNumber, Location,
  [Academy or Major], District (read only to decide who may see a student — see below; never shown or stored); `deploy/student-roster-view.sql`;
  parameterised queries, LIKE wildcards escaped, view/column names checked, lookups in batches of 100), `SampleStudentRoster` in Development (Okafor 20451,
  Okon 20452, Ruiz 20453), `NoStudentRoster` otherwise. Admin → Student access keeps the per-person flag
  and has "Check the connection". `AppUser.StudentAccess` is the flag — **not** implied by Admin.
  `FieldTypes.Student`: the browser sends only an ID; `AccessService.StudentsForAsync` looks it up in the
  roster and `FormEvaluator.NormalizeStudent` takes every detail from it, refusing people without the
  flag. `/api/students` returns 403 without it and never lists the roster (2+ characters, 15 results).
  **Only the student number is stored** (owner, Nov 18, 2026): `StudentData.Minimize` reduces a student
  answer to `{ id }` and drops everything worked out from student details, in `RunService.Stored` (every
  save of a run) and in drafts. `StudentAnswers.RestoreAsync` puts the details back from the live roster
  (re-evaluating the form for derived values) when a run is loaded for the engine (`RunService.LoadAsync`,
  task evaluation), on the request/print page for viewers with the flag, and in CSV exports (one batched
  lookup). A student no longer on the roster shows as "ID n (not on the current student roster)".
  Limitation: a "Set value" step computed from student details is not recomputed after a reload.
  Viewers without the flag see "Restricted" on the request, print view and CSV export; student answers
  are never copied to a new request; the audit log records access changes, never student details.
  Not covered: text a builder puts into a ticket, email or approval message is seen by whoever
  receives it. **Not verified against the owner's SQL Server yet.**
- **Who sees which students (owner, Nov 18, 2026):** the on/off flag stays; `AppUser.StudentScope` =
  `location` (default) | `district` | `all` (migration `AddStudentScope`; Admin → Student access).
  Where a person works comes from the district's **staff list** (`IStaffDirectory` in `Services/Staff.cs`:
  `SqlServerStaffDirectory` over `ThingsOfBergen.dbo.ActiveStaff` — StaffID, FirstName, LastName, Title,
  DistrictShort, Location, Department, WorkEmail; `Staff:ConnectionString` defaults to the roster's;
  `SampleStaffDirectory` in Development). Staff and student place names differ, so
  `Students:Match:Districts`/`Locations` map staff values to roster values (unmapped = as is). The
  district's full list (52 locations; BCTS students use codes 20/300/301/302/70/75) is in
  `deploy/student-location-match.json` and goes into the owner's settings file.
  `StudentScopeService.FilterForAsync(email)` → `StudentFilter` (null = no access; empty = not on the
  staff list → nobody). Applied to `/api/students` (in the SQL), to form submission (out-of-reach =
  "not found"), and to viewing (`StudentVisibility.MaySee`): people **asked to act on the request**
  (assignee, stand-in, escalation, decided) see its students even without access (owner's choice); the
  requester with access sees their own; otherwise access must cover every student on it. Exports apply
  it per request. The staff list also feeds email suggestions (`/api/people`; Freshservice only when there
  is no staff list). **Not verified against the owner's SQL Server yet.**
- **Name (owner, Nov 20, 2026; was "Bergen Forms"):** the site is called **Greenlight** everywhere people see it
  (brand mark: a tick on a green badge). Code, namespaces, the `X-SchoolFlow-Secret` webhook header and the workflow
  file marker keep "SchoolFlow"; the host name stays forms.bergen.org.
- **New-notification alerts (owner, Nov 20, 2026):** `common.js` (`SF.alerts`) asks `GET /api/notifications/new?after=`
  (`NotificationsController`; `after=0` = baseline only) every 30 s (60 s in a background tab), updates the bell badge
  (`[data-note-badge]`, always rendered), plays a Web Audio chime and, with browser permission, shows a desktop pop-up
  (`Notification`, tag `greenlight-{id}` so tabs do not double up; the last announced id is shared in localStorage).
  Per-device switches on the Notifications page (`alert-settings.js`, localStorage `sf.alerts.sound/popups/last`).
  Only while a tab is open; real push (service worker + Web Push) not built.
- **Sidebar:** Build and Admin are `<details class="nav-group">`; the group holding the current page is
  open (`data-here="true"`), otherwise `common.js` restores the person's own last click (localStorage).
- **Accessibility**: `tests`-independent check with axe-core (WCAG 2.1 A/AA) over the main screens
  found only contrast, unlabeled builder inputs and non-underlined text links; all fixed, zero
  violations now. Keep: `--muted` at #5a607a or darker, `row()` in `builder.js` ties labels to
  controls, the skip link and `main#main`, `aria-invalid`/`aria-describedby` set in
  `form-runtime.js apply()`. Accessibility mode = cookie `sf_a11y` → `html.a11y` (CSS only),
  toggled on `/Account/Display`. The flow canvas is still mouse/touch only.
- **Waiting on a ticket**: use `IN(ticket.status, 4, 5)`, not `ticket.status >= 4` — custom
  Freshservice statuses have numbers above 5 and would end the wait. Create/Update ticket accept
  custom status numbers (6–999). In the travel template Resolved = Board approved, Closed without
  resolving = not approved (owner keeps such tickets in a custom "Travel Pending" status).
- **Form opening dates** (`FormDefinition.OpensOn/ClosesOn`, `ClosedMessage`) are part of the
  definition, so they are versioned and take effect on publish. Enforced on the Start page and in
  `forms/submit`; resubmitting a sent-back request is deliberately still allowed after closing.
- **Version history**: `WorkflowVersions` gets a row on every publish (latest 50 kept);
  `POST api/builder/{id}/versions/{n}/restore` copies it into `DraftJson` only. Export/import are
  page handlers on `Pages/Builder/Index` (`?handler=Export`, `Import`); an import is always a new
  draft owned by the importer, never published.
- **Retention** (owner's decision: requests and files 7 years, audit log forever):
  `RetentionService.PurgeAsync`, run daily by `RetentionWorker`. Deletes runs that are
  Completed/Rejected/Cancelled/Failed and untouched (`UpdatedAt`) for `Retention:Years` (default 7,
  0 = off) with their events, approval tasks, comments, attachment rows and files; also
  notifications and drafts of that age. Never deletes a run still in progress, never touches
  `AuditEntries`, and writes a `retention.purged` audit entry. Database rows go before files.
- **Freshservice ticket fields (Nov 19, 2026):** Admin → Settings → "Show ticket fields" lists the ticket form
  (`IFreshserviceClient.TicketFieldsAsync` → `GET api/v2/ticket_form_fields`, `FreshserviceClient.ParseTicketFields`;
  nested choices flattened as "A > B > C") so Create ticket steps can be mapped exactly. Create ticket also sends
  `item_category` (node config `itemCategory`) and `cc_emails` (node config `cc`, split on , ; space).
  **"Report an Issue"** (skill example `report-an-issue.json`, packaged as `templates/Report an Issue (import in Workflows).json`): the owner's Freshservice
  portal form rebuilt (requester = staff field defaulting to the submitter, CC, subject, location, room, phone,
  the owner's 10 categories, description, files, availability). Its Create ticket step names custom fields by their **labels**. `FreshserviceClient`
  reads the ticket form (cached 30 min) before creating/updating a ticket and `MatchCustomFields` maps each key by
  exact name, simplified name, agent label or **portal label** (`label_for_customers` → `TicketField.CustomerLabel`; the
  owner's "Room #" shows as "Room Number" on the portal, "Extension / Phone #" as "Best number to reach you")
  (`Simple`: lower-case alphanumerics, no `cf_`), matches dropdown values and
  the category levels to the form's choices (`MatchChoice`), turns a location *lookup* field's text into the
  Freshservice location id, and **drops** anything that does not fit with a note (`TicketCreate/TicketUpdate.Notes`
  → timeline warning) rather than letting Freshservice refuse the ticket. Unreadable form = values sent as given.
  The owner's category and location routing lives in Freshservice automators and applies to these tickets
  (source = Portal). "Printer & Copier Supplies" was cut off in their screenshot (choice matching covers spelling). The connection test checks `api/v2/tickets` first (404 = wrong
  `Freshservice:Domain`), then groups (`api/v2/groups`, falling back to `api/v2/agent_groups`).
- **Freshservice**: `IFreshserviceClient` has a live client and `SimulatedFreshserviceClient`
  (used when no domain/API key is configured; timeline entries are prefixed `[Simulated]`).
- **Permissions** (owner: staff only sign in; admins keep the ability to approve on someone's
  behalf). Role = highest of hand-set (`Users.Role`), a registered Entra group (`DirectoryGroups`,
  matched against the token's `groups` claim), an Entra app role (`roles` claim) and `Auth:Admins`
  — see `RoleResolver`, applied by `RoleClaimsTransformation`. **All workflow/request access goes
  through `AccessService`** (`CanSubmit`, `CanManage`, `CanViewRunAsync`, `CanManageRunAsync`); do
  not add `User.IsBuilder()` checks for data access — Builder alone grants nothing over a workflow
  the person does not own. `Workflow.Owners` and `Workflow.AudienceGroups` live on the row, not in
  the definition JSON, so they apply immediately and are not versioned. Things a person may not
  touch return 404, not 403. Anything that changes who can do what, or overrides the normal flow,
  is recorded with `AuditService`.

## Conventions that matter

- **No inline scripts or styles-in-JS-HTML.** The CSP is `script-src 'self'`. Pages pass data via
  `data-` attributes or `<script type="application/json">` (with `<` escaped). JS builds DOM with
  `SF.h(...)` / `textContent`, never `innerHTML` with user data.
- **API controllers** carry `[AutoValidateAntiforgeryToken]`; `SF.api` sends the token header.
  Signed-out `/api` calls get 401 from middleware in `Program.cs` (the webhook is the one anonymous
  API and checks its own secret).
- **Never trust the browser for identity or lists**: department/location names come from the
  server's tables; `submitter` is set server-side; webhook payloads cannot set reserved names.
- **Reserved formula names**: `submitter, ticket, approval, approvals, run, event, chain, attachments, rates, task, _previous, _restart` plus
  keywords — see `DefinitionValidator.Reserved` (mirrored in `builder.js` `RESERVED`).
- **Adding a field type**: `FieldTypes` → `FormEvaluator` normalisation → `form-runtime.js`
  control → `builder.js` palette/inspector → `Ui.Display` if it needs special display →
  `FormCopy` if it should be skipped in summaries. **Adding a flow step**: `NodeTypes` (+ `Ports`)
  → `WorkflowEngine.ExecuteAsync` → `DefinitionValidator` → `builder.js` (`NODE_TYPES`,
  `nodeSummary`, inspector).
- **Mobile**: list tables use `class="table stack"` with `data-label` on cells so they stack on
  phones. Use `minmax(0, 1fr)` for grid tracks; plain `1fr` caused real overflow bugs.
- Dates/"today" use the server's time zone; database timestamps are UTC (`Ui.Local` for display).
- Money/number display is fixed to en-US (`Values.DisplayCulture`).
- **Look: design direction B ("Bold")** — chosen by the owner Nov 23, 2026 from the Calm / Bold /
  Compact samples. Colours are the `:root` tokens in `app.css` (deep-green sidebar `--side`, header
  band `--band`, emerald `--brand`, bright `--go` for badges and main buttons in the band). Font: Plus
  Jakarta Sans, served from `wwwroot/fonts` (OFL licence file beside it; CSP allows only 'self').
  A page puts its title in the band with `@section Hero { ... }`; the layout renders it first inside
  `<main>`. Used by Home (greeting + three number tiles: waiting on you, in progress, completed this
  month) and Request detail (progress ring, "Now: <stop> · waiting on <who>"). The band keeps
  `.page-head` so the browser test's `.page-head .pill` / `.sub` checks still apply. Form colours
  (`tone-*`, chosen per form in the builder) are unchanged; form icons are now solid tiles of that colour.

## Not verified against real systems

Everything below works against simulators/fakes only. Treat first contact as a test, not a formality.

1. **Freshservice live API** — least certain: requester name search filter syntax, the
   `user_id` asset filter for "my devices", `parent_location_id` on locations, the service
   catalog `place_request` payload, the webhook placeholder `{{ticket.id_numeric}}`, and adding
   files to a ticket (multipart `PUT /api/v2/tickets/{id}` with `attachments[]` parts).
2. **Entra ID sign-in** end to end (needs a real tenant).
3. **Microsoft Graph email** (needs `Mail.Send` application permission; recommend an application
   access policy limiting it to the sender mailbox).
4. **SQL Server migrations** — the owner's first start on their SQL Server (Nov 16, 2026, site
   `forms.bergen.org`, folder `X:\wwwroot\SchoolFlow`) applied all seven migrations through
   `AddRates` without error, run from a console as their own account. Not yet confirmed: the same
   under the IIS app pool's account, and an upgrade of a database that already holds data.

## Open items

Parked ideas (owner said "sidebar it"; not in the queue):

- **16-bit city map of the connections** (Dec 2, 2026): pixel-art city, Greenlight in the middle, one building
  per connection (Freshservice, Entra, Graph email, SQL Server, staff list, students, GSA/State per diem, image
  server), roads showing what flows where. Owner wants a picture only, **no live status lights**. Suggested as a
  standalone shared page first. Original art, no addresses/keys shown.

- **File boxes only some steps can see** (feature review Dec 5, 2026): e.g. a medical note for the nurse only.
  Owner: "side table this for now", may be requested later.

Waiting on the owner:

- **SQL Server data.** The owner has existing data on their SQL Server and said they would provide
  it. Unknown: what it contains (staff? departments and heads? budget codes?) and whether
  SchoolFlow should read it live or import it. If it includes departments and their heads, use it
  to fill `Departments` (name + final approvers) instead of manual entry. Ask before designing.
- **Admin templates needing a specific interface.** The owner will add "a few templates" that
  "warrant a specific user interface for best adaptation by staff". The travel form is done (paper
  look + worksheet, fixed rates, per-district route, fully in-app); the owner fills in its
  teams and rates themselves. More templates may follow.
  Need from the owner, per template: what it collects and what should look/behave differently from
  the standard form. Likely shape: a per-workflow custom layout/renderer on top of the same
  definition and `FormEvaluator`, so logic and validation stay shared.

Known gaps (not requested yet, worth raising):

- The webhook is rate-limited (300/min per address); other APIs have a 1200/min ceiling per person,
  and search-as-you-type lookups a burst of 60 then 1/second (queue #27).
- The app is written for the root of a host name (absolute `/...` links in pages and scripts). It
  does not support running as a sub-folder application; the owner chose its own site.
- Staff-only sign-in is enforced in Entra ("Assignment required"), not in the app. Any signed-in
  person can use lookups, including the Freshservice people search.
- Group membership is read from the sign-in token, so it is as fresh as the person's last sign-in,
  and people in more than ~200 groups get none (no Graph fallback is implemented).
- The owner has Entra groups but did not have their IDs to hand; none are registered yet.
- Reminders, escalation and the missed-ticket check run inside the web process: the IIS app pool
  must be AlwaysRunning (see the deploy guide) or they are late.
- Departments cannot be deleted (only switched off); chain templates in use by a workflow cannot
  be deleted.
- The flow builder works on a phone but is cramped; fine on tablet/desktop.
- Repository default branch should be switched to `main` in GitHub settings (it is still the
  original work branch).

## Feature reviews

Skill `.claude/skills/greenlight-feature-review/` (owner, Dec 5, 2026): reviews a feature or the whole app from the
users' side (school situations, roles, things going wrong, the school year, admin work) and reports gaps, ideas and
questions, keeping security and data privacy in mind (🔒 items). The full security review stays with Anti-Gravity (`docs/REVIEW.md`). Review only; the owner picks items for the queue.
Log each review here (date, area, one line per item: queued as #N / declined / later) so later reviews don't repeat it.

- **Dec 5, 2026, whole app** (light pass, code and notes only): 1 replace a person everywhere → #88; 2 admin sets a
  stand-in → #89; 3 cancel after approval → #90; 4 search requests → #91; 5 confirm network-folder permissions at
  go-live (PDFs hold student names) → not picked; 6 reports by school year → #92 (fiscal year July–June); 7 summer
  "count every weekday" for escalation → not picked; 8 new school year checklist → #93; 9 linked group requests → #94;
  10 fiscal year = July–June; 11 new hires/long-term subs reach the staff list sometimes, up to a week before they
  start (late arrivals get no school/department or student access until then); 12 attachments visible only to some
  steps → parked (Open items).

## Working agreements with the owner

- The school has a .NET developer on staff who can maintain this; the app is used alongside
  Freshservice and Microsoft 365, not instead of them. Seven-year retention matches state rules.

- They asked for clarifying questions before big features and for bug checking: run the unit tests and the
  browser smoke test once per batch, and look at screenshots (desktop and phone) rather than relying on
  measurements alone.
- The current working rules (queue, branch, PR per batch, CI, zip only on request) are in `CLAUDE.md`; they
  replace the older Nov 18–20 notes that used to be here (#79).

## Nov 23, 2026 batch (queue #1–#6)

- **Names**: Entra display names are "Last_First"; Greenlight shows "First Last" via
  `SchoolFlow.Core.PersonName` (`User.DisplayName()` prefers given_name + family_name claims).
- **Help desk status wording**: a request that finished by opening a ticket (without a Wait-for-ticket
  step) reads "Submitted" (`Ui.HandedToHelpDesk`). `WorkflowRun.WaitingTicketId` is now kept after the
  wait ends, so "did it wait?" is answerable; all lookups also check `Status == WaitingTicket`.
- **Live ticket** on the request page: `TicketView.LoadAsync` → `GetTicketAsync` + `PublicRepliesAsync`
  (`GET /api/v2/tickets/{id}/conversations`, only `private: false`). Unverified against real Freshservice.
- **Ticket status names** (queue #21, Nov 24): custom statuses by name via `TicketStatusNames`
  (see "Change history" #21 below). The shape of the Status field's choices in real Freshservice is **unverified**; the parser
  accepts [{id,value}], {"6":"Name"}, {"6":["Name",…]} and {"Name":6}, and a list without 2–5 (internal ids)
  falls back to the standard four, which then show "In progress" for custom numbers as before.
  Check: Settings → Show ticket fields → the "Ticket statuses" line should list e.g. "6 Pending client info".
- **Signature**: button fills `body[data-my-name]`; print shows the typed name + signed date (form
  fields: request created; task fields: task completed).
- **Signature pictures** (owner, Nov 24, 2026, queue #14): menu → **My Signature**
  (`/Account/Signature`) uploads a PNG (`Signatures.Check`: real PNG magic + IHDR + IEND, 500 KB,
  20–4000 px; recommended 600 × 200 shown on the page). Stored in `SignatureImages` (rows never
  change; `AppUser.SignatureImageId` = current). Owner's choice: if a picture exists, "Sign" signs
  with it automatically. The browser only fills in the name; on submit / task done / resubmit
  `RunService` calls `Signatures.Stamp`, which puts the **signer's own** current picture in the
  run's `_signatures` (field key → picture id, reserved name) only when the answer equals their own
  display name; an unchanged answer keeps its picture (snapshot). Used pictures get `UsedAt` and are
  kept when replaced/removed (unused ones are deleted). Served by `SignaturesController`:
  `/signatures/mine` (own only) and `/signatures/run/{id}/{key}` (`CanViewRunAsync`, else 404).
  Request page and printout show the picture + "signed electronically". Not removed by retention
  when a request is deleted (small; open item if it matters). Not browser-tested yet.

## Nov 23, 2026 batch 2 (queue #7–#11)

- **Daily summary email** (owner): per person "right away" or "once a day at <time>" (6 AM–6 PM,
  30-min steps) on the Notifications page. Non-urgent emails are stored `EmailStatus.Held` and sent as
  one email by `EmailOutboxWorker.ProcessDigestsAsync` once their time has passed, on school days only
  (weekends and `ClosedDays` skipped, owner's choice). `NotifyAsync(..., urgent: true)` skips holding:
  "Changes needed", "Escalated to you", "Overdue". Switching back to right away releases held ones.
- **Chains**: personal → shared template is a move (owner's choice), builders/admins only.
- **Email suggestion list** is re-parented into an open modal `<dialog>` so it shows on top.
- **Review brief** for outside reviewers (Anti-Gravity): `docs/REVIEW.md`.
- **Anti-Gravity review Nov 24** (at 0beb608), all 4 fixed: rule maker saved `field == ""` / empty
  calc when the shown default was never written (now draw, then save); Signature allowed in Task steps;
  staff caches split (`staff-info:` / `staff-places:`); request track names go through `PersonName.Tidy`.

## Nov 29, 2026 batch (queue #22–#31)

- **#22 Database down**: `Services/DatabaseHealth.cs`. Start-up setup is `DatabaseSetup.Initialize`; if it
  fails with a database error the site still starts and `DatabaseStartupWorker` retries every 15 s. A
  middleware before sign-in shows `DatabaseOutagePage` (static HTML, no DB, refresh 30 s; 503; `/api` gets
  JSON; `/healthz` says `database down`) while `DatabaseHealth.IsDown`; a page that throws a DB-looking
  error triggers a `CanConnect` check, and only a failed one shows the outage page (other errors behave as
  before). Rechecked at most every 10 s. `DatabaseOutageAlert` emails `Alerts:DatabaseDownEmail` directly
  through Graph (not the outbox), at most once an hour, plus "back" email; EventId 2201/2202 in the event
  log. Workers wait for `WaitUntilReadyAsync` and skip passes while down. Owner's address: server
  settings file only, never the repo.
- **#23/#24 System check** (`Pages/Admin/SystemCheck`): GET shows settings only; POST runs read-only
  checks in parallel (15 s each): DB + pending migrations, Freshservice `TestConnectionAsync`, Graph
  sign-in only (`GraphEmailSender.CheckSignInAsync`, nothing sent), GSA for 07601, Photon search
  "Main Street Hackensack", roster/staff `TestAsync` (counts only). `JobHeartbeats` (in memory,
  singleton): workers call `Ran`/`Failed`/`Off`; "Late" = no run in 2 periods.
- **#25** `docs/GO-LIVE-CHECKLIST.md`. Also fixed DEPLOY-IIS step 13 (roster is a live view, not CSV).
- **#27** Rate limit policy `LookupLimit.Policy` (token bucket per person: 60, +1/s) on `/api/people`,
  `/api/staff`, `/api/addresses`, `/api/students`, `/api/lookup`; JSON "Too many searches…" shown under
  people boxes (`slowDown` in common.js) and in the address list.
- **#28 Test requests** (owner: auto-delete after 7 days): `WorkflowRun.IsTest`. `/Start/{id}?test=1`
  (owners/admins, `AccessService.CanManage`) runs `DraftJson`, ignores audience/opening dates, refused
  while the checker has errors; no drafts or copy. `RunService`: own engine with a fresh
  `SimulatedFreshserviceClient`; `NotifyAsync(run, …)` sends everything to the tester with "[Test] " and
  "would have gone to"; new approval/task steps are reassigned to the tester (timeline says who it would
  ask), no stand-ins, escalation or due-notify; forwarding refused; no `DepartmentId`; skipped by ticket
  polling, webhook matching, live ticket view, copy-from-previous, managed/department lists, exports,
  reports, Home counts, builder counts. `RetentionService.PurgeAsync` deletes tests older than 7 days
  (`DeleteRunsAsync` is the shared delete).
- **#29 View as** (owner: admins only): `Services/ViewAs.cs`. Data-protected cookie (admin, target,
  expiry 1 h), honoured only for that admin while still Admin. Middleware after authentication swaps
  `User` for a principal built from the target's stored name, groups, Entra role and resolved role.
  Read only: any non-GET (except `/Account/StopViewAs`, sign-out) and writing GETs (`?handler=`,
  `/Notifications?open=`, `/signatures/mine`) get 403. Student details: `ViewAsService.Active`
  (AsyncLocal) makes `CanViewStudentsAsync`/`FilterForAsync` say no, so "Restricted" (never more than
  the admin could see). Audit: `viewas.started` / `viewas.stopped`.
- **#30 Approve several** (`Approvals` page, `OnPostApproveSelectedAsync`): approvals only, never as an
  admin override, max 100, each through `RunService.DecideAsync`; skipped ones listed with reasons.
- **#31 Go live** (owner: one-way switch): `AppSetting` table (`site.liveSince`), `GoLiveService`,
  `Pages/Admin/GoLive` (type GO LIVE). Clears all requests (+files, drafts, notifications, webhook log),
  optionally signature pictures, personal chains, stand-ins; set-up and audit log always kept. Request
  numbers are not reset.
- **#26** PR #1 merged into `main` after this batch (owner's go-ahead); default branch is a GitHub
  setting the owner changes.

## Nov 30, 2026 batch (queue #32–#34)

- **#32 Freshservice allowance** (school is on **Growth**; ~200 calls/min from memory, the real figure shows
  on System check): `FreshserviceSearchGate` (singleton token bucket, burst 20, 60/min, site-wide) in front
  of uncached Requester / My devices lookups (`/api/lookup`, cached 5 min per source+query, per person for
  My devices) and the Freshservice people search (cached 15 min; when the gate is shut, suggestions come
  from Greenlight's own lists only). Gate skipped in simulation. `FreshserviceClient.LastRateLimit` records
  `X-Ratelimit-Total/-Remaining` from every reply; System check shows it (amber under 20% left).
  Departments/groups/locations/agents were already cached 15 min.
- **#33 Lists** (owner's answers): Requests `period` = 30 (default) / 90 / 365 / all, counted on last
  activity, open requests always shown; "Needs action" (Mine only) = own requests ChangesRequested or with a
  pending Task assigned to the person; period ignored while it is on. Approvals: waiting items always shown;
  "Your decisions" last 30 days, `?older=true` for up to 200.
- **#34 Security review** (independent reviewer, whole codebase, Nov 30). Six findings, all checked against
  the code and fixed:
  1. View As showed students when the viewed person acted on the request: `StudentVisibility.MaySee` now
     says no while `ViewAsService.Active`.
  2. A Set value step built from student details wrote the value into the timeline: `RunState.PrivateKeys`
     (Student field keys, set in `RunService`) makes the engine log "Set x (worked out from student
     details…)" and hide due-date results built from them.
  3. "Approve selected" named any task ID's request and title: now only the person's own waiting items are
     named; the rest are counted.
  4. Adding a stand-in opened test requests to them: Away page skips `IsTest`.
  5. Shared approval-chain template edits and deletes were not audited: `chain.updated` / `chain.deleted`
     now record old and new steps. **Owner (Nov 30): only admins may change or delete a shared template a
     workflow uses** (draft or published): `ChainsController.InUseByOthersAsync`; the chains list sends
     `usedBy` and `canEdit`, and the page says "Used by … · only an administrator can change it".
     Builders can still change templates no workflow uses.
  6. Builder preview and chain APIs answered 403: now 404. The Workflows *page* keeps the friendly
     "no access" page.
  Found sound: the webhook, access checks on every page/API, files, XSS/CSP, CSRF, emails, formulas, CSV
  export, redirects, no secrets committed.

## Dec 1, 2026 batch (queue #35–#36)

- **#35 Email look** (owner approved the email mock-up; removed in #78 once built): every email is drawn by
  `Services/EmailLayout.cs` — dark green band with the ✓ mark and the district name, coloured tag, headline,
  details card, highlighted notes, a button named for the action with the address printed under it, footer
  (why you got it, "never asks for your password", email settings link). Tables + inline styles only (no
  pictures, no SVG) for Outlook/Gmail; all text HTML-encoded, `**x**` in an intro becomes bold.
  What an email says is an `EmailCard` stored as JSON in the new `Notification.Email` column (migration
  `EmailCard`, both engines), passed as `card:` to `NotifyAsync`; `RunService.Card(...)` adds Request / From
  (+department) / Sent rows. Null card = plain look (builders' "Notify" steps, emails queued before this).
  Outside addresses get `External` = no button, no settings link. Test requests: tag "Test · …" plus a
  "Would have gone to" row. Daily summary: `EmailLayout.Digest` (tag per item); one held item is sent as its
  own email. DB down/back alerts and the Settings test email use the same look (`EmailLayout.Alert`); the
  alert uses `SiteSettings.LastDistrictName` (read at start-up) because the database may be down.
  Not checked in real Outlook/Gmail yet (rendered in Chromium only) — owner to send a test from Settings.
  Owner: form answers in emails **not now** (sensitive fields).
- **#36 + district name** — `Services/SiteSettings.cs`, rows in `AppSetting` (no migration):
  `site.districtName` (blank = none), `email.defaultDigestMinute` (blank = right away), `followUp.remindDays`
  (default 2), `followUp.escalateDays` (default 0 = never). Admin → Settings → "Emails and reminders" (audited
  `settings.changed`). Owner's answers: the email default applies **only to people signing in for the first
  time** (`Identity.TouchUserAsync`, and the Student Access page when it creates a person); people with no
  account row yet get emails right away until they first sign in. Reminder defaults: the engine's
  `RemindDaysWhenBlank`/`EscalateDaysWhenBlank`, used when a step's own box is blank (escalation still needs
  an "Escalate to"); approvals already waiting keep their days. Builder shows the site default as the
  placeholder (`data-remind-days`/`data-escalate-days` on `#builder`).

## Dec 1, 2026 batch 2 (queue #37–#40, review fixes)

- #37 Test requests are the tester's alone: `AccessService.CanViewRunAsync` / `CanManageRunAsync` return
  "only the submitter" for `run.IsTest` (admins and co-owners get 404 on the page, files zip and signature
  pictures). `RunService.DecideAsync` and `OpenTaskAsync` (complete / send back / task checking) refuse
  anyone but the tester. Unit test `TestRequest_IsHiddenFromOtherAdmins_AndOnlyTheTesterCanAct`.
- #38 View As: `/api/forms/evaluate` and `/api/tasks/{id}/evaluate` are allowed (read only), so forms show
  their defaults and hidden/shown fields. Submit, drafts and uploads stay blocked. Browser test checks it.
- #39 Go live: "Signature pictures" with requests kept deletes only pictures never used on a request.
  Unit test `GoLive_KeepingRequests_KeepsSignaturePicturesTheyUse`.
- #40 Security headers are added in `Response.OnStarting` (Program.cs), so the database-down 503 page and
  the error page keep them. Checked by hand: 503 page and `/api/…` 503 both carry all four headers.

## Dec 2, 2026 batch (queue #47–#52)

- **#47/#48**: builder help says international rates update monthly (upload = backup). Paper-look fields pack
  their grid rows at the top (`align-content: start`), so a neighbour of a field with a note under its box stays level.
- **Assigned signature lines (#49, owner: DocuSign-style)**: approval step setting `signs` = a form Signature
  field key (`Core/Workflows/ApproverSignatures`). `LockForRequester` makes those lines read-only/not required
  wherever the requester's form is built or checked (Start, Revise, FormsController evaluate/upload, RunService
  submit/resubmit); the server ignores what the browser sends. `DecideAsync`: the approval that completes the step
  writes the approver's display name to the line and `Signatures.Stamp`s their own picture; timeline "signed by".
  "All must approve": the last approver signs (checker warning). Approvals restarted on resubmit clear the lines.
  Request page / printout: "To be signed by the approver at “step”" (or "Not signed" once finished); signed time =
  the approval's DecidedAt. Approval steps only (not chains, not tasks — tasks already have their own fields).
- **"Request complete" email + sharing (#50; owner changed it from a PDF attachment)**: `Form.NotifyWhenDone`
  (emails/[Team]s, form setting, so admin-only like other form settings). On Completed: link email (card) to them,
  requester excluded (they get "Completed"). `WorkflowRun.SharedWith` (";a;b;", migration `RunSharedWith`) =
  read-only view in `CanViewRunAsync`; filled by NotifyWhenDone, **"Send notification" steps** (found Dec 2: their
  recipients got a link they could not open) and **Email a link** (`ShareLinkAsync`: finished, non-test requests;
  requester or managers only; ≤10 district addresses; timeline + audit `request.link-emailed`). All go through
  `NotifyAsync`, so each person's right-away/daily-summary/off choice is followed.
- **PDF to a network folder (#51; owner: just the PDF + name pattern, made with Edge)**: `Form.SavePdfFolder`
  (must be `\\server\share\…`, checker) and `SavePdfName` ({form} {id} {title} {requester} {department} {date};
  `Core/PdfFileName`, Windows-safe, never overwrites → " (2)"). On Completed (not test requests) a `PdfExports` row
  is queued; `PdfExportWorker` (30 s, heartbeat "pdf-saving") → `PdfExportService`: issues a `PdfExportPasses` pass
  (random, in memory, 3 min, one request; GET only on `/Requests/Print/{id}`, `/signatures/run/{id}/…` and
  letterheads; query once then a Strict cookie) → `PdfMaker` runs headless Edge `--print-to-pdf` on
  `{PdfExport:SiteUrl or Email:BaseUrl}/Requests/Print/{id}?pdfpass=` → writes with `FileMode.CreateNew`.
  The pass identity can view only that request (`AccessService`), manage nothing, has no email → student
  answers would show "Restricted", so it counts as acting on its request in `Detail` (queue #53, owner: PDFs show
  student names); `PdfExportService` checks the roster first and retries rather than save a PDF without names. Retries 1/5/15/60/240 min, then
  Failed + urgent admin email + "Save the PDF again" (admins) on the request page. System check light makes a test
  PDF and writes/deletes a test file in each published form's folder. Dev: `PdfExport:DevFolder` replaces every
  folder (Development only), `PdfExport:BrowserPath=/opt/pw-browsers/chromium` (adds `--no-sandbox` off Windows).
  **Unverified on the real server**: Edge under the app pool identity, the share permissions, the server reaching
  its own public address.
- **Service request step (#52)**: `PlaceServiceRequestAsync(..., notes)` reads the item's fields
  (`GET api/v2/service_catalog/items/{id}` → `service_item.custom_fields`, cached 30 min; shape **unverified**) and
  uses `MatchCustomFields` (label or API name, dropdown choices, left out + timeline warning). If the fields cannot
  be read they are sent as typed (noted). New "Attach the request's files" toggle: attached to the resulting
  ticket via the same multipart PUT as Create ticket (unverified for service requests).
- **Fixed in passing**: the builder's approval, chain and task panels showed "[object HTMLHeadingElement]…" instead
  of the reminder/escalation/due-date settings (`followUp()` array was appended without spreading).
- **Student names and emailed links (owner, Dec 2, 2026)**: people who can open a request only because they were
  emailed a link (`SharedWith`: "When a request is finished", "Email a link", Send notification steps) keep seeing
  students as "Restricted" unless their own student access covers them. Do not treat them as acting on the request.

## Dec 3, 2026 batch (queue #53–#57)

- **#53** Saved PDFs show student names (see the #51 notes above); the deploy guide says the folder then holds them.
- **#54** CI actions moved to their Node 24 majors (checked on the official releases pages Dec 2, 2026): checkout@v7,
  setup-dotnet@v6, upload-artifact@v7, download-artifact@v8 (v8 fails on an artifact digest mismatch by default).
  Not verified until the PR's CI run. Build has 0 compiler warnings again.
- **#55 Email look in Outlook** (`Services/EmailLayout.cs`): Outlook for Windows (Word engine) ignores padding, margins
  and sizes on spans/divs/links and max-width. Tag = a padded table cell; logo = 30×30 table cell with bgcolor +
  spacer cell; vertical gaps = `Space(px)` spacer tables (not margins); note bar = its own 4px cell; button = padded
  cell for other apps plus a VML roundrect inside `<!--[if mso]>`; outer background on a table with bgcolor, and a
  fixed 600px mso table around the card. Checked in Chromium only; **Outlook desktop itself not available here** —
  the owner's next real email is the test.
- **Outlook results of #55 (owner's screenshot, Dec 2) — lessons for any email styling:** two faults, both from
  tiny "filler" cells holding only `&nbsp;` with `font-size:0;line-height:0` (Outlook for Windows will not shrink text
  to 0, so it draws those cells its own way). (1) Header logo: the 10px spacer cell between the ✓ square and
  "Greenlight" showed as a **white block** at the square's bottom-right and the gap vanished. (2) Note bar: the 4px
  coloured cell left of "Problem" was drawn **broken** (pieces by the first and last line, gap in between) instead of
  one bar. Rules: never make shapes or gaps from empty `&nbsp;` cells — make gaps with `padding` on the real content
  cell and side bars with `border-left:4px solid` on the text cell; give every cell inside a coloured area its own
  `bgcolor`; Chromium previews do not show these faults, so say "not checked in Outlook" until the owner confirms.
  (`Space()` vertical spacers sit on white, so they look fine, but use the same care if they ever sit on colour.)
- **Dec 2 batch (#60–#63)**: `FieldTypes.Instructions` ("instructions": text in `Help`, optional `Label` title, rendered
  `.sf-instructions`, never a tip) and `FieldTypes.TaskAnswer` ("task_answer": `Source` = a Task step field's key, grey
  `Placeholder` text on the form, default "Filled in later"). Both are `IsLayout` (no answer; the browser cannot set
  them). `Detail` (request page + Print) shows a task-answer spot with the task field's value and skips that field under
  the task's heading; while waiting: "Filled in by <step label>" (muted), nothing once finished and blank. Checker:
  spot must name an existing task field; instructions without text = warning. Travel (#63, owner Dec 2): `trip_days`
  (calculated, DATEDIFF + 1), `meal_days` = MAX(trip_days − 2, 0) calculated, all persons/rooms read only = 1,
  `meal_last` only when trip_days ≥ 2 (Claude's guard so a day trip is not paid first AND last day — owner to confirm).
  Side effect: every trip now claims one person's meals, so the per diem box is always required (destination needed;
  a trip in a year GSA has not published cannot be submitted). Owner keeps a copy of the old form for student trips.
  Review fix (Dec 3): tick box `claiming_meals` ("Claiming a meal allowance", ticked by default) gates `meal_first`,
  `meal_full`, `meal_last` and the per diem box (`gsa.requiredWhen` = claiming_meals or hotel nights); the "meal rate not
  known" rule moved from the read-only persons boxes to the tick box. Unticked = $0 meals, no destination lookup needed.
  Request page: a completed task whose answers all have their own form spot no longer shows an empty heading.
  Verified: unit tests, browser test (instructions block on a form; travel worksheet). Not verified: a task-answer spot
  in the browser (unit-tested checker only), the email fixes in real Outlook.
- **#56 Signature lines on approval chains**: chain config `signs.1` … `signs.8` and `signs.final`
  (`ApproverSignatures.Named/SlotNow/LineAt`). The position = the chain's current index; the department's final
  approver is always the last step when `departmentSource` is set. `ApproverSignatures.TimesKey` ("_signedat") keeps
  when each line was signed (request page/printout time). A chain rebuilt from scratch after a resubmit clears its
  lines (`ApproverSignatures.Clear`). Checker: one approver per line across steps and chains; "final" without a
  department is a warning.
- **#57 Tables**: `.form-shell:has(.sf-table)` 1100px; desktop tables use `table-layout: fixed` (headings wrap,
  columns share the width); 7+ columns get `many-cols` and may still scroll. Phones already stacked rows as cards.
  Empty-table message is now "Fill in at least one row."

## Dec 2, 2026 review fixes (PRs #4–#9)

- **PDF only counts if the printout was really served**: Edge makes a PDF of any page (error, sign-in). The pass
  entry records `PrintedCleanly` when `/Requests/Print/{id}` answered 200 and the roster was reachable
  (`Detail` sets `HttpContext.Items[PdfExportPasses.RosterProblemItem]`); otherwise the try fails and is retried.
- `/api/perdiem/places` uses the `LookupLimit` rate limit like the other search-as-you-type lookups.
- Resubmit with a new title also updates `{{run.title}}` in the run context.
- `[Team name]` in "When a request is finished, also email" is checked at publish (`TeamCheck`, area "form") and
  counted in Admin → Teams usage (`WorkflowEngine.TeamsNamedBy(def)`).
- `_signedat` and `_title` are reserved names (validator + `builder.js`).

## Dec 2, 2026 batch 2 (queue #58–#59, board memos)

- **Owner's answers (Dec 2):** PDF only; the approved line is filled in automatically by whoever approved (differs per
  district); wording can be fixed per request and paragraphs can depend on answers; one memo per request (several
  students on it is fine); saved on the request and in the form's network folder (not help desk tickets); no signature
  picture; the form's own letterhead; initials from the roster; one memo layout (only the body varies). First user:
  the owner's "Home Instruction Admin Notification" form (built in Greenlight, not in seed data).
- **Step `memo` ("Make memo")**: the layout lives on the step as `NodeDef.Memo` (`Core/Workflows/Memos.cs`: `MemoDef` —
  heading, subheading (default "Interoffice Memorandum"), to/from/date (default today, MM/dd/yyyy)/re, `ApprovedBy` =
  `nodeId` or `nodeId:1..8|final`, `ApprovedLabel`, `Paragraphs[{text, when}]`). Not a separate "Memos" tab as first
  planned: the step's panel holds it, so a flow can have more than one memo.
- **Freezing**: `Memos.Freeze` fills it in when the step runs and the web app keeps it in `RunMemos` (`ContentJson` =
  `FrozenMemo`). Placeholders that read student data (`StudentData.KeysOf`) stay formulas (`MemoPart.F`) and are worked
  out when the memo is shown, so nothing about a student is stored (owner's rule). Everything else is fixed text. A
  paragraph's "Show only when" may not use student data (checker error) — which paragraphs a memo has is stored.
  The step running again (resubmit, sent back) makes a new memo; the earlier one becomes `Replaced`.
- **Approved line**: `Memos.FindApproval` reads `approvals` (approval step) or the `chain` step at that position.
  Approval records and chain steps now also keep `email` (and chain steps `at`); `ApprovalDecision.Email`. Name and
  title come from the staff list (`StaffLookup`), else the Greenlight user's name. Nobody approved yet → blank line + a
  warning on the timeline.
- **`INITIALS(...)`**: student record → first+last initials; "Last, First" names; plain text → each word; several values
  or a list → "R.J., A.B. and C.D.". Students cannot be table columns, so several students = several Student fields.
- **Review (#59)**: step setting "Who checks the wording" (`reviewers`, in `PeopleSettings` so teams work). The memo is
  made as `Draft` and a `task`-kind ApprovalTask waits (reminders, due date, pass-on, send back all as for tasks). The
  request page shows `memo-review.js` (one box per paragraph) instead of the task form; it posts `_memo` (list of
  strings) to `/api/tasks/{id}/complete`. `Memos.ApplyEdits`: text as typed, `{{…}}` only if the memo already had that
  student placeholder, blank paragraphs dropped. Then `Final`, `ReviewedBy/At`, PDF queued.
- **Showing**: `/Requests/Memo/{memoId}` (`MemoModel : DetailModel`, `DetailModel.OnGetAsync` is now virtual; exposes
  `LoadedContext`/`SeesStudents`) — same access as the request; student parts show `[restricted]` for people who may not
  see the students (people asked to act on the request do see them, as on the request page). "Download PDF"
  (`?handler=Pdf`) makes the PDF with the server's Edge through a PDF pass, offered only to people who see the students
  (the PDF always shows them). Print works for everyone.
- **Network folder**: `PdfExport.MemoId` (FK, cascade); `PdfExportService.EnqueueMemo` → file "{form's pattern} - {memo
  title}.pdf"; the worker opens `/Requests/Memo/{id}` instead of the printout. Pass pages: `PdfExportPasses.IsPrintout`.
  Test requests make memos but save no PDFs. Migration `RunMemos` (both engines). Retention/Go live delete `RunMemos`.
- **Verified**: unit tests (`MemoTests`, two RunService tests), browser test section 16 incl. a real PDF from Chromium.
  Not verified: Edge on the school's server making the memo PDF (same path as #51), the owner's own form.
- **Review fixes (Dec 2, PR #11 review)**: (1) `PdfMaker` runs at most `MaxAtOnce` = 2 browsers site-wide (others
  wait up to 2 min, then "server is busy"); "Download PDF" also has a per-person limit in `MemoModel` (3 at once, then
  one per 20 s) shown as a plain message. (2) Test requests: `PdfExportPasses.Issue(runId, allowTest)` — only
  `MemoPdfAsync` sets it (claim `sf:pdf-test`), so the tester can download a test memo; folder copies still skip test
  requests. (3) Request page shows any failed PDF (not just the newest row); "Save the PDF again" resets all failed rows.
  (4) "Approved line words" is plain text now (no `{{…}}`; not checked as a template). Verified: unit + browser tests.

## Dec 3, 2026 (queue #65, memo names from the staff list)

- **TO/FROM from the staff list**: `MemoDef.ToPeople`/`FromPeople` (people setting: addresses, `{{field}}`, `[Team]`).
  The engine resolves them when the memo step runs (`Memos.Freeze(..., people)`) into `MemoLine.Emails`; `RunService
  .FillPeopleLinesAsync` turns each into "Name, Title" (`Memos.PersonLine`, staff list via `StaffLookup`; else the
  Greenlight name; else the address), several joined with "; ". Frozen with the memo like everything else. Set = the
  typed TO/FROM is only used if nobody is found (timeline warning; checker warns when both are filled in). Builder: "TO
  from the staff list" / "FROM from the staff list" rows above the typed ones.
- **Template**: skill example `home-instruction-notification.json` (packaged as `templates/Home Instruction Admin Notification (import in Workflows).json`) — the owner's form
  (Supervisor or Get Contract → BA (Outside Agency, signs BA line) → Assistant Superintendent → Board memo), TO
  [Assistant Superintendent], FROM [Special Ed Supervisor] (teams the school sets up in Admin → Teams; no real addresses in the repo). `HomeInstructionImportFile_…` test checks it passes the checker.
- **Verified**: unit tests (staff-list lines, fallback to Greenlight name, template file), browser test, builder
  screenshot. Not verified: the school's real staff list giving the titles; the owner importing the file.

## Dec 3, 2026 batch (queue #66–#71)

- **#66 Approved line from a later step**: `MemoApproval.Ref` keeps the step the line names. A memo made before that
  approval (`Memos.WaitsForApproval`) is filled in by `RunService.FillLateApprovalsAsync` on the save where the approval
  is recorded (timeline: "the … line was filled in"), and its PDF is queued only then. Completed without that approval →
  PDF with the line blank; rejected → no memo PDF. Older memos (no `Ref`) are never filled in. Home Instruction:
  Supervisor/BA → memo (Business Office checks wording) → Assistant Superintendent approves.
- **Request page order (#67–#70, owner Dec 3)**: Where this request is → What was submitted (fold-out, open) → help desk
  ticket → Progress (fold-out, closed, count in the title) → PDF problem / Email a link → memo(s) → your task /
  approval / waiting boxes → Discussion (always last). Fold-outs are `details.panel.fold`.
- **Memo on the request page (#70)**: owner chose the full memo on the page, folded open, standing out (rose border,
  "Read before deciding"). `MemoView.Build` (Services/MemoView.cs) works out the shown text for the memo page, the PDF
  and the request page; `_MemoBody.cshtml` is the shared layout (no letterhead on the request page). Student parts
  follow the same rule as the memo page.
- **Private messages (#71)**: `RunComment.Private` (migration `PrivateComments`, both engines). Owner's choices:
  private = everyone who can open the request except the requester; new messages start as Private; the requester's own
  messages are always public (no choice shown; enforced in `RunService.CommentAsync`). Private messages are not emailed
  to the requester and are filtered out of the page for them (`DetailModel.IsRequester`). Someone who sent the request
  and is also an admin/approver still never sees private ones on that request.
- **Verified**: unit tests (late approved line + PDF timing, rejected = no PDF, private messages/emails), browser test
  (private by default, requester cannot see or choose private), screenshots of the request page.

## Dec 4, 2026 batch (queue #72, #73)

- **Letterhead library (#72, owner Dec 4, 2026):** `LetterheadImage` (table `Letterheads`: Id, Name, ContentType,
  FileName, Data, UpdatedAt/By) replaces `FormImages`. Admin → Letterheads (`Pages/Admin/Letterheads`): add (name +
  picture), rename, replace the picture (every form using it changes), remove (refused while a form or a memo step
  uses it; memo use found by `"letterhead": id` in Draft/Published JSON). PNG/JPEG/GIF/WebP by magic bytes, 2 MB, no SVG
  (`Letterhead.ContentTypeOf`). Served at `/letterheads/{id}?v=` to anyone signed in (PDF passes allow `/letterheads`).
  A form picks one: `Workflow.LetterheadId`, builder → Settings → Letterhead dropdown, saved at once by
  `PUT api/builder/{id}/letterhead` (admins; audited). A "Make memo" step can pick its own (`MemoDef.Letterhead`,
  frozen into `FrozenMemo.LetterheadId` when the memo is made; null or removed = the form's). Copying a workflow copies
  its choice. Migration `LetterheadLibraryAndDepartmentDistrict` moved each form's picture into the library (one entry
  per different picture, named after the first form, keeping that form's id) and dropped `FormImages`. The data move
  was tested on SQLite only; the SQL Server version (with IDENTITY_INSERT) runs first on the real server.
- **Departments and Schools by district (#73, owner Dec 4, 2026):** menu/page "Departments and Schools" (route still
  `/Admin/Departments`), "Freshservice Locations" (route `/Admin/Locations`) — labels only. `Department.District`
  (code; blank = **both**, owner's choice); shown as a pill and a District dropdown (Both + codes from
  `Students:Match:Districts` and in use) on each card; changes audited (`department.district`). A Department field
  takes the same "Which …" district setting as Location/Staff (`District` / `DistrictField`); `PlaceDistricts.DepartmentDistricts`
  (cached 30 s with the other lists) and `FormEvaluator.DepartmentInDistrict` reject a wrong pair on the server; a
  `DistrictField` that is a department answer is looked up among departments (`WantedDistrict` gets the field list).
  `/api/departments` returns `district` + `districts` aliases; `form-runtime.js` narrows the dropdown (blank = always
  offered) and clears the choice when the district changes. A shared office with a different approver per district
  = two rows, e.g. "Business Office (BCTS)" / "(BCSS)" (owner's choice). Builder palette: "Department or school".
- **Notifications in two fold-outs (#74, owner Dec 4, 2026):** Notifications page: "Unread" (open) and "Read" (folded)
  `details.form-group[data-fold]` (fold remembered per device), each up to 200, list in `_NotificationList.cshtml`;
  under Read: "Read notifications are removed after 7 days." `RetentionService.PurgeAsync` (daily) deletes
  notifications read more than `KeepReadNotificationsFor` (7 days) ago, except ones whose email is Pending or Held
  (daily summary); unread ones follow the 7-year rule. No audit entry (routine). Wording "removed" — no archive.
- **Form designer skill (#75, owner Dec 4, 2026):** `.claude/skills/greenlight-form-designer/` — `SKILL.md` (how to
  design + checklist), `reference/format.md` (import file format, every field/step type), `reference/functions.md`
  (GENERATED: `SF_WRITE_SKILL=1 dotnet test --filter FormDesignerSkillTests`), `examples/` (the three deploy templates
  + field-trip and purchase-request made by a trial run of the skill). `FormDesignerSkillTests` fails when a field
  type, step type, reserved name or formula function is missing from the skill, or an example stops passing the
  checker: **update the skill in any batch that changes fields or steps.** The browser test imports two examples
  (they only wait for their team). For claude.ai: zip the folder (`cd .claude/skills && zip -r
  greenlight-form-designer.zip greenlight-form-designer`) and upload it under Settings → Capabilities → Skills;
  re-upload after changes. The claude.ai copy cannot see the code, so the files must stand alone.
- **Student field by district (#76, owner Dec 4, 2026):** the Student field takes the same "Which students" district
  setting (`District` / `DistrictField`). `GET /api/students?q=&district=` (code or full name, via
  `SchoolCalendar.DistrictAliases`) searches 60 within the person's own access, keeps that district's, returns 15; the
  district is still never sent to the browser. `FormEvaluator.NormalizeStudent` refuses a student of another district
  ("That student is not in the chosen district"); roster districts are compared through `PlaceDistricts.Same`.
  The skill's format.md lists `student` under district settings.
- **School names for student codes (#77, owner Dec 4, 2026):** `Students:SchoolNames` (roster value → name; owner's:
  20 BCA, 300 ATHS, 301 Northern Valley, 302 CIHS, 70 Teterboro, 75 Paramus) in the example settings file and
  `deploy/student-location-match.json`. `NamedSchoolRoster` wraps the roster (outside the 2-minute cache) and swaps
  `StudentInfo.School` for the name, keeping the roster's value in `StudentInfo.RosterSchool`; `StudentFilter.Allows`
  uses `RosterSchool`, so `Students:Match:Locations` keeps the codes. Applies to the lookup, request page, printout,
  exports and old requests alike (only the ID is stored). The owner tried renaming in the view (Dec 4) and undid it.

## Dec 4, 2026 batch 2 (queue #78, code tidy-up)

- Owner approved the tidy-up report (all items except squashing migrations, which would need the live database rebuilt).
- **Help page contact** is a setting: Admin → Settings → "Emails and reminders" → "Help page contact"
  (`SiteSettings.HelpContactKey` = `site.helpContact`, max 120). Blank shows "the Technology office". After this update
  the owner sets it once (the name used to be written into `Guide.cshtml`).
- **Import templates: one copy.** The three forms live only in `.claude/skills/greenlight-form-designer/examples/`;
  CI (`build.yml`, update-package step) copies them into the package's `templates/` folder under the old file names.
  `deploy/templates` is gone. Tests read the skill examples.
- `RunServiceTests` is one partial class split by topic: `RunServiceTests.cs` (set-up + core) and
  `RunServiceTests.<Topic>.cs`. Shared helpers stay in the main file. New tests go in the matching topic file.
- Removed: unused `WorkflowEngine.IsWaiting`, `ApproverSignatures.LineFor`, `Functions.Arg`; unused CSS (`.callout*`,
  `.detail-grid`, `.group-label`, `.memo-list`, `.chain-track`/`.chain-mark`, a duplicate `sf-tick` keyframe and
  `sf-breathe`); `docs/mockups/emails.html` (built in #35).
- `QUEUE.md` Done is one line per item; the full old entries are under "Change history" at the end of this file.

## Dec 4, 2026 batch 3 (queue #79, deeper tidy-up)

- Every tracked file was read line by line (8 parallel reviewers, disjoint file sets; owner: "read all lines").
  Behaviour unchanged; 458 unit tests + full browser test pass; screenshots looked the same.
- Removed: unused `RunService.TaskFormAsync`, `Functions.Exists`, `TicketFields.Priorities`, `Scope.Set`,
  `Detail.Chain`/`ChainStepView`, `SystemCheck._env`, `StudentAccess.StaffConfigured`, `describeChain` (chain-editor.js),
  `SF.builderRules.internals`, icons `ticket`/`x`/`compass` in `_Icons.cshtml`, many unused usings; CSS rules that were
  duplicated or always overridden (the global `[hidden]`, reduced-motion `*` and `html.a11y *` rules already cover them).
- Merged small duplicates (one "someone else acted" message in RunService, `PdfExportService.RequestFileName`,
  `WorkflowEngine.ChainStepRecord`, `submitTrip(name, why)` in smoke.js). Fixed ~15 doc comments that sat on the wrong member.
- Docs corrected against the code (README, DEPLOY-IIS, GO-LIVE checklist, purchase-requisition plan, easter-egg mock-up
  sprite path). A test name that looked like a real staff member's was replaced (still in older git history).
- Tag `working-2026-12-04` (main before #78/#79) could not be pushed from the cloud session (refused); the owner can
  make it on GitHub: Releases → Draft a new release → tag `working-2026-12-04`, target `main`.
- **Possible bugs found (owner: fix them all, Dec 5 — done as #80–#87, see the next section):**
  1. `RunService.FollowUpPageAsync` (escalation/overdue) and `CheckWaitingTicketsAsync` ("still waiting") save without
     `run.Version++`.
  2. Catch filters `ex is A or B or TaskCanceledException && !ct.IsCancellationRequested` (RunService ~1189,
     Notifications ~329/~382) skip A/B during shutdown; probably meant `(TaskCanceledException && !cancelled)`.
  3. Journey: a rejected chain step without `by` shows "Not approved by " with no name (approved has a fallback).
  4. `BuilderController.Validate` does not catch `JsonException` (500 instead of a message).
  5. Builder: people boxes (Approvers, Who does this, Send to, Escalate/overdue, memo TO/FROM, reviewers) never get
     staff suggestions — `people()`/`mpeople()` look for an `<input>` but the box is a `<textarea>`.
  6. Audit log shows raw codes for newer actions (category.*, letterhead.*, viewas.*, signature.*, settings.changed, …).
  7. "SchoolFlow" shown to users on Audit and Settings pages; Approvals says "Last 30 days" as fixed text.
  8. smoke.js checks that can never fail (`|| true`, ~534 and ~863).
- **Bigger tidy-ups suggested, not done:** shared partial for the 3 "Pass to someone else" forms on Detail; one
  Flash/Fail helper for ~9 admin page models; one email regex and one case-insensitive lookup helper in Core;
  shared `{{…}}` scanning; shared close/blur code for the three lookups in form-runtime.js; unused `StartingLocations`
  overloads; unused egg frames `fwave.png`/`s2-g.png`.

## Dec 5, 2026 (queue #80–#87, fixes from the #79 review)

- **#80** Builder people boxes are `<textarea>`s from `formulaInput`: `people()`/`mpeople()` now find the textarea, and
  `common.js` suggestions listen on `input[data-people], textarea[data-people]`. Browser test types "avery" in a new
  Send notification step's Send to box (cleared first: the step starts with `{{submitter.email}}`).
- **#81** `AuditModel.Describe` has plain names for every code the code writes (checked by grepping `Record(` and
  `new AuditEntry`). Add a line there whenever a new audit code is introduced.
- **#82** Audit/Settings text says Greenlight; Approvals "Last N days only" uses `RecentDays`.
- **#83** `FollowUpPageAsync` does `run.Version++` with escalation and overdue changes. `CheckWaitingTicketsAsync`'s
  "still waiting" save deliberately does **not** (a webhook for the same run must still win) — comment in the code.
- **#84** Catch filters now read `ex is A or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested)`
  (RunService, Notifications, FreshserviceClient).
- **#85** Journey: "Not approved by" falls back to the task's `DecidedBy` like "Approved by".
- **#86** `POST api/builder/validate` with an unreadable definition → 400 "could not be read" (browser test checks it).
- **#87** smoke.js: the notification check opens an id that is not the person's own; the Lab Booking owner check
  confirms the request is Completed (Start → End) with no Cancel button; audit check reads "View As started".
- Verified: 458 unit tests, full browser test, audit log screenshot.

## Dec 5, 2026 batch 2 (queue #88–#94, from the whole-app feature review)

- **#88 Replace a person** (`Services/PersonReplace.cs`, Admin → Replace a Person): "Look" lists where an address is named
  (waiting steps asking them, steps they can act on only as stand-in/escalation, teams, departments, shared chains, workflows
  draft/published, active stand-ins). "Hand over" uses `RunService.ForwardAsync(..., placeOf: from)` per waiting step (normal
  hand-over: timeline, audit, email to the new person), drops them as stand-in, moves escalations, replaces them in teams,
  departments and chains, removes their stand-ins; audit `person.replaced`. **Workflows are only listed** (changing one is a
  new version; the admin edits them in the builder). Their own requests and finished history are untouched.
- **#89 Admin stand-in**: Away page fold-out (admins) "Set a stand-in for someone else" (`forEmail`); same rules as one's
  own; both people told; audit `delegation.added` / `delegation.removed` (admins can remove anyone's). Self-set stand-ins
  are still not audited.
- **#90 Cancel after approval**: `RunService.CancelAfterApprovalAsync` for WaitingTask/WaitingTicket/Completed, requester
  or manager, reason required (≤ 500). Tells everyone who approved/did a task, anyone still asked, the `SharedWith` list
  and the requester (unless they did it); the usual "Your request was cancelled" email is skipped then
  (`_submitterAlreadyTold`). A help desk ticket is **not** changed (message says close it in Freshservice). A PDF already
  saved to the network folder stays as it was. Audit `request.cancelled-after-approval`. The manager's plain "Cancel
  request" button stays for the other unfinished states.
- **#91 Search**: `q` on the request list (`IndexModel.ApplySearch`): a number (or `#n`) finds that request; otherwise each
  word (up to 5) must match title, form name, requester name or email (LIKE, wildcards escaped). Only within the scope's
  list; ignores the period.
- **#92 School year**: `SchoolYear` (in `SchoolCalendar.cs`), **July 1 – June 30** (owner). Request list periods `sy`/`lsy`
  (by submitted date); Reports periods `sy`/`lsy` with a CSV link (the list's export, same scope). Per diem keeps the
  federal Oct–Sep year. `.seg` now wraps on phones.
- **#93 New school year** (System check section, database only): closed days this year (and next year's from April),
  rates not saved since Oct 1 (saving an unchanged rate on Admin → Rates now marks it checked), teams and letterheads not
  changed since July 1 (amber only July–September). After "Run the checks": people named in teams, departments, chains
  and workflows who are not on the staff list (one lookup each, max 200); shared mailboxes show too and are fine to leave.
- **#94 Linked requests**: `WorkflowRun.GroupId` (migration `RequestGroups`, both engines) = number of the first request.
  Requester or manager links by number on the request page (`LinkGroupAsync` merges groups, max 40, no test requests;
  timeline on both); "Take this one out" (`UnlinkGroupAsync`; a group of one ends). The group lists only requests the
  viewer may open ("and N more you cannot open"); Approvals shows "Group #n" and keeps a group's items together.
- Not checked in the app against real data: the staff-list check (dev has no staff list), Freshservice side of a
  cancelled request.

## Change history (full queue entries, moved from QUEUE.md in #78)

Newest first. Short list in `docs/QUEUE.md`.

- #77 School names for student codes (Dec 4): `Students:SchoolNames` in the settings file (20 BCA, 300 ATHS,
  301 Northern Valley, 302 CIHS, 70 Teterboro, 75 Paramus); display only. See NOTES.
- #76 Student field by district (Dec 4): fixed district or the one chosen on the form; search and the server check
  follow it, on top of each person's own student access. See NOTES.
- #74 Notifications in two fold-outs (Dec 4): Unread (open) / Read (folded, "removed after 7 days"); read ones are
  deleted 7 days after being read (not unread ones, not ones still waiting to be emailed). See NOTES.
- #75 Form designer skill (Dec 4): `.claude/skills/greenlight-form-designer` + zip for claude.ai; a test keeps it in
  step with the app. See NOTES.
- #72 Letterhead library (Dec 4): Admin → Letterheads (add, rename, replace, remove when unused); forms and memo
  steps pick one from a dropdown; each form's old picture moved into the library. See NOTES "Dec 4, 2026 batch".
- #73 Departments and Schools by district (Dec 4): District (BCTS/BCSS/Both) on each row; the Department box can follow
  the district chosen on the form (checked on the server); menu renames. See NOTES "Dec 4, 2026 batch".
- #66–#71 (Dec 3): memo approved line filled in when a later step approves (PDF saved then); request page: What was
  submitted under "Where this request is" and Progress as fold-outs, memo shown in full above the approval box,
  approval near the bottom, Discussion last; private/public messages (private by default, requester never sees private).
- #65 Memo names from the staff list (Dec 3): "TO/FROM from the staff list" boxes on Make memo; Home
  Instruction form added to deploy/templates.
- #64 Conference hotel box on the "5. Lodging" line (Dec 3): worksheet row 5 now holds {conference_hotel}; nights/rate/rooms
  on the next line. Template + import file updated.
- #60 Instructions block (Dec 2): "Instructions" in the Layout group; always-visible text, optional title, "Show only when".
- #61 Task answers in their form spot (Dec 2): "Answer from a task" (group "Filled in later"); grey "Filled in by …" on
  the form; request page/printout show the task's answer there, not again under the task.
- #62 Email fixes (Dec 2): logo gap and note bar no longer use empty filler cells (padding / left border instead).
- #63 Travel form per staff member (Dec 2): "Number of days" from the dates; full meeting days = days − 2 (read only);
  all persons/rooms fixed at 1; last-day meal only on trips of 2+ days. Template + import file updated.
- #58 Board memos (Dec 2): "Make memo" step (letterhead, heading, TO/FROM/DATE/RE, approved line signed by whoever
  approved, paragraphs shown by rules, INITIALS() for students); kept on the request, Download PDF, network folder.
- #59 Checking a memo's wording (Dec 2): optional reviewer edits the paragraphs, then makes the memo final.
- #53 Student names in saved PDFs (Dec 3): the PDF for the document repository shows students; waits for the roster.
- #54 Build warnings (Dec 3): GitHub build steps on their current versions; 0 compiler warnings.
- #55 Email look in Outlook (Dec 3): tag, logo, details box, note bar, button and spacing rebuilt from table cells (+ Outlook button).
- #56 Signature lines on approval chains (Dec 3): "Step N signs" and "The department's final approver signs" on the chain step.
- #57 Tables fit the form (Dec 3): wider form, columns share the width, headings wrap; "Fill in at least one row."
- #47 Builder wording (Dec 2): per diem help says the international rates update automatically each month (upload = backup).
- #48 Side-by-side fields (Dec 2): fields next to one with a note under its box stay level (travel form).
- #49 Assigned signature lines (Dec 2): approval step → "Approver signs"; the requester cannot fill that line; approving signs it.
- #50 "Request complete" email with a link (Dec 2): form setting "When a request is finished, also email"; "Email a link"
  on finished requests; people emailed (and "Send notification" recipients) can open the request read-only.
- #51 PDF to a network folder (Dec 2): form setting (admins) "Save a PDF to a folder" + file name pattern; Edge makes it;
  retried, admins told on failure; System check light; deploy guide "Saving PDFs". See NOTES.
- #52 Service request step (Dec 2): item's fields matched by label or API name, dropdown values checked, files attachable.
- #45 Automatic international per diem (Dec 1): fetched from allowances.state.gov (POST, "All Locations") on or after the
  1st, every 6 hours until the new month's rates are in; "Update now" on Admin → Rates; upload (now also .html) stays the backup.
- #46 System check light for the State Dept page (Dec 1): reads the page and shows when the rates in use were last updated.
  See NOTES "International per diem, automatic".
- #41 International per diem (Dec 1): State Dept rates uploaded monthly on Admin → Rates (instructions on the page);
  "Outside the US" + city on the travel form. Official feed not testable from here (network) — see NOTES.
- #42 Department label (Dec 1): the "Final approval" line sits under the box; label stays level (`.sf-listed`).
- #43 Conference-hotel tick box (Dec 1): its own worksheet row under Additional Lodging (tick boxes now allowed in worksheets).
- #44 Request title (Dec 1): optional box on every form; in email subjects, the email card, lists, request page, printout.
- #37 Test requests (Dec 1): only the tester can open, decide or work on them (security review fix).
- #38 View As (Dec 1): forms' live checking allowed, so forms look right; saving still blocked.
- #39 Go live (Dec 1): keeping requests keeps the signature pictures they use.
- #40 Database-down page (Dec 1): keeps the security headers.
  See NOTES "Dec 1, 2026 batch 2".
- #35 Email redesign (Dec 1): every email in the new look (`Services/EmailLayout.cs`), district name on
  Admin → Settings → "Emails and reminders". See NOTES "Dec 1, 2026 batch".
- #36 Defaults (Dec 1): starting email choice for first-time sign-ins, and site-wide "Remind every" /
  "Escalate after" days for steps whose boxes are blank (same Settings section).
- #32 Freshservice allowance (Nov 30): site-wide cap of 60 Freshservice searches a minute, results
  remembered, allowance shown on System check (Growth plan).
- #33 Lists (Nov 30): My Requests opens on the last 30 days (in-progress always shown) with a
  "Needs action" filter; Approvals shows decisions from the last 30 days.
- #34 Security review (Nov 30): six findings, all fixed; see NOTES "Nov 30, 2026 batch".

- Nov 29, 2026 batch (owner's answers: test requests auto-delete after 7 days; a one-way "Go live" switch;
  merge PR #1 after the batch; View as for admins only). Details in NOTES "Nov 29, 2026 batch".
- #22 Database-down banner: site starts without the database; red "Database connection failed.
  Technology has been notified." page until it is back; `Alerts:DatabaseDownEmail` (server settings
  only) emailed at most once an hour; event log ID 2201.
- #23 System check page (Admin → System check) and #24 background-job lights on it.
- #25 `docs/GO-LIVE-CHECKLIST.md` (first real test of each connection).
- #26 PR #1 merged into `main`; the owner switches the default branch in GitHub settings.
- #27 Per-person limit on search-as-you-type lookups (60, then 1 a second), friendly message.
- #28 Test requests from the builder's **Test** button (draft, everything to the tester, pretend help
  desk, hidden from others, deleted after 7 days).
- #29 Admin → View As (read only, students restricted, audited, 1 hour).
- #30 Approve several at once on Approvals & Tasks.
- #31 Admin → Settings → Go live… (optional clear-out, one way).

- #21 Custom ticket status names (Nov 24): `TicketStatusNames` (Web service) reads the Status field's
  choices (`IFreshserviceClient.TicketStatusesAsync` → `ticket_form_fields`, `FreshserviceClient.ParseStatuses`),
  cached 1 day (10 min after a failure, standard four meanwhile). Request page ticket box shows the real
  name (custom "…pending…" names get the Pending colour); builder status dropdowns and the rule maker list
  them by name (`ticketStatuses` from `GET /api/builder/{id}`); Settings → "Show ticket fields" also lists
  statuses with numbers and refreshes the cached list. Simulation adds 6 "Pending client info", 7 "Travel Pending".
- #15 Address suggestions (Nov 24): builder → Text field → "Suggest addresses as people type"
  (`FieldDef.Suggest = "address"`; the answer stays plain text). `GET /api/addresses?q=` (3+ characters)
  → `AddressLookup` (1-day cache, about 1 search/second site-wide, failure = "not connected", box keeps
  working) → `PhotonAddressSource` (OpenStreetMap via photon.komoot.io, owner's choice; biased to
  Hackensack; US only; "540 Main Street, Hackensack, NJ 07601"). Development uses `SampleAddressSource`.
  `Addresses:Provider` photon | sample | off. Not tried against the real Photon service (no internet here).
- #16 Menu icons (Nov 24): CSS keyframes per menu item on hover/keyboard focus (hop, drop, wiggle, spin,
  blink, scribble, pop; bell rings only when there is no unread badge). Off under reduced motion and
  accessibility mode.
- #17 Logo (Nov 24): on hover (owner's choice) the mark goes red → yellow → green and the tick draws in
  (`sf-traffic`, `.brand-check`). Easter egg "t" unchanged.
- #18 All requests (Nov 24): filters Form, Status, Department; admin subtitle "Every request from across
  the district." (also Reports). Workflow-owner and department views keep their own (owner's choice).
- #19 Home (Nov 24): `.form-groups` puts the category fold-outs in 2 columns (one card per row inside);
  one column under 640 px.
- #20 Help (Nov 24): `/Guide` (`Pages/Guide.cshtml`), fold-out sections from the approved Claude Doc,
  6 annotated screenshots in `wwwroot/img/help` (WebP, from `docs/help/help-shots.js`), contact name
  (owner's choice; a setting since #78). Round "?" button bottom right on every signed-in page
  except builder pages; pages got 96 px more room at the bottom so it covers nothing. Update the guide
  when a feature it describes changes.

- #12 Easter egg (Nov 24): `wwwroot/js/egg.js` + `.egg-*` in `app.css`; the "t" of the sidebar and
  phone-bar logo is a button (`.egg-t`), the rest stays the Home link (`.brand-link`). Sprites in
  `img/egg/` load on first click; skipped with reduced motion; Escape stops; stage ignores clicks.
  Mockup kept in `docs/mockups/easter-egg.html`. Optional later: two more walk frames.
- #13 Friendlier form logic (Nov 24): plain-language rule maker on every logic box and a guided
  maker for Calculated fields; formulas folded under "Advanced" (`builder-rules.js`, see NOTES "Rule maker").
- #4 Table field with "Add row" (Nov 23): already exists — builder field type **Table**
  (columns, "+ Add row", optional max rows). Told the owner; reopen if something is missing.
- #1 Names as "First Last" (Nov 23): `Core/PersonName` (Tidy "Last_First"/"Last, First"; given+family
  name claims win); used by `User.DisplayName()` and the people suggestions. Old test requests keep
  the name they were saved with; users' stored names update at their next sign-in.
- #2 "Submitted" (Nov 23): `Ui.HandedToHelpDesk` — finished, opened a ticket, never waited on it.
- #3 Live ticket on the request page (Nov 23): `Services/TicketView` (status + public replies,
  2-min cache, 6-s limit, private notes skipped); everyone who can open the request sees it.
- #5 Signature (Nov 23): "Sign with my name" button (`body[data-my-name]`), printout shows the signed
  name in script with "Signed electronically · date"; the blank signature line only without one.
- #6 Preview scrolled past the form (Nov 23): hidden file input escaped its field; anchored it.
- #7 Suggestions behind pop-up windows (Nov 23): the list moves into the open `<dialog>` (top layer).
- #8 Personal chain → shared template (Nov 23): "Make shared template" (builders/admins), moves it;
  `POST /api/chains/{id}/share`, refused if a shared one has the same name; audited.
- #9/#10 Menu (Nov 23): Teams = people icon, Rates = dollar, Student Access = caution; Title Case labels.
- Red count badges in the menu (Nov 23, asked during the batch).
- #11 Daily summary email (Nov 23): `AppUser.DigestMinute`/`DigestSentOn`, `EmailStatus.Held`,
  `EmailOutboxWorker.ProcessDigestsAsync`; school days only; urgent = sent back, escalated, overdue.
- #14 Signature picture (Nov 24): menu → My Signature uploads a PNG (600 × 200 recommended, 500 KB);
  "Sign" then signs with it (server attaches only the signer's own picture); request page + printout show it.
