// What the Drawings tab does about reading the sheets of a file, apart from the page so the decisions can be tested.
//
// A worker reads each page's title block (number, title, discipline, kind, views) with the identify-sheets task. It only reads pages that are not recorded yet, so
// nothing may record placeholders first: a page the browser had already written down as an unnamed "Plan" would never be read properly. After a file is stored the
// page asks for that task itself, once, and then watches it.

const ACTIVE = new Set(["Queued", "Running"]);
export const TASK_TYPE = "identify-sheets";
export const MAX_ATTEMPTS = 2;

/** The files that have no sheets recorded and are not copies of a file already on the job (a copy is read once, as its original). */
export function filesNeedingSheets(files, sheets) {
  const has = new Set((sheets || []).map((s) => s.fileId));
  return (files || []).filter((f) => !f.duplicateOf && !has.has(f.fileId));
}

/**
 * What to do next about reading sheets.
 * @param unread files with no sheets (filesNeedingSheets)
 * @param tasks the job's tasks
 * @param queuedByThisPage how many times this page has asked for the task for the current set of files
 * @returns { action: "done" | "wait" | "queue" | "give-up", task, message }
 */
export function nextStep(unread, tasks, queuedByThisPage) {
  if (!unread.length) return { action: "done" };
  const mine = (tasks || []).filter((t) => t.taskType === TASK_TYPE).sort((a, b) => b.processingTaskId - a.processingTaskId);
  const active = mine.find((t) => ACTIVE.has(t.status));
  if (active) return { action: "wait", task: active, message: waitingText(active, unread.length) };

  const last = mine[0];
  if (queuedByThisPage >= MAX_ATTEMPTS) {
    return { action: "give-up", task: last, message: last?.status === "Failed" && last.errorMessage ? last.errorMessage : "Reading finished, but no sheets were recorded for these files." };
  }

  return { action: "queue" };
}

function waitingText(task, count) {
  const noun = count === 1 ? "file" : "files";
  if (task.status === "Queued") return `Waiting for a worker to read the sheets of ${count} ${noun}…`;
  const pct = task.progressTotal ? ` (${Math.min(100, Math.round((task.progressDone / task.progressTotal) * 100))}%)` : "";
  return `Reading the sheets of ${count} ${noun}${pct}…${task.progressMessage ? ` ${task.progressMessage}` : ""}`;
}
