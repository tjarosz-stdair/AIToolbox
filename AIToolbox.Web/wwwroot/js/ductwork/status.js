// Ductwork status, for administrators: whether the instance is ready, what is happening on it now, and how past jobs went. Read-only.
// The readiness checks are made when the page opens and on request; what is happening now is re-read every few seconds while the page is in view.

import { createApi } from "./api.js";
import { antiforgeryFrom, readBoot } from "./boot.js";
import { h, clear, badge, titleCase, fmtDate, toast } from "./util.js";
import { LEVEL_KIND, LEVEL_WORD, sortChecks, summarize, duration, since, hours, days, percent, timeSaved, progressPercent, shownOf, successRate } from "./status-model.js";

const NOW_MS = 5000;
const CHECKS_MS = 60000;

export async function startStatus(root, boot = readBoot(), api = createApi({ base: boot.api, antiforgery: antiforgeryFrom() })) {
  const els = {
    head: h("div"), checks: h("div", { class: "dw-card" }, h("p", { class: "text-muted mb-0" }, "Checking…")),
    now: h("div", {}, h("div", { class: "dw-card" }, h("p", { class: "text-muted mb-0" }, "Loading…"))),
    past: h("div", {}, h("div", { class: "dw-card" }, h("p", { class: "text-muted mb-0" }, "Loading…")))
  };

  const get = async (path, what) => {
    try { return await api.get(path); } catch (e) { toast(`${what} could not be loaded: ${e.message || e}`, "error"); return null; }
  };

  const paintChecks = async () => {
    const report = await get("/admin/status/checks", "The readiness checks");
    if (!report) return;
    const sorted = sortChecks(report.checks);
    clear(els.checks);
    els.checks.append(
      h("div", { class: "d-flex justify-content-between align-items-center flex-wrap gap-2" },
        h("h2", { class: "mb-0" }, "Is it ready?"),
        h("div", { class: "d-flex align-items-center gap-2" }, badge(LEVEL_WORD[report.overall], LEVEL_KIND[report.overall]), h("span", { class: "text-muted small" }, `checked ${fmtDate(report.asOfUtc)}`),
          h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", onclick: paintChecks }, "Check again"))),
      h("p", { class: `mb-2 ${report.overall === "Problem" ? "text-danger fw-bold" : ""}`, role: "status" }, summarize(report.checks)),
      h("div", { class: "dw-checks" }, sorted.map(checkRow)),
      h("p", { class: "text-muted small mt-2 mb-0" }, `This server speaks worker contract ${report.serverContractVersion}.`));
  };

  const paintNow = async () => {
    if (document.hidden) return;
    const a = await get("/admin/status/activity", "What is happening now");
    if (!a) return;
    clear(els.now);
    els.now.append(h("div", { class: "dw-card" },
      h("div", { class: "d-flex justify-content-between align-items-center flex-wrap gap-2" }, h("h2", { class: "mb-0" }, "Right now"), h("span", { class: "text-muted small" }, `updates every ${NOW_MS / 1000} s · as of ${fmtDate(a.asOfUtc)}`)),
      tiles([
        ["Tasks running", a.tasksRunning, a.tasksRunning ? "primary" : null],
        ["Tasks waiting", a.tasksQueued, a.tasksQueued ? "warning" : null, a.oldestQueuedSeconds != null ? `oldest ${duration(a.oldestQueuedSeconds)}` : null],
        ["Jobs in process", a.openJobsTotal, null, `${a.jobsWithActiveTasks} with work in flight`],
        ["People on jobs", new Set(a.peopleOnJobs.map((p) => p.userEmail)).size, null, "heard from in the last 2 minutes"],
        ["Uploads in progress", a.openUploads, a.stalledUploads ? "warning" : null, a.stalledUploads ? `${a.stalledUploads} stalled` : null],
        ["Archive operations", a.archiveOperations.length, a.archiveOperations.length ? "primary" : null]
      ]),
      h("h3", {}, "Work in flight"), activeTasks(a),
      h("h3", {}, "People on jobs now"), people(a),
      a.archiveOperations.length ? h("div", {}, h("h3", {}, "Archive and restore"), archives(a)) : null,
      h("h3", {}, "Jobs in process"), openJobs(a)));
  };

  const paintPast = async () => {
    const s = await get("/admin/status/stats", "Past jobs");
    if (!s) return;
    const saved = timeSaved(s);
    clear(els.past);
    els.past.append(h("div", { class: "dw-card" },
      h("div", { class: "d-flex justify-content-between align-items-center flex-wrap gap-2" }, h("h2", { class: "mb-0" }, "Past jobs"), h("span", { class: "text-muted small" }, `as of ${fmtDate(s.asOfUtc)}`)),
      tiles([
        ["Jobs, all time", s.totalJobs, null],
        ["Completed", s.completedJobs, null],
        ["Time to complete", days(s.medianDaysToComplete), null, `median; average ${days(s.averageDaysToComplete)}`],
        ["Active time per job", hours(s.averageActiveHoursPerCompletedJob), null, `average over ${s.completedJobs} completed`],
        ["Time against baseline", saved.headline, null, `${s.jobsWithBaseline} job(s) with a baseline`],
        ["Reports issued", s.reportsIssued, null, `${s.archivedJobs} job(s) archived`]
      ]),
      h("p", { class: "text-muted small" }, saved.detail),
      h("div", { class: "dw-grid2" },
        h("div", {}, h("h3", {}, "Jobs by state"), stateTable(s.jobsByState), h("h3", {}, "Items"), itemStats(s.items)),
        h("div", {}, h("h3", {}, `By month (last ${s.months.length})`), monthTable(s.months))),
      h("h3", {}, "Kinds of work"), taskTable(s.tasks),
      h("h3", {}, "Owners"), ownerTable(s)));
  };

  root.append(
    h("div", { class: "page-heading" },
      h("div", {}, h("h1", {}, "Ductwork status"), h("p", { class: "text-muted mb-0" }, "Whether the site is ready, what is running now, and how past jobs went. Administrators only.")),
      h("div", { class: "d-flex gap-2" }, h("a", { class: "btn btn-outline-secondary btn-sm", href: `${boot.base}/Admin` }, "Settings"), h("a", { class: "btn btn-outline-secondary btn-sm", href: `${boot.base}/Archives` }, "Archives"),
        h("a", { class: "btn btn-outline-secondary btn-sm", href: boot.base }, "← Jobs"))),
    els.checks, els.now, els.past);

  await Promise.all([paintChecks(), paintNow(), paintPast()]);
  setInterval(paintNow, NOW_MS);
  setInterval(paintChecks, CHECKS_MS);
}

// ------------------------------------------------------------------ pieces

function checkRow(c) {
  return h("div", { class: `dw-check dw-check-${c.level.toLowerCase()}` },
    h("div", { class: "dw-check-badge" }, badge(LEVEL_WORD[c.level], LEVEL_KIND[c.level])),
    h("div", {}, h("strong", {}, c.title), c.detail ? h("div", { class: "small" }, c.detail) : null, c.fix ? h("div", { class: "small text-muted" }, h("em", {}, "To fix: "), c.fix) : null));
}

function tiles(items) {
  return h("div", { class: "dw-tiles" }, items.map(([label, value, kind, note]) =>
    h("div", { class: `dw-tile${kind ? ` dw-tile-${kind}` : ""}` }, h("div", { class: "dw-tile-value" }, String(value ?? "")), h("div", { class: "dw-tile-label" }, label), note ? h("div", { class: "dw-tile-note" }, note) : null)));
}

const empty = (text) => h("p", { class: "text-muted small" }, text);
const table = (head, rows) => h("table", { class: "table table-sm align-middle" }, h("thead", {}, h("tr", {}, head.map((t) => h("th", {}, t)))), h("tbody", {}, rows));
const note = (text) => (text ? h("p", { class: "text-muted small" }, text) : null);

function activeTasks(a) {
  if (!a.activeTasks.length) return empty("Nothing is running or waiting.");
  return h("div", {}, table(["Work", "Job", "Owner", "Started by", "Status", "Progress", "On", "Waiting / running"], a.activeTasks.map((t) => {
    const pct = progressPercent(t.progressDone, t.progressTotal);
    return h("tr", {},
      h("td", {}, h("strong", {}, t.taskType), t.sendsToHostedModel ? h("span", { class: "ms-1" }, badge("hosted vision", "danger")) : null, t.cancelRequested ? h("span", { class: "ms-1" }, badge("cancelling", "secondary")) : null),
      h("td", {}, t.jobName), h("td", { class: "small" }, t.ownerEmail), h("td", { class: "small" }, t.startedBy),
      h("td", {}, badge(t.status, t.status === "Running" ? "primary" : "secondary"), t.attempt > 1 ? h("span", { class: "small text-muted ms-1" }, `try ${t.attempt} of ${t.maxAttempts}`) : null),
      h("td", { style: "min-width:11rem" }, pct == null ? h("span", { class: "small text-muted" }, t.progressMessage || "") : h("div", {}, h("div", { class: "progress", style: "height:.6rem" }, h("div", { class: "progress-bar", style: `width:${pct}%` })), h("div", { class: "small text-muted" }, `${pct}% ${t.progressMessage || ""}`))),
      h("td", { class: "small" }, t.worker || ""),
      h("td", { class: "small" }, t.status === "Running" ? `running ${since(t.startedUtc)}` : `waiting ${since(t.queuedUtc)}`));
  })), note(shownOf(a.activeTasks.length, a.activeTasksTotal, "tasks")));
}

function people(a) {
  if (!a.peopleOnJobs.length) return empty("Nobody has a job open.");
  return table(["Person", "Job", "Step", "Here since", "Last heard"], a.peopleOnJobs.map((p) =>
    h("tr", {}, h("td", {}, p.userEmail), h("td", {}, p.jobName), h("td", {}, p.step || ""), h("td", { class: "small" }, since(p.sessionStartedUtc)), h("td", { class: "small" }, `${since(p.lastSeenUtc)} ago`))));
}

function archives(a) {
  return table(["Job", "What", "Status", "Requested by", "Waiting", "Progress"], a.archiveOperations.map((o) =>
    h("tr", {}, h("td", {}, o.jobName), h("td", {}, o.kind), h("td", {}, badge(o.status, o.status === "Running" ? "primary" : "secondary")), h("td", { class: "small" }, o.requestedBy), h("td", { class: "small" }, since(o.requestedUtc)),
      h("td", { class: "small" }, o.message || (o.progressTotal ? percent(o.progressDone, o.progressTotal) : "")))));
}

function openJobs(a) {
  if (!a.openJobs.length) return empty("No job is in process.");
  return h("div", {}, table(["Job", "Owner", "Created by", "State", "Items", "People", "Work in flight", "Editing now", "Last activity", "Created"], a.openJobs.map((j) =>
    h("tr", {}, h("td", {}, h("strong", {}, j.name)), h("td", { class: "small" }, j.ownerEmail), h("td", { class: "small" }, j.createdBy),
      h("td", {}, badge(titleCase(j.state), j.state === "Completing" ? "warning" : "primary")), h("td", {}, j.items.toLocaleString("en-US")), h("td", {}, j.members),
      h("td", {}, j.activeTasks || ""), h("td", { class: "small" }, j.editingBy || ""), h("td", { class: "small" }, j.lastActivityUtc ? `${since(j.lastActivityUtc)} ago` : "none"), h("td", { class: "small" }, fmtDate(j.createdUtc))))),
    note(shownOf(a.openJobs.length, a.openJobsTotal, "jobs")));
}

function stateTable(states) {
  if (!states.length) return empty("No jobs yet.");
  return table(["State", "Jobs"], states.map((s) => h("tr", {}, h("td", {}, titleCase(s.state)), h("td", {}, s.jobs))));
}

function itemStats(i) {
  if (!i.total) return empty("No items on any job (items of archived jobs that were purged are not counted here).");
  return table(["", ""], [
    ["Items on jobs", i.total.toLocaleString("en-US")], ["Waiting for review", `${i.proposed.toLocaleString("en-US")} (${percent(i.proposed, i.total)})`], ["Verified", `${i.verified.toLocaleString("en-US")} (${percent(i.verified, i.total)})`],
    ["Rejected", `${i.rejected.toLocaleString("en-US")} (${percent(i.rejected, i.total)})`], ["Added by hand", `${i.addedByHand.toLocaleString("en-US")} (${percent(i.addedByHand, i.total)})`], ["Jobs with items", i.jobsWithItems]
  ].map(([k, v]) => h("tr", {}, h("td", {}, k), h("td", {}, String(v)))));
}

function monthTable(months) {
  const peak = Math.max(1, ...months.map((m) => Math.max(m.created, m.completed)));
  return table(["Month", "Created", "Completed", ""], [...months].reverse().map((m) =>
    h("tr", {}, h("td", {}, m.month), h("td", {}, m.created), h("td", {}, m.completed),
      h("td", { style: "width:35%" }, h("div", { class: "dw-bar" }, h("span", { class: "dw-bar-created", style: `width:${(m.created / peak) * 100}%` }), h("span", { class: "dw-bar-done", style: `width:${(m.completed / peak) * 100}%` }))))));
}

function taskTable(tasks) {
  if (!tasks.length) return empty("No work has been run yet.");
  return table(["Kind of work", "Runs", "Succeeded", "Failed", "Cancelled", "Success rate", "Average time", "Retries", "Last finished"], tasks.map((t) => {
    const rate = successRate(t);
    return h("tr", {}, h("td", {}, h("strong", {}, t.taskType)), h("td", {}, t.runs), h("td", {}, t.succeeded), h("td", { class: t.failed ? "text-danger" : "" }, t.failed), h("td", {}, t.cancelled),
      h("td", {}, rate == null ? "n/a" : `${rate}%`), h("td", {}, t.averageSeconds == null ? "n/a" : duration(t.averageSeconds)), h("td", {}, t.retries), h("td", { class: "small" }, t.lastFinishedUtc ? fmtDate(t.lastFinishedUtc) : ""));
  }));
}

function ownerTable(s) {
  if (!s.owners.length) return empty("No jobs yet.");
  return h("div", {}, table(["Owner", "Jobs", "In process", "Completed", "Closed"], s.owners.map((o) =>
    h("tr", {}, h("td", {}, o.ownerEmail), h("td", {}, o.jobs), h("td", {}, o.open), h("td", {}, o.completed), h("td", {}, o.closed)))),
    note(shownOf(s.owners.length, s.ownersTotal, "owners")));
}

if (typeof document !== "undefined" && document.getElementById("dw-app")?.dataset.page === "status") {
  startStatus(document.getElementById("dw-app"));
}
