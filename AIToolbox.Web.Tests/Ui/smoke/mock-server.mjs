// A stand-in for the Ductwork API and pages, enough to run the real screens in a real browser. It serves the site's static
// files, three page shells (the same hooks the Razor views render), a one-page PDF, and the JSON the screens read, with a
// little state so that edits can be seen to happen. It also checks that every request carries what the real API requires.

import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const wwwroot = path.resolve(here, "../../../AIToolbox.Web/wwwroot");

export const PAGE_W = 612;
export const PAGE_H = 792;

const TYPES = { ".js": "text/javascript", ".mjs": "text/javascript", ".css": "text/css", ".html": "text/html", ".json": "application/json", ".pdf": "application/pdf" };

/** A small but valid PDF with live text, so pdf.js has something real to read and draw. */
export function makePdf(pages = 2) {
  const objects = [];
  const add = (body) => { objects.push(body); return objects.length; };
  add("<< /Type /Catalog /Pages 2 0 R >>");
  const kids = [];
  add("PLACEHOLDER");
  const fontId = add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
  // One optional-content layer, "Added markup", holding a thick red bar: what another tool's lines look like to a viewer that can hide them.
  const ocgId = add("<< /Type /OCG /Name (Added markup) >>");
  objects[0] = `<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [${ocgId} 0 R] /D << /Order [${ocgId} 0 R] /ON [${ocgId} 0 R] >> >> >>`;
  for (let i = 1; i <= pages; i++) {
    const content = `BT /F1 14 Tf 40 700 Td (Unit plan ${i}) Tj ET BT /F1 18 Tf 500 40 Td (M1.${i}) Tj ET 0 0 1 RG 100 100 200 150 re S /OC /oc1 BDC 1 0 0 rg 50 40 300 40 re f EMC`;
    const contentId = add(`<< /Length ${content.length} >>\nstream\n${content}\nendstream`);
    const pageId = add(`<< /Type /Page /Parent 2 0 R /MediaBox [0 0 ${PAGE_W} ${PAGE_H}] /Resources << /Font << /F1 ${fontId} 0 R >> /Properties << /oc1 ${ocgId} 0 R >> >> /Contents ${contentId} 0 R >>`);
    kids.push(`${pageId} 0 R`);
  }

  objects[1] = `<< /Type /Pages /Kids [${kids.join(" ")}] /Count ${pages} >>`;
  let out = "%PDF-1.4\n";
  const offsets = [];
  objects.forEach((body, i) => { offsets.push(out.length); out += `${i + 1} 0 obj\n${body}\nendobj\n`; });
  const xref = out.length;
  out += `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n${offsets.map((o) => String(o).padStart(10, "0") + " 00000 n ").join("\n")}\ntrailer\n<< /Size ${objects.length + 1} /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF\n`;
  return Buffer.from(out, "latin1");
}

const shell = (page, extra = "", q = new URLSearchParams()) => `<!doctype html><html><head><meta charset="utf-8"><title>smoke</title>
<link rel="stylesheet" href="/css/ductwork.css"></head><body>
<div id="dw-boot" hidden data-api="/ductwork/api" data-base="/Ductwork" data-job-id="${page === "job" ? 1 : 0}" data-email="owner@example.com" data-admin="true"
 data-pdfjs="/lib/pdfjs/pdf.min.mjs" data-pdfjs-worker="/lib/pdfjs/pdf.worker.min.mjs"
 data-review-max-items="${q.get("maxItems") || 50000}" data-page-size="${q.get("pageSize") || 1000}"></div>
<form id="dw-token-form"><input name="__RequestVerificationToken" value="test-token"></form>
<main class="container-fluid app-shell" style="padding:1rem"><div id="dw-app" data-page="${page}"></div></main>
<script type="module" src="/js/ductwork/${{ job: "workbench", jobs: "jobs-list", admin: "admin", archives: "archives", status: "status" }[page]}.js"></script>${extra}</body></html>`;

// A traced run is measured like the real server does: points / 72 x scale ratio / 12, in feet to two decimals, with the box around the line.
let runState = null;
const PALETTE = ["#2563eb", "#ea580c", "#0d9488", "#a16207", "#4f46e5", "#be123c", "#0369a1", "#4d7c0f"];
// The layer a new run goes on when none is chosen: named after its type and size, made on first use (as the server does).
function layerFor(type, size) {
  const name = [type, size].filter(Boolean).join(" ").replace(/\s+/g, " ").trim();
  let l = runState.runLayers.find((x) => x.name.toLowerCase() === name.toLowerCase());
  if (!l) { l = { runLayerId: ++runState.runLayerSeq, name, color: PALETTE[runState.runLayers.length % PALETTE.length], revision: 1 }; runState.runLayers.push(l); }
  return l.runLayerId;
}

function runFields(path, viewId) {
  const view = runState.sheets.flatMap((x) => x.views).find((v) => v.viewId === viewId);
  let pts = 0;
  for (let i = 1; i < path.length; i++) pts += Math.hypot(path[i][0] - path[i - 1][0], path[i][1] - path[i - 1][1]);
  const xs = path.map((p) => p[0]);
  const ys = path.map((p) => p[1]);
  return { unit: "LF", quantity: Math.round((pts / 72) * (view?.scaleRatio || 0) / 12 * 100) / 100, box: [Math.min(...xs), Math.min(...ys), Math.max(...xs), Math.max(...ys)] };
}

// The totals lines for traced runs, worked out the way the real count sheet does it: a line per size and product, each run rounded up to whole packs unless a person set its packs,
// flagged when a lot is left over or the packs fall short, and the flag grey while the person's acknowledgement still matches.
function runTotals() {
  const st = runState;
  const runs = st.entities.filter((e) => e.path);
  const groups = new Map();
  for (const e of runs) { const k = `${e.size}|${e.jobProductId ?? ""}`; if (!groups.has(k)) groups.set(k, []); groups.get(k).push(e); }
  const out = [];
  for (const list of groups.values()) {
    const first = list[0];
    const product = st.products.find((p) => p.productId === first.jobProductId);
    const key = `|||${first.type.toLowerCase()}|${(first.size || "").toLowerCase()}||||lf|${first.jobProductId ?? ""}`;
    const own = st.settings.lines[key];
    const waste = own ?? st.settings.defaultWastePercent;
    const total = list.reduce((n, e) => n + e.quantity, 0);
    const plans = product ? list.map((e) => {
      const required = Math.round(e.quantity * (1 + waste / 100) * 10000) / 10000;
      const packs = e.packsOverride ?? Math.ceil(required / product.packQuantity);
      const supplied = packs * product.packQuantity;
      const leftoverPercent = supplied > 0 ? Math.round(((supplied - required) / supplied) * 10000) / 100 : 0;
      const flag = supplied < required ? "Short" : leftoverPercent > st.settings.leftoverFlagPercent ? "Leftover" : "None";
      const signature = flag === "None" ? null : `${flag.toLowerCase()}:${packs}:${required}:${product.packQuantity}:${st.settings.leftoverFlagPercent}`;
      return { entityId: e.publicId, revision: e.revision, buildingType: "Not assigned to a building type", length: e.quantity, multiplier: 1, required, packs, packsOverridden: e.packsOverride != null, packsTotal: packs, supplied,
        leftover: supplied - required, leftoverPercent, flag, flagSignature: signature, acknowledged: signature !== null && e.packFlagAck === signature };
    }) : [];
    out.push({ category: null, tag: null, type: first.type, size: first.size, manufacturer: null, model: null, customerPartCode: null, unit: "LF", total: Math.round(total * 100) / 100, knownPart: total, isComplete: true, pendingBuildingTypes: [], proposedCount: 0,
      lineKey: key, productId: first.jobProductId ?? null, productName: product?.name ?? null, packQuantity: product?.packQuantity ?? null, packUnit: product?.packUnit ?? null, wastePercent: waste, wasteIsDefault: own === undefined,
      countedWithAllowance: Math.round(total * (1 + waste / 100) * 10000) / 10000, packs: product ? plans.reduce((n, p) => n + p.packs, 0) : null, runs: plans, unacknowledgedFlags: plans.filter((p) => p.flag !== "None" && !p.acknowledged).length,
      entityIds: list.map((e) => e.publicId) });
  }

  return out;
}

