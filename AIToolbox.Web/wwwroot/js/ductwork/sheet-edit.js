// One dialog for editing a sheet's details, used from the Review tab (where the sheet can be looked at) and from the Drawings tab.

import { h, field, select, dialog, toast } from "./util.js";
import { KINDS, outOfScopeReason, sheetChanges } from "./sheet-scope.js";

/** Opens the dialog. Resolves true if a change was saved. A sheet turned out of scope leaves Review's list, so the caller is told through `onSaved`. */
export async function editSheetDialog(ctx, sheet, { onSaved } = {}) {
  const f = {
    sheetNumber: h("input", { class: "form-control", value: sheet.sheetNumber || "", maxlength: 40 }),
    title: h("input", { class: "form-control", value: sheet.title || "", maxlength: 200 }),
    kind: select(KINDS, sheet.kind),
    discipline: h("input", { class: "form-control", value: sheet.discipline || "", maxlength: 20, placeholder: "Mechanical, Electrical, ..." }),
    inScope: h("input", { type: "checkbox", class: "form-check-input", checked: sheet.inScope })
  };
  const why = outOfScopeReason(sheet);
  const result = await dialog({
    title: `Edit ${sheet.sheetNumber || `page ${sheet.pageNo}`}`,
    body: h("div", {},
      h("div", { class: "dw-formgrid" },
        field("Sheet number", f.sheetNumber, "Detectors refer to a sheet by its number."), field("Title", f.title), field("Kind", f.kind),
        field("Discipline", f.discipline, "A discipline other than mechanical or HVAC leaves the page out of the takeoff when it is first read.")),
      h("label", { class: "form-check mt-2" }, f.inScope, " Include in takeoff"),
      h("div", { class: "small text-muted" }, why ? `Currently left out: ${why}.` : "Pages left out are skipped by detectors and are not reviewed or counted."),
      h("div", { class: "small text-muted" }, "Pages that are not included stay in this list on the Drawings tab and can be brought back at any time.")),
    actions: [{ label: "Cancel" }, { label: "Save", kind: "primary" }]
  });
  if (result !== "Save") return false;
  const body = sheetChanges(sheet, { sheetNumber: f.sheetNumber.value, title: f.title.value, kind: f.kind.value, discipline: f.discipline.value, inScope: f.inScope.checked });
  if (!Object.keys(body).length) { toast("Nothing changed.", "info"); return false; }
  const updated = await ctx.edit(() => ctx.api.patch(`/jobs/${ctx.jobId}/sheets/${sheet.sheetId}`, body), { ok: "Saved." });
  if (!updated) return false;
  ctx.invalidate("sheets");
  if (onSaved) await onSaved(updated);
  return true;
}
