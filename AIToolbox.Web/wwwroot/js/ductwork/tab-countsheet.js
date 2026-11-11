// The count sheet: what was found, by building type, multiplied out, and the job totals. It is computed by the server and
// never typed in, so what is shown here, in the CSV and on paper cannot disagree. A person's own settings (a waste allowance, the packs chosen for a run) sit
// beside the counts and are estimates for information: they never change a count. A quantity that cannot be known yet is
// shown as "to be determined", never as zero, and the page says in plain words what is holding it up.

import { h, clear, badge, titleCase, fmtQty, fmtBytes, fmtDate, toCsv, download, toast } from "./util.js";
import { countSheetBlockers } from "./model.js";
import { areaCsvRows, areaNoteText, allowanceText, flagKind, flagText, flagTone, flaggedRunRows, overageText, packLengthText, packSizeText, subtotalText, parsePacks, parseWaste, totalsCsvRows, unacknowledgedFlags } from "./count-model.js";
import { chosenProductId, productSelect } from "./products-ui.js";
import { NEW_PRODUCT } from "./products-model.js";

const STATE_TEXT = {
  Known: null,
  MultiplierUnconfirmed: "Waiting for a confirmed multiplier",
  ItemUndetermined: "Item not decided yet",
  NotCounted: "Not counted"
};

export async function render(container, ctx) {
  const paint = async () => {
    const [sheet, reports, products] = await Promise.all([ctx.run(() => ctx.api.get(`/jobs/${ctx.jobId}/count-sheet`)), ctx.run(() => ctx.api.get(`/jobs/${ctx.jobId}/reports`)), ctx.products(true)]);
    clear(container);
    if (!sheet) { container.append(h("div", { class: "alert alert-danger" }, "The count sheet could not be built.")); return; }
    container.append(view(ctx, sheet, products || [], paint), issuedReports(ctx, reports || []));
  };

  await paint();
  return { refresh: paint };
}

function view(ctx, sheet, products, repaint) {
  const blockers = countSheetBlockers(sheet);
  const status = sheet.isFinal
    ? h("div", { class: "alert alert-success" }, h("strong", {}, "Final. "), "Every count is verified, every multiplier is confirmed and every question is answered.")
    : h("div", { class: "alert alert-warning" }, h("strong", {}, "Not final yet. "), blockers.length ? h("ul", { class: "mb-0" }, blockers.map((b) => h("li", {}, b))) : "Something is still open.");

  return h("div", {},
    h("div", { class: "d-flex justify-content-between align-items-center flex-wrap gap-2" },
      h("h2", { class: "mb-0" }, "Count sheet"),
      h("div", { class: "d-flex gap-2 dw-noprint" },
        h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", onclick: repaint }, "Refresh"),
        h("a", { class: "btn btn-outline-secondary btn-sm", href: ctx.api.url(`/jobs/${ctx.jobId}/reports/draft/xlsx`), title: "A draft of the count sheet as it is now, as an Excel file" }, "Download Excel"),
        h("a", { class: "btn btn-outline-secondary btn-sm", href: ctx.api.url(`/jobs/${ctx.jobId}/reports/draft/pdf`), title: "A draft of the count sheet as it is now, as a PDF" }, "Download PDF"),
        h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", onclick: () => { download(`count-sheet-${ctx.jobId}.csv`, csv(ctx, sheet)); toast("Downloaded.", "success", 2000); } }, "Download CSV"),
        h("button", { class: "btn btn-primary btn-sm", type: "button", onclick: () => window.print() }, "Print"))),
    h("p", { class: "text-muted small" }, "Extended quantity is the count in one building times how many buildings there are. Items are only added together when they are the same item in the same unit."),
    status,
    sheet.openFindings?.length ? openFindings(ctx, sheet) : null,
    sheet.blocks.map((b) => block(b)),
    totals(ctx, sheet, products, repaint),
    sheet.openItems?.length ? openItems(sheet) : null);
}

