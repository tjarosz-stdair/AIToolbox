// Review: the sheet viewer with the items the detector found, a tree of everything by building type, and a panel for the
// item you are looking at. A person verifies or rejects what was found, corrects it, adds what was missed, decides what to
// do about it, and takes any of it back. Nothing a detector proposes counts as checked until a person says so.

import { h, clear, append as appendKids, field, select, badge, titleCase, toast, dialog, promptDialog, confirmDialog, pct, fmtDate, fmtQty, debounce } from "./util.js";
import { SheetViewer } from "./viewer.js";
import { openPdf } from "./pdfpages.js";
import * as model from "./model.js";
import * as geo from "./geometry.js";
import { truncationNotice } from "./paging.js";
import { reviewSheets, outOfScopeReason } from "./sheet-scope.js";
import { editSheetDialog } from "./sheet-edit.js";
import { applyHidden, describeLayers, loadHidden, saveHidden, setLayer } from "./layers.js";
import { productSelect, chosenProductId } from "./products-ui.js";
import { packLabel } from "./products-model.js";
import * as rl from "./run-layers.js";
import * as reg from "./registers.js";

const UNITS = ["EA", "LF", "SF"];

export async function render(container, ctx) {
  const [sheetsAll, entities, types, products, runLayers] = await Promise.all([ctx.sheets(true), ctx.entities(true), ctx.buildingTypes(true), ctx.products(true), ctx.runLayers(true)]);
  // A sheet that was left out of the takeoff is not offered here, unless a person asked to see it or opened it by name (from the Drawings tab).
  const route = (location.hash.match(/^#\/review\/([^/]+)(?:\/calibrate\/([^/]+))?/) || []);
  const showOutOfScope = sheetsAll.some((s) => s.sheetId === route[1] && !s.inScope);
  const sheets = reviewSheets(sheetsAll, showOutOfScope);

  const st = {
    ctx, sheets, allSheets: sheetsAll, entities, types, products, showOutOfScope, runLayers: runLayers || [], hiddenRunLayers: rl.loadHiddenRunLayers(ctx.jobId),
    sheetId: null, selectedId: null, selection: new Set(), expanded: new Set(),
    filter: { statuses: new Set(), dispositions: new Set(), minConfidence: null, text: "", showRejected: false, thisSheetOnly: true },
    advance: true, tool: "select", calibrateViewId: null, viewer: null
  };

  st.sheetId = sheets.find((s) => s.sheetId === route[1])?.sheetId || sheets.find((s) => model.entitiesForSheet(entities, s).length)?.sheetId || sheets[0]?.sheetId || null;
  st.calibrateViewId = route[2] || null;

  if (!sheets.length) {
    container.append(h("div", { class: "dw-card" }, h("h2", {}, "Nothing to review yet"), h("p", { class: "text-muted" }, sheetsAll.length
      ? `${sheetsAll.length} page${sheetsAll.length === 1 ? " is" : "s are"} on this job, but none is included in the takeoff. Include a page on the Drawings tab and it appears here.`
      : "Upload drawings and run detection first. Sheets that are in scope appear here.")));
    return {};
  }

  const els = {
    top: h("div", { class: "dw-review-top" }),
    tree: h("div", { class: "dw-tree" }),
    filters: h("div", { class: "dw-filters" }),
    stage: h("div", { class: "dw-stage" }),
    panel: h("div", { class: "dw-itempanel" })
  };
  els.notice = h("div", { class: "dw-truncation" });
  // Each side pane has a header button that collapses it to a thin rail; the rail's button brings it back.
  const paneHead = (text, name, arrow) => h("div", { class: "dw-panehead" }, h("span", {}, text),
    h("button", { class: "btn btn-sm btn-outline-secondary py-0", type: "button", dataset: { [`collapse${name}`]: "" }, title: `Hide the ${text.toLowerCase()} pane to give the drawing more room`, "aria-label": `Hide ${text}`, onclick: () => togglePane(name === "Left" ? "left" : "panel") }, arrow));
  const paneRail = (text, name, arrow) => h("button", { class: "dw-rail", type: "button", dataset: { [`expand${name}`]: "" }, title: `Show the ${text.toLowerCase()} pane`, "aria-label": `Show ${text}`, onclick: () => togglePane(name === "Left" ? "left" : "panel") },
    h("span", { class: "dw-rail-arrow" }, arrow), h("span", { class: "dw-rail-text" }, text));
  const left = h("div", { class: "dw-left" }, paneRail("Items", "Left", "▶"), paneHead("Items", "Left", "◀"), els.filters, els.tree);
  const center = h("div", { class: "dw-center" }, els.top, els.stage);
  const right = h("div", { class: "dw-right" }, paneRail("Details", "Panel", "◀"), paneHead("Details", "Panel", "▶"), els.panel);
  els.review = h("div", { class: "dw-review" }, left, center, right);
  els.wrap = h("div", { class: "dw-reviewwrap" }, els.notice, els.review);
  container.append(els.wrap);

  // ---- layout: collapsible panes and full screen (the pane choices are remembered per browser)
  const put = (el, ...kids) => appendKids(el, kids);
  const paneKey = (name) => `dw-review-hide-${name}`;
  const readPane = (name) => { try { return localStorage.getItem(paneKey(name)) === "1"; } catch { return false; } };
  const writePane = (name, on) => { try { localStorage.setItem(paneKey(name), on ? "1" : "0"); } catch { /* remembering is a convenience */ } };
  st.hideLeft = readPane("left");
  st.hidePanel = readPane("panel");
  st.fullScreen = false;
  const exitFs = h("button", { class: "dw-fs-exit btn btn-dark btn-sm", type: "button", title: "Exit full screen (Esc)", dataset: { exitFullScreen: "" }, onclick: () => setFullScreen(false) }, "✕ Exit full screen");
  els.wrap.append(exitFs);
  applyLayout(); // pane choices remembered from last time

  function applyLayout() {
    els.wrap.classList.toggle("dw-fs", st.fullScreen);
    els.review.classList.toggle("dw-noleft", st.hideLeft);
    els.review.classList.toggle("dw-nopanel", st.hidePanel);
    els.review.querySelector(".dw-left").classList.toggle("dw-collapsed", st.hideLeft);
    els.review.querySelector(".dw-right").classList.toggle("dw-collapsed", st.hidePanel);
    document.body.classList.toggle("dw-fs-lock", st.fullScreen);
    // The viewer's resize observer redraws at the new size and keeps the person's zoom and position.
  }

  function setFullScreen(on) { st.fullScreen = on; applyLayout(); paintTop(); }
  function togglePane(name) {
    if (name === "left") { st.hideLeft = !st.hideLeft; writePane("left", st.hideLeft); }
    else { st.hidePanel = !st.hidePanel; writePane("panel", st.hidePanel); }
    applyLayout();
  }

  st.viewer = new SheetViewer(els.stage, {
    onSelect: (id, { additive } = {}) => selectItem(id, { additive }),
    onTool: (ev) => handleTool(ev),
    // The scale a run is measured at is that of the view its first point is in.
    traceRatio: (point) => geo.viewAt(currentSheet()?.views, point)?.scaleRatio || null
  });

  // ---- derived views of the data

  const filtered = () => model.filterEntities(st.entities, { ...st.filter, statuses: st.filter.statuses, dispositions: st.filter.dispositions });
  const currentSheet = () => st.sheets.find((s) => s.sheetId === st.sheetId) || null;
  const visibleEntities = () => {
    const all = filtered();
    const sheet = currentSheet();
    return st.filter.thisSheetOnly && sheet ? model.entitiesForSheet(all, sheet) : all;
  };
  const selected = () => st.entities.find((e) => e.publicId === st.selectedId) || null;

  const setEntities = (list) => {
    st.entities = list;
    ctx.cache.entities = Promise.resolve(list);
  };

  const applyUpdated = (updated) => {
    setEntities(model.replaceEntity(st.entities, updated));
    paintAll();
  };

  // ---- the viewer

  const docs = (ctx.cache.docs ||= new Map());
  const docFor = (fileId) => {
    if (!docs.has(fileId)) docs.set(fileId, openPdf(ctx.boot, { url: ctx.api.url(`/jobs/${ctx.jobId}/files/${fileId}/content?inline=true`) }));
    return docs.get(fileId);
  };

  // PDF layers: hide the ones a person does not want to see (for example marks another tool added). Remembered by name in this browser.
  const hiddenLayers = loadHidden();
  const useLayersOf = async (doc, fileId) => {
    if (st.layers?.fileId === fileId) return;
    let config = null;
    try { config = await doc.getOptionalContentConfig(); } catch { config = null; }
    const list = config ? applyHidden(config, hiddenLayers) : [];
    st.layers = { fileId, config, list };
    st.viewer.setOptionalContent(list.length ? config : null);
    paintTop();
  };

  const toggleLayer = (layer, visible) => {
    st.layers.list = setLayer(st.layers.config, hiddenLayers, layer, visible);
    saveHidden(hiddenLayers);
    st.viewer.setOptionalContent(st.layers.config);
    paintTop();
  };

  let shown = null;
  const showSheet = async (sheetId, { keepSelection = true } = {}) => {
    st.sheetId = sheetId;
    const sheet = currentSheet();
    if (!sheet) return;
    history.replaceState(null, "", `#/review/${sheet.sheetId}`);
    paintTop();
    if (!keepSelection) st.selectedId = null;
    try {
      const doc = await docFor(sheet.fileId);
      if (st.sheetId !== sheetId) return;
      await useLayersOf(doc, sheet.fileId);
      if (st.sheetId !== sheetId) return;
      const page = await doc.getPage(sheet.pageNo);
      if (st.sheetId !== sheetId) return;
      await st.viewer.showPage(page);
      shown = sheetId;
    } catch (e) {
      st.viewer.clearPage();
      toast(`The drawing could not be shown: ${e.message || e}`, "error");
    }

    paintViewerItems();
    paintTree();
    paintPanel();
    if (st.selectedId) st.viewer.select(st.selectedId, { focus: true });
  };

  const viewerItems = () => {
    const sheet = currentSheet();
    if (!sheet) return [];
    const byBoot = reg.registersByBoot(st.entities);
    return model.entitiesForSheet(filtered(), sheet).filter((e) => e.box && !e.parentId && rl.isShown(e, st.hiddenRunLayers)).map((e) => ({
      id: e.publicId, box: e.box, path: e.path || null, color: rl.colorOf(st.runLayers, e), status: model.statusKey(e), dashed: e.disposition === "TBD" || e.disposition === "Excluded" || e.disposition === "FactoryFurnished",
      registers: reg.isBoot(e) ? reg.marksFor(e, byBoot) : null,
      label: e.path ? `${e.type}${e.size ? " " + e.size : ""} ${fmtQty(e.quantity)} ft` : `${e.type}${e.size ? " " + e.size : ""}${reg.isBoot(e) && byBoot.has(e.publicId) ? " + register" : ""}`,
      tip: `${model.itemLabel(e)} · ${e.reviewStatus}${e.disposition !== "Included" ? " · " + titleCase(e.disposition) : ""} · ${pct(e.confidence)}`
    }));
  };

  const paintViewerItems = () => {
    st.viewer.setItems(viewerItems());
    const sheet = currentSheet();
    st.viewer.setRegions((sheet?.regions || []).map((r) => ({ kind: r.kind, polygon: r.polygon, label: r.kind === "Subtotal" ? r.label : null })));
    st.viewer.setViews((sheet?.views || []).map((v) => ({ label: geo.viewLabel(v), polygon: v.polygon })), st.showViews !== false);
    st.viewer.select(st.selectedId);
  };

  // ---- selecting

  const selectItem = async (id, { additive = false, focus = false } = {}) => {
    if (additive && id) {
      st.selection.has(id) ? st.selection.delete(id) : st.selection.add(id);
      paintTree();
      paintToolbarCount();
      return;
    }

    st.selectedId = id;
    if (id) {
      const entity = selected();
      const sheet = entity ? model.sheetOf(entity, st.sheets) : null;
      if (sheet && sheet.sheetId !== st.sheetId) { await showSheet(sheet.sheetId); }
      st.viewer.select(id, { focus: focus || !geoVisible(entity) });
      expandTo(entity);
    } else {
      st.viewer.select(null);
    }

    paintTree();
    paintPanel();
  };

  const geoVisible = (e) => {
    if (!e?.box) return true;
    const v = st.viewer.view;
    const r = geo.boxToScreen(v, e.box);
    return r.x >= 0 && r.y >= 0 && r.x + r.w <= st.viewer.width && r.y + r.h <= st.viewer.height;
  };

  const expandTo = (e) => {
    if (!e) return;
    st.expanded.add(`bt:${model.buildingKey(e)}`);
    st.expanded.add(`g:${model.buildingKey(e)}:${[e.type, e.size ?? "", e.tag ?? ""].join("|")}`);
  };

  const queue = () => visibleEntities();
  const step = (dir) => { const next = model.stepItem(queue(), st.selectedId, dir); if (next) selectItem(next.publicId, { focus: true }); };
  const nextProposal = () => {
    const q = queue();
    const i = q.findIndex((e) => e.publicId === st.selectedId);
    const after = [...q.slice(i + 1), ...q.slice(0, Math.max(i, 0))].find((e) => e.reviewStatus === "Proposed" && e.publicId !== st.selectedId);
    return after || null;
  };

  // ---- actions on items

  const review = async (entity, status, reason = null) => {
    const updated = await ctx.edit(() => ctx.api.put(`/jobs/${ctx.jobId}/entities/${entity.publicId}/review`, { status, expectedRevision: entity.revision, reason }));
    if (!updated) return;
    const nxt = st.advance && status !== "Proposed" ? nextProposal() : null;
    applyUpdated(updated);
    if (nxt) selectItem(nxt.publicId, { focus: true });
  };

  const bulk = async (status, ids) => {
    if (!ids.length) { toast("Choose some items first.", "error"); return; }
    let reason = null;
    if (status === "Rejected") { reason = await promptDialog(`Reject ${ids.length} item(s)? Say why, so it can be explained later.`, { title: "Reject items", required: false, placeholder: "Optional reason", ok: "Reject" }); if (reason === null) return; }
    const result = await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/entities/review`, { entityIds: ids, status, reason }));
    if (!result) return;
    toast(`${result.changed} item(s) ${status === "Verified" ? "verified" : status === "Rejected" ? "rejected" : "reopened"}.`, "success", 3000);
    st.selection.clear();
    setEntities(await ctx.entities(true));
    paintAll();
  };

  const undo = async (entity) => {
    const updated = await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/entities/${entity.publicId}/undo`));
    if (updated) applyUpdated(updated);
  };

  const undoMine = async () => {
    const updated = await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/undo`));
    if (!updated) return;
    applyUpdated(updated);
    toast("Took back your last change.", "success", 2500);
    selectItem(updated.publicId, { focus: true });
  };

  const setDisposition = async (entity) => {
    const sel = select([["Included", "Count it"], ["Excluded", "Leave it out"], ["FactoryFurnished", "Furnished by the factory"], ["TBD", "Not decided yet"]], entity.disposition);
    const reason = h("input", { class: "form-control", value: entity.dispositionReason || "", maxlength: 400, placeholder: "Why" });
    const row = field("Reason", reason, "Needed for leaving an item out or marking it factory-furnished.");
    const toggle = () => { row.hidden = !["Excluded", "FactoryFurnished"].includes(sel.value); };
    sel.addEventListener("change", toggle);
    toggle();
    const result = await dialog({
      title: "What should happen to this item?", body: h("div", {}, field("Decision", sel), row),
      actions: [{ label: "Cancel" }, { label: "Save", kind: "primary", validate: () => (["Excluded", "FactoryFurnished"].includes(sel.value) && !reason.value.trim() ? "A reason is needed." : null) }]
    });
    if (result !== "Save") return;
    const updated = await ctx.edit(() => ctx.api.put(`/jobs/${ctx.jobId}/entities/${entity.publicId}/disposition`, { disposition: sel.value, expectedRevision: entity.revision, reason: reason.value.trim() || null }));
    if (updated) applyUpdated(updated);
  };

  const editItem = async (entity) => {
    const f = {
      type: h("input", { class: "form-control", value: entity.type, maxlength: 100 }),
      size: h("input", { class: "form-control", value: entity.size || "", maxlength: 100, disabled: Boolean(entity.parentId && entity.sizeFollowsParent) }),
      follow: h("input", { type: "checkbox", class: "form-check-input", checked: Boolean(entity.sizeFollowsParent) }),
      tag: h("input", { class: "form-control", value: entity.tag || "", maxlength: 100 }),
      quantity: h("input", { class: "form-control", type: "number", min: "0", step: "any", value: entity.quantity, disabled: Boolean(entity.path || entity.parentId), title: entity.path ? "Measured from the line. Use Trace again to change it." : "" }),
      unit: select(UNITS, entity.unit, { disabled: Boolean(entity.path) }),
      category: h("input", { class: "form-control", value: entity.category || "", maxlength: 100 }),
      manufacturer: h("input", { class: "form-control", value: entity.manufacturer || "", maxlength: 100 }),
      model: h("input", { class: "form-control", value: entity.model || "", maxlength: 100 }),
      partCode: h("input", { class: "form-control", value: entity.customerPartCode || "", maxlength: 100 }),
      building: select(model.buildingOptions(st.types), model.buildingValue(entity), { disabled: Boolean(entity.parentId) }),
      product: productSelect(ctx, st.products, entity.unit, entity.jobProductId ?? null),
      layer: select(rl.layerOptions(st.runLayers, null), entity.runLayerId ?? ""),
      reason: h("input", { class: "form-control", maxlength: 400, placeholder: "Optional note on why" })
    };
    f.follow.addEventListener("change", () => { f.size.disabled = f.follow.checked; });
    const result = await dialog({
      title: "Correct this item", wide: true,
      body: h("div", { class: "dw-formgrid" }, field("Type", f.type), field("Size", f.size, entity.parentId ? h("label", { class: "form-check small" }, f.follow, " Size follows its boot (the boot's face)") : null), field("Tag", f.tag), field("Quantity", f.quantity, entity.parentId ? "One for each boot." : null), field("Unit", f.unit), field("Building type", f.building, entity.parentId ? "A register is in the same building types as its boot." : "All building types counts it once in every building type, times each one's multiplier."),
        field("Category", f.category), field("Manufacturer", f.manufacturer), field("Model", f.model, entity.parentId ? "For a register, its finish: for example White louvered." : null), field("Part code", f.partCode), field("Product", f.product, "What it is bought as. Packs are worked out from it on the Count sheet."), field("Layer", f.layer, "A colour group for the sheet. It only changes how the item looks there, never the count. Make new layers from the Layers button."), field("Note", f.reason)),
      actions: [{ label: "Cancel" }, { label: "Save", kind: "primary", validate: () => (!f.type.value.trim() ? "An item needs a type." : Number(f.quantity.value) < 0 ? "A quantity cannot be negative." : null) }]
    });
    if (result !== "Save") return;
    const where = model.buildingChoice(f.building.value);
    const bt = where.buildingTypeId;
    const wantedLayer = f.layer.value === "" ? null : Number(f.layer.value);
    const layerChange = wantedLayer !== (entity.runLayerId ?? null) ? (wantedLayer === null ? { clearRunLayer: true } : { runLayerId: wantedLayer }) : {};
    const body = {
      expectedRevision: entity.revision, reason: f.reason.value.trim() || null, type: f.type.value, size: f.size.value, tag: f.tag.value, category: f.category.value, manufacturer: f.manufacturer.value,
      model: f.model.value, customerPartCode: f.partCode.value, quantity: Number(f.quantity.value), unit: f.unit.value, buildingTypeId: bt, appliesToAllBuildingTypes: where.appliesToAllBuildingTypes, clearBuildingType: bt === null && !where.appliesToAllBuildingTypes && entity.buildingTypeId != null,
      viewId: null, clearSheetView: false, jobProductId: chosenProductId(f.product), clearJobProduct: chosenProductId(f.product) === null && entity.jobProductId != null, ...layerChange
    };
    if (entity.parentId) {
      // A register is where its boot is and counts once per boot: those are not sent. Its size is sent only when it does not follow the boot.
      for (const key of ["buildingTypeId", "appliesToAllBuildingTypes", "clearBuildingType", "quantity"]) delete body[key];
      body.sizeFollowsParent = f.follow.checked;
      if (f.follow.checked) delete body.size;
    }

    const updated = await ctx.edit(() => ctx.api.patch(`/jobs/${ctx.jobId}/entities/${entity.publicId}`, body));
    if (updated) { applyUpdated(updated); if (Object.keys(layerChange).length) await reloadRunLayers(); }
  };

  // ---- tools

  const ensureView = async (sheet) => {
    if (sheet.views.length) return sheet.views[0];
    const created = await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/sheets/${sheet.sheetId}/views`, { title: "Whole page", floor: null, type: "Plan", buildingTypeId: null, polygon: null }));
    if (!created) return null;
    ctx.invalidate("sheets");
    const fresh = await ctx.sheets(true);
    st.allSheets = fresh;
    st.sheets = reviewSheets(fresh, st.showOutOfScope);
    return st.sheets.find((s) => s.sheetId === sheet.sheetId)?.views[0] || null;
  };

  const handleTool = async (ev) => {
    const sheet = currentSheet();
    if (!sheet) return;
    try {
      if (ev.tool === "add") await addItemDialog(sheet, ev.point);
      else if (ev.tool === "calibrate") await calibrate(sheet, ev.points);
      else if (ev.tool === "trace") await traceRun(sheet, ev.points);
      else if (ev.tool === "region") await addRegion(sheet, ev.polygon);
    } catch (error) {
      // Never fail silently: say so, and give a trace back rather than losing it.
      toast(`That did not work: ${error?.message || error}`, "error", 9000);
      if (ev.tool === "trace") st.viewer.resumeTrace(ev.points);
    }
  };

  /** Attaches a register grille to one boot, or (no boot given) to every boot of the job that has none. */
  const attachRegisters = async (boot = null) => {
    const targets = boot ? [boot] : reg.bootsWithoutRegister(st.entities);
    if (!targets.length) { toast("Every boot already has a register.", "info"); return; }
    const finish = h("input", { class: "form-control", maxlength: 100, placeholder: "For example White louvered", value: st.lastFinish || "" });
    const product = productSelect(ctx, st.products, "EA", null);
    const result = await dialog({
      title: boot ? "Attach a register to this boot" : "Add registers to boots",
      body: h("div", { class: "dw-formgrid" },
        h("p", { class: "w-100 small" }, boot
          ? `A register grille goes on ${reg.bootLabel(boot)}. Its size is the boot's face, so a 12x10x7 boot gets a 12x10 register.`
          : `A register grille is attached to every boot that has none (${targets.length} found). Its size is the boot's face, so a 12x10x7 boot gets a 12x10 register. Boots that already have a register, and rejected boots, are left alone.`),
        field("Finish", finish, "For example White louvered. It shows on the count sheet with the grille."), field("Product", product, "Optional. What the register is bought as.")),
      actions: [{ label: "Cancel" }, { label: boot ? "Attach register" : `Add ${targets.length} register${targets.length === 1 ? "" : "s"}`, kind: "primary" }]
    });
    if (!result || result === "Cancel") return;
    st.lastFinish = finish.value.trim();
    const done = await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/registers/attach`, { bootIds: boot ? [boot.publicId] : null, finish: st.lastFinish || null, jobProductId: chosenProductId(product) }));
    if (!done) return;
    toast(done.added ? `Attached ${done.added} register${done.added === 1 ? "" : "s"}.` : "Nothing to add: every boot already has a register.", "success", 4000);
    ctx.invalidate("entities");
    setEntities((await ctx.entities(true)) || st.entities);
    paintAll();
  };

  const addItemDialog = async (sheet, point) => {
    const f = {
      type: h("input", { class: "form-control", maxlength: 100, placeholder: "For example Boot, Damper, Grille" }), size: h("input", { class: "form-control", maxlength: 100 }),
      tag: h("input", { class: "form-control", maxlength: 100 }), quantity: h("input", { class: "form-control", type: "number", min: "0", step: "any", value: 1 }), unit: select(UNITS, "EA"),
      building: select(model.buildingOptions(st.types), ""), evidence: h("input", { class: "form-control", maxlength: 1000, placeholder: "What you saw" })
    };
    const result = await dialog({
      title: "Add an item the detector missed", body: h("div", { class: "dw-formgrid" }, field("Type", f.type), field("Size", f.size), field("Tag", f.tag), field("Quantity", f.quantity), field("Unit", f.unit), field("Building type", f.building, "All building types counts it once in every building type, times each one's multiplier."), field("Note", f.evidence)),
      actions: [{ label: "Cancel" }, { label: "Add", kind: "primary", validate: () => (f.type.value.trim() ? null : "An item needs a type.") }]
    });
    if (result !== "Add") return;
    const view = await ensureView(sheet);
    if (!view) return;
    const box = geo.boxAround(point, 24, st.viewer.pageW, st.viewer.pageH);
    const created = await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/entities`, {
      type: f.type.value.trim(), size: f.size.value.trim() || null, tag: f.tag.value.trim() || null, quantity: Number(f.quantity.value), unit: f.unit.value,
      ...model.buildingChoice(f.building.value), viewId: view.viewId, box: [box.x0, box.y0, box.x1, box.y1], evidence: f.evidence.value.trim() || null
    }), { ok: "Added." });
    if (!created) return;
    setEntities([...st.entities, created]);
    paintAll();   // draws the new item on the sheet straight away
    setTool("select");
    selectItem(created.publicId);
  };

  const RUN_TYPES = ["Flex duct", "Duct", "Exhaust pipe", "Dryer duct"];

  /** A traced line becomes a run: its length is measured on the server from the line and the scale of the view it starts in. */
  const traceRun = async (sheet, points) => {
    const view = geo.viewAt(sheet.views, points[0]);
    if (!view || !view.scaleRatio) {
      toast(view ? `The view "${view.title}" has no scale set, so a run on it cannot be measured. Your line is still on the sheet: use Calibrate (or set the scale on the Setup tab), then trace again.` : "The line starts outside every view on this sheet, so there is no scale to measure it with. Your line is still on the sheet: start it inside a view, or add one on the Setup tab.", "error", 12000);
      st.viewer.resumeTrace(points);
      return;
    }

    const feet = geo.feetFor(geo.polylineLength(points), view.scaleRatio);
    const retrace = st.retraceId ? st.entities.find((e) => e.publicId === st.retraceId) : null;
    st.retraceId = null;
    if (retrace) {
      const updated = await ctx.edit(() => ctx.api.patch(`/jobs/${ctx.jobId}/entities/${retrace.publicId}`, { expectedRevision: retrace.revision, reason: "Traced again", path: points, viewId: view.viewId }), { ok: `Measured again: ${feet.toFixed(2)} ft.` });
      if (!updated) { st.retraceId = retrace.publicId; st.viewer.resumeTrace(points); return; }
      applyUpdated(updated);
      selectItem(updated.publicId);
      setTool("select");
      return;
    }

    const f = {
      type: h("input", { class: "form-control", maxlength: 100, value: "Flex duct", list: "dw-run-types" }),
      size: h("input", { class: "form-control", maxlength: 100, placeholder: "For example 7in, 4in, 6in" }),
      tag: h("input", { class: "form-control", maxlength: 100 }),
      building: select(model.buildingOptions(st.types), view.buildingTypeId ?? ""),
      product: productSelect(ctx, st.products, "LF", null),
      layer: select(rl.layerOptions(st.runLayers, "Automatic (named from the type and size)"), ""),
      note: h("input", { class: "form-control", maxlength: 1000, placeholder: "What you traced" })
    };
    const result = await dialog({
      title: "Add a duct run",
      body: h("div", {},
        h("datalist", { id: "dw-run-types" }, RUN_TYPES.map((t) => h("option", { value: t }))),
        h("p", { class: "mb-2" }, h("strong", {}, `${feet.toFixed(2)} ft`), ` along the line you traced, at ${geo.scaleLabel(view.scaleRatio)} (view "${view.title}"). The saved length is measured again on the server.`),
        h("div", { class: "dw-formgrid" }, field("Type", f.type), field("Size", f.size), field("Tag", f.tag), field("Building type", f.building, "All building types counts it once in every building type, times each one's multiplier."), field("Product", f.product, "Optional. Packs are worked out from it."), field("Layer", f.layer, "The colour group this run is drawn in. Automatic uses (or makes) the layer named after its type and size."), field("Note", f.note))),
      actions: [{ label: "Cancel" }, { label: "Add run", kind: "primary", validate: () => (f.type.value.trim() ? null : "A run needs a type.") }]
    });
    if (result !== "Add run") { st.viewer.resumeTrace(points); return; }   // cancelled: the line stays so it can be saved, edited or dropped
    const created = await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/entities`, {
      type: f.type.value.trim(), size: f.size.value.trim() || null, tag: f.tag.value.trim() || null, unit: "LF", quantity: 1,
      ...model.buildingChoice(f.building.value), viewId: view.viewId, path: points, evidence: f.note.value.trim() || null, jobProductId: chosenProductId(f.product), runLayerId: f.layer.value === "" ? null : Number(f.layer.value)
    }), { ok: "Run added." });
    if (!created) { st.viewer.resumeTrace(points); return; }
    await reloadRunLayers();   // the run may have made its layer
    setEntities([...st.entities, created]);
    paintAll();   // draws the new item on the sheet straight away
    setTool("select");
    selectItem(created.publicId);
  };

  const retraceRun = (entity) => {
    st.retraceId = entity.publicId;
    setTool("trace");
  };

  const calibrate = async (sheet, points) => {
    const distance = geo.distance(points[0], points[1]);
    const length = h("input", { class: "form-control", type: "number", min: "0", step: "any", placeholder: "feet" });
    const views = sheet.views;
    const viewSel = select(views.length ? views.map((v) => [v.viewId, v.title]) : [["", "Whole page (a view will be created)"]], st.calibrateViewId || views[0]?.viewId || "");
    const result = await dialog({
      title: "Calibrate the scale",
      body: h("div", {}, h("p", {}, `You marked two points ${(distance / 72).toFixed(2)} inches apart on the page. How long is that in real life?`), field("Real length in feet", length), field("Applies to view", viewSel)),
      actions: [{ label: "Cancel" }, { label: "Set scale", kind: "primary", validate: () => (Number(length.value) > 0 ? null : "Enter the real length in feet.") }]
    });
    setTool("select");
    if (result !== "Set scale") return;
    const ratio = geo.ratioFromCalibration(points[0], points[1], Number(length.value));
    if (!ratio) { toast("Those two points are the same spot.", "error"); return; }
    const view = viewSel.value ? { viewId: viewSel.value } : await ensureView(sheet);
    if (!view) return;
    const done = await ctx.edit(() => ctx.api.put(`/jobs/${ctx.jobId}/views/${view.viewId}/scale`, {
      ratio, method: "Calibrated", calibration: { pointsPts: points, knownLengthFeet: Number(length.value), distancePts: distance }
    }), { ok: `Scale set to ${geo.scaleLabel(ratio)}.` });
    if (done) { ctx.invalidate("sheets"); await refreshSheets(); }
  };

  const addRegion = async (sheet, polygon) => {
    const kind = select([["Subtotal", "Subtotal this area (show it as its own named subtotal)"], ["Exclude", "Leave this area out of the count"], ["Include", "Count only this area"]], "Subtotal");
    const reason = h("input", { class: "form-control", maxlength: 300, placeholder: "For example: legend, not part of the plan" });
    const label = h("input", { class: "form-control", maxlength: 100, placeholder: "For example: Kitchen", dataset: { areaName: "" } });
    const reasonField = field("Reason", reason, "Required when leaving an area out.");
    const labelField = field("Name of the area", label, "Shown as its own subtotal on the count sheet and the reports. Everything completely inside it, and each run whose middle is inside it, is in the subtotal.");
    const show = () => { reasonField.hidden = kind.value !== "Exclude"; labelField.hidden = kind.value !== "Subtotal"; };
    kind.addEventListener("change", show);
    show();
    const result = await dialog({
      title: "Mark an area", body: h("div", {}, field("What to do", kind), labelField, reasonField),
      actions: [{ label: "Cancel" }, { label: "Save", kind: "primary", validate: () => (kind.value === "Exclude" && !reason.value.trim() ? "Say why this area is left out." : kind.value === "Subtotal" && !label.value.trim() ? "Give the area a name, such as Kitchen." : null) }]
    });
    setTool("select");
    if (result !== "Save") return;
    const done = await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/sheets/${sheet.sheetId}/regions`, {
      kind: kind.value, reason: kind.value === "Exclude" ? reason.value.trim() : null, label: kind.value === "Subtotal" ? label.value.trim() : null, polygon }), { ok: "Area marked." });
    if (done) await refreshSheets();
  };

  const refreshSheets = async () => {
    const fresh = await ctx.sheets(true);
    st.allSheets = fresh;
    st.sheets = reviewSheets(fresh, st.showOutOfScope);
    paintTop();
    paintViewerItems();
    paintPanel();
  };

  const setTool = (tool) => { st.tool = tool; st.viewer.setTool(tool); paintTop(); };

  const toggleLeftOut = () => {
    st.showOutOfScope = !st.showOutOfScope;
    st.sheets = reviewSheets(st.allSheets, st.showOutOfScope);
    // Hiding them while looking at one moves to the nearest sheet that is still offered.
    if (!st.sheets.some((s) => s.sheetId === st.sheetId)) showSheet(st.sheets[0]?.sheetId ?? null, { keepSelection: false });
    else paintTop();
    paintSheetPanelIfIdle();
  };

  const editSheet = (sheet) => editSheetDialog(ctx, sheet, {
    onSaved: async (updated) => {
      await refreshSheets();
      // Turning the sheet off while it is the one on screen would otherwise leave Review showing a page it no longer lists.
      if (updated && updated.inScope === false && !st.showOutOfScope) {
        st.sheets = reviewSheets(st.allSheets, false);
        if (!st.sheets.some((s) => s.sheetId === st.sheetId)) {
          toast(`${sheet.sheetNumber || `Page ${sheet.pageNo}`} is now left out of the takeoff. Use "Left-out pages" to see it again.`, "info", 6000);
          showSheet(st.sheets[0]?.sheetId ?? null, { keepSelection: false });
        }
      }
    }
  });

  const paintSheetPanelIfIdle = () => { if (!st.selectedId) paintPanel(); };

  // ---- painting

  /** A list that is not complete is announced at the top of the screen, in red, and stays there. It is never a small print footnote. */
  function paintNotice() {
    clear(els.notice);
    const notice = truncationNotice(ctx.entityLoad);
    if (!notice) return;
    put(els.notice, h("div", { class: "alert alert-danger", role: "alert", dataset: { truncated: ctx.entityLoad.reason } }, h("strong", {}, notice.title), " ", notice.body));
  }

  function paintAll() {
    paintNotice();
    paintTop();
    paintFilters();
    paintViewerItems();
    paintTree();
    paintPanel();
  }

  function paintTop() {
    clear(els.top);
    const sheet = currentSheet();
    const idx = st.sheets.findIndex((s) => s.sheetId === st.sheetId);
    const count = (s) => model.entitiesForSheet(st.entities, s).filter((e) => e.reviewStatus !== "Rejected").length;
    const todo = (s) => model.entitiesForSheet(st.entities, s).filter((e) => e.reviewStatus === "Proposed").length;
    const leftOut = st.allSheets.filter((s) => !s.inScope).length;
    const sheetSel = select(st.sheets.map((s) => [s.sheetId, `${s.inScope ? "" : "(left out) "}${s.sheetNumber || `Page ${s.pageNo}`}${s.title ? " – " + s.title : ""}  (${count(s)} items, ${todo(s)} to review)`]), st.sheetId, { "aria-label": "Sheet" });
    sheetSel.addEventListener("change", () => showSheet(sheetSel.value, { keepSelection: false }));
    const tool = (id, text, title) => h("button", { class: `btn btn-sm ${st.tool === id ? "btn-primary" : "btn-outline-secondary"}`, type: "button", title, disabled: id !== "select" && !ctx.canChange, onclick: () => setTool(st.tool === id ? "select" : id) }, text);
    // Not the DOM's own append: it would print an absent control (null) as the word "null".
    put(els.top,
      h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", disabled: idx <= 0, title: "Previous sheet", onclick: () => showSheet(st.sheets[idx - 1].sheetId, { keepSelection: false }) }, "‹"),
      sheetSel,
      h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", disabled: idx < 0 || idx >= st.sheets.length - 1, title: "Next sheet", onclick: () => showSheet(st.sheets[idx + 1].sheetId, { keepSelection: false }) }, "›"),
      leftOut ? h("button", {
        class: `btn btn-sm ${st.showOutOfScope ? "btn-outline-primary" : "btn-outline-secondary"}`, type: "button", "aria-pressed": st.showOutOfScope, dataset: { showLeftOut: "" },
        title: "Pages left out of the takeoff are normally hidden here. Show them to look at one or to include it again.", onclick: toggleLeftOut
      }, `Left-out pages (${leftOut})`) : null,
      st.layers?.list?.length || st.runLayers.length || ctx.canChange ? layersControl() : null,
      sheet?.regions?.length ? areasControl(sheet) : null,
      sheet ? h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", title: "Change this sheet's number, title, kind or whether it is counted", dataset: { editSheet: "" }, onclick: () => editSheet(sheet) }, "Edit sheet…") : null,
      h("span", { class: "dw-sep" }),
      h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", dataset: { fullScreen: "" }, title: "Full screen: the drawing and panes fill the window (Esc to leave)", onclick: () => setFullScreen(!st.fullScreen) }, "⛶ Full screen"),
      h("span", { class: "dw-sep" }),
      h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", title: "Fit page (F)", onclick: () => st.viewer.fit() }, "Fit"),
      h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", onclick: () => st.viewer.zoomBy(1.25), "aria-label": "Zoom in" }, "+"),
      h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", onclick: () => st.viewer.zoomBy(0.8), "aria-label": "Zoom out" }, "−"),
      h("span", { class: "dw-sep" }),
      tool("add", "Add item", "Click on the page to add an item the detector missed"),
      tool("trace", "Trace run", "Click along a duct to measure it. Double-click or Enter to finish, Backspace to take back a point"),
      tool("calibrate", "Calibrate", "Click two points a known distance apart"),
      tool("region", "Mark area", "Drag a rectangle to subtotal an area, leave it out of the count, or count only it"),
      h("span", { class: "dw-sep" }),
      h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", disabled: !ctx.canChange, title: "Undo my last change (U)", onclick: undoMine }, "Undo"),
      h("button", { class: `btn btn-sm ${st.showViews === false ? "btn-outline-secondary" : "btn-outline-primary"}`, type: "button", "aria-pressed": st.showViews !== false, title: "Outline the views on this sheet",
        onclick: () => { st.showViews = st.showViews === false; paintViewerItems(); paintTop(); } }, "Views"),
      sheet ? h("span", { class: "d-inline-flex gap-1 flex-wrap ms-2 align-items-center" },
        sheet.views.length ? sheet.views.map((v) => h("button", {
          class: "btn btn-sm btn-link p-0 small", type: "button", title: Array.isArray(v.polygon) ? "Show this view" : "This view is the whole drawing",
          onclick: () => { if (Array.isArray(v.polygon)) st.viewer.focusPolygon(v.polygon); }
        }, geo.viewLabel(v))) : h("span", { class: "small text-muted" }, "No views set up")) : null);
    if (st.tool !== "select") put(els.top, h("span", { class: "dw-toolhint" }, { add: "Click where the item is.", trace: st.retraceId ? "Trace the run again: click along it, double-click or Enter to finish." : "Click along the duct. Double-click or Enter to finish, Backspace takes back a point.", calibrate: "Click two points a known distance apart.", region: "Drag a rectangle." }[st.tool]));
  }

  function layersControl() {
    const list = st.layers?.list || [];
    const hidden = list.filter((l) => !l.visible).length + rl.hiddenCount(st.runLayers, st.hiddenRunLayers);
    const total = list.length + st.runLayers.length;
    // The top bar is redrawn after every change, so the popover remembers whether it was open; otherwise it would close on each click.
    return h("details", { class: "dw-layers", dataset: { layers: "" }, open: Boolean(st.layersOpen), ontoggle: (ev) => { st.layersOpen = ev.target.open; } },
      h("summary", { class: "btn btn-sm btn-outline-secondary", title: "Show or hide layers, change their colours, and make your own." }, hidden ? `Layers (${hidden} hidden)` : `Layers (${total})`),
      h("div", { class: "dw-layers-pop" },
        list.length ? h("div", { class: "small text-muted mb-1" }, "Drawing layers. Hiding a layer only changes what you see here, never the file or the count.") : null,
        list.map((l) => h("label", { class: "form-check small d-block" },
          h("input", { class: "form-check-input", type: "checkbox", checked: l.visible, dataset: { layerName: l.name }, onchange: (ev) => toggleLayer(l, ev.target.checked) }), ` ${l.name}`)),
        runLayerSection(list.length > 0)));
  }

  /** The areas marked on this sheet, always reachable from the toolbar, each with a way to remove it. */
  function areasControl(sheet) {
    const what = (r) => (r.kind === "Subtotal" ? `Subtotal: ${r.label}` : r.kind === "Exclude" ? `Left out: ${r.reason || ""}` : "Count only this area");
    return h("details", { class: "dw-layers", dataset: { areas: "" }, open: Boolean(st.areasOpen), ontoggle: (ev) => { st.areasOpen = ev.target.open; } },
      h("summary", { class: "btn btn-sm btn-outline-secondary", title: "The areas marked on this sheet. Open to remove one." }, `Areas (${sheet.regions.length})`),
      h("div", { class: "dw-layers-pop" },
        h("div", { class: "small text-muted mb-1" }, "Areas marked on this sheet. Removing one puts its items back as they were: nothing about the items themselves changed."),
        sheet.regions.map((r) => h("div", { class: "d-flex align-items-center gap-2 small mb-1", dataset: { area: r.regionId } },
          badge(r.kind === "Subtotal" ? "Subtotal" : r.kind === "Exclude" ? "Left out" : "Count only", r.kind === "Exclude" ? "danger" : r.kind === "Subtotal" ? "primary" : "success"), h("span", { class: "text-break" }, what(r)),
          h("button", { class: "btn btn-link btn-sm text-danger p-0 ms-auto", type: "button", disabled: !ctx.canChange, dataset: { removeArea: r.regionId }, onclick: () => removeArea(r) }, "Remove")))));
  }

  async function removeArea(region) {
    if (await ctx.edit(() => ctx.api.del(`/jobs/${ctx.jobId}/regions/${region.regionId}`), { ok: "Area removed." })) { ctx.invalidate("sheets"); await refreshSheets(); }
  }

  /** The job's duct run layers: show or hide, colour and name. Saved with the job, except the show/hide choice, which is this browser's. */
  function runLayerSection(separate) {
    const can = ctx.canChange;
    const patch = async (l, body, ok) => { await ctx.edit(() => ctx.api.patch(`/jobs/${ctx.jobId}/run-layers/${l.runLayerId}`, { expectedRevision: l.revision, ...body }), { ok }); await reloadRunLayers(); };
    return h("div", { class: separate ? "mt-2 pt-2 border-top" : "", dataset: { runLayers: "" } },
      h("div", { class: "small text-muted mb-1" }, "Your layers. A new duct run goes on the layer named after its type and size. Put any item on a layer with Correct. Switching a layer off only hides its items on the sheet: they stay in the count."),
      st.runLayers.map((l) => h("div", { class: "d-flex align-items-center gap-2 small mb-1", dataset: { runLayer: l.runLayerId } },
        h("input", { class: "form-check-input mt-0", type: "checkbox", checked: !st.hiddenRunLayers.has(l.runLayerId), dataset: { runLayerShow: l.runLayerId }, "aria-label": `Show ${l.name}`, onchange: (ev) => toggleRunLayer(l, ev.target.checked) }),
        h("input", { type: "color", class: "dw-colorbox", value: l.color, disabled: !can, dataset: { runLayerColor: l.runLayerId }, "aria-label": `Colour of ${l.name}`, title: "The colour these runs are drawn in", onchange: (ev) => patch(l, { color: ev.target.value }, "Colour changed.") }),
        h("input", { class: "form-control form-control-sm dw-layername", value: l.name, maxlength: 100, disabled: !can, dataset: { runLayerName: l.runLayerId }, "aria-label": "Layer name", onchange: (ev) => patch(l, { name: ev.target.value }, "Renamed.") }),
        h("span", { class: "text-muted text-nowrap" }, `${l.itemCount} item${l.itemCount === 1 ? "" : "s"}`),
        h("button", { class: "btn btn-link btn-sm text-danger p-0", type: "button", disabled: !can || l.itemCount > 0, dataset: { removeRunLayer: l.runLayerId },
          title: l.itemCount > 0 ? "Move its items to another layer first (Correct on an item)" : "Remove this empty layer", onclick: async () => { await ctx.edit(() => ctx.api.del(`/jobs/${ctx.jobId}/run-layers/${l.runLayerId}`), { ok: "Layer removed." }); await reloadRunLayers(); } }, "Remove"))),
      h("button", { class: "btn btn-link btn-sm p-0", type: "button", disabled: !can, dataset: { addLayer: "" }, onclick: addLayer }, "Add layer…"));
  }

  /** A layer made by hand: a name and a colour. Items are put on it with Correct. */
  async function addLayer() {
    const name = h("input", { class: "form-control", maxlength: 100, placeholder: "For example Kitchen exhaust" });
    const color = h("input", { type: "color", class: "dw-colorbox", value: rl.nextColor(st.runLayers) });
    const result = await dialog({
      title: "Add a layer", body: h("div", { class: "dw-formgrid" }, field("Name", name), field("Colour", color, "What its items are drawn in on the sheet.")),
      actions: [{ label: "Cancel" }, { label: "Add layer", kind: "primary", validate: () => (name.value.trim() ? null : "Give the layer a name.") }]
    });
    if (result !== "Add layer") return;
    if (await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/run-layers`, { name: name.value.trim(), color: color.value }), { ok: "Layer added." })) await reloadRunLayers();
  }

  function toggleRunLayer(layer, show) {
    show ? st.hiddenRunLayers.delete(layer.runLayerId) : st.hiddenRunLayers.add(layer.runLayerId);
    rl.saveHiddenRunLayers(ctx.jobId, st.hiddenRunLayers);
    paintViewerItems();
    paintTop();
  }

  /** The layers change when a run is made (its layer may be new) or moved, so they are read again; the sheet and the control are redrawn with them. */
  async function reloadRunLayers() {
    ctx.invalidate("runLayers");
    st.runLayers = (await ctx.runLayers(true)) || [];
    for (const id of [...st.hiddenRunLayers]) if (!st.runLayers.some((l) => l.runLayerId === id)) st.hiddenRunLayers.delete(id);
    paintTop();
    paintViewerItems();
    paintPanel();
  }

  function paintToolbarCount() {
    const b = els.filters.querySelector("[data-bulk-count]");
    if (b) b.textContent = String(st.selection.size);
    // The buttons' disabled state was fixed when the toolbar was drawn (with nothing chosen), so it must follow the selection too.
    for (const btn of els.filters.querySelectorAll("[data-needs-selection]"))
      btn.disabled = !st.selection.size || (btn.hasAttribute("data-needs-change") && !ctx.canChange);
  }

  function paintFilters() {
    clear(els.filters);
    const c = model.counts(st.entities);
    const statusChip = (name, text, n) => {
      const on = st.filter.statuses.has(name);
      return h("button", { class: `dw-chip${on ? " dw-chip-on" : ""} dw-chip-${name.toLowerCase()}`, type: "button", "aria-pressed": on, onclick: () => { on ? st.filter.statuses.delete(name) : st.filter.statuses.add(name); paintAll(); } }, `${text} ${n}`);
    };
    const search = h("input", { class: "form-control form-control-sm", placeholder: "Search items…", value: st.filter.text, "aria-label": "Search items" });
    search.addEventListener("input", debounce(() => { st.filter.text = search.value; paintViewerItems(); paintTree(); }, 150));
    const conf = h("input", { type: "range", min: "0", max: "100", value: Math.round((st.filter.minConfidence ?? 0) * 100), class: "form-range", "aria-label": "Minimum confidence" });
    const confLabel = h("span", { class: "small text-muted" }, st.filter.minConfidence ? `≥ ${pct(st.filter.minConfidence)}` : "any");
    conf.addEventListener("input", () => { st.filter.minConfidence = Number(conf.value) / 100 || null; confLabel.textContent = st.filter.minConfidence ? `≥ ${pct(st.filter.minConfidence)}` : "any"; });
    conf.addEventListener("change", () => { paintViewerItems(); paintTree(); });

    const verifiable = model.bulkVerifiable(visibleEntities(), st.filter.minConfidence ?? 0.95);
    put(els.filters, 
      h("div", { class: "dw-chips" }, statusChip("Proposed", "To review", c.Proposed), statusChip("Verified", "Verified", c.Verified), statusChip("Manual", "Added", c.Manual), statusChip("Rejected", "Rejected", c.Rejected),
        h("button", {
          class: `dw-chip${st.filter.dispositions.has("TBD") ? " dw-chip-on" : ""}`, type: "button", "aria-pressed": st.filter.dispositions.has("TBD"),
          onclick: () => { st.filter.dispositions.has("TBD") ? st.filter.dispositions.delete("TBD") : st.filter.dispositions.add("TBD"); paintAll(); }
        }, `Undecided ${c.tbd}`)),
      search,
      h("div", { class: "d-flex align-items-center gap-2" }, h("span", { class: "small" }, "Confidence"), conf, confLabel),
      h("label", { class: "form-check small" }, h("input", { class: "form-check-input", type: "checkbox", checked: st.filter.thisSheetOnly, onchange: (e) => { st.filter.thisSheetOnly = e.target.checked; paintTree(); } }), " This sheet only"),
      h("label", { class: "form-check small" }, h("input", { class: "form-check-input", type: "checkbox", checked: st.advance, onchange: (e) => { st.advance = e.target.checked; } }), " Move to the next item after verifying or rejecting"),
      h("div", { class: "dw-bulkbar" },
        h("button", { class: "btn btn-success btn-sm", type: "button", dataset: { needsSelection: "", needsChange: "" }, disabled: !ctx.canChange || !st.selection.size, onclick: () => bulk("Verified", [...st.selection]) }, "Verify chosen (", h("span", { dataset: { bulkCount: "" } }, String(st.selection.size)), ")"),
        h("button", { class: "btn btn-outline-danger btn-sm", type: "button", dataset: { needsSelection: "", needsChange: "" }, disabled: !ctx.canChange || !st.selection.size, onclick: () => bulk("Rejected", [...st.selection]) }, "Reject chosen"),
        h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", dataset: { needsSelection: "" }, disabled: !st.selection.size, onclick: () => { st.selection.clear(); paintTree(); paintFilters(); } }, "Clear")),
      h("div", { class: "dw-bulkbar" },
        h("button", {
          class: "btn btn-outline-success btn-sm", type: "button", disabled: !ctx.canChange || !verifiable.length || !!ctx.entityLoad?.truncated,
          title: ctx.entityLoad?.truncated ? "Switched off: this list is not complete, so “all” would leave items out" : "Verify every visible proposal at or above this confidence that is not undecided",
          onclick: async () => { if (await confirmDialog(`Verify ${verifiable.length} proposal(s) at ${pct(st.filter.minConfidence ?? 0.95)} confidence or higher? You can undo them one by one.`, { ok: "Verify all", kind: "success" })) bulk("Verified", verifiable.map((e) => e.publicId)); }
        }, `Verify all ≥ ${pct(st.filter.minConfidence ?? 0.95)} (${verifiable.length})`)));
  }

  function paintTree() {
    clear(els.tree);
    // Most boots have a register grille the drawing never shows: say how many boots have none, with the way to attach them.
    const unregistered = reg.bootsWithoutRegister(st.entities).length;
    if (unregistered) put(els.tree, h("div", { class: "dw-regnudge small p-2 border-bottom", dataset: { registerNudge: "" } },
      h("span", { class: "text-warning-emphasis" }, `${unregistered} boot${unregistered === 1 ? " has" : "s have"} no register. `),
      h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", disabled: !ctx.canChange, dataset: { addRegisters: "" }, title: "Attach a register grille to every boot that has none", onclick: () => attachRegisters() }, "Add registers to boots…")));
    const list = visibleEntities();
    const tree = model.buildTree(list, st.types);
    const byBoot = reg.registersByBoot(st.entities);
    const byId = new Map(st.entities.map((x) => [x.publicId, x]));
    if (!tree.length) { put(els.tree, h("p", { class: "text-muted small p-2" }, "Nothing matches the filters.")); return; }

    for (const bt of tree) {
      const open = st.expanded.has(bt.key);
      put(els.tree, h("div", { class: "dw-node dw-node-bt" },
        h("button", { class: "dw-twisty", type: "button", "aria-expanded": open, onclick: () => { open ? st.expanded.delete(bt.key) : st.expanded.add(bt.key); paintTree(); } }, open ? "▾" : "▸"),
        h("strong", {}, bt.label), h("span", { class: "dw-count" }, `${bt.count} · ${fmtQty(bt.quantity)}`), bt.proposed ? badge(`${bt.proposed} to review`, "warning") : null));
      if (!open) continue;
      for (const g of bt.groups) {
        const gopen = st.expanded.has(g.key);
        const allChosen = g.items.every((e) => st.selection.has(e.publicId));
        put(els.tree, h("div", { class: "dw-node dw-node-g" },
          h("input", { type: "checkbox", class: "form-check-input", checked: allChosen && g.items.length > 0, "aria-label": `Choose all ${g.label}`, onchange: (ev) => { for (const e of g.items) ev.target.checked ? st.selection.add(e.publicId) : st.selection.delete(e.publicId); paintTree(); paintFilters(); } }),
          h("button", { class: "dw-twisty", type: "button", "aria-expanded": gopen, onclick: () => { gopen ? st.expanded.delete(g.key) : st.expanded.add(g.key); paintTree(); } }, gopen ? "▾" : "▸"),
          h("span", {}, g.label), h("span", { class: "dw-count" }, `${g.count}`), g.proposed ? h("span", { class: "dw-dot dw-dot-proposed", title: `${g.proposed} to review` }) : null));
        if (!gopen) continue;
        for (const e of g.items.slice(0, 400)) {
          put(els.tree, h("div", { class: `dw-node dw-node-i${e.publicId === st.selectedId ? " dw-selected" : ""}`, role: "button", tabindex: 0, dataset: { id: e.publicId },
            onclick: () => selectItem(e.publicId, { focus: true }), onkeydown: (ev) => { if (ev.key === "Enter") selectItem(e.publicId, { focus: true }); } },
          h("input", { type: "checkbox", class: "form-check-input", checked: st.selection.has(e.publicId), "aria-label": "Choose item", onclick: (ev) => ev.stopPropagation(), onchange: (ev) => { ev.target.checked ? st.selection.add(e.publicId) : st.selection.delete(e.publicId); paintToolbarCount(); } }),
          h("span", { class: `dw-dot dw-dot-${model.statusKey(e)}`, style: rl.colorOf(st.runLayers, e) ? { background: rl.colorOf(st.runLayers, e) } : null }), h("span", { class: "dw-itemtext" }, e.parentId ? `register on ${reg.bootLabel(byId.get(e.parentId))}` : `${fmtQty(e.quantity)} × ${e.sheetViewRef || "?"}${reg.isBoot(e) ? " · " + reg.noteFor(e, byBoot) : ""}`), h("span", { class: "dw-count" }, pct(e.confidence)),
          e.disposition !== "Included" ? badge(titleCase(e.disposition), "light") : null));
        }

        if (g.items.length > 400) put(els.tree, h("div", { class: "text-muted small ps-4" }, `…and ${g.items.length - 400} more. Narrow the filters to see them.`));
      }
    }

    els.tree.querySelector(".dw-selected")?.scrollIntoView({ block: "nearest" });
  }

  function paintPanel() {
    clear(els.panel);
    const e = selected();
    if (!e) { put(els.panel, sheetPanel()); return; }
    const can = ctx.canChange;
    const sheet = model.sheetOf(e, st.sheets);
    const typeName = e.appliesToAllBuildingTypes ? "all building types" : st.types.find((t) => t.buildingTypeId === e.buildingTypeId)?.name;

    const confidence = h("div", { class: "dw-confbar", title: `Detector confidence ${pct(e.confidence)}` }, h("div", { style: { width: pct(e.confidence) } }));
    const history = h("div", { class: "dw-history" });
    const loadHistory = async () => {
      const list = await ctx.run(() => ctx.api.get(`/jobs/${ctx.jobId}/entities/${e.publicId}/history`));
      clear(history);
      if (!list) return;
      put(history, list.length ? list.slice().reverse().map((r) => h("div", { class: "dw-hist" }, h("strong", {}, r.action), ` by ${r.changedBy}, ${fmtDate(r.changedUtc)}`, r.reason ? h("div", { class: "text-muted" }, r.reason) : null)) : h("div", { class: "text-muted small" }, "No changes yet."));
    };

    put(els.panel, 
      h("div", { class: "dw-card dw-card-tight" },
        h("div", { class: "d-flex justify-content-between align-items-start" }, h("h2", { class: "mb-1" }, model.itemLabel(e)), badge(e.reviewStatus, { Verified: "success", Rejected: "secondary", Manual: "primary" }[e.reviewStatus] || "warning")),
        h("div", { class: "text-muted small" }, `${fmtQty(e.quantity)} ${e.unit} · ${typeName || "no building type"} · ${sheet?.sheetNumber || e.sheetViewRef || "no sheet"}`),
        confidence,
        (() => { const l = rl.layerOf(st.runLayers, e); return l || e.path ? h("div", { class: "small mt-1", dataset: { layerLine: "" } }, "Layer: ", l ? [h("span", { class: "dw-swatch", style: { background: l.color } }), ` ${l.name}`] : "none") : null; })(),
        (() => {
          if (e.parentId) {
            const boot = st.entities.find((x) => x.publicId === e.parentId);
            return h("div", { class: "small mt-1", dataset: { registerLine: "" } }, "On boot: ", reg.bootLabel(boot), " ",
              h("button", { class: "btn btn-link btn-sm p-0 align-baseline", type: "button", onclick: () => selectItem(e.parentId, { focus: true }) }, "Go to boot"));
          }

          if (!reg.isBoot(e)) return null;
          const kids = reg.registersByBoot(st.entities).get(e.publicId) || [];
          if (!kids.length) {
            return h("div", { class: "small mt-1", dataset: { registerLine: "" } }, h("span", { class: "text-warning-emphasis" }, "No register on this boot. "),
              h("button", { class: "btn btn-link btn-sm p-0 align-baseline", type: "button", disabled: !can, onclick: () => attachRegisters(e) }, "Attach register…"));
          }

          return h("div", { class: "small mt-1", dataset: { registerLine: "" } }, "Register: ", kids.map((k) => h("button", { class: "btn btn-link btn-sm p-0 align-baseline me-2", type: "button", onclick: () => selectItem(k.publicId, { focus: true }) },
            `${k.type} ${k.size || ""}${k.model ? " · " + k.model : ""}${reg.isCounted(k) ? "" : " (not counted)"}`)));
        })(),
        e.jobProductId != null ? h("div", { class: "small mt-1", dataset: { productLine: "" } }, "Product: ", (() => { const p = st.products.find((x) => x.productId === e.jobProductId); return p ? `${p.name} (${packLabel(p)})` : "no longer on the list"; })()) : null,
        e.path ? h("div", { class: "small mt-1", dataset: { runLength: "" } }, h("strong", {}, `${fmtQty(e.quantity)} ft`), ` measured along ${e.path.length} points at the scale of its view. `,
          h("button", { class: "btn btn-link btn-sm p-0 align-baseline", type: "button", disabled: !can, onclick: () => retraceRun(e) }, "Trace again")) : null,
        h("dl", { class: "dw-facts" },
          h("dt", {}, "Found by"), h("dd", {}, `${e.method}${e.family ? ` (${titleCase(e.family)})` : ""}${e.resolutionSource !== "Detector" ? `, then ${titleCase(e.resolutionSource)}${e.resolvedByRuleId ? " (rule)" : ""}` : ""}`),
          h("dt", {}, "Decision"), h("dd", {}, `${titleCase(e.disposition)}${e.dispositionReason ? `: ${e.dispositionReason}` : ""}`),
          e.evidence ? [h("dt", {}, "Evidence"), h("dd", {}, e.evidence)] : null,
          e.isStale ? [h("dt", {}, "Note"), h("dd", { class: "text-danger" }, "Something it depends on changed, so check it again.")] : null),
        h("div", { class: "d-flex gap-2 flex-wrap mt-2" },
          e.reviewStatus !== "Verified" && e.reviewStatus !== "Manual" ? h("button", { class: "btn btn-success btn-sm", type: "button", disabled: !can || e.resolutionSource === "UserAdded", onclick: () => review(e, "Verified") }, "Verify (V)") : null,
          e.reviewStatus !== "Rejected" ? h("button", {
            class: "btn btn-outline-danger btn-sm", type: "button", disabled: !can,
            onclick: async () => { const reason = await promptDialog("Reject this item? It will not be counted. Say why if you can.", { title: "Reject item", required: false, placeholder: "Optional reason", ok: "Reject" }); if (reason !== null) review(e, "Rejected", reason || null); }
          }, "Reject (X)") : null,
          e.reviewStatus === "Verified" || e.reviewStatus === "Rejected" ? h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", disabled: !can, onclick: () => review(e, "Proposed") }, "Reopen") : null),
        h("div", { class: "d-flex gap-2 flex-wrap mt-2" },
          h("button", { class: "btn btn-outline-primary btn-sm", type: "button", disabled: !can, onclick: () => editItem(e) }, "Correct…"),
          h("button", { class: "btn btn-outline-primary btn-sm", type: "button", disabled: !can, onclick: () => setDisposition(e) }, "Decision…"),
          h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", disabled: !can || e.revision <= 1, title: "Take back the last change to this item (U)", onclick: () => undo(e) }, "Undo")),
        h("div", { class: "d-flex gap-2 mt-3" },
          h("button", { class: "btn btn-link btn-sm p-0", type: "button", onclick: () => selectItem(model.stepItem(queue(), e.publicId, -1)?.publicId, { focus: true }) }, "‹ Previous (K)"),
          h("button", { class: "btn btn-link btn-sm p-0", type: "button", onclick: () => selectItem(model.stepItem(queue(), e.publicId, 1)?.publicId, { focus: true }) }, "Next (J) ›"),
          h("button", { class: "btn btn-link btn-sm p-0 ms-auto", type: "button", onclick: () => selectItem(null) }, "Close"))),
      h("details", { class: "dw-card dw-card-tight", ontoggle: (ev) => { if (ev.target.open) loadHistory(); } }, h("summary", {}, `History (revision ${e.revision})`), history));
  }

  function sheetPanel() {
    const sheet = currentSheet();
    const wrap = h("div", { class: "dw-card dw-card-tight" });
    if (!sheet) return wrap;
    const items = model.entitiesForSheet(st.entities, sheet);
    const c = model.counts(items);
    const why = outOfScopeReason(sheet);
    put(wrap, h("h2", {}, sheet.sheetNumber || `Page ${sheet.pageNo}`), h("div", { class: "text-muted small" }, sheet.title || ""),
      why ? h("div", { class: "alert alert-secondary py-1 px-2 small mt-2", dataset: { leftOut: "" } }, `Left out of the takeoff: ${why}. Its items are not counted. Use Edit sheet to include it.`) : null,
      h("button", { class: "btn btn-outline-secondary btn-sm mt-1", type: "button", onclick: () => editSheet(sheet) }, "Edit sheet…"),
      h("p", { class: "mt-2 mb-1" }, `${c.total} items: ${c.Proposed} to review, ${c.Verified} verified, ${c.Manual} added, ${c.Rejected} rejected.`),
      !sheet.hasTextLayer ? h("p", { class: "text-warning small" }, "This page has no live text, so a detector cannot read its labels directly.") : null,
      h("h3", { class: "dw-h3" }, "Views"),
      sheet.views.length ? sheet.views.map((v) => h("div", { class: "small" }, `${v.title}: scale ${geo.scaleLabel(v.scaleRatio)}`)) : h("div", { class: "small text-muted" }, "None. Add views on the Setup tab."),
      h("h3", { class: "dw-h3" }, "Marked areas"),
      sheet.regions.length ? sheet.regions.map((r) => h("div", { class: "d-flex align-items-center gap-2 small" }, badge(r.kind, r.kind === "Exclude" ? "danger" : r.kind === "Subtotal" ? "primary" : "success"), r.kind === "Subtotal" ? r.label : r.reason || "",
        h("button", { class: "btn btn-link btn-sm text-danger p-0 ms-auto", type: "button", disabled: !ctx.canChange, onclick: () => removeArea(r) }, "Remove"))) : h("div", { class: "small text-muted" }, "None."),
      h("div", { class: "small text-muted mt-3" }, "Keys: J next, K previous, V verify, X reject, U undo, F fit, Esc stop a tool or leave full screen."));
    return wrap;
  }

  // ---- keyboard

  const onKey = (ev) => {
    if (ev.ctrlKey || ev.metaKey || ev.altKey) return;
    const tag = (ev.target?.tagName || "").toLowerCase();
    if (["input", "textarea", "select"].includes(tag) || document.querySelector(".dw-overlay")) return;
    const e = selected();
    switch (ev.key.toLowerCase()) {
      case "j": step(1); break;
      case "k": step(-1); break;
      case "f": st.viewer.fit(); break;
      case "escape": if (st.tool !== "select") { st.retraceId = null; setTool("select"); } else if (st.fullScreen) setFullScreen(false); else selectItem(null); break;
      case "enter": if (st.viewer.tracing) st.viewer.finishTrace(); else return; break;
      case "backspace": if (st.viewer.tracing) st.viewer.undoTracePoint(); else return; break;
      case "v": if (e && ctx.canChange && e.resolutionSource !== "UserAdded" && e.reviewStatus !== "Verified") review(e, "Verified"); break;
      case "x": if (e && ctx.canChange && e.reviewStatus !== "Rejected") review(e, "Rejected"); break;
      case "u": if (e && ctx.canChange) undo(e); else if (ctx.canChange) undoMine(); break;
      default: return;
    }

    ev.preventDefault();
  };
  document.addEventListener("keydown", onKey);

  const offInvalid = ctx.on("invalidated", async (names) => {
    if (names.includes("entities")) { setEntities(await ctx.entities(true)); paintAll(); }
  });

  paintAll();
  await showSheet(st.sheetId);
  if (st.calibrateViewId && ctx.canChange) setTool("calibrate");
  const wanted = ctx.nav?.focusEntity;
  if (wanted) {
    ctx.nav = null;
    const entity = st.entities.find((e) => e.publicId === wanted);
    if (entity) await selectItem(entity.publicId, { focus: true });
  }

  return {
    dispose() { document.removeEventListener("keydown", onKey); document.body.classList.remove("dw-fs-lock"); offInvalid(); st.viewer.dispose(); },
    refresh: async () => { setEntities(await ctx.entities(true)); paintAll(); }
  };
}
