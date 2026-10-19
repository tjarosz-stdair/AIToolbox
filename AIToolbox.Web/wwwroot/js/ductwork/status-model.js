// The words and arithmetic behind the status page, apart from the page so they can be tested.

const ORDER = { Problem: 0, Warning: 1, Info: 2, Ok: 3 };

export const LEVEL_KIND = { Problem: "danger", Warning: "warning", Info: "secondary", Ok: "success" };
export const LEVEL_WORD = { Problem: "Problem", Warning: "Check", Info: "Info", Ok: "OK" };

/** Problems first, then warnings, then information, then what is fine; checks of one level keep the order they came in. */
export function sortChecks(checks) {
  return checks.map((c, i) => [c, i]).sort((a, b) => ORDER[a[0].level] - ORDER[b[0].level] || a[1] - b[1]).map(([c]) => c);
}

/** One line saying how ready it is. */
export function summarize(checks) {
  const n = (level) => checks.filter((c) => c.level === level).length;
  const problems = n("Problem");
  const warnings = n("Warning");
  if (problems) return `${problems} problem${problems === 1 ? "" : "s"}${warnings ? ` and ${warnings} thing${warnings === 1 ? "" : "s"} to check` : ""}. It is not ready.`;
  if (warnings) return `Ready, with ${warnings} thing${warnings === 1 ? "" : "s"} to check.`;
  return "Ready. Nothing needs attention.";
}

/** "45 s", "12 min", "3.5 h", "2.0 days": the largest unit that keeps the number small. */
export function duration(seconds) {
  if (seconds == null || Number.isNaN(seconds)) return "";
  const s = Math.max(0, Math.round(seconds));
  if (s < 90) return `${s} s`;
  if (s < 5400) return `${Math.round(s / 60)} min`;
  if (s < 172800) return `${(s / 3600).toFixed(1)} h`;
  return `${(s / 86400).toFixed(1)} days`;
}

/** Seconds since an ISO time, as a duration; the server's times are UTC. */
export function since(iso, now = Date.now()) {
  if (!iso) return "";
  const t = new Date(/Z$|[+-]\d\d:\d\d$/.test(iso) ? iso : iso + "Z").getTime();
  return Number.isNaN(t) ? "" : duration((now - t) / 1000);
}

export const hours = (value) => (value == null ? "n/a" : `${Number(value).toFixed(1)} h`);
export const days = (value) => (value == null ? "n/a" : `${Number(value).toFixed(1)} days`);

export function percent(part, whole) {
  return whole ? `${Math.round((part / whole) * 100)}%` : "n/a";
}

/**
 * What the manual-baseline comparison says, without claiming more than it knows. Only jobs that had a baseline recorded are in it, and the text
 * says how many, because "saved 40 hours" from two jobs is not the same statement as from two hundred.
 */
export function timeSaved(stats) {
  if (!stats.jobsWithBaseline || stats.baselineManualHours == null || stats.activeHoursOnThoseJobs == null) {
    return { headline: "n/a", detail: "No completed job has a manual-time baseline recorded yet, so there is nothing to compare." };
  }

  const saved = stats.baselineManualHours - stats.activeHoursOnThoseJobs;
  const jobs = `${stats.jobsWithBaseline} completed job${stats.jobsWithBaseline === 1 ? "" : "s"} with a baseline`;
  return {
    headline: `${saved >= 0 ? "" : "-"}${Math.abs(saved).toFixed(1)} h`,
    detail: `${hours(stats.baselineManualHours)} estimated by hand against ${hours(stats.activeHoursOnThoseJobs)} of active time, over ${jobs}. An estimate: the baseline is a person's guess.`
  };
}

/** A progress fraction between 0 and 100, or null when the task does not know its total. */
export function progressPercent(done, total) {
  return total ? Math.min(100, Math.max(0, Math.round((done / total) * 100))) : null;
}

/** "Showing 200 of 913" when a list is a part of its total, and nothing when it is all of it. */
export function shownOf(shown, total, noun) {
  return shown < total ? `Showing ${shown.toLocaleString("en-US")} of ${total.toLocaleString("en-US")} ${noun}.` : "";
}

/** Task success rate over the runs that have finished, or null when none has. */
export function successRate(task) {
  const finished = task.succeeded + task.failed + task.cancelled;
  return finished ? Math.round((task.succeeded / finished) * 100) : null;
}
