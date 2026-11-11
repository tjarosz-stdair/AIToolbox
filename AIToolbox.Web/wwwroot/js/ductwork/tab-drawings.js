// Drawings: upload PDFs, record the pages found in each file as sheets, and say what each sheet is.

import { h, clear, fmtBytes, fmtDate, toast, select, badge, titleCase, confirmDialog } from "./util.js";
import { Upload, UploadCancelled } from "./uploader.js";
import { openPdf, readPages } from "./pdfpages.js";
import { describeUpload, visibleUploads, resumeProblem, namesDiffer } from "./upload-list.js";
import { filesNeedingSheets, nextStep, TASK_TYPE } from "./sheet-reading.js";
import { KINDS, outOfScopeReason, scopeSummary } from "./sheet-scope.js";
import { editSheetDialog } from "./sheet-edit.js";

export async function render(container, ctx) {
  const uploads = h("div", { class: "dw-uploads" });
  const lists = h("div", {});
  const disposers = [];
  // The uploads this page is sending, or has a row for (a failed one waits there for Retry or Discard). The list of open uploads on the server leaves these out.
  const live = { owned: new Set(), changed: () => {}, read: () => {} };

  const refresh = async () => {
    const [files, sheets] = await Promise.all([ctx.files(true), ctx.sheets(true)]);
    clear(lists);
    lists.append(filesTable(ctx, files, sheets, refresh), sheetsTable(ctx, files, sheets, refresh));
  };

  const open = openUploadsCard(ctx, live, uploads, refresh);
  const reader = sheetReaderCard(ctx, refresh);
  live.changed = open.paint;
  live.read = reader.want;
  container.append(dropZone(ctx, uploads, refresh, live), uploads, reader.el, open.el, lists);
  await Promise.all([refresh(), open.paint(), reader.tick()]);
  // Uploads left open by a closed page or a failed request are found here whether or not this page started them, and a sheet reading in progress is followed.
  const timer = setInterval(() => { if (!document.hidden && container.isConnected) { open.paint(); reader.tick(); } }, 5000);
  disposers.push(() => clearInterval(timer));
  return { dispose() { disposers.forEach((d) => d()); }, refresh };
}

function dropZone(ctx, uploads, refresh, live) {
  const input = h("input", { type: "file", accept: "application/pdf,.pdf", multiple: true, class: "d-none" });
  const zone = h("div", { class: "dw-drop", tabindex: 0, role: "button", "aria-label": "Choose PDF drawings to upload" },
    h("strong", {}, "Drop PDF drawings here, or click to choose"),
    h("div", { class: "text-muted small" }, "Large files are sent in pieces and checked as they arrive. Sheets are recorded automatically when a file finishes."),
    input);
  const choose = () => input.click();
  zone.addEventListener("click", choose);
  zone.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); choose(); } });
  zone.addEventListener("dragover", (e) => { e.preventDefault(); zone.classList.add("dw-drop-over"); });
  zone.addEventListener("dragleave", () => zone.classList.remove("dw-drop-over"));
  const take = (files) => { for (const f of files) startUpload(ctx, f, uploads, refresh, live); };
  zone.addEventListener("drop", (e) => { e.preventDefault(); zone.classList.remove("dw-drop-over"); take([...e.dataTransfer.files]); });
  input.addEventListener("change", () => { take([...input.files]); input.value = ""; });
  return zone;
}

/**
 * How many files this page sends at once. The server allows a job only a few open uploads (5), so a long list of files is sent a few at a time and the rest wait
 * in line, each with a row that says so. Kept under the server's limit so a person's other open uploads still leave room.
 */
const SEND_AT_ONCE = 3;
const sending = { running: 0, waiting: [] };
function takeSlot() {
  if (sending.running < SEND_AT_ONCE) { sending.running++; return Promise.resolve(); }
  return new Promise((go) => sending.waiting.push(go));
}
function giveSlot() {
  const next = sending.waiting.shift();
  if (next) next(); else sending.running--;   // the slot passes straight to the next file in line
}