/** The reports made when the job was completed. They are the record of what was issued: they never change, and each says whether it was final. */
function issuedReports(ctx, reports) {
  if (!reports.length) {
    return h("div", { class: "dw-card dw-noprint" }, h("h3", {}, "Issued reports"), h("p", { class: "text-muted small mb-0" }, "Nothing has been issued yet. Excel, PDF and web page versions are made and kept when the job is completed. “Download Excel” and “Download PDF” above are drafts of the sheet as it is now."));
  }

  return h("div", { class: "dw-card dw-noprint" }, h("h3", {}, "Issued reports"),
    h("table", { class: "table table-sm align-middle mb-0" },
      h("thead", {}, h("tr", {}, ["File", "Version", "Final", "Made", "Size", ""].map((t) => h("th", {}, t)))),
      h("tbody", {}, reports.map((r) => h("tr", {},
        h("td", {}, r.fileName), h("td", {}, r.completionVersion), h("td", {}, r.isFinal ? badge("final", "success") : badge("not final", "warning")),
        h("td", { class: "small" }, `${fmtDate(r.generatedUtc)} by ${r.generatedBy}`), h("td", { class: "small" }, fmtBytes(r.bytes)),
        h("td", { class: "text-end" }, h("a", { class: "btn btn-outline-primary btn-sm", href: ctx.api.url(`/jobs/${ctx.jobId}/reports/${r.reportId}/download`) }, "Download")))))));
}

function block(b) {
  const mult = b.multiplierConfirmed ? badge(`× ${b.multiplier} confirmed`, "success") : b.multiplier != null ? badge(`× ${b.multiplier} suggested, not confirmed`, "warning") : badge("multiplier not set", "danger");
  return h("div", { class: "dw-card dw-countblock" },
    h("div", { class: "d-flex justify-content-between align-items-center" }, h("h3", {}, b.name), h("div", {}, b.isUnassigned ? badge("needs a building type", "warning") : mult)),
    b.multiplierEvidence && b.multiplierConfirmed ? h("div", { class: "small text-muted mb-1" }, `${titleCase(b.multiplierSource)}: ${b.multiplierEvidence}`) : null,
    b.lines.length ? h("table", { class: "table table-sm dw-counttable" },
      h("thead", {}, h("tr", {}, ["Item", "Size", "Tag", "Per building", "Multiplier", "Extended", ""].map((t, i) => h("th", { class: i >= 3 && i < 6 ? "text-end" : "" }, t)))),
      h("tbody", {}, b.lines.map((l) => line(l)))) : h("p", { class: "text-muted small" }, "Nothing counted for this building type yet."));
}

function line(l) {
  const note = STATE_TEXT[l.state];
  const counted = l.state === "Known";
  return h("tr", { class: l.state === "NotCounted" ? "text-muted" : "" },
    h("td", {}, l.type, l.category ? h("span", { class: "text-muted small ms-1" }, l.category) : null, l.manufacturer || l.model ? h("div", { class: "small text-muted" }, [l.manufacturer, l.model].filter(Boolean).join(" ")) : null),
    h("td", {}, l.size || ""), h("td", {}, l.tag || ""),
    h("td", { class: "text-end" }, boldNumber(`${fmtQty(l.quantityPerBuilding)} ${l.unit}`)),
    h("td", { class: "text-end" }, l.multiplier != null ? `× ${l.multiplier}` : ""),
    h("td", { class: "text-end" }, counted ? boldNumber(`${fmtQty(l.extendedQuantity)} ${l.unit}`) : h("span", { class: "text-muted" }, "TBD")),
    h("td", {}, [note ? badge(note, l.state === "NotCounted" ? "secondary" : "warning") : null, l.proposedCount ? badge(`${l.proposedCount} unverified`, "warning") : null, l.staleCount ? badge("recheck", "danger") : null,
      l.disposition !== "Included" ? badge(titleCase(l.disposition), "light") : null]));
}

/** Which lines have their runs open, kept across redraws so a person is not thrown out of the list they were working in. */
const openLines = new Set();