export function createState() {
  const iso = "2026-10-16T12:00:00Z";
  const item = (n, over = {}) => ({
    entityId: n, publicId: `e${n}`, jobId: 1, buildingTypeId: 1, producerId: 1, processingTaskId: 1, detectionId: `d${n}`, type: "Boot", category: null, tag: null, size: "4x10x7", manufacturer: null, model: null,
    customerPartCode: null, quantity: 1, unit: "EA", method: "Text", family: "LabelFlagCount", confidence: 0.9, surfacedAs: "Batch", reviewLevelAtCreation: "Sensitive", reviewStatus: "Proposed",
    disposition: "Included", resolutionSource: "Detector", isStale: false, sheetViewRef: "M1.1", box: { x0: 100 + n * 40, y0: 120, x1: 130 + n * 40, y1: 140 }, evidence: "label", revision: 1, sheetViewId: null,
    dispositionReason: null, resolvedByRuleId: null, viewId: null, sheetId: null, runLayerId: null, ...over
  });
  return {
    products: [],
    settings: { defaultWastePercent: 0, leftoverFlagPercent: 15, lines: {} },
    violations: [], calls: [], lockHeld: false, fencing: 0, regionSeq: 0, runLayers: [], runLayerSeq: 0,
    job: { jobId: 1, publicId: "j1", name: "Whiteland Apartments", customerName: "Acme", projectName: "Phase 2", siteAddress: "1 Main St", ownerEmail: "owner@example.com", state: "Draft", completionVersion: 0, stateVersion: 3,
      reviewLevel: "Sensitive", baselineManualHours: null, createdUtc: iso, createdBy: "owner@example.com", updatedUtc: iso },
    members: [{ jobId: 1, userEmail: "owner@example.com", role: "Owner", addedUtc: iso, addedBy: "owner@example.com" }, { jobId: 1, userEmail: "ed@example.com", role: "Editor", addedUtc: iso, addedBy: "owner@example.com" }],
    tags: ["Bid"], steps: { Setup: "Done", Process: "Active", Review: "NotStarted", Report: "NotStarted" },
    files: [{ fileId: "f1", fileName: "mech.pdf", bytes: 4096, sha256: "a".repeat(64), contentType: "application/pdf", revision: 1, duplicateOf: null, uploadedBy: "owner@example.com", uploadedUtc: iso }],
    sheets: [
      { sheetId: "s1", fileId: "f1", pageNo: 1, sheetNumber: "M1.1", title: "Level 1", discipline: "Mechanical", kind: "Plan", widthPts: PAGE_W, heightPts: PAGE_H, rotation: 0, hasTextLayer: true, inScope: true, contentHash: null, duplicateOf: null, views: [], regions: [] },
      { sheetId: "s2", fileId: "f1", pageNo: 2, sheetNumber: "M1.2", title: "Level 2", discipline: "Mechanical", kind: "Plan", widthPts: PAGE_W, heightPts: PAGE_H, rotation: 0, hasTextLayer: false, inScope: true, contentHash: null, duplicateOf: null, views: [{ viewId: "vd1", title: "1. LEVEL 2 PLAN", floor: null, type: "Plan", buildingTypeId: null, polygon: [[100, 100], [900, 100], [900, 600], [100, 600]], scaleRatio: 96, scaleMethod: "Stated", scaleCalibration: null, scaleSetBy: "c1:farm", scaleSetUtc: "2026-10-16T12:00:00Z", extractionMethod: "Geometry" }], regions: [] }
    ],
    types: [{ buildingTypeId: 1, publicId: "b1", jobId: 1, name: "Type 4", kind: "UnitType", multiplier: 26, multiplierSource: "Manual", multiplierEvidence: null, confirmed: true, confirmedBy: "owner@example.com", notes: null },
      { buildingTypeId: 2, publicId: "b2", jobId: 1, name: "Type 5", kind: "UnitType", multiplier: null, multiplierSource: null, multiplierEvidence: null, confirmed: false, confirmedBy: null, notes: null }],
    entities: [item(1), item(2, { size: "4x12x7", confidence: 0.5 }), item(3, { reviewStatus: "Verified", revision: 2 }), item(4, { disposition: "TBD", tag: "100 CFM", confidence: 0.3 }), item(5, { buildingTypeId: 2 }), item(6, { sheetViewRef: "M1.2" })],
    findings: [{ findingId: "fi1", entityId: "e2", item: "Boot 4x12x7", kind: "GrammarVariant", question: "A boot labelled 4x12: is the depth 7?", candidates: ["4x12x7", "4x12x4"], evidence: "label 4x12", state: "Open", resolvedByKind: null, resolvedRuleId: null, resolvedBy: null, resolvedUtc: null, resolutionNote: null, createdUtc: iso }],
    rules: [{ ruleId: "r1", ruleKey: "k1", version: 1, name: "Depth 7", description: "Convention", scope: "Job", buildingTypeId: null, sheetId: null, match: { type: "Boot", sizePattern: "^\\d+x\\d+$" }, action: { sizeSuffix: "x7" }, status: "Approved", createdBy: "owner@example.com", createdUtc: iso, approvedBy: "owner@example.com", approvedUtc: iso, retiredBy: null, retiredUtc: null, retireReason: null }],
    tasks: [{ processingTaskId: 1, publicId: "t1", jobId: 1, taskType: "detect-residential-labels", status: "Succeeded", cancelRequested: false, progressDone: 4, progressTotal: 4, progressMessage: "Done", attempt: 1, maxAttempts: 3, sendsDrawingContentToHostedModel: false, createdUtc: iso, createdBy: "owner@example.com", startedUtc: iso, finishedUtc: iso, errorMessage: null }],
    audit: [{ jobId: 1, eventId: 1, occurredUtc: iso, actorType: "User", actorEmail: "owner@example.com", actorDisplayName: "owner", category: "job", action: "job.created", summary: "Created the job.", beforeJson: null, afterJson: "{\"name\":\"x\"}", reason: null }],
    approvals: [], transmissions: [],
    managers: [{ userEmail: "mgr@example.com", grantedBy: "admin@example.com", grantedUtc: iso }],
    old: { state: "Closed", polled: 0, archive: null, op: null },
    workers: [{ workerInstanceId: 1, workerName: "farm-1", workerId: "c5:farm-1", apiConsumerId: 5, keyName: "Ductwork worker: farm-1", keyEnabled: true, hostName: "FARM-01", workerVersion: "1.0.0", contractVersion: "0.1.0",
      taskTypes: ["detect-residential-labels"], maxConcurrency: 2, firstSeenUtc: iso, lastSeenUtc: iso, lastClaimUtc: iso, secondsSinceSeen: 4, runningTasks: 1, status: "Online", drainRequested: false, drainRequestedBy: null, drainRequestedUtc: null }],
    uploads: new Map(), nextEntity: 100
  };
}