/**
 * Sends one file. When it fails, the row says why and offers Retry (which carries on the same upload from where the server has it, or starts it if it never
 * started) and Discard (which cancels it on the server so it stops holding one of the job's upload slots). A failed upload is never just left on screen.
 */
async function startUpload(ctx, file, host, refresh, live, resumeUploadId = null) {
  if (!/\.pdf$/i.test(file.name)) { toast(`${file.name} is not a PDF.`, "error"); return; }
  if (!(await ctx.ensureLock())) return;

  const bar = h("div", { class: "progress-bar", role: "progressbar", style: { width: "0%" } });
  const status = h("span", { class: "text-muted small dw-uploadstatus" }, "Starting…");
  const actions = h("div", { class: "d-flex gap-1" });
  const row = h("div", { class: "dw-uploadrow" }, h("div", { class: "dw-uploadname" }, h("strong", {}, file.name), h("span", { class: "text-muted small" }, fmtBytes(file.size))),
    h("div", { class: "progress flex-grow-1" }, bar), status, actions);
  host.append(row);
  // In line behind the files being sent; a file already started (a resume) is not held back.
  let held = false;
  if (!resumeUploadId) { status.textContent = "Waiting for the other files…"; await takeSlot(); held = true; }

  const upload = new Upload({
    api: ctx.api, jobId: ctx.jobId, file, resumeUploadId,
    onProgress: ({ sent, total, state }) => {
      if (upload.uploadId && !live.owned.has(upload.uploadId)) { live.owned.add(upload.uploadId); live.changed(); }
      bar.style.width = `${total ? Math.round((sent / total) * 100) : 0}%`;
      status.textContent = { starting: "Starting…", checking: "Checking the file…", sending: `${fmtBytes(sent)} of ${fmtBytes(total)}`, retrying: "Connection problem, retrying…", finishing: "Verifying…", done: "Stored" }[state] || state;
    }
  });
  if (resumeUploadId) live.owned.add(resumeUploadId);

  const cancel = h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", onclick: () => upload.cancel() }, "Cancel");
  const release = () => { if (upload.uploadId) live.owned.delete(upload.uploadId); live.changed(); };

  const attempt = async () => {
    bar.classList.remove("bg-danger");
    status.classList.remove("text-danger");
    clear(actions);
    actions.append(cancel);
    try {
      const stored = await upload.run();
      release();
      clear(actions);
      status.textContent = stored.duplicateOf ? "Stored (identical to a file already on this job)" : "Stored. A worker will read its sheets.";
      ctx.invalidate("files", "sheets");
      if (!stored.duplicateOf) live.read();
      await refresh();
      setTimeout(() => row.remove(), 4000);
    } catch (e) {
      clear(actions);
      if (e instanceof UploadCancelled) {
        release();
        bar.classList.add("bg-danger");
        status.textContent = "Cancelled";
        setTimeout(() => row.remove(), 3000);
        return;
      }

      bar.classList.add("bg-danger");
      status.classList.add("text-danger");
      status.textContent = e.message || "The upload failed.";
      actions.append(
        h("button", { class: "btn btn-outline-primary btn-sm", type: "button", onclick: attempt }, "Retry"),
        h("button", {
          class: "btn btn-outline-secondary btn-sm", type: "button", title: "Cancel it on the server so it stops holding one of this job's upload slots",
          onclick: () => { upload.cancel(); release(); row.remove(); }
        }, "Discard"));
      ctx.report(e);
      live.changed();
    }
  };

  try { await attempt(); } finally { if (held) giveSlot(); }
}

/**
 * Reading the sheets of the files that have none. A worker does it (the identify-sheets task) and records number, title, discipline, kind and views for every page. This
 * asks for that task after files are stored, follows it, and tries once more if it ended without recording anything. If the task cannot be queued (it is not switched
 * on, say) it says so and offers the basic reading in the browser, which records every page as an unnamed plan and is no substitute.
 */