function totals(ctx, sheet, products, repaint) {
  if (!sheet.totals.length) return h("div", { class: "dw-card" }, h("h3", {}, "Job totals"), h("p", { class: "text-muted" }, "No totals yet."));
  const can = ctx.canChange;
  const unseen = unacknowledgedFlags(sheet);

  // A person's own settings, saved with the job. Each change is checked, audited, and redraws the sheet.
  const save = async (promiseFn, ok = "Saved.") => { if (await ctx.edit(promiseFn, { ok })) { ctx.invalidate("entities", "products"); await repaint(); } else await repaint(); };
  const saveDefaults = (body) => save(() => ctx.api.put(`/jobs/${ctx.jobId}/count-settings`, body));
  const box = (value, label, onChange, extra = {}) => {
    const el = h("input", { class: "form-control form-control-sm dw-narrow", type: "text", inputmode: "decimal", value, disabled: !can, "aria-label": label, ...extra });
    el.addEventListener("change", () => onChange(el.value, el));
    return el;
  };
  const defaultBox = box(String(sheet.settings.defaultWastePercent), "Default waste allowance", (text) => {
    const r = parseWaste(text);
    if (r.error) { toast(r.error, "error"); repaint(); return; }
    saveDefaults({ defaultWastePercent: r.value ?? 0 });
  });
  const flagBox = box(String(sheet.settings.leftoverFlagPercent), "Leftover percentage that earns a warning", (text) => {
    const r = parseWaste(text, 100);
    if (r.error || r.value === null) { toast(r.error || "Enter a percentage, for example 15.", "error"); repaint(); return; }
    saveDefaults({ leftoverFlagPercent: r.value });
  });

  const assign = async (t, productId) => {
    if (!t.entityIds) { toast("This line has too many items to change in one go. Choose the product on the Review tab instead.", "error", 7000); repaint(); return; }
    save(() => ctx.api.post(`/jobs/${ctx.jobId}/products/assign`, { entityIds: t.entityIds, productId }), productId === null ? "Product taken off." : "Product chosen.");
  };

  // One line of totals. In a subtotal area it is the same line, indented under the area's name; `scope` keeps each copy's open/closed run list apart.
  const lineRows = (t, scope = "", indent = false) => {
    const wasteBox = box(t.wasteIsDefault ? "" : String(t.wastePercent), `Waste allowance for ${t.type} ${t.size || ""}`, (text) => {
      const r = parseWaste(text);
      if (r.error) { toast(r.error, "error"); repaint(); return; }
      save(() => ctx.api.put(`/jobs/${ctx.jobId}/count-settings/lines`, { lineKey: t.lineKey, wastePercent: r.value }));
    }, { placeholder: `${t.wastePercent}`, title: t.wasteIsDefault ? "Using the job's default. Type a number to give this line its own." : "This line's own allowance. Clear the box to use the job's default again." });
    const productBox = productSelect(ctx, products, t.unit, t.productId ?? null, { onAdded: (p) => assign(t, p.productId) });
    productBox.disabled = !can;
    productBox.addEventListener("change", () => { if (productBox.value !== NEW_PRODUCT) assign(t, chosenProductId(productBox)); });

    const main = h("tr", { dataset: { totalLine: t.lineKey, ...(scope ? { area: scope } : {}) } },
      h("td", { class: indent ? "dw-indent" : "" }, t.type), h("td", {}, t.size || ""), h("td", {}, t.tag || ""),
      h("td", { class: "text-end" }, t.isComplete ? boldNumber(`${fmtQty(t.total)} ${t.unit}`) : h("span", {}, h("span", { class: "text-muted" }, `TBD (at least ${fmtQty(t.knownPart)} ${t.unit})`))),
      h("td", {}, h("div", { class: "d-flex align-items-center gap-1" }, wasteBox, "%")),
      h("td", { class: "text-end" }, allowanceText(t) || h("span", { class: "text-muted" }, "")),
      h("td", {}, productBox),
      h("td", { class: "text-end", dataset: { subtotal: "" } }, t.productName ? (t.packs == null ? h("span", { class: "text-muted" }, "TBD") : boldNumber(subtotalText(t))) : "", t.productName && t.packQuantity && packSizeText(t) ? h("div", { class: "small text-muted" }, packSizeText(t)) : null),
      h("td", { class: "text-end", dataset: { packLength: "" } }, t.productName && t.packs == null ? h("span", { class: "text-muted" }, "TBD") : boldNumber(packLengthText(t))),
      h("td", { class: "small" }, t.pendingBuildingTypes?.length ? `Multiplier for ${t.pendingBuildingTypes.join(", ")}` : t.proposedCount ? `${t.proposedCount} unverified` : "",
        t.unacknowledgedFlags ? h("div", {}, h("span", { class: "dw-flag dw-flag-leftover" }, "▲"), ` ${t.unacknowledgedFlags} to look at`) : null));
    if (!t.runs?.length) return [main];

    const runRows = t.runs.map((r) => runRow(ctx, r, t, can, save));
    const flagged = t.runs.filter((r) => flagKind(r)).length;
    const detail = h("tr", { class: "dw-runs-row" }, h("td", { colspan: 10 },
      h("details", { open: openLines.has(scope + t.lineKey), ontoggle: (ev) => { if (ev.target.open) openLines.add(scope + t.lineKey); else openLines.delete(scope + t.lineKey); }, dataset: { runs: t.lineKey } },
        h("summary", { class: "small" }, `${t.runs.length} traced run${t.runs.length === 1 ? "" : "s"}${flagged ? `, ${flagged} flagged` : ""}: packs for each`),
        h("table", { class: "table table-sm dw-runtable mt-1" },
          h("thead", {}, h("tr", {}, ["Building type", "Length", "Packs", "Pack length", "Overage", ""].map((x, i) => h("th", { class: i >= 1 && i <= 3 ? "text-end" : "" }, x)))), h("tbody", {}, runRows)))));
    return [main, detail];
  };

  const rows = sheet.totals.flatMap((t) => lineRows(t));
  // Each subtotal area: a named band, then the same lines for the items inside it. Those items are in the job totals above as well.
  for (const area of sheet.areaSubtotals || []) {
    rows.push(h("tr", { class: "dw-area-band", dataset: { areaBand: area.regionId } }, h("td", { colspan: 10 },
      h("strong", {}, `Subtotal area: ${area.label}`), ` (sheet ${area.sheetLabel}). `, h("span", { class: "text-muted" }, "These items are also in the job totals above."))));
    if (!area.totals.length) rows.push(h("tr", {}, h("td", { colspan: 10, class: "dw-indent text-muted small" }, "Nothing counted inside this area.")));
    for (const t of area.totals) rows.push(...lineRows(t, area.regionId + "|", true));
  }

  return h("div", { class: "dw-card", dataset: { totals: "" } },
    h("h3", {}, "Job totals"),
    h("p", { class: "text-muted small" }, "The counts never change. The waste allowance, packs and flags beside them are estimates from the settings below, for information. A run is rounded up to whole packs unless you set its packs yourself; a pack count too low to make the run is flagged red, and a lot of leftover is flagged orange. Accept a flag to turn it grey: it comes back if anything it depends on changes."),
    h("div", { class: "d-flex flex-wrap align-items-center gap-3 mb-2 dw-noprint" },
      h("label", { class: "d-flex align-items-center gap-1 small" }, "Default waste allowance", defaultBox, "%"),
      h("label", { class: "d-flex align-items-center gap-1 small" }, "Warn when more than", flagBox, "% of the last pack is left over")),
    (sheet.areaNotes || []).length ? h("ul", { class: "small text-muted", dataset: { areaNotes: "" } }, sheet.areaNotes.map((n) => h("li", {}, areaNoteText(n)))) : null,
    unseen ? h("div", { class: "alert alert-warning py-1 px-2 small", dataset: { unseenFlags: "" } }, h("span", { class: "dw-flag dw-flag-leftover" }, "▲"), ` ${unseen} run${unseen === 1 ? "" : "s"} with a pack flag nobody has looked at.`) : null,
    h("div", { class: "table-responsive" }, h("table", { class: "table table-sm dw-counttable align-middle" },
      h("thead", {}, h("tr", {}, ["Item", "Size", "Tag", "Total", "Waste", "With allowance", "Product", "Subtotal", "Extended total", "Holding it up"].map((t, i) => h("th", { class: i === 3 || i === 5 || i === 7 || i === 8 ? "text-end" : "" }, t)))),
      h("tbody", {}, rows))));
}

