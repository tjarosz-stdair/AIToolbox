// The informational side of the count sheet: waste allowance, packs and the flags on a run's rounding. Pure functions: no DOM and no network, so Node can test them.
// None of this changes a counted quantity. It is an estimate from a person's own settings, shown beside the count.

/** "leftover", "short" or "" for a run. */
export function flagKind(run) {
  return run.flag === "Leftover" ? "leftover" : run.flag === "Short" ? "short" : "";
}

/** What the flag says, in plain words. `unit` (for example "LF") goes after the lengths when given. */
export function flagText(run, unit = "") {
  if (run.flag === "Short") return `Short: ${run.packs} pack${run.packs === 1 ? "" : "s"} (${fmt(run.supplied)}) do not cover ${fmt(run.required)}`;
  if (run.flag === "Leftover") return overageText(run, unit);
  return "";
}

/** What is left of the packs bought for a run, as a length and as a share of the pack total: "Overage: 9.42 LF (18.5% of pack total)". */
export function overageText(run, unit = "") {
  return `Overage: ${fmt(run.leftover)}${unit ? " " + unit : ""} (${fmt(run.leftoverPercent, 1)}% of pack total)`;
}

/** A product bought one at a time: no pack to describe. */
export function soldEach(t) {
  return t.packUnit === "EA" && Number(t.packQuantity) === 1;
}

/** A line's subtotal with its unit of measure: "7 PK" for packs, "12 EA" for a product bought one at a time. "TBD" while it is to be determined, "" with no product. */
export function subtotalText(t) {
  if (!t.productName) return "";
  if (t.packs == null) return "TBD";
  return `${t.packs} ${soldEach(t) ? "EA" : "PK"}`;
}

/** The conversion under a subtotal: "25 LF/pack". Nothing for a product bought one at a time, whose unit is already beside the number. */
export function packSizeText(t) {
  return soldEach(t) ? "" : `${fmt(t.packQuantity)} ${t.packUnit}/pack`;
}

/** The length of pack bought for a line: packs times the pack size ("TBD" while the packs are to be determined, "" with no product). */
export function packLengthText(t) {
  if (!t.productName) return "";
  if (t.packs == null) return "TBD";
  return `${fmt(t.packs * (t.packQuantity ?? 0))} ${t.packUnit ?? ""}`.trim();
}

/** The colour of a flag: orange or red while nobody has looked at it, grey once a person has accepted it. */
export function flagTone(run) {
  if (!flagKind(run)) return "";
  if (run.acknowledged) return "ack";
  return run.flag === "Short" ? "short" : "leftover";
}

/** How many flagged runs nobody has acknowledged, across the totals. */
export function unacknowledgedFlags(sheet) {
  return (sheet.totals || []).reduce((n, t) => n + (t.unacknowledgedFlags || 0), 0);
}

/** A waste allowance typed into a box. Empty means "use the job's default". Returns { value } (a number, or null for the default) or { error }. */
export function parseWaste(text, max = 200) {
  const raw = String(text ?? "").trim().replace(/%$/, "").trim();
  if (raw === "") return { value: null };
  const n = Number(raw);
  if (!Number.isFinite(n)) return { error: "Enter a percentage, for example 10." };
  if (n < 0 || n > max) return { error: `A waste allowance must be between 0 and ${max}%.` };
  return { value: Math.round(n * 100) / 100 };
}

/** The number of packs typed into a box. Empty means "as many as it takes" (the rounded-up default). Returns { value } (a whole number, or null for the default) or { error }. */
export function parsePacks(text) {
  const raw = String(text ?? "").trim();
  if (raw === "") return { value: null };
  const n = Number(raw);
  if (!Number.isInteger(n)) return { error: "Enter a whole number of packs." };
  if (n < 0 || n > 100000) return { error: "The number of packs must be between 0 and 100,000." };
  return { value: n };
}

export function allowanceText(t, unit = t.unit) {
  if (!t.wastePercent) return "";
  return t.countedWithAllowance == null ? "TBD" : `${fmt(t.countedWithAllowance)} ${unit}`;
}

export function packsText(t) {
  if (!t.productName) return "";
  return t.packs == null ? "TBD" : String(t.packs);
}

/** The rows of the totals in the CSV, with the allowance and packs beside the count. */
export function totalsCsvRows(sheet, totals = sheet.totals) {
  const rows = [["Item", "Size", "Tag", "Unit", "Total", "Complete", "Waste %", "Total with allowance (estimate)", "Product", "Subtotal (estimate)", "Extended total (estimate)"]];
  for (const t of totals || [])
    rows.push([t.type, t.size ?? "", t.tag ?? "", t.unit, t.isComplete ? t.total : "TBD", t.isComplete ? "yes" : "no", t.wastePercent || "", t.wastePercent ? (t.countedWithAllowance ?? "TBD") : "", t.productName ?? "", t.productName ? (t.packs ?? "TBD") : "", packLengthText(t)]);
  return rows;
}

/** Each subtotal area in the CSV: its name, then the same columns as the job totals. */
export function areaCsvRows(sheet) {
  const rows = [];
  for (const a of sheet.areaSubtotals || []) {
    rows.push([]);
    rows.push([`Subtotal area: ${a.label} (sheet ${a.sheetLabel}). These items are also in the job totals above.`]);
    rows.push(...totalsCsvRows(sheet, a.totals));
  }
  return rows;
}

/** What a marked area did to the count, in words. */
export function areaNoteText(n) {
  if (n.kind === "Exclude") return `Area left out of the count on sheet ${n.sheetLabel} (${n.reason}): ${n.items} item${n.items === 1 ? "" : "s"} not counted.`;
  if (n.kind === "Include") return `Count-only area on sheet ${n.sheetLabel}: ${n.items} item${n.items === 1 ? "" : "s"} outside it not counted.`;
  return `Subtotal area "${n.label}" on sheet ${n.sheetLabel}: ${n.items} item${n.items === 1 ? "" : "s"} inside it.`;
}

/** Runs with a flag, one row each, for the CSV. */
export function flaggedRunRows(sheet) {
  const rows = [];
  for (const t of sheet.totals || [])
    for (const r of t.runs || [])
      if (flagKind(r)) rows.push([t.type, t.size ?? "", r.buildingType, r.length, r.packs, r.packsTotal ?? "TBD", flagText(r, t.unit),r.acknowledged ? "Accepted" : "Needs a look"]);
  return rows;
}

function fmt(n, places = 2) {
  const v = Number(n);
  return Number.isInteger(v) ? String(v) : v.toFixed(places).replace(/0+$/, "").replace(/\.$/, "");
}