function sheetReaderCard(ctx, refresh) {
  const el = h("div", {});
  const st = { wanted: false, busy: false, queued: 0, failedToQueue: false };

  const show = (kind, title, body, ...buttons) => {
    clear(el);
    el.append(h("div", { class: `alert alert-${kind} d-flex justify-content-between align-items-center flex-wrap gap-2`, role: "status", dataset: { sheetReader: kind } },
      h("div", {}, h("strong", {}, title), body ? h("div", { class: "small" }, body) : null), h("div", { class: "d-flex gap-1" }, ...buttons)));
  };

  const queue = async () => {
    const queued = await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/tasks`, { taskType: TASK_TYPE, inputManifestRef: null, visionApprovalId: null }));
    if (queued) { st.queued++; st.failedToQueue = false; return true; }
    st.failedToQueue = true;
    return false;
  };

  const basic = async (unread) => {
    if (!(await ctx.ensureLock())) return;
    for (const f of unread) await recordPages(ctx, f, null);
    st.wanted = false;
    ctx.invalidate("files", "sheets");
    await refresh();
    await tick();
  };

  const retry = () => { st.queued = 0; st.failedToQueue = false; st.wanted = true; tick(); };

  async function tick() {
    if (st.busy) return;
    st.busy = true;
    try {
      const [files, sheets] = await Promise.all([ctx.files(true), ctx.sheets(true)]);
      const unread = filesNeedingSheets(files, sheets);
      if (!unread.length) {
        const was = st.wanted || el.firstChild;
        st.wanted = false;
        st.queued = 0;
        st.failedToQueue = false;
        clear(el);
        if (was) await refresh();
        return;
      }

      const basicButton = h("button", { class: "btn btn-outline-secondary btn-sm", type: "button", disabled: !ctx.canChange, onclick: () => basic(unread),
        title: "Records every page as an unnamed plan, with no title, discipline or views. A page recorded this way is not read again by the sheet reader." }, "Record pages in the browser (basic)");

      const showFailed = () => show("warning", "The sheets could not be read by a worker.", "The reason is in the message that appeared. Reading sheets may not be switched on, or no worker is connected.",
        h("button", { class: "btn btn-outline-primary btn-sm", type: "button", disabled: !ctx.canChange, onclick: retry }, "Try again"), basicButton);
      if (st.failedToQueue) { showFailed(); return; }

      if (!st.wanted) {
        show("info", `${unread.length} file${unread.length === 1 ? " has" : "s have"} no sheets yet.`, "A worker reads each page's number, title and kind. Nothing can be counted until that is done.",
          h("button", { class: "btn btn-primary btn-sm", type: "button", disabled: !ctx.canChange, onclick: retry }, "Read sheets"), basicButton);
        return;
      }

      const tasks = (await ctx.api.get(`/jobs/${ctx.jobId}/tasks`)) || [];
      const step = nextStep(unread, tasks, st.queued);
      if (step.action === "wait") { show("info", step.message, "This page updates on its own when it is done."); return; }
      if (step.action === "give-up") {
        show("danger", "The sheets could not be read.", step.message, h("button", { class: "btn btn-outline-primary btn-sm", type: "button", disabled: !ctx.canChange, onclick: retry }, "Try again"), basicButton);
        return;
      }

      if (await queue()) show("info", "Waiting for a worker to read the sheets…", "This page updates on its own when it is done.");
      else showFailed();
    } catch (e) {
      show("warning", "The state of sheet reading could not be checked.", e.message || "");
    } finally {
      st.busy = false;
    }
  }

  return { el, tick, want() { st.queued = 0; st.failedToQueue = false; st.wanted = true; return tick(); } };
}

/**
 * The uploads that are open on the server and not being sent from this page: ones left by a page that was closed or reloaded, or by a request that failed, and
 * other people's. Each can be cancelled; the person who started one can carry it on by choosing the same file again. Nothing here depends on the page that
 * started the upload still being alive.
 */
function openUploadsCard(ctx, live, uploadsHost, refresh) {
  const el = h("div", {});

  const cancelOne = async (u) => {
    if (!(await confirmDialog(`Cancel the upload of "${u.fileName}"? What has arrived so far is thrown away.`, { ok: "Cancel upload", kind: "danger" }))) return;
    try { await ctx.api.del(`/jobs/${ctx.jobId}/uploads/${u.uploadId}`); toast("Cancelled.", "success", 2500); } catch (e) { toast(e.message || "That could not be cancelled.", "error"); }
    await paint();
  };

  const clearStalled = async (stalled) => {
    if (!(await confirmDialog(`Cancel ${stalled.length} stalled upload${stalled.length === 1 ? "" : "s"}? Nothing has arrived for any of them for a while, and what each sent is thrown away.`, { ok: "Clear them", kind: "danger" }))) return;
    const results = await Promise.allSettled(stalled.map((u) => ctx.api.del(`/jobs/${ctx.jobId}/uploads/${u.uploadId}`)));
    const failed = results.filter((r) => r.status === "rejected");
    if (failed.length) toast(`${results.length - failed.length} cleared, ${failed.length} could not be: ${failed[0].reason?.message || "not allowed"}`, "error", 8000);
    else toast(`Cleared ${results.length}.`, "success", 2500);
    await paint();
  };

  const resume = (u) => {
    const input = h("input", { type: "file", accept: "application/pdf,.pdf", class: "d-none" });
    input.addEventListener("change", async () => {
      const file = input.files[0];
      if (!file) return;
      const problem = resumeProblem(u, file);
      if (problem) { toast(problem, "error", 9000); return; }
      if (namesDiffer(u, file) && !(await confirmDialog(`This file is called "${file.name}", but the upload was of "${u.fileName}". Carry on with it anyway? It is checked against the original when it finishes.`, { ok: "Carry on" }))) return;
      await startUpload(ctx, file, uploadsHost, refresh, live, u.uploadId);
    });
    input.click();
  };

  const row = (u) => {
    const d = describeUpload(u, ctx.me, live.owned);
    return h("tr", {},
      h("td", {}, h("strong", {}, u.fileName), h("div", { class: "small text-muted" }, fmtBytes(u.totalBytes))),
      h("td", { style: "min-width:9rem" }, h("div", { class: "progress", style: "height:.5rem" }, h("div", { class: "progress-bar", style: `width:${d.percent}%` })), h("div", { class: "small text-muted" }, `${d.percent}% sent`)),
      h("td", { class: "small" }, `started by ${d.who}, ${fmtDate(u.startedUtc)}`),
      h("td", {}, d.stalled ? badge("stalled", "warning") : badge("in progress", "secondary"), h("div", { class: "small text-muted" }, d.note)),
      h("td", { class: "text-end" }, h("div", { class: "d-flex gap-1 justify-content-end" },
        d.canResume ? h("button", { class: "btn btn-outline-primary btn-sm", type: "button", onclick: () => resume(u), title: "Choose the same file again and carry on from where it stopped" }, "Resume") : null,
        h("button", { class: "btn btn-outline-danger btn-sm", type: "button", onclick: () => cancelOne(u) }, "Cancel"))));
  };

  async function paint() {
    let list;
    try { list = await ctx.api.get(`/jobs/${ctx.jobId}/uploads`); } catch { return; }
    const rows = visibleUploads(list, live.owned);
    clear(el);
    if (!rows.length) return;
    const stalled = rows.filter((u) => describeUpload(u, ctx.me, live.owned).stalled);
    el.append(h("div", { class: "dw-card", dataset: { openUploads: "" } },
      h("div", { class: "d-flex justify-content-between align-items-center flex-wrap gap-2" }, h("h2", { class: "mb-0" }, `Uploads in progress (${rows.length})`),
        stalled.length ? h("button", { class: "btn btn-outline-danger btn-sm", type: "button", onclick: () => clearStalled(stalled) }, `Clear ${stalled.length} stalled`) : null),
      h("p", { class: "text-muted small" }, "These are still open on the server and count toward this job's limit on uploads at once. One that has not moved for a while is stalled: the page that was sending it closed or failed. Stalled uploads are also cleared automatically when the job needs the room."),
      h("table", { class: "table table-sm align-middle mb-0" }, h("thead", {}, h("tr", {}, ["File", "Sent", "Started", "State", ""].map((t) => h("th", {}, t)))), h("tbody", {}, rows.map(row)))));
  }

  return { el, paint };
}

/** Opens the stored file in the browser, reads its pages, and tells the server what it found. */
export async function recordPages(ctx, file, statusEl) {
  try {
    const doc = await openPdf(ctx.boot, { url: ctx.api.url(`/jobs/${ctx.jobId}/files/${file.fileId}/content?inline=true`) });
    const pages = await readPages(doc, { onProgress: (n, total) => { if (statusEl) statusEl.textContent = `Reading page ${n} of ${total}…`; } });
    const sheets = pages.map((p) => ({
      pageNo: p.pageNo, widthPts: p.widthPts, heightPts: p.heightPts, rotation: p.rotation, sheetNumber: p.sheetNumber, title: p.title, discipline: null,
      kind: "Plan", contentHash: null, hasTextLayer: p.hasTextLayer
    }));
    await ctx.api.post(`/jobs/${ctx.jobId}/files/${file.fileId}/sheets`, { sheets });
    if (statusEl) statusEl.textContent = `Stored. ${pages.length} page(s) recorded.`;
    const blind = pages.filter((p) => !p.hasTextLayer).length;
    if (blind) toast(`${blind} page(s) in ${file.fileName} have no live text. They will need OCR or hosted vision to be read.`, "info", 8000);
    return pages.length;
  } catch (e) {
    ctx.report(e);
    if (statusEl) statusEl.textContent = "Stored, but its pages could not be recorded. Use Record pages.";
    return 0;
  }
}

function filesTable(ctx, files, sheets, refresh) {
  const pagesByFile = new Map();
  for (const s of sheets) pagesByFile.set(s.fileId, (pagesByFile.get(s.fileId) || 0) + 1);

  const rows = files.map((f) => {
    const recorded = pagesByFile.get(f.fileId) || 0;
    const actions = [h("a", { class: "btn btn-outline-secondary btn-sm", href: ctx.api.url(`/jobs/${ctx.jobId}/files/${f.fileId}/content`) }, "Download")];
    if (!f.duplicateOf && recorded === 0 && ctx.canChange) {
      actions.push(h("button", {
        class: "btn btn-outline-primary btn-sm", type: "button",
        onclick: async (ev) => { ev.target.disabled = true; if (await ctx.ensureLock()) { await recordPages(ctx, f, null); ctx.invalidate("sheets"); await refresh(); } ev.target.disabled = false; }
      }, "Record pages (basic)"));
    }

    return h("tr", {}, h("td", {}, f.fileName, f.duplicateOf ? h("span", { class: "ms-2" }, badge("copy", "warning")) : null),
      h("td", {}, fmtBytes(f.bytes)), h("td", {}, f.duplicateOf ? "—" : recorded), h("td", {}, `${f.uploadedBy}, ${fmtDate(f.uploadedUtc)}`), h("td", { class: "text-end" }, h("div", { class: "d-flex gap-1 justify-content-end" }, actions)));
  });

  return h("div", { class: "dw-card" }, h("h2", {}, `Files (${files.length})`),
    files.length ? h("table", { class: "table table-sm align-middle" }, h("thead", {}, h("tr", {}, ["File", "Size", "Pages", "Uploaded", ""].map((t) => h("th", {}, t)))), h("tbody", {}, rows))
      : h("p", { class: "text-muted" }, "No drawings yet."));
}

function sheetsTable(ctx, files, sheets, refresh) {
  const fileNames = new Map(files.map((f) => [f.fileId, f.fileName]));
  const can = ctx.canChange;

  const patch = async (sheet, body) => {
    const ok = await ctx.edit(() => ctx.api.patch(`/jobs/${ctx.jobId}/sheets/${sheet.sheetId}`, body));
    if (ok) ctx.invalidate("sheets");
    else await refresh();
    return ok;
  };

  const rows = sheets.map((s) => {
    const why = outOfScopeReason(s);
    const number = h("input", { class: "form-control form-control-sm", value: s.sheetNumber || "", disabled: !can, maxlength: 40, "aria-label": `Sheet number of page ${s.pageNo}` });
    const title = h("input", { class: "form-control form-control-sm", value: s.title || "", disabled: !can, maxlength: 200, "aria-label": `Title of page ${s.pageNo}` });
    const kind = select(KINDS, s.kind, { disabled: !can, "aria-label": `Kind of page ${s.pageNo}` });
    const scope = h("input", { type: "checkbox", class: "form-check-input", checked: s.inScope, disabled: !can, "aria-label": `Page ${s.pageNo} is included in the takeoff`, title: "Include this page in the takeoff. Pages left out are skipped by detectors and are not reviewed or counted." });
    number.addEventListener("change", () => patch(s, { sheetNumber: number.value }));
    title.addEventListener("change", () => patch(s, { title: title.value }));
    kind.addEventListener("change", () => patch(s, { kind: kind.value }));
    scope.addEventListener("change", () => patch(s, { inScope: scope.checked }));
    return h("tr", { class: s.inScope ? "" : "text-muted" },
      h("td", {}, h("div", { class: "small text-muted" }, fileNames.get(s.fileId) || ""), `p. ${s.pageNo}`),
      h("td", {}, number), h("td", {}, title), h("td", {}, kind),
      h("td", { class: "text-center" }, scope, why ? h("div", { class: "small", dataset: { scopeReason: "" } }, why) : null),
      h("td", {}, [s.hasTextLayer ? null : badge("no text", "warning"), s.duplicateOf ? badge("duplicate", "secondary") : null, s.views.length ? badge(`${s.views.length} view(s)`, "light") : null]),
      h("td", { class: "text-end text-nowrap" },
        h("button", { class: "btn btn-outline-secondary btn-sm me-1", type: "button", disabled: !can, dataset: { editSheet: "" }, onclick: async () => { if (await editSheetDialog(ctx, s)) await refresh(); } }, "Edit…"),
        h("a", { class: "btn btn-outline-primary btn-sm", href: `#/review/${s.sheetId}` }, "Open")));
  });

  const summary = scopeSummary(sheets);
  return h("div", { class: "dw-card" }, h("h2", {}, `Sheets (${sheets.length})`),
    h("p", { class: "text-muted small" }, "A page is included in the takeoff unless it is a duplicate of one already on the job or another discipline (electrical, plumbing, ...): only mechanical sheets are counted. Detectors refer to a sheet by its number, so keep the numbers right."),
    summary ? h("div", { class: "alert alert-secondary py-1 px-2 small", dataset: { scopeSummary: "" } }, summary, " Tick Include to bring a page back.") : null,
    sheets.length ? h("div", { class: "table-responsive" }, h("table", { class: "table table-sm align-middle" },
      h("thead", {}, h("tr", {}, ["Page", "Sheet number", "Title", "Kind", "Include in takeoff", "", ""].map((t) => h("th", {}, t)))), h("tbody", {}, rows)))
      : h("p", { class: "text-muted" }, "Upload a drawing and its pages are recorded here."));
}