/** A quantity with its unit of measure: the number in bold, the unit (and anything after it) in the normal weight. */
function boldNumber(text) {
  const at = text.indexOf(" ");
  return at < 0 ? h("strong", {}, text) : [h("strong", {}, text.slice(0, at)), text.slice(at)];
}

/** One run in a line's list: its length, its packs (editable), what is left over, and its flag with a way to accept it. */
function runRow(ctx, run, line, can, save) {
  const tone = flagTone(run);
  const patch = (body, ok) => save(() => ctx.api.patch(`/jobs/${ctx.jobId}/entities/${run.entityId}`, { expectedRevision: run.revision, ...body }), ok);
  const packs = h("input", {
    class: "form-control form-control-sm dw-narrow text-end", type: "text", inputmode: "numeric", value: run.packsOverridden ? String(run.packs) : "", placeholder: String(run.packs), disabled: !can,
    "aria-label": `Packs for the run of ${fmtQty(run.length)} ${line.unit} in ${run.buildingType}`, title: run.packsOverridden ? "Your number. Clear the box to round up again." : "Rounded up. Type a number to choose your own, lower or higher."
  });
  packs.addEventListener("change", () => {
    const r = parsePacks(packs.value);
    if (r.error) { toast(r.error, "error"); save(async () => true); return; }
    patch(r.value === null ? { clearPacksOverride: true } : { packsOverride: r.value }, r.value === null ? "Rounded up again." : "Saved.");
  });
  const action = tone
    ? h("button", {
      class: "btn btn-outline-secondary btn-sm", type: "button", disabled: !can, dataset: { flagAction: run.acknowledged ? "reopen" : "accept" },
      title: run.acknowledged ? "Show this flag again" : "I have seen this and it is fine: turn the flag grey",
      onclick: () => patch(run.acknowledged ? { clearPackFlagAck: true } : { packFlagAck: run.flagSignature }, run.acknowledged ? "Flag shown again." : "Accepted.")
    }, run.acknowledged ? "Show again" : "Accept")
    : null;
  return h("tr", { dataset: { run: run.entityId, flag: tone } },
    h("td", {}, run.buildingType), h("td", { class: "text-end" }, `${fmtQty(run.length)} ${line.unit}`), h("td", { class: "text-end" }, packs),
    h("td", { class: "text-end", dataset: { runPackLength: "" } }, `${fmtQty(run.supplied)} ${line.unit}`),
    h("td", {}, tone ? [h("span", { class: `dw-flag dw-flag-${tone}`, title: flagText(run, line.unit) }, "▲"), ` ${flagText(run, line.unit)}`, run.acknowledged ? h("span", { class: "text-muted small ms-1" }, "(accepted)") : null] : h("span", { class: "text-muted small" }, overageText(run, line.unit))),
    h("td", { class: "text-end" }, action));
}