export function startServer(state = createState()) {
  runState = state;
  const pdf = makePdf(2);
  const json = (res, status, body) => { res.writeHead(status, { "Content-Type": "application/json" }); res.end(body === undefined ? "" : JSON.stringify(body)); };
  const readBody = (req) => new Promise((resolve) => { const chunks = []; req.on("data", (c) => chunks.push(c)); req.on("end", () => resolve(Buffer.concat(chunks))); });
  const err = (res, status, code, error) => json(res, status, { code, error });

  const server = http.createServer(async (req, res) => {
    const url = new URL(req.url, "http://x");
    const p = url.pathname;
    try {
      if (p === "/__seed-unread-file" && req.method === "POST") {
        state.files.push({ fileId: "f-unread", fileName: "unread.pdf", bytes: 4096, sha256: "b".repeat(64), contentType: "application/pdf", revision: 1, duplicateOf: null, uploadedBy: "owner@example.com", uploadedUtc: "2026-10-16T12:00:00Z" });
        return json(res, 200, { seeded: 1 });
      }
      if (p === "/__unseed-unread-file" && req.method === "POST") {
        state.files = state.files.filter((f) => f.fileId !== "f-unread");
        state.tasks = state.tasks.filter((t) => t.taskType !== "identify-sheets");
        return json(res, 200, { ok: true });
      }
      if (p === "/__seed-uploads" && req.method === "POST") {
        // Two uploads left open: one of this person's that never got a piece in (the 405 case), and another person's that was half sent.
        state.uploads.set("stuck1", { id: "stuck1", total: 5000, received: 0, chunk: 4096, name: "stuck-405.pdf", bytes: [], stalled: true, idle: 1500, by: "owner@example.com" });
        state.uploads.set("stuck2", { id: "stuck2", total: 8000, received: 4096, chunk: 4096, name: "half-sent.pdf", bytes: [], stalled: true, idle: 3000, by: "ed@example.com" });
        return json(res, 200, { seeded: 2 });
      }
      if (p === "/__state") return json(res, 200, { violations: state.violations, calls: state.calls, entities: state.entities, runLayers: state.runLayers, tasks: state.tasks, lockHeld: state.lockHeld, job: state.job, uploads: [...state.uploads.values()].map((u) => ({ id: u.id, received: u.received, total: u.total })), files: state.files, sheets: state.sheets, types: state.types, findings: state.findings, rules: state.rules, tags: state.tags, approvals: state.approvals, steps: state.steps, products: state.products, settings: state.settings });
      if (p === "/Ductwork") { res.writeHead(200, { "Content-Type": "text/html" }); return res.end(shell("jobs")); }
      if (/^\/Ductwork\/Jobs\/\d+$/.test(p)) { res.writeHead(200, { "Content-Type": "text/html" }); return res.end(shell("job", "", url.searchParams)); }
      if (p === "/Ductwork/Archives") { res.writeHead(200, { "Content-Type": "text/html" }); return res.end(shell("archives")); }
      if (p === "/Ductwork/Status") { res.writeHead(200, { "Content-Type": "text/html" }); return res.end(shell("status")); }
      if (p === "/Ductwork/Admin") { res.writeHead(200, { "Content-Type": "text/html" }); return res.end(shell("admin")); }
      if (/\/files\/[^/]+\/content$/.test(p)) {
        res.writeHead(200, { "Content-Type": "application/pdf", "Content-Length": pdf.length, "Accept-Ranges": "bytes" });
        return res.end(pdf);
      }

      if (p.startsWith("/ductwork/api/")) return await api(req, res, url, p.slice("/ductwork/api".length), await readBody(req));

      const file = path.join(wwwroot, decodeURIComponent(p));
      if (!file.startsWith(wwwroot) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) { res.writeHead(404); return res.end("not found: " + p); }
      res.writeHead(200, { "Content-Type": TYPES[path.extname(file)] || "application/octet-stream" });
      return fs.createReadStream(file).pipe(res);
    } catch (e) {
      res.writeHead(500);
      res.end(String(e.stack || e));
    }
  });

  // One job the Archives page can act on. It moves through archiving and restoring as the page asks again, standing in for the server working.
  function oldJobView() {
    const o = state.old;
    if ((o.state === "Archiving" || o.state === "Restoring") && o.polled++ >= 1) {
      if (o.state === "Archiving") { o.state = o.requested?.kind === "Purge" ? "Archived" : "Closed"; o.archive = { status: o.requested?.kind === "Purge" ? "Purged" : "Ready" }; o.op = { operationId: 5, jobId: 7, kind: o.requested?.kind === "Purge" ? "ArchivePurge" : "ArchiveZip", status: "Succeeded", finishedUtc: "2026-10-16T12:00:00Z" }; }
      else { o.state = "Closed"; o.archive = { status: "Ready" }; o.op = { operationId: 6, jobId: 7, kind: "Restore", status: "Succeeded", finishedUtc: "2026-10-16T12:00:00Z" }; }
    } else if (o.state === "Archiving" || o.state === "Restoring") {
      o.op = { operationId: 5, jobId: 7, kind: o.state === "Restoring" ? "Restore" : o.requested?.kind === "Purge" ? "ArchivePurge" : "ArchiveZip", status: "Running", message: o.state === "Restoring" ? "Putting the job back." : "Writing the archive.", progressDone: 40, progressTotal: 100 };
    }

    const a = o.archive && { archiveId: 3, jobId: 7, completionVersion: 1, kind: "Purge", status: o.archive.status, stateAtArchive: "Closed", sizeBytes: 123456, sourceFileCount: 1, createdUtc: "2026-10-16T12:00:00Z", createdBy: "owner@example.com", storageKey: "jobs/7/x.zip", lastProblem: null };
    return { admin: true, problems: [], jobs: [{ jobId: 7, name: "Old Bid", customerName: "Acme", projectName: null, ownerEmail: "owner@example.com", state: o.state, completionVersion: 1, updatedUtc: "2026-10-16T12:00:00Z", latestArchive: a, operation: o.op }] };
  }

  async function api(req, res, url, route, body) {
    const method = req.method;
    state.calls.push(`${method} ${route}${url.search}`);
    // What the real API demands of every request.
    if (!req.headers["x-ductwork-tab"] || req.headers["x-ductwork-tab"].length < 8) state.violations.push(`no tab id: ${method} ${route}`);
    if (method !== "GET" && req.headers.requestverificationtoken !== "test-token") state.violations.push(`no antiforgery token: ${method} ${route}`);
    // Everything that changes a job's content needs the fencing token. These do not: they are not edits of content.
    const exempt = /(\/tags|\/members|\/baseline|\/activity|\/lock|\/vision|\/uploads\/[^/]+$|\/uploads\/[^/]+\/resume|\/rules\/preview|\/cancel|^\/jobs\/1\/(complete|close|reopen|archive|restore)|^\/admin)/;
    const needsLock = (m, r) => m !== "GET" && r.startsWith("/jobs/1") && !exempt.test(r);
    if (needsLock(method, route) && !req.headers["x-ductwork-fencing-token"]) {
      state.violations.push(`no fencing token: ${method} ${route}`);
      return err(res, 400, "bad-request", "Send the fencing token.");
    }

    const bodyJson = () => { try { return body.length ? JSON.parse(body.toString("utf8")) : {}; } catch { return {}; } };
    const m = (re) => route.match(re);
    const entity = (id) => state.entities.find((e) => e.publicId === id);
    const bump = (e, patch) => { Object.assign(e, patch); e.revision += 1; return e; };
    let r;

    if (method === "GET") {
      if (route === "/jobs") return json(res, 200, [state.job]);
      if (route === "/jobs/1") return json(res, 200, { job: state.job, myRole: "Owner", canEdit: true, members: state.members, tags: state.tags, steps: state.steps, lifecycleEditable: state.job.state === "Draft" });
      if (route === "/jobs/1/lock") return json(res, 200, { holder: null, youHoldIt: state.lockHeld, fencingToken: state.lockHeld ? state.fencing : null, pendingRequest: null });
      if (route === "/jobs/1/sheets") return json(res, 200, state.sheets);
      if (route === "/jobs/1/files") return json(res, 200, state.files);
      if (route === "/jobs/1/entities") {
        // Paged like the real API: in id order, with the total and where the next page starts (null on the last).
        const after = Number(url.searchParams.get("after") || 0);
        const size = Math.max(1, Number(url.searchParams.get("limit") || 1000));
        const rest = state.entities.filter((e) => e.entityId > after).sort((a, b) => a.entityId - b.entityId);
        const items = rest.slice(0, size);
        return json(res, 200, { items, total: state.entities.length, pageSize: size, nextAfter: rest.length > size ? items[items.length - 1].entityId : null });
      }
      if (route === "/jobs/1/building-types") return json(res, 200, state.types);
      if (route === "/jobs/1/products") return json(res, 200, state.products.map((p) => ({ ...p, itemCount: state.entities.filter((e) => e.jobProductId === p.productId).length })));
      if (route === "/jobs/1/findings") return json(res, 200, state.findings);
      if (route === "/jobs/1/rules") return json(res, 200, state.rules);
      if ((r = m(/^\/jobs\/1\/rules\/([^/]+)\/preview$/))) return json(res, 200, { changes: [{ entityId: 2, entityPublicId: "e2", item: "Boot 4x12x7", change: "size 4x12 -> 4x12x7" }], skipped: [], conflicts: [] });
      if (route === "/jobs/1/tasks") return json(res, 200, state.tasks);
      if (route === "/jobs/1/audit") return json(res, 200, state.audit);
      if (route === "/jobs/1/audit/verify") return json(res, 200, { isValid: true, eventCount: 1, firstBadEventId: null, problem: null, headHash: "x" });
      if (route === "/jobs/1/activity") return json(res, 200, { jobId: 1, activeSeconds: 7200, idleSeconds: 600, sessions: 3, byUser: [{ userEmail: "owner@example.com", activeSeconds: 7200 }] });
      if (route === "/jobs/1/vision-approvals") return json(res, 200, state.approvals);
      if (route === "/jobs/1/vision-transmissions") return json(res, 200, state.transmissions);
      if (route === "/vision/policy") return json(res, 200, { enabled: true, noticeText: "Drawing content leaves this server.", noticeVersion: 2, approverRule: "EditPermission", requireReason: true, maxPagesPerApproval: 10, maxImagesPerPage: 6, approvalLifetimeMinutes: 60, providers: [{ providerId: 7, name: "Foundry Vision", model: "vision-1", governanceRoute: "Microsoft Foundry" }] });
      if (route === "/task-types") return json(res, 200, [{ taskType: "detect-residential-labels", sendsDrawingContent: false, maxAttempts: 3 }, { taskType: "classify-crops", sendsDrawingContent: true, maxAttempts: 2 }]);
      if ((r = m(/^\/jobs\/1\/entities\/([^/]+)\/history$/))) return json(res, 200, [{ entityRevisionId: 1, entityId: 3, revisionNo: 2, action: "Reviewed", changedBy: "owner@example.com", changedUtc: "2026-10-16T12:00:00Z", reason: null, beforeJson: "{}", afterJson: "{}", undoOfRevisionNo: null }]);
      if (route === "/jobs/1/run-layers") return json(res, 200, state.runLayers.map((l) => ({ ...l, itemCount: state.entities.filter((e) => e.runLayerId === l.runLayerId).length })));
      if (route === "/jobs/1/reports") return json(res, 200, [{ reportId: "11111111-1111-1111-1111-111111111111", completionVersion: 1, format: "xlsx", fileName: "count-sheet-1-v1-20261016.xlsx", bytes: 8192, isFinal: true, generatedBy: "owner@example.com", generatedUtc: "2026-10-16T12:00:00Z", sha256: "ab" }]);
      if (route === "/jobs/1/count-sheet") {
        const sheet = {
          jobId: 1, isFinal: false, unconfirmedBuildingTypes: ["Type 5"], openFindings: [{ findingId: "fi1", kind: "GrammarVariant", question: "A boot labelled 4x12: is the depth 7?", item: "Boot 4x12x7" }],
          openItems: [{ buildingType: "Type 4", type: "CfmOnlyTerminal", tag: "100 CFM", size: null, quantity: 1, unit: "EA", disposition: "TBD", reason: "Not decided" }],
          blocks: [{ buildingTypeId: 1, name: "Type 4", kind: "UnitType", multiplier: 26, multiplierSource: "Manual", multiplierEvidence: null, multiplierConfirmed: true, isUnassigned: false,
            lines: [{ category: null, tag: null, type: "Boot", size: "4x10x7", manufacturer: null, model: null, customerPartCode: null, unit: "EA", disposition: "Included", quantityPerBuilding: 3, multiplier: 26, extendedQuantity: 78, state: "Known", entityCount: 3, verifiedCount: 1, proposedCount: 2, staleCount: 0 }] },
          { buildingTypeId: 2, name: "Type 5", kind: "UnitType", multiplier: null, multiplierSource: null, multiplierEvidence: null, multiplierConfirmed: false, isUnassigned: false,
            lines: [{ category: null, tag: null, type: "Boot", size: "4x10x7", manufacturer: null, model: null, customerPartCode: null, unit: "EA", disposition: "Included", quantityPerBuilding: 1, multiplier: null, extendedQuantity: null, state: "MultiplierUnconfirmed", entityCount: 1, verifiedCount: 0, proposedCount: 1, staleCount: 0 }] }],
          totals: [{ category: null, tag: null, type: "Boot", size: "4x10x7", manufacturer: null, model: null, customerPartCode: null, unit: "EA", total: null, knownPart: 78, isComplete: false, pendingBuildingTypes: ["Type 5"], proposedCount: 3,
            lineKey: "boot", productId: null, productName: null, wastePercent: 0, wasteIsDefault: true, countedWithAllowance: null, packs: null, runs: [], unacknowledgedFlags: 0, entityIds: ["e1", "e2"] }]
        };
        sheet.settings = { defaultWastePercent: state.settings.defaultWastePercent, leftoverFlagPercent: state.settings.leftoverFlagPercent };
        sheet.totals.push(...runTotals());
        // Each subtotal area marked on a sheet shows its own copy of the lines, for the items inside it.
        sheet.areaSubtotals = state.sheets.flatMap((sh) => sh.regions.filter((x) => x.kind === "Subtotal").map((x) => ({
          regionId: x.regionId, label: x.label, sheetLabel: sh.sheetNumber,
          totals: [{ ...sheet.totals[0], total: 12, knownPart: 12, isComplete: true, pendingBuildingTypes: [], proposedCount: 0 }]
        })));
        sheet.areaNotes = state.sheets.flatMap((sh) => sh.regions.map((x) => ({ regionId: x.regionId, kind: x.kind, label: x.label, reason: x.reason, sheetLabel: sh.sheetNumber, items: 3 })));
        return json(res, 200, sheet);
      }
      if (route === "/jobs/1/archive") return json(res, 200, { state: "Draft", canArchive: false, canRestore: false, archives: [], operations: [] });
      if (route === "/admin/job-managers") return json(res, 200, state.managers);
      if (route === "/archives") return json(res, 200, oldJobView());
      if (route === "/admin/workers") return json(res, 200, state.workers);
      if (route === "/workers/summary") return json(res, 200, { online: state.workers.filter((w) => w.status === "Online").length, draining: state.workers.filter((w) => w.status === "Draining").length, total: state.workers.length });
      if (route === "/admin/status/checks") return json(res, 200, { asOfUtc: "2026-10-19T12:00:00Z", overall: "Problem", serverContractVersion: "0.1.0", checks: [
        { id: "schema", group: "Database", title: "Database schema is current", level: "Ok", detail: "All 15 migrations are applied.", fix: null },
        { id: "workers.none", group: "Workers", title: "No worker has ever connected", level: "Problem", detail: "Detection runs on a worker.", fix: "Create a worker key on the Ductwork settings page." },
        { id: "storage.drawings", group: "Storage", title: "Drawings folder is in the default place inside the app", level: "Warning", detail: "D:/app/App_Data/ductwork: 120 GB free.", fix: "Set Ductwork:ArtifactRoot." }] });
      if (route === "/admin/status/activity") return json(res, 200, { asOfUtc: "2026-10-19T12:00:00Z", jobsByState: [{ state: "Draft", jobs: 2 }], tasksQueued: 1, tasksRunning: 1, jobsWithActiveTasks: 1, oldestQueuedSeconds: 120,
        activeTasks: [{ taskId: 1, jobId: 1, jobName: "Whiteland Apartments", ownerEmail: "owner@example.com", taskType: "detect-residential-labels", status: "Running", startedBy: "ed@example.com", queuedUtc: "2026-10-19T11:50:00Z", startedUtc: "2026-10-19T11:55:00Z", progressDone: 3, progressTotal: 10, progressMessage: "page 3 of 10", attempt: 1, maxAttempts: 3, worker: "worker-1", cancelRequested: false, sendsToHostedModel: false }],
        activeTasksTotal: 2,
        openJobs: [{ jobId: 1, name: "Whiteland Apartments", ownerEmail: "owner@example.com", createdBy: "owner@example.com", state: "Draft", createdUtc: "2026-10-01T12:00:00Z", updatedUtc: "2026-10-19T11:00:00Z", reviewLevel: "Normal", members: 3, items: 412, activeTasks: 1, editingBy: "ed@example.com", lastActivityUtc: "2026-10-19T11:59:00Z" }],
        openJobsTotal: 2, peopleOnJobs: [{ userEmail: "ed@example.com", jobId: 1, jobName: "Whiteland Apartments", step: "Review", sessionStartedUtc: "2026-10-19T11:30:00Z", lastSeenUtc: "2026-10-19T11:59:40Z" }], archiveOperations: [], openUploads: 0 });
      if (route === "/admin/status/stats") return json(res, 200, { asOfUtc: "2026-10-19T12:00:00Z", totalJobs: 9, jobsByState: [{ state: "Complete", jobs: 5 }, { state: "Draft", jobs: 4 }], months: [{ month: "2026-09", created: 3, completed: 2 }, { month: "2026-10", created: 6, completed: 3 }],
        completedJobs: 5, averageDaysToComplete: 4.5, medianDaysToComplete: 3.2, averageActiveHoursPerCompletedJob: 2.5, jobsWithBaseline: 4, baselineManualHours: 40, activeHoursOnThoseJobs: 10,
        items: { total: 2000, proposed: 100, verified: 1700, rejected: 50, addedByHand: 150, jobsWithItems: 7 },
        tasks: [{ taskType: "detect-residential-labels", runs: 12, succeeded: 10, failed: 1, cancelled: 1, active: 0, averageSeconds: 95, retries: 2, lastFinishedUtc: "2026-10-19T10:00:00Z" }],
        owners: [{ ownerEmail: "owner@example.com", jobs: 9, open: 4, completed: 5, closed: 0 }], ownersTotal: 1, reportsIssued: 15, archivedJobs: 1 });
      if (route === "/admin/task-bindings") return json(res, 200, [{ taskBindingId: 1, taskType: "detect-residential-labels", producerId: 1, evalRunId: 1, sendsDrawingContentToHostedModel: false, maxAttempts: 3, activeFromUtc: "2026-10-16T12:00:00Z", retiredUtc: null, createdBy: "admin@example.com" }]);
      if (route === "/admin/task-bindings/producers") return json(res, 200, [{ producerId: 1, kind: "Algorithm", label: "residential-label-counter 0.1.0", supportsVision: false, evalRuns: [{ evalRunId: 1, taskKey: "bind", startedUtc: "2026-10-16T12:00:00Z", finishedUtc: null }] }]);
      if (route === "/admin/vision-policy") return json(res, 200, { policy: { enabled: false, allowedProviderIds: [], approverRule: "EditPermission", noticeText: "Notice", noticeVersion: 1, maxPagesPerApproval: 10, maxImagesPerPage: 6, requireReason: true, approvalLifetimeMinutes: 60, standingTaskTypes: [], standingMaxPagesPerJob: 0, changedBy: "", changedUtc: null }, providers: [{ providerId: 7, name: "Foundry Vision", model: "vision-1", governanceRoute: "Microsoft Foundry", enabled: true, eligible: true, whyNot: null }, { providerId: 8, name: "Plain", model: "text", governanceRoute: null, enabled: true, eligible: false, whyNot: "The provider is not vision-enabled." }] });
      if (route === "/jobs/1/uploads") {
        const now = Date.now();
        return json(res, 200, [...state.uploads.values()].filter((u) => u.open !== false && !u.done).map((u) => ({
          uploadId: u.id, fileName: u.name, totalBytes: u.total, receivedBytes: u.received, status: "Open", chunkBytes: u.chunk, startedBy: u.by || "owner@example.com",
          startedUtc: new Date(now - (u.idle || 0) * 1000 - 60000).toISOString(), lastActivityUtc: new Date(now - (u.idle || 0) * 1000).toISOString(), idleSeconds: u.idle || 0, isStalled: !!u.stalled, isExpired: false })));
      }
      let uploadStatus;
      if ((uploadStatus = m(/^\/jobs\/1\/uploads\/([^/]+)$/))) { const u = state.uploads.get(uploadStatus[1]); return u ? json(res, 200, { uploadId: u.id, receivedBytes: u.received, totalBytes: u.total, status: "Open", chunkBytes: u.chunk }) : err(res, 404, "not-found", "No such upload."); }
      return err(res, 404, "not-found", `mock has no GET ${route}`);
    }

    if (route === "/jobs/1/lock" && method === "POST") { state.lockHeld = true; state.fencing += 1; return json(res, 200, { outcome: "Acquired", fencingToken: state.fencing, holder: { email: "owner@example.com", name: "owner", isExpired: false } }); }
    if (route === "/jobs/1/lock" && method === "DELETE") { state.lockHeld = false; return json(res, 200, { released: true }); }
    if (route === "/jobs/1/lock/heartbeat") return json(res, 200, { stillHolder: state.lockHeld, message: null, pendingRequest: null });
    if (route === "/jobs/1/activity/heartbeat") return json(res, 200, { activeSeconds: 1, idleSeconds: 0, heartbeats: 1 });
    if (route === "/jobs/1/activity/end") return json(res, 200, { ended: true });

    if (method === "PUT" && (r = m(/^\/jobs\/1\/entities\/([^/]+)\/review$/))) {
      const e = entity(r[1]); const b = bodyJson();
      if (!e) return err(res, 404, "not-found", "No such item.");
      if (b.expectedRevision !== e.revision) return json(res, 409, { code: "version-conflict", error: "Changed by someone else.", actualRevision: e.revision });
      return json(res, 200, bump(e, { reviewStatus: b.status }));
    }
    if (method === "POST" && route === "/jobs/1/entities/review") {
      const b = bodyJson(); let changed = 0;
      for (const id of b.entityIds || []) { const e = entity(id); if (e && e.reviewStatus !== b.status) { bump(e, { reviewStatus: b.status }); changed++; } }
      return json(res, 200, { changed, requested: (b.entityIds || []).length });
    }
    if (method === "POST" && (r = m(/^\/jobs\/1\/entities\/([^/]+)\/undo$/))) { const e = entity(r[1]); return json(res, 200, bump(e, { reviewStatus: "Proposed" })); }
    if (method === "POST" && route === "/jobs/1/undo") { const e = state.entities.find((x) => x.revision > 1) || state.entities[0]; return json(res, 200, bump(e, { reviewStatus: "Proposed" })); }
    if (method === "PATCH" && (r = m(/^\/jobs\/1\/entities\/([^/]+)$/))) { const e = entity(r[1]); const b = bodyJson(); const run = b.path ? runFields(b.path, b.viewId || e.viewId) : {}; return json(res, 200, bump(e, { size: b.size ?? e.size, quantity: b.quantity ?? e.quantity, ...(b.jobProductId != null ? { jobProductId: b.jobProductId } : {}), ...(b.runLayerId != null ? { runLayerId: b.runLayerId } : {}), ...(b.clearRunLayer ? { runLayerId: null } : {}), ...(b.appliesToAllBuildingTypes === true ? { appliesToAllBuildingTypes: true, buildingTypeId: null } : b.buildingTypeId != null ? { appliesToAllBuildingTypes: false, buildingTypeId: b.buildingTypeId } : b.appliesToAllBuildingTypes === false ? { appliesToAllBuildingTypes: false } : {}), ...(b.clearJobProduct ? { jobProductId: null } : {}),
      ...(b.packsOverride != null ? { packsOverride: b.packsOverride } : {}), ...(b.clearPacksOverride ? { packsOverride: null } : {}), ...(b.packFlagAck != null ? { packFlagAck: b.packFlagAck } : {}), ...(b.clearPackFlagAck ? { packFlagAck: null } : {}), ...(b.path ? { path: b.path, quantity: run.quantity, box: { x0: run.box[0], y0: run.box[1], x1: run.box[2], y1: run.box[3] } } : {}) })); }
    // Registers on boots: one grille per boot that has none, its size the boot's face. A boot that already has one (of any state) is left alone.
    if (method === "POST" && route === "/jobs/1/registers/attach") {
      const b = bodyJson();
      const boots = state.entities.filter((e) => !e.parentId && (b.bootIds?.length ? b.bootIds.includes(e.publicId) : e.type === "Boot" && e.reviewStatus !== "Rejected"));
      let added = 0, had = 0;
      for (const boot of boots) {
        if (state.entities.some((x) => x.parentId === boot.publicId)) { had++; continue; }
        const parts = (boot.size || "").split("x");
        state.entities.push({ ...boot, entityId: state.nextEntity, publicId: `e${state.nextEntity++}`, type: "Grille", size: parts.length >= 3 ? `${parts[0]}x${parts[1]}` : boot.size, tag: null, model: b.finish || null,
          parentId: boot.publicId, sizeFollowsParent: true, reviewStatus: "Manual", resolutionSource: "UserAdded", method: "Manual", family: null, confidence: 1, revision: 1, jobProductId: b.jobProductId ?? null, runLayerId: null, evidence: "A register on this boot" });
        added++;
      }

      return json(res, 200, { added, alreadyHad: had, considered: boots.length });
    }

    if (method === "POST" && route === "/jobs/1/entities") {
      const b = bodyJson();
      if (b.path) Object.assign(b, runFields(b.path, b.viewId));
      const e = { entityId: state.nextEntity, publicId: `e${state.nextEntity++}`, jobId: 1, buildingTypeId: b.buildingTypeId, type: b.type, size: b.size, tag: b.tag, quantity: b.quantity, unit: b.unit, method: "Manual", family: null, confidence: 1,
        reviewStatus: "Manual", disposition: "Included", resolutionSource: "UserAdded", isStale: false, sheetViewRef: null, box: { x0: b.box[0], y0: b.box[1], x1: b.box[2], y1: b.box[3] }, path: b.path || null, jobProductId: b.jobProductId ?? null, runLayerId: b.path ? (b.runLayerId ?? layerFor(b.type, b.size)) : null, evidence: b.evidence, revision: 1, viewId: b.viewId, sheetId: (state.sheets.find((x) => x.views.some((v) => v.viewId === b.viewId)) || { sheetId: "s1" }).sheetId };
      state.entities.push(e);
      return json(res, 201, e);
    }
    if (method === "PUT" && route === "/jobs/1/count-settings") {
      const b = bodyJson();
      if (b.defaultWastePercent != null) state.settings.defaultWastePercent = b.defaultWastePercent;
      if (b.leftoverFlagPercent != null) state.settings.leftoverFlagPercent = b.leftoverFlagPercent;
      return json(res, 200, state.settings);
    }
    if (method === "PUT" && route === "/jobs/1/count-settings/lines") {
      const b = bodyJson();
      if (b.wastePercent == null) delete state.settings.lines[b.lineKey]; else state.settings.lines[b.lineKey] = b.wastePercent;
      return json(res, 200, state.settings);
    }
    if (method === "POST" && route === "/jobs/1/products/assign") {
      const b = bodyJson();
      for (const e of state.entities) if ((b.entityIds || []).includes(e.publicId)) e.jobProductId = b.productId;
      return json(res, 200, { changed: (b.entityIds || []).length, requested: (b.entityIds || []).length });
    }
    if (method === "POST" && route === "/jobs/1/products") {
      const b = bodyJson();
      const p = { productId: state.products.length + 1, name: b.name, itemCode: b.itemCode, description: b.description, packQuantity: b.packQuantity, packUnit: b.packUnit, source: "Manual", isActive: true, revision: 1 };
      state.products.push(p);
      return json(res, 201, p);
    }
    if (method === "PATCH" && (r = m(/^\/jobs\/1\/products\/(\d+)$/))) {
      const b = bodyJson();
      const p = state.products.find((x) => x.productId === Number(r[1]));
      for (const k of ["name", "itemCode", "description", "packQuantity", "packUnit", "isActive"]) if (b[k] !== undefined && b[k] !== null) p[k] = b[k];
      p.revision++;
      return json(res, 200, p);
    }
    if (method === "POST" && (r = m(/^\/jobs\/1\/sheets\/([^/]+)\/views$/))) {
      const b = bodyJson(); const sheet = state.sheets.find((s) => s.sheetId === r[1]); const v = { viewId: `v${sheet.views.length + 1}`, title: b.title, floor: b.floor, type: b.type, buildingTypeId: b.buildingTypeId, polygon: null, scaleRatio: null, scaleMethod: null, scaleCalibration: null, scaleSetBy: null, scaleSetUtc: null, extractionMethod: "Manual" };
      sheet.views.push(v); return json(res, 201, v);
    }
    if (method === "PUT" && (r = m(/^\/jobs\/1\/views\/([^/]+)\/scale$/))) {
      const b = bodyJson(); for (const s of state.sheets) for (const v of s.views) if (v.viewId === r[1]) Object.assign(v, { scaleRatio: b.ratio, scaleMethod: b.method, scaleSetBy: "owner@example.com" });
      return json(res, 200, { viewId: r[1], scaleRatio: b.ratio });
    }
    if (method === "POST" && route === "/jobs/1/run-layers") { const b = bodyJson(); const l = { runLayerId: ++state.runLayerSeq, name: b.name, color: b.color || PALETTE[state.runLayers.length % PALETTE.length], revision: 1 }; state.runLayers.push(l); return json(res, 201, { ...l, itemCount: 0 }); }
    if (method === "PATCH" && (r = m(/^\/jobs\/1\/run-layers\/(\d+)$/))) { const l = state.runLayers.find((x) => x.runLayerId === Number(r[1])); if (!l) return err(res, 404, "not-found", "No such layer."); const b = bodyJson(); if (b.name) l.name = b.name; if (b.color) l.color = b.color; l.revision++; return json(res, 200, l); }
    if (method === "DELETE" && (r = m(/^\/jobs\/1\/run-layers\/(\d+)$/))) { const id = Number(r[1]); if (state.entities.some((e) => e.runLayerId === id)) return err(res, 422, "rule", "Move its runs first."); state.runLayers = state.runLayers.filter((x) => x.runLayerId !== id); return json(res, 200, { removed: true }); }
    if (method === "POST" && (r = m(/^\/jobs\/1\/sheets\/([^/]+)\/regions$/))) { const b = bodyJson(); const s = state.sheets.find((x) => x.sheetId === r[1]); const reg = { regionId: `rg${++state.regionSeq}`, kind: b.kind, reason: b.reason, label: b.label ?? null, polygon: b.polygon }; s.regions.push(reg); return json(res, 201, reg); }
    if (method === "DELETE" && (r = m(/^\/jobs\/1\/regions\/([^/]+)$/))) { let removed = false; for (const s of state.sheets) { const n = s.regions.length; s.regions = s.regions.filter((x) => x.regionId !== r[1]); removed ||= s.regions.length !== n; } return removed ? json(res, 200, { removed: true }) : err(res, 404, "not-found", "That region does not exist."); }
    if (method === "PATCH" && (r = m(/^\/jobs\/1\/sheets\/([^/]+)$/))) { const b = bodyJson(); const s = state.sheets.find((x) => x.sheetId === r[1]); for (const k of ["sheetNumber", "title", "kind", "inScope", "discipline"]) if (b[k] !== undefined && b[k] !== null) s[k] = b[k]; s.outOfScopeReason = s.inScope ? null : s.duplicateOf ? "Identical to another page already on this job" : s.discipline && !/^(mech|hvac$)/i.test(s.discipline) ? `Not mechanical (${s.discipline})` : "Left out by a person"; return json(res, 200, s); }
    if (method === "POST" && (r = m(/^\/jobs\/1\/files\/([^/]+)\/sheets$/))) { const b = bodyJson(); return json(res, 201, (b.sheets || []).map((x) => ({ ...x, sheetId: `n${x.pageNo}`, fileId: r[1], views: [], regions: [], inScope: true, kind: x.kind || "Plan" }))); }
    if (method === "PUT" && route === "/jobs/1/details") { const b = bodyJson(); Object.assign(state.job, { name: b.name || state.job.name, stateVersion: state.job.stateVersion + 1 }); return json(res, 200, state.job); }
    if (method === "PUT" && (r = m(/^\/jobs\/1\/building-types\/(\d+)\/multiplier$/))) { const b = bodyJson(); const t = state.types.find((x) => x.buildingTypeId === Number(r[1])); Object.assign(t, { multiplier: b.multiplier, multiplierSource: b.source, confirmed: true }); return json(res, 200, t); }
    if (method === "POST" && route === "/jobs/1/building-types") { const b = bodyJson(); const t = { buildingTypeId: state.types.length + 1, name: b.name, kind: b.kind, multiplier: null, confirmed: false, notes: b.notes }; state.types.push(t); return json(res, 201, t); }
    if (method === "POST" && route === "/jobs/1/tags") { state.tags.push(bodyJson().tag); return json(res, 200, state.tags); }
    if (method === "PUT" && (r = m(/^\/jobs\/1\/workflow\/(\w+)$/))) { state.steps[r[1]] = bodyJson().status; return json(res, 200, state.steps); }
    if (method === "POST" && route === "/jobs/1/rules/preview") return json(res, 200, { changes: [{ entityId: 2, entityPublicId: "e2", item: "Boot 4x12x7", change: "size 4x12 -> 4x12x7" }], skipped: [], conflicts: [] });
    if (method === "POST" && route === "/jobs/1/rules") { const b = bodyJson(); const rule = { ruleId: `r${state.rules.length + 1}`, ruleKey: `k${state.rules.length + 1}`, version: 1, ...b, status: "Proposed", createdBy: "owner@example.com", createdUtc: "2026-10-16T12:00:00Z" }; state.rules.push(rule); return json(res, 201, rule); }
    if (method === "POST" && (r = m(/^\/jobs\/1\/rules\/([^/]+)\/approve$/))) { const rule = state.rules.find((x) => x.ruleId === r[1]); rule.status = "Approved"; return json(res, 200, rule); }
    if (method === "POST" && (r = m(/^\/jobs\/1\/rules\/([^/]+)\/apply$/))) { const e = entity("e2"); if (e) bump(e, { size: "4x12x7", resolutionSource: "Rule" }); return json(res, 200, { batchId: "b", changed: 1, skipped: 0, conflicts: 0, findingsRaised: 0 }); }
    if (method === "POST" && (r = m(/^\/jobs\/1\/findings\/([^/]+)\/resolve$/))) { const f = state.findings.find((x) => x.findingId === r[1]); Object.assign(f, { state: "Resolved", resolvedByKind: bodyJson().kind, resolvedBy: "owner@example.com" }); return json(res, 200, f); }
    if (method === "POST" && route === "/jobs/1/tasks") { const t = { ...state.tasks[0], taskType: bodyJson().taskType || state.tasks[0].taskType, processingTaskId: state.tasks.length + 1, status: "Queued", progressDone: 0, progressTotal: null, finishedUtc: null }; state.tasks.push(t); return json(res, 201, t); }
    if (method === "POST" && route === "/jobs/1/vision/disclosure") return json(res, 200, { canApprove: true, problems: [], pageCount: 1, imageBudget: 6, lifetimeMinutes: 60, noticeText: "Drawing content leaves this server.", noticeVersion: 2, requireReason: true, provider: { providerId: 7, name: "Foundry Vision", model: "vision-1", host: "foundry.example", governanceRoute: "Microsoft Foundry" }, sheets: [{ sheetId: "s2", sheetNumber: "M1.2", title: "Level 2", pageNo: 2, fileName: "mech.pdf" }] });
    if (method === "POST" && route === "/jobs/1/vision-approvals") { const a = { approvalId: "a1", kind: "PerRun", status: "Active", approvedBy: "owner@example.com", approvedUtc: "2026-10-16T12:00:00Z", expiresUtc: "2099-01-01T00:00:00Z", isExpired: false, sheetIds: ["s2"], pageCount: 1, imageBudget: 6, imagesSent: 0, reason: bodyJson().reason, noticeVersion: 2 }; state.approvals.push(a); return json(res, 201, a); }
    if (method === "POST" && (r = m(/^\/admin\/workers\/(\d+)\/drain$/))) { const w = state.workers.find((x) => x.workerInstanceId === Number(r[1])); const on = bodyJson().drain === true; Object.assign(w, { drainRequested: on, status: on ? "Draining" : "Online", drainRequestedBy: on ? "admin@example.com" : null, drainRequestedUtc: on ? "2026-10-16T12:00:00Z" : null }); return json(res, 200, w); }
    if (method === "POST" && route === "/admin/workers/keys") { const b = bodyJson(); return json(res, 201, { apiConsumerId: 9, keyId: 9, workerName: b.workerName, apiKey: "aitb_SMOKE", scopes: ["ductwork:worker", "tool:DuctworkTakeoff"], serverUrl: "http://x", settings: JSON.stringify({ Worker: { ServerUrl: "http://x", ApiKey: "aitb_SMOKE", WorkerName: b.workerName } }, null, 2) }); }
    if (method === "POST" && route === "/admin/job-managers") { state.managers.push({ userEmail: bodyJson().email, grantedBy: "admin@example.com", grantedUtc: "2026-10-16T12:00:00Z" }); return json(res, 201, state.managers); }
    if (method === "DELETE" && (r = m(/^\/admin\/job-managers\/(.+)$/))) { state.managers = state.managers.filter((x) => x.userEmail !== decodeURIComponent(r[1])); return json(res, 200, state.managers); }
    if (method === "POST" && route === "/jobs/7/archive") { const b = bodyJson(); state.old.requested = b; state.old.state = "Archiving"; state.old.polled = 0; state.old.archive = { status: "Writing" }; return json(res, 202, { operationId: 5, jobId: 7, kind: b.kind === "Purge" ? "ArchivePurge" : "ArchiveZip", status: "Queued" }); }
    if (method === "POST" && route === "/jobs/7/restore") { state.old.state = "Restoring"; state.old.polled = 0; return json(res, 202, { operationId: 6, jobId: 7, kind: "Restore", status: "Queued" }); }
    if (method === "PUT" && route === "/admin/vision-policy") return json(res, 200, bodyJson());
    if (method === "POST" && route === "/admin/task-bindings") return json(res, 201, bodyJson());

    // ---- uploads
    if (method === "DELETE" && (r = m(/^\/jobs\/1\/uploads\/([^/]+)$/))) { const u = state.uploads.get(r[1]); if (!u) return err(res, 404, "not-found", "No such upload."); u.open = false; return json(res, 200, { cancelled: true }); }
    if (method === "POST" && (r = m(/^\/jobs\/1\/uploads\/([^/]+)\/resume$/))) {
      const u = state.uploads.get(r[1]); if (!u || u.open === false) return err(res, 422, "rule", "This upload is aborted. Start it again.");
      u.stalled = false; u.idle = 0; return json(res, 200, { uploadId: u.id, fileName: u.name, totalBytes: u.total, receivedBytes: u.received, status: "Open", chunkBytes: u.chunk });
    }
    if (method === "POST" && route === "/jobs/1/uploads") {
      // Like the real server: a job takes only a few open uploads at once.
      const openNow = [...state.uploads.values()].filter((x) => x.open !== false && !x.done).length;
      if (openNow >= 5) return err(res, 422, "rule", `This job already has ${openNow} uploads in progress. Let them finish, or cancel one on the Drawings tab.`);
      const b = bodyJson(); const id = `u${state.uploads.size + 1}`; const u = { id, total: b.totalBytes, received: 0, chunk: 4096, name: b.fileName, sha: b.sha256, bytes: [] };
      state.uploads.set(id, u); return json(res, 201, { uploadId: id, fileName: b.fileName, totalBytes: b.totalBytes, receivedBytes: 0, status: "Open", chunkBytes: u.chunk });
    }
    if (method === "PUT" && (r = m(/^\/jobs\/1\/uploads\/([^/]+)$/))) {
      const u = state.uploads.get(r[1]); const offset = Number(url.searchParams.get("offset"));
      // What a site with IIS's WebDAV module in front of it does to a PUT: a 405 before the app is reached. "-once" fails the first piece only.
      if (u.name.startsWith("fail-405") && (!u.name.includes("once") || !u.failedOnce)) { u.failedOnce = true; res.writeHead(405, { "Content-Type": "text/html" }); return res.end("<h1>405 Method Not Allowed</h1>"); }
      if (offset !== u.received) return json(res, 409, { code: "offset-mismatch", error: "wrong offset", expectedOffset: u.received });
      if (!req.headers["x-chunk-sha256"] || req.headers["x-chunk-sha256"].length !== 64) state.violations.push("no chunk hash");
      u.bytes.push(body); u.received += body.length;
      return json(res, 200, { uploadId: u.id, receivedBytes: u.received, totalBytes: u.total, status: "Open", chunkBytes: u.chunk });
    }
    if (method === "POST" && (r = m(/^\/jobs\/1\/uploads\/([^/]+)\/complete$/))) {
      const u = state.uploads.get(r[1]); const all = Buffer.concat(u.bytes);
      const { createHash } = await import("node:crypto");
      if (u.sha && createHash("sha256").update(all).digest("hex") !== u.sha) return err(res, 422, "rule", "checksum mismatch");
      u.done = true;
      return json(res, 201, { fileId: `f-${u.id}`, fileName: u.name, bytes: all.length, sha256: u.sha, contentType: "application/pdf", revision: 1, duplicateOf: null, uploadedBy: "owner@example.com", uploadedUtc: "2026-10-16T12:00:00Z" });
    }

    return err(res, 404, "not-found", `mock has no ${method} ${route}`);
  }

  return new Promise((resolve) => {
    server.listen(0, "127.0.0.1", () => resolve({ server, state, port: server.address().port, close: () => new Promise((r) => server.close(r)) }));
  });
}
