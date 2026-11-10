// Which sheets are part of the takeoff, and why a sheet is not. Pure functions: no DOM and no network, so Node can test them.

export const KINDS = ["Plan", "Schedule", "Legend", "Notes", "Detail", "Riser", "Other"];

/** Sheets in document order: by file, then by page. */
export function sortSheets(sheets) {
  return [...sheets].sort((a, b) => (a.fileId === b.fileId ? a.pageNo - b.pageNo : String(a.fileId).localeCompare(String(b.fileId))));
}

/** The sheets Review offers. Out-of-scope ones are left out unless a person asks to see them. */
export function reviewSheets(all, showOutOfScope = false) {
  return sortSheets(showOutOfScope ? all : all.filter((s) => s.inScope));
}

/** Why a sheet is out of scope. The server says; this only fills in when an older response did not. Null while the sheet is in scope. */
export function outOfScopeReason(sheet) {
  if (sheet.inScope) return null;
  if (sheet.outOfScopeReason) return sheet.outOfScopeReason;
  if (sheet.duplicateOf) return "Identical to another page already on this job";
  return sheet.discipline && !/^(mech|hvac$)/i.test(sheet.discipline.trim()) ? `Not mechanical (${sheet.discipline.trim()})` : "Left out by a person";
}

/** "4 of 8 pages are out of scope: 4 not mechanical (Electrical)". Null when everything is in scope. */
export function scopeSummary(sheets) {
  const out = sheets.filter((s) => !s.inScope);
  if (!out.length) return null;
  const groups = new Map();
  for (const s of out) {
    const reason = outOfScopeReason(s);
    const label = reason.startsWith("Not mechanical (") ? `${reason.slice(16, -1)} (not mechanical)` : reason === "Identical to another page already on this job" ? "duplicate" : "left out by a person";
    groups.set(label, (groups.get(label) || 0) + 1);
  }
  const parts = [...groups].map(([label, n]) => `${n} ${label}`).join(", ");
  return `${out.length} of ${sheets.length} page${sheets.length === 1 ? " is" : "s are"} out of scope: ${parts}.`;
}

/** The body of a sheet PATCH holding only what changed, so an unchanged field is never rewritten and the audit trail stays honest. */
export function sheetChanges(sheet, form) {
  const body = {};
  const norm = (v) => (v ?? "").toString().trim();
  if (norm(form.sheetNumber) !== norm(sheet.sheetNumber)) body.sheetNumber = norm(form.sheetNumber);
  if (norm(form.title) !== norm(sheet.title)) body.title = norm(form.title);
  if (norm(form.discipline) !== norm(sheet.discipline)) body.discipline = norm(form.discipline);
  if (form.kind !== sheet.kind) body.kind = form.kind;
  if (Boolean(form.inScope) !== Boolean(sheet.inScope)) body.inScope = Boolean(form.inScope);
  return body;
}