function openItems(sheet) {
  return h("div", { class: "dw-card" },
    h("h3", {}, "Still to be determined"),
    h("p", { class: "text-muted small" }, "These are listed but never added into a total until they are decided."),
    h("table", { class: "table table-sm" }, h("tbody", {}, sheet.openItems.map((o) => h("tr", {}, h("td", {}, o.buildingType), h("td", {}, [o.type, o.size, o.tag].filter(Boolean).join(" ")), h("td", {}, `${fmtQty(o.quantity)} ${o.unit}`), h("td", { class: "text-muted small" }, o.reason))))));
}

function openFindings(ctx, sheet) {
  return h("div", { class: "dw-card" },
    h("h3", {}, "Unanswered questions"),
    h("ul", {}, sheet.openFindings.map((f) => h("li", {}, f.item ? h("strong", {}, `${f.item}: `) : null, f.question))),
    h("a", { class: "btn btn-outline-primary btn-sm dw-noprint", href: "#/findings" }, "Answer them"));
}

function csv(ctx, sheet) {
  const rows = [["Building type", "Multiplier", "Multiplier confirmed", "Item", "Size", "Tag", "Unit", "Per building", "Extended", "Status", "Decision"]];
  for (const b of sheet.blocks) for (const l of b.lines) {
    rows.push([b.name, b.multiplier ?? "", b.multiplierConfirmed ? "yes" : "no", l.type, l.size ?? "", l.tag ?? "", l.unit, l.quantityPerBuilding, l.state === "Known" ? l.extendedQuantity : "TBD", titleCase(l.state), titleCase(l.disposition)]);
  }

  rows.push([]);
  rows.push(["Job totals"]);
  rows.push(...totalsCsvRows(sheet));
  rows.push(...areaCsvRows(sheet));
  const flagged = flaggedRunRows(sheet);
  if (flagged.length) {
    rows.push([]);
    rows.push(["Runs to look at (estimates from this job's settings, for information)"]);
    rows.push(["Item", "Size", "Building type", "Length per building", "Packs per building", "Packs for the job", "Left over", "Status"]);
    rows.push(...flagged);
  }
  rows.push([]);
  rows.push([sheet.isFinal ? "FINAL" : "NOT FINAL: " + countSheetBlockers(sheet).join(" ")]);
  return toCsv(rows);
}
