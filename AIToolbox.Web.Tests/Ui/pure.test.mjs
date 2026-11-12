// Tests of the Ductwork screens' pure logic, run with `node --test`. The modules are the real ones the browser loads.
import test from "node:test";
import assert from "node:assert/strict";
import * as g from "../../AIToolbox.Web/wwwroot/js/ductwork/geometry.js";
import * as m from "../../AIToolbox.Web/wwwroot/js/ductwork/model.js";
import { createApi, ApiError, qs } from "../../AIToolbox.Web/wwwroot/js/ductwork/api.js";
import { LockManager } from "../../AIToolbox.Web/wwwroot/js/ductwork/lock.js";
import { Upload, sha256Hex, UploadCancelled } from "../../AIToolbox.Web/wwwroot/js/ductwork/uploader.js";

const close = (a, b, eps = 1e-9) => assert.ok(Math.abs(a - b) < eps, `${a} is not within ${eps} of ${b}`);

// ------------------------------------------------------------------ geometry

test("a page is fitted inside the viewport and centred", () => {
  const v = g.fitView(2592, 1728, 1000, 800);
  close(v.scale, (1000 - 32) / 2592);
  close(v.x + 2592 * v.scale / 2, 500);
  close(v.y + 1728 * v.scale / 2, 400);
  assert.equal(g.fitScale(0, 0, 100, 100), 1);
});

test("zooming keeps the point under the cursor where it was and respects the limits", () => {
  const v = { scale: 1, x: 10, y: 20 };
  const z = g.zoomAt(v, 2, 300, 200);
  const before = g.toPage(v, 300, 200);
  const after = g.toPage(z, 300, 200);
  close(before[0], after[0]);
  close(before[1], after[1]);
  assert.equal(g.zoomAt({ scale: g.MAX_SCALE, x: 0, y: 0 }, 10, 0, 0).scale, g.MAX_SCALE);
  assert.equal(g.zoomAt({ scale: g.MIN_SCALE, x: 0, y: 0 }, 0.01, 0, 0).scale, g.MIN_SCALE);
});

test("screen and page coordinates round trip", () => {
  const v = { scale: 0.37, x: 41, y: -9 };
  const [sx, sy] = g.toScreen(v, 123.4, 567.8);
  const [px, py] = g.toPage(v, sx, sy);
  close(px, 123.4);
  close(py, 567.8);
});

test("the smallest box under the point is hit, and a tiny box is still reachable", () => {
  const v = { scale: 1, x: 0, y: 0 };
  const items = [
    { id: "region", box: { x0: 0, y0: 0, x1: 500, y1: 500 } },
    { id: "label", box: { x0: 100, y0: 100, x1: 160, y1: 120 } },
    { id: "dot", box: { x0: 300, y0: 300, x1: 301, y1: 301 } },
    { id: "none" }
  ];
  assert.equal(g.hitTest(v, items, 110, 110).id, "label");
  assert.equal(g.hitTest(v, items, 400, 400).id, "region");
  assert.equal(g.hitTest(v, items, 304, 303).id, "dot");
  assert.equal(g.hitTest(v, items, 900, 900), null);
});

test("only boxes that touch the viewport are drawn", () => {
  const v = { scale: 1, x: 0, y: 0 };
  const items = [{ id: "in", box: { x0: 10, y0: 10, x1: 20, y1: 20 } }, { id: "out", box: { x0: 5000, y0: 10, x1: 5010, y1: 20 } }, { id: "edge", box: { x0: 990, y0: 10, x1: 1100, y1: 20 } }];
  assert.deepEqual(g.visibleItems(v, items, 1000, 800).map((i) => i.id), ["in", "edge"]);
});

test("focusing a box centres it and zooms in, but never beyond the limit", () => {
  const v = g.focusBox({ scale: 0.2, x: 0, y: 0 }, { x0: 1000, y0: 500, x1: 1040, y1: 520 }, 800, 600);
  const [sx, sy] = g.toScreen(v, 1020, 510);
  close(sx, 400);
  close(sy, 300);
  assert.ok(v.scale > 0.2 && v.scale <= 4);
  assert.equal(g.focusBox({ scale: 8, x: 0, y: 0 }, { x0: 0, y0: 0, x1: 1, y1: 1 }, 800, 600).scale, 4);
});

test("a scale calibrated from two points is the real length per drawn length", () => {
  // A quarter inch on paper is 18 points. If it stands for one foot, the scale is 48.
  close(g.ratioFromCalibration([0, 0], [18, 0], 1), 48);
  close(g.ratioFromCalibration([0, 0], [0, 36], 2), 48);
  assert.equal(g.ratioFromCalibration([5, 5], [5, 5], 3), null);
  assert.equal(g.ratioFromCalibration([0, 0], [10, 0], 0), null);
  close(g.feetFor(18, 48), 1);
});

test("standard scales are named and an odd one is shown as a ratio", () => {
  assert.equal(g.scaleLabel(48), "1/4\" = 1'-0\"");
  assert.equal(g.scaleLabel(null), "not set");
  assert.equal(g.scaleLabel(47.5), "1 : 47.5");
});

test("a rectangle becomes a four-point polygon whichever corner is first, and a placed box stays on the page", () => {
  assert.deepEqual(g.rectPolygon([10, 20], [4, 2]), [[4, 2], [10, 2], [10, 20], [4, 20]]);
  assert.deepEqual(g.boxAround([5, 5], 20, 100, 100), { x0: 0, y0: 0, x1: 15, y1: 15 });
  assert.deepEqual(g.boxAround([500, 500], 20, 100, 100), { x0: 90, y0: 90, x1: 100, y1: 100 });
});

// ------------------------------------------------------------------ model

const sheet = { sheetId: "s1", sheetNumber: "M1.2", pageNo: 2, title: "Level 1 plan" };
const e = (id, over = {}) => ({ entityId: id, publicId: `e${id}`, type: "Boot", size: "4x10x7", tag: null, quantity: 1, confidence: 0.9, reviewStatus: "Proposed", disposition: "Included", buildingTypeId: 1, sheetId: null, sheetViewRef: "M1.2", ...over });

test("a detector's sheet reference matches the sheet number loosely, and a placed item wins over its reference", () => {
  assert.ok(m.refMatchesSheet("m1.2", sheet));
  assert.ok(m.refMatchesSheet(" M1 .2 ", sheet));
  assert.ok(m.refMatchesSheet("p2", sheet));
  assert.ok(!m.refMatchesSheet("M1.3", sheet));
  assert.ok(!m.refMatchesSheet(null, sheet));
  const items = [e(1), e(2, { sheetId: "s1", sheetViewRef: "elsewhere" }), e(3, { sheetId: "s9", sheetViewRef: "M1.2" })];
  assert.deepEqual(m.entitiesForSheet(items, sheet).map((x) => x.entityId), [1, 2]);
  assert.equal(m.sheetOf(items[1], [sheet]).sheetId, "s1");
  assert.equal(m.sheetOf(items[2], [sheet]), null);
});

test("filters combine, rejected items are hidden unless asked for, and an empty filter keeps everything visible", () => {
  const items = [e(1), e(2, { reviewStatus: "Verified" }), e(3, { reviewStatus: "Rejected" }), e(4, { confidence: 0.3, disposition: "TBD", tag: "100 CFM" })];
  assert.deepEqual(m.filterEntities(items, {}).map((x) => x.entityId), [1, 2, 4]);
  assert.deepEqual(m.filterEntities(items, { showRejected: true }).map((x) => x.entityId), [1, 2, 3, 4]);
  assert.deepEqual(m.filterEntities(items, { statuses: new Set(["Rejected"]) }).map((x) => x.entityId), [3]);
  assert.deepEqual(m.filterEntities(items, { dispositions: new Set(["TBD"]) }).map((x) => x.entityId), [4]);
  assert.deepEqual(m.filterEntities(items, { maxConfidence: 0.5 }).map((x) => x.entityId), [4]);
  assert.deepEqual(m.filterEntities(items, { text: "100cfm" }).map((x) => x.entityId), [4]);
  assert.deepEqual(m.filterEntities(items, { buildingTypeId: "2" }).map((x) => x.entityId), []);
});

test("the tree groups by building type then kind of item, orders naturally and counts what is still proposed", () => {
  const types = [{ buildingTypeId: 1, name: "Type 10" }, { buildingTypeId: 2, name: "Type 2" }];
  const items = [e(1), e(2, { size: "4x10x7" }), e(3, { size: "4x9x7" }), e(4, { buildingTypeId: 2, reviewStatus: "Verified" }), e(5, { buildingTypeId: null })];
  const tree = m.buildTree(items, types);
  assert.deepEqual(tree.map((t) => t.label), ["Type 2", "Type 10", "Not assigned to a building type"]);   // natural order, unassigned last
  const t10 = tree[1];
  assert.deepEqual(t10.groups.map((x) => x.label), ["Boot 4x9x7", "Boot 4x10x7"]);
  assert.deepEqual([t10.count, t10.proposed, t10.quantity], [3, 3, 3]);
  assert.equal(tree[0].proposed, 0);
});

test("stepping through a list wraps and starts at the first item", () => {
  const list = [e(1), e(2), e(3)];
  assert.equal(m.stepItem(list, null, 1).entityId, 1);
  assert.equal(m.stepItem(list, null, -1).entityId, 3);
  assert.equal(m.stepItem(list, "e3", 1).entityId, 1);
  assert.equal(m.stepItem(list, "e1", -1).entityId, 3);
  assert.equal(m.stepItem([], null, 1), null);
});

test("the review queue is proposals by lowest confidence and bulk verification never includes undetermined items", () => {
  const items = [e(1, { confidence: 0.9 }), e(2, { confidence: 0.4 }), e(3, { reviewStatus: "Verified" }), e(4, { confidence: 0.99, disposition: "TBD" })];
  assert.deepEqual(m.reviewQueue(items).map((x) => x.entityId), [2, 1, 4]);
  assert.deepEqual(m.bulkVerifiable(items, 0.8).map((x) => x.entityId), [1]);
});

test("the count sheet says in plain words what stops it being final", () => {
  const blockers = m.countSheetBlockers({ unconfirmedBuildingTypes: ["Type 4"], openItems: [{}], openFindings: [{}, {}], totals: [{ proposedCount: 2 }, { proposedCount: 1 }] });
  assert.equal(blockers.length, 4);
  assert.match(blockers[0], /Type 4/);
  assert.match(blockers[2], /2 question/);
  assert.match(blockers[3], /3 counted item/);
  assert.deepEqual(m.countSheetBlockers({ totals: [] }), []);
});

// ------------------------------------------------------------------ api

function fakeFetch(script) {
  const calls = [];
  const fn = async (url, init) => {
    calls.push({ url, init });
    const step = script.shift();
    if (step instanceof Error) throw step;
    const { status = 200, body = null } = step;
    const text = body === null ? "" : typeof body === "string" ? body : JSON.stringify(body);
    return { ok: status >= 200 && status < 300, status, text: async () => text };
  };
  fn.calls = calls;
  return fn;
}

test("requests carry the tab id and antiforgery token, and writes carry the fencing token once the lock is held", async () => {
  const f = fakeFetch([{ body: { a: 1 } }, { body: { b: 2 } }, { body: { c: 3 } }]);
  const api = createApi({ base: "/x/ductwork/api/", tabId: "tab-1", antiforgery: () => "csrf", fetchImpl: f });
  await api.get("/jobs");
  api.setFencing(77);
  await api.post("/jobs/1/tags", { tag: "a" });
  await api.get("/jobs/1");
  assert.equal(f.calls[0].url, "/x/ductwork/api/jobs");
  const [read, write, read2] = f.calls.map((c) => c.init.headers);
  assert.equal(read["X-Ductwork-Tab"], "tab-1");
  assert.equal(read.RequestVerificationToken, "csrf");
  assert.equal(read["X-Ductwork-Fencing-Token"], undefined);
  assert.equal(write["X-Ductwork-Fencing-Token"], "77");
  assert.equal(write["Content-Type"], "application/json");
  assert.equal(read2["X-Ductwork-Fencing-Token"], undefined);          // reads never need it
  assert.equal(f.calls[1].init.body, JSON.stringify({ tag: "a" }));
});

test("a failure carries the server's code and words, and the helpers recognise the cases screens care about", async () => {
  const f = fakeFetch([
    { status: 409, body: { code: "lock-lost", error: "You no longer hold the lock." } },
    { status: 409, body: { code: "version-conflict", error: "Changed by someone else." } },
    { status: 404, body: { code: "not-found", error: "No such job." } },
    { status: 500, body: "<html>boom</html>" },
    new TypeError("failed to fetch"),
    { status: 204 }
  ]);
  const api = createApi({ base: "/api", tabId: "t", fetchImpl: f });
  const lost = await api.post("/a").catch((x) => x);
  assert.ok(lost instanceof ApiError && lost.isLockLost && lost.message === "You no longer hold the lock.");
  assert.ok((await api.post("/a").catch((x) => x)).isVersionConflict);
  assert.ok((await api.get("/a").catch((x) => x)).isNotFound);
  assert.equal((await api.get("/a").catch((x) => x)).message, "The server answered 500.");   // markup is never shown to a person
  const net = await api.get("/a").catch((x) => x);
  assert.equal(net.code, "network");
  assert.equal(await api.get("/a"), null);
});

test("a query string leaves out what is empty and repeats what is a list", () => {
  assert.equal(qs({ a: 1, b: "", c: null, d: undefined }), "?a=1");
  assert.equal(qs({ state: ["Draft", "Complete"], q: "a b" }), "?state=Draft&state=Complete&q=a%20b");
  assert.equal(qs({}), "");
});

// ------------------------------------------------------------------ lock

function fakeLockApi(script) {
  const calls = [];
  return {
    calls, fencing: null, script,
    setFencing(v) { this.fencing = v; },
    async get(path) { calls.push(["GET", path]); return this.script.get?.(path); },
    async post(path) { calls.push(["POST", path]); return this.script.post?.(path); },
    async del(path) { calls.push(["DELETE", path]); return this.script.del?.(path); },
    request(method, path) { calls.push([method, path, "keepalive"]); }
  };
}

const noTimers = { setInterval: () => 1, clearInterval: () => {} };

test("taking the lock gives the api its fencing token and keeps it alive until it is lost", async () => {
  let beat = () => {};
  const timers = { setInterval: (fn) => { beat = fn; return 1; }, clearInterval: () => { beat = null; } };
  const api = fakeLockApi({ post: (p) => (p.endsWith("/lock") ? { outcome: "Acquired", fencingToken: 42, holder: { email: "me" } } : { stillHolder: true }) });
  const lock = new LockManager(api, 5, { ...timers });

  assert.equal(await lock.acquire(), true);
  assert.equal(api.fencing, 42);
  await lock.beat();
  assert.ok(lock.holding);

  api.script.post = async () => ({ stillHolder: false, message: "Someone took over." });
  await lock.beat();
  assert.equal(lock.holding, false);
  assert.equal(api.fencing, null);
  assert.equal(lock.state.lost, true);
  assert.equal(lock.state.message, "Someone took over.");
  assert.equal(beat, null);                                              // the heartbeat stopped
});

test("a lock held by someone else is not taken and says who has it", async () => {
  const api = fakeLockApi({ post: () => ({ outcome: "HeldByOther", fencingToken: null, holder: { name: "Pat", email: "pat@example.com" } }) });
  const lock = new LockManager(api, 5, noTimers);
  assert.equal(await lock.acquire(), false);
  assert.equal(api.fencing, null);
  assert.match(lock.state.message, /Pat is editing/);
});

test("a takeover request either takes the lock at once or waits, and the holder can hand over", async () => {
  const api = fakeLockApi({ post: () => ({ granted: false, message: "Asked Pat.", request: { id: 9 } }) });
  const lock = new LockManager(api, 5, noTimers);
  const r = await lock.requestTakeover();
  assert.equal(r.granted, false);
  assert.equal(lock.state.pendingRequest.id, 9);

  api.script.post = async () => ({ granted: true, fencingToken: 55, holder: { email: "me" } });
  await lock.requestTakeover();
  assert.equal(lock.holding, true);
  assert.equal(api.fencing, 55);

  api.script.post = async () => ({ handedOver: true });
  await lock.respond(9, true);
  assert.equal(lock.holding, false);
  assert.equal(api.fencing, null);
});

test("an edit that comes back lock-lost marks the lock lost without another round trip", async () => {
  const api = fakeLockApi({ post: () => ({ outcome: "Acquired", fencingToken: 7, holder: {} }) });
  const lock = new LockManager(api, 5, noTimers);
  await lock.acquire();
  const calls = api.calls.length;
  lock.markLost("The lock moved on.");
  assert.deepEqual([lock.holding, lock.state.lost, api.fencing, api.calls.length], [false, true, null, calls]);
});

test("releasing frees the lock and a page that is closing asks without waiting", async () => {
  const api = fakeLockApi({ post: () => ({ outcome: "Acquired", fencingToken: 7, holder: {} }) });
  const lock = new LockManager(api, 5, noTimers);
  await lock.acquire();
  lock.releaseOnUnload();
  assert.deepEqual(api.calls.at(-1), ["DELETE", "/jobs/5/lock", "keepalive"]);
  await lock.release();
  assert.equal(lock.holding, false);
});

// ------------------------------------------------------------------ uploader

function fileOf(text, name = "plan.pdf") {
  const blob = new Blob([text]);
  return Object.assign(blob, { name });
}

function uploadApi({ chunk = 4, failures = [], received: already = 0, totalBytes = null, beginFailures = [] } = {}) {
  const log = { puts: [], posts: [], gets: 0, dels: 0 };
  let received = already;
  let total = totalBytes;
  const api = {
    log,
    async post(path, body) {
      log.posts.push([path, body]);
      if (path.endsWith("/uploads")) {
        const failure = beginFailures.shift();
        if (failure) throw failure;
        total = body.totalBytes;
        return { uploadId: "u1", chunkBytes: chunk, receivedBytes: 0 };
      }
      // Taking an open upload over: the server says where it is up to and how big the file was.
      if (path.endsWith("/resume")) return { uploadId: path.split("/")[4], chunkBytes: chunk, receivedBytes: received, totalBytes: total };
      return { fileId: "f1", fileName: "plan.pdf" };
    },
    async get() { log.gets++; return { receivedBytes: received }; },
    async del() { log.dels++; return { cancelled: true }; },
    async request(method, path, opts) {
      const offset = Number(new URL("http://x" + path).searchParams.get("offset"));
      log.puts.push({ offset, size: opts.rawBody.size, hash: opts.headers["X-Chunk-Sha256"] });
      const failure = failures.shift();
      if (failure) {
        if (failure.landed !== undefined) received = failure.landed;
        throw failure.error;
      }
      received = offset + opts.rawBody.size;
      return { receivedBytes: received };
    }
  };
  return api;
}

test("a file is sent in the pieces the server asks for, each with its own hash, then completed with the whole file's hash", async () => {
  const api = uploadApi({ chunk: 4 });
  const file = fileOf("0123456789");
  const progress = [];
  const result = await new Upload({ api, jobId: 3, file, onProgress: (p) => progress.push(p.state) }).run();

  assert.deepEqual(api.log.puts.map((p) => [p.offset, p.size]), [[0, 4], [4, 4], [8, 2]]);
  assert.equal(api.log.puts[0].hash, await sha256Hex(fileOf("0123")));
  assert.equal(api.log.posts[0][1].sha256, await sha256Hex(file));
  assert.equal(api.log.posts[0][1].totalBytes, 10);
  assert.equal(api.log.posts[1][0], "/jobs/3/uploads/u1/complete");
  assert.equal(result.fileId, "f1");
  assert.equal(progress.at(-1), "done");
});

test("a piece that failed in transit but had landed is not sent twice", async () => {
  const net = Object.assign(new Error("net"), { code: "network", status: 0 });
  // The first piece's answer is lost, but the server has it (4 bytes). Asking tells the upload to carry on from there.
  const api = uploadApi({ chunk: 4, failures: [{ error: net, landed: 4 }] });
  await new Upload({ api, jobId: 1, file: fileOf("0123456789"), retryDelaysMs: [0, 0, 0] }).run();
  assert.deepEqual(api.log.puts.map((p) => p.offset), [0, 4, 8]);
  assert.equal(api.log.gets, 1);
});

test("transient failures are retried a limited number of times and a refusal is not retried", async () => {
  const unavailable = Object.assign(new Error("busy"), { status: 503 });
  let api = uploadApi({ chunk: 100, failures: [{ error: unavailable }, { error: unavailable }] });
  await new Upload({ api, jobId: 1, file: fileOf("hello"), retryDelaysMs: [0, 0, 0] }).run();
  assert.equal(api.log.puts.length, 3);

  const forbidden = Object.assign(new Error("no"), { status: 403, code: "forbidden" });
  api = uploadApi({ chunk: 100, failures: [{ error: forbidden }] });
  await assert.rejects(new Upload({ api, jobId: 1, file: fileOf("hello"), retryDelaysMs: [0, 0, 0] }).run(), (x) => x.status === 403);
  assert.equal(api.log.puts.length, 1);

  api = uploadApi({ chunk: 100, failures: Array.from({ length: 10 }, () => ({ error: unavailable })) });
  await assert.rejects(new Upload({ api, jobId: 1, file: fileOf("hello"), retryDelaysMs: [0, 0] }).run(), (x) => x.status === 503);
  assert.equal(api.log.puts.length, 3);                                  // the first try and two retries
});

test("a server that is somewhere else tells the upload where to carry on from", async () => {
  const mismatch = Object.assign(new Error("offset"), { status: 409, code: "offset-mismatch", body: { expectedOffset: 8 } });
  const api = uploadApi({ chunk: 4, failures: [{ error: mismatch }] });
  await new Upload({ api, jobId: 1, file: fileOf("0123456789") }).run();
  assert.deepEqual(api.log.puts.map((p) => p.offset), [0, 8]);
});

test("cancelling stops sending and tells the server to drop what it holds", async () => {
  const api = uploadApi({ chunk: 4 });
  const upload = new Upload({ api, jobId: 1, file: fileOf("0123456789"), onProgress: ({ sent }) => { if (sent >= 4) upload.cancel(); } });
  await assert.rejects(upload.run(), UploadCancelled);
  assert.equal(api.log.dels, 1);
  assert.ok(api.log.puts.length <= 2);
});

test("a big file skips the whole-file hash but every piece still carries one", async () => {
  const api = uploadApi({ chunk: 4 });
  await new Upload({ api, jobId: 1, file: fileOf("01234567"), hashFile: false }).run();
  assert.equal(api.log.posts[0][1].sha256, null);
  assert.ok(api.log.puts.every((p) => p.hash.length === 64));
});

// ------------------------------------------------------------------ archive wording

test("an operation is described in plain words, with progress while it runs and the reason when it stopped", async () => {
  const { operationLine, isActive } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/archive-ui.js");
  assert.equal(operationLine({ kind: "ArchivePurge", status: "Running", message: "Removing Entity.", progressDone: 25, progressTotal: 100 }), "Archiving and removing from the database: Removing Entity. (25%)");
  assert.equal(operationLine({ kind: "Restore", status: "Queued" }), "Restoring: waiting for the server to start");
  assert.equal(operationLine({ kind: "ArchiveZip", status: "Failed", error: "The archive failed verification." }), "Archiving stopped: The archive failed verification.");
  assert.equal(operationLine(null), "");
  assert.ok(isActive({ status: "Queued" }) && isActive({ status: "Running" }) && !isActive({ status: "Failed" }) && !isActive(null));
});

test("progress never reads past one hundred percent", async () => {
  const { operationLine } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/archive-ui.js");
  assert.match(operationLine({ kind: "Restore", status: "Running", message: "x", progressDone: 150, progressTotal: 100 }), /\(100%\)$/);
});

// ------------------------------------------------------------------ views on a sheet

test("a view is named by its title and its scale, or just its title when no scale is set", () => {
  assert.equal(g.viewLabel({ title: "1. LEVEL 1 PLAN", scaleRatio: 96 }), "1. LEVEL 1 PLAN: 1/8\" = 1'-0\"");
  assert.equal(g.viewLabel({ title: "2. ROOF DETAIL", scaleRatio: null }), "2. ROOF DETAIL");
  assert.equal(g.viewLabel({ title: "ODD", scaleRatio: 37 }), "ODD: 1 : 37");
});

// ------------------------------------------------------------------ live progress

function fakeHub({ failStart = 0 } = {}) {
  const hub = { calls: [], handlers: {}, starts: 0, stops: 0 };
  hub.connection = {
    on: (name, fn) => { hub.handlers[name] = fn; },
    onreconnecting: (fn) => { hub.handlers.reconnecting = fn; },
    onreconnected: (fn) => { hub.handlers.reconnected = fn; },
    onclose: (fn) => { hub.handlers.close = fn; },
    start: async () => { hub.starts++; if (hub.starts <= failStart) throw new Error("no hub"); },
    stop: async () => { hub.stops++; },
    invoke: async (name, ...args) => { hub.calls.push([name, ...args]); }
  };
  return hub;
}

async function progressClient(hub, extra = {}) {
  const { ProgressClient } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/progress.js");
  const timers = [];
  const client = new ProgressClient({ signalr: "/lib/signalr.js", progressHub: "/hubs/x" }, {
    createConnection: async () => hub.connection, setTimeout: (fn, ms) => { timers.push({ fn, ms }); return timers.length; }, clearTimeout: () => {}, ...extra
  });
  return { client, timers };
}

const tick = () => new Promise((r) => setTimeout(r, 0));

test("watching a job asks the hub for it and hands each pushed change to the page", async () => {
  const hub = fakeHub();
  const { client } = await progressClient(hub);
  const seen = [];

  client.watch(7, (events, info) => seen.push([events, info]));
  await tick();
  hub.handlers.progress(7, [{ kind: "task", id: "1", status: "Running" }]);
  hub.handlers.progress(8, [{ kind: "task", id: "2" }]);   // another job's change is not this page's

  assert.deepEqual(hub.calls, [["Watch", 7]]);
  assert.equal(client.connected, true);
  assert.deepEqual(seen, [[[{ kind: "task", id: "1", status: "Running" }], { resync: false }]]);
});

test("a page that stops watching tells the hub, and a second page on the same job keeps it", async () => {
  const hub = fakeHub();
  const { client } = await progressClient(hub);
  const stopA = client.watch(7, () => {});
  const stopB = client.watch(7, () => {});
  await tick();

  stopA();
  assert.deepEqual(hub.calls.filter((c) => c[0] === "Unwatch"), []);
  stopB();
  assert.deepEqual(hub.calls.filter((c) => c[0] === "Unwatch"), [["Unwatch", 7]]);
});

test("after the connection comes back every job is watched again and the page is told to re-read", async () => {
  const hub = fakeHub();
  const { client } = await progressClient(hub);
  const states = [];
  client.onState((s) => states.push(s));
  const seen = [];
  client.watch(7, (events, info) => seen.push(info.resync));
  await tick();

  hub.handlers.reconnecting();
  assert.equal(client.connected, false);
  await hub.handlers.reconnected();

  assert.equal(client.connected, true);
  assert.deepEqual(hub.calls, [["Watch", 7], ["Watch", 7]]);
  assert.deepEqual(seen, [true]);
  assert.deepEqual(states, [true, false, true]);
});

test("a hub that will not start leaves the page polling, and the client tries again later", async () => {
  const hub = fakeHub({ failStart: 1 });
  const { client, timers } = await progressClient(hub);

  client.watch(7, () => {});
  await tick();
  assert.equal(client.connected, false);
  assert.equal(timers.length, 1);

  await timers[0].fn();
  assert.equal(client.connected, true);
  assert.deepEqual(hub.calls, [["Watch", 7]]);
});

test("without the hub address or script the client does nothing at all", async () => {
  const { ProgressClient } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/progress.js");
  const client = new ProgressClient({});

  const stop = client.watch(7, () => assert.fail("no events"));
  stop();

  assert.equal(client.connected, false);
});

test("settle runs once after a burst of requests", async () => {
  const { settle } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/progress.js");
  const timers = new Map();
  let n = 0;
  const run = settle(() => n++, 400, { setTimeout: (fn) => { const id = timers.size + 1; timers.set(id, fn); return id; }, clearTimeout: (id) => timers.delete(id) });

  run(); run(); run();
  assert.equal(timers.size, 1);
  [...timers.values()][0]();

  assert.equal(n, 1);
});

// ------------------------------------------------------------------ long lists in pages

const pagesOf = (all, size) => async (after) => {
  const rest = all.filter((e) => after == null || e.entityId > after);
  const items = rest.slice(0, size);
  return { items, total: all.length, pageSize: size, nextAfter: rest.length > size ? items[items.length - 1].entityId : null };
};
const entitiesUpTo = (n) => Array.from({ length: n }, (_, i) => ({ entityId: i + 1 }));

test("a list is followed page by page until there is no next page, and is complete", async () => {
  const { loadAllPages, truncationNotice } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/paging.js");
  const load = await loadAllPages(pagesOf(entitiesUpTo(23), 5), { maxItems: 1000 });

  assert.equal(load.items.length, 23);
  assert.deepEqual([load.total, load.loaded, load.truncated, load.reason], [23, 23, false, null]);
  assert.equal(truncationNotice(load), null);
  assert.deepEqual(load.items.map((e) => e.entityId), entitiesUpTo(23).map((e) => e.entityId));   // in order, none twice
});

test("an empty job and an exact multiple of the page size are complete too", async () => {
  const { loadAllPages } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/paging.js");

  assert.equal((await loadAllPages(pagesOf([], 5), { maxItems: 100 })).truncated, false);
  const exact = await loadAllPages(pagesOf(entitiesUpTo(10), 5), { maxItems: 100 });
  assert.deepEqual([exact.loaded, exact.truncated], [10, false]);
});

test("a job bigger than the browser is asked to hold stops at the ceiling and says so with the numbers", async () => {
  const { loadAllPages, truncationNotice } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/paging.js");
  const load = await loadAllPages(pagesOf(entitiesUpTo(1234), 100), { maxItems: 500 });

  assert.deepEqual([load.loaded, load.total, load.truncated, load.reason], [500, 1234, true, "limit"]);
  const notice = truncationNotice(load);
  assert.equal(notice.title, "Showing 500 of 1,234 items. 734 are not shown.");
  assert.match(notice.body, /Count sheet and the reports are worked out on the server and include every item/);
  assert.match(notice.body, /“Verify all” is switched off/);
});

test("a list that does not add up to the server's total is announced as possibly incomplete", async () => {
  const { loadAllPages, truncationNotice } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/paging.js");
  const lying = async () => ({ items: [{ entityId: 1 }, { entityId: 2 }], total: 9, nextAfter: null });
  const load = await loadAllPages(lying, { maxItems: 100 });

  assert.deepEqual([load.truncated, load.reason], [true, "mismatch"]);
  assert.match(truncationNotice(load).title, /may be incomplete/);
  assert.match(truncationNotice(load).body, /counted 9 items but this screen received 2/);
});

test("a failing page is an error, never a short list, and a cursor that does not move is refused", async () => {
  const { loadAllPages } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/paging.js");
  let calls = 0;
  const failing = async () => { if (++calls === 2) throw new Error("network down"); return { items: [{ entityId: calls }], total: 3, nextAfter: calls }; };

  await assert.rejects(loadAllPages(failing, { maxItems: 100 }), /network down/);
  const stuck = async () => ({ items: [{ entityId: 1 }], total: 5, nextAfter: 4 });
  await assert.rejects(loadAllPages(stuck, { maxItems: 100 }), /did not move on/);
  await assert.rejects(loadAllPages(async () => [], { maxItems: 100 }), /not in the expected form/);
});

// ------------------------------------------------------------------ status page

test("checks are ordered problems first and the summary says how ready the site is", async () => {
  const { sortChecks, summarize } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/status-model.js");
  const checks = [{ id: "a", level: "Ok" }, { id: "b", level: "Warning" }, { id: "c", level: "Problem" }, { id: "d", level: "Info" }, { id: "e", level: "Problem" }];

  assert.deepEqual(sortChecks(checks).map((c) => c.id), ["c", "e", "b", "d", "a"]);
  assert.equal(summarize(checks), "2 problems and 1 thing to check. It is not ready.");
  assert.equal(summarize([{ level: "Problem" }]), "1 problem. It is not ready.");
  assert.equal(summarize([{ level: "Warning" }, { level: "Ok" }]), "Ready, with 1 thing to check.");
  assert.equal(summarize([{ level: "Info" }, { level: "Ok" }]), "Ready. Nothing needs attention.");
});

test("durations use the largest sensible unit and times are read as UTC", async () => {
  const { duration, since } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/status-model.js");

  assert.equal(duration(45), "45 s");
  assert.equal(duration(600), "10 min");
  assert.equal(duration(12600), "3.5 h");
  assert.equal(duration(3 * 86400), "3.0 days");
  assert.equal(duration(null), "");
  assert.equal(since("2026-10-19T12:00:00", Date.parse("2026-10-19T12:10:00Z")), "10 min");   // no zone on the string means UTC
  assert.equal(since(null), "");
});

test("the time comparison says how many jobs it rests on and does not claim a saving it cannot show", async () => {
  const { timeSaved } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/status-model.js");

  assert.equal(timeSaved({ jobsWithBaseline: 0, baselineManualHours: null, activeHoursOnThoseJobs: null }).headline, "n/a");
  const some = timeSaved({ jobsWithBaseline: 3, baselineManualHours: 30, activeHoursOnThoseJobs: 12.5 });
  assert.equal(some.headline, "17.5 h");
  assert.match(some.detail, /over 3 completed jobs with a baseline/);
  assert.match(some.detail, /An estimate/);
  assert.equal(timeSaved({ jobsWithBaseline: 1, baselineManualHours: 2, activeHoursOnThoseJobs: 5 }).headline, "-3.0 h");   // slower than the baseline is shown, not hidden
  assert.match(timeSaved({ jobsWithBaseline: 1, baselineManualHours: 2, activeHoursOnThoseJobs: 1 }).detail, /over 1 completed job with a baseline/);
});

test("lists that are a part of their total say so, and rates are over finished runs only", async () => {
  const { shownOf, successRate, progressPercent, percent } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/status-model.js");

  assert.equal(shownOf(200, 913, "jobs"), "Showing 200 of 913 jobs.");
  assert.equal(shownOf(5, 5, "jobs"), "");
  assert.equal(successRate({ succeeded: 3, failed: 1, cancelled: 0 }), 75);
  assert.equal(successRate({ succeeded: 0, failed: 0, cancelled: 0 }), null);
  assert.equal(progressPercent(5, 20), 25);
  assert.equal(progressPercent(5, null), null);
  assert.equal(progressPercent(30, 20), 100);
  assert.equal(percent(1, 4), "25%");
  assert.equal(percent(1, 0), "n/a");
});

// ------------------------------------------------------------------ stuck uploads: carrying on and retrying

test("an open upload is carried on from where the server has it, without starting the file over", async () => {
  const api = uploadApi({ chunk: 4, received: 4, totalBytes: 10 });
  const states = [];

  const stored = await new Upload({ api, jobId: 3, file: fileOf("0123456789"), resumeUploadId: "u9", onProgress: (p) => states.push(p.state) }).run();

  assert.deepEqual(api.log.posts.map((p) => p[0]), ["/jobs/3/uploads/u9/resume", "/jobs/3/uploads/u9/complete"]);   // no new upload was begun
  assert.deepEqual(api.log.puts.map((p) => [p.offset, p.size]), [[4, 4], [8, 2]]);                                   // only what was missing
  assert.equal(stored.fileId, "f1");
  assert.ok(!states.includes("checking"));                                                                           // and the file was not hashed again
});

test("a file that is not the one the upload was for is refused before anything is sent", async () => {
  const api = uploadApi({ chunk: 4, received: 4, totalBytes: 99 });

  await assert.rejects(new Upload({ api, jobId: 3, file: fileOf("0123456789"), resumeUploadId: "u9" }).run(), (e) => e.code === "wrong-file" && /not the same file/.test(e.message));
  assert.equal(api.log.puts.length, 0);
});

test("running a failed upload again carries on the same upload instead of starting another", async () => {
  const refusal = Object.assign(new Error("The server refused that."), { status: 422, code: "rule" });
  const api = uploadApi({ chunk: 4, failures: [{ landed: undefined, error: refusal }] });
  const upload = new Upload({ api, jobId: 3, file: fileOf("0123456789"), retryDelaysMs: [] });

  await assert.rejects(upload.run(), /refused/);
  assert.equal(upload.uploadId, "u1");                                                  // it started, so it can be carried on
  const stored = await upload.run();

  const paths = api.log.posts.map((p) => p[0]);
  assert.equal(paths.filter((p) => p === "/jobs/3/uploads").length, 1);                 // begun once
  assert.ok(paths.includes("/jobs/3/uploads/u1/resume"));
  assert.equal(stored.fileId, "f1");
});

test("an upload the server refused to start is begun afresh when it is retried, for example once room has been made", async () => {
  const full = Object.assign(new Error("This job already has 5 uploads in progress."), { status: 422, code: "rule" });
  const api = uploadApi({ chunk: 4, beginFailures: [full] });
  const upload = new Upload({ api, jobId: 3, file: fileOf("0123456789") });

  await assert.rejects(upload.run(), /5 uploads in progress/);
  assert.equal(upload.uploadId, null);
  await upload.run();

  assert.equal(api.log.posts.filter((p) => p[0] === "/jobs/3/uploads").length, 2);
  assert.equal(api.log.posts.filter((p) => p[0].endsWith("/resume")).length, 0);
});

test("open uploads read as stalled, moving or someone else's, and the page's own are left to its own rows", async () => {
  const { describeUpload, visibleUploads, resumeProblem, namesDiffer } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/upload-list.js");
  const base = { uploadId: "a", fileName: "Plan.pdf", totalBytes: 1000, receivedBytes: 250, startedBy: "Me@Example.com", idleSeconds: 30, isStalled: false };

  assert.deepEqual([describeUpload(base, "me@example.com").state, describeUpload(base, "me@example.com").percent, describeUpload(base, "me@example.com").note], ["active", 25, "moving now"]);
  const stalled = describeUpload({ ...base, idleSeconds: 1500, isStalled: true }, "me@example.com");
  assert.deepEqual([stalled.state, stalled.stalled, stalled.canResume], ["stalled", true, true]);
  assert.match(stalled.note, /nothing has arrived for 25 min, 25% was sent/);
  assert.match(describeUpload({ ...base, receivedBytes: 0, idleSeconds: 1500, isStalled: true }, "me@example.com").note, /no data was sent/);
  const theirs = describeUpload({ ...base, startedBy: "other@example.com" }, "me@example.com");
  assert.deepEqual([theirs.mine, theirs.canResume, theirs.who], [false, false, "other@example.com"]);       // only the starter can carry it on

  const mine = new Set(["a"]);
  assert.equal(describeUpload(base, "me@example.com", mine).state, "running");
  assert.deepEqual(visibleUploads([base, { ...base, uploadId: "b" }], mine).map((u) => u.uploadId), ["b"]);
  assert.equal(visibleUploads(null).length, 0);

  assert.match(resumeProblem(base, { size: 999 }), /999 bytes.*1,000 bytes/);
  assert.equal(resumeProblem(base, { size: 1000 }), null);
  assert.equal(namesDiffer(base, { name: "plan.PDF" }), false);
  assert.equal(namesDiffer(base, { name: "other.pdf" }), true);
});

// ------------------------------------------------------------------ reading the sheets of stored files

test("only files with no sheets, and that are not copies, are waiting to be read", async () => {
  const { filesNeedingSheets } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/sheet-reading.js");
  const files = [{ fileId: "a" }, { fileId: "b" }, { fileId: "c", duplicateOf: "a" }];

  assert.deepEqual(filesNeedingSheets(files, [{ fileId: "a" }]).map((f) => f.fileId), ["b"]);
  assert.deepEqual(filesNeedingSheets(files, []).map((f) => f.fileId), ["a", "b"]);
  assert.deepEqual(filesNeedingSheets([], null), []);
});

test("sheet reading is asked for once, waited for, and given up on after a second try, with the reason", async () => {
  const { nextStep } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/sheet-reading.js");
  const unread = [{ fileId: "a" }];
  const task = (over) => ({ processingTaskId: 1, taskType: "identify-sheets", status: "Succeeded", progressDone: 0, progressTotal: null, ...over });

  assert.equal(nextStep([], [], 0).action, "done");
  assert.equal(nextStep(unread, [], 0).action, "queue");
  assert.equal(nextStep(unread, [task({ taskType: "detect-residential-labels", status: "Running" })], 0).action, "queue");   // another kind of work is not this one
  const waiting = nextStep(unread, [task({ status: "Queued" })], 1);
  assert.deepEqual([waiting.action, waiting.message], ["wait", "Waiting for a worker to read the sheets of 1 file…"]);
  const running = nextStep([{}, {}], [task({ status: "Running", progressDone: 1, progressTotal: 4, progressMessage: "plan.pdf" })], 1);
  assert.equal(running.message, "Reading the sheets of 2 files (25%)… plan.pdf");

  // It ended without recording the file: one more try, then the reason, so a person is never left watching a spinner.
  assert.equal(nextStep(unread, [task({ status: "Succeeded" })], 1).action, "queue");
  const failed = nextStep(unread, [task({ status: "Failed", errorMessage: "Reading the sheets failed (exit 1)." })], 2);
  assert.deepEqual([failed.action, failed.message], ["give-up", "Reading the sheets failed (exit 1)."]);
  assert.match(nextStep(unread, [task({ status: "Succeeded" })], 2).message, /no sheets were recorded/);
  // The newest task is the one that counts.
  assert.equal(nextStep(unread, [task({ processingTaskId: 1, status: "Running" }), task({ processingTaskId: 2, status: "Succeeded" })], 1).action, "wait");
});

test("which sheets Review offers, and why a sheet is out of scope", async () => {
  const { reviewSheets, outOfScopeReason, scopeSummary, sheetChanges, sortSheets } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/sheet-scope.js");
  const sheet = (over) => ({ sheetId: "s", fileId: "a", pageNo: 1, inScope: true, kind: "Plan", sheetNumber: "M1.1", title: "Plan", discipline: "Mechanical", duplicateOf: null, ...over });
  const all = [sheet({ sheetId: "p2", pageNo: 2 }), sheet({ sheetId: "e1", pageNo: 3, inScope: false, discipline: "Electrical", sheetNumber: "E1.1" }),
    sheet({ sheetId: "d1", fileId: "b", pageNo: 1, inScope: false, duplicateOf: "p2" }), sheet({ sheetId: "p1", pageNo: 1 })];

  assert.deepEqual(reviewSheets(all).map((s) => s.sheetId), ["p1", "p2"]);                       // left-out pages are not offered, and the rest is in file/page order
  assert.deepEqual(reviewSheets(all, true).map((s) => s.sheetId), ["p1", "p2", "e1", "d1"]);     // unless asked for
  assert.deepEqual(sortSheets(all).map((s) => s.sheetId), ["p1", "p2", "e1", "d1"]);

  assert.equal(outOfScopeReason(all[0]), null);                                                   // in scope: nothing to explain
  assert.equal(outOfScopeReason(all[1]), "Not mechanical (Electrical)");
  assert.equal(outOfScopeReason(all[2]), "Identical to another page already on this job");
  assert.equal(outOfScopeReason(sheet({ inScope: false })), "Left out by a person");              // a mechanical sheet somebody switched off
  assert.equal(outOfScopeReason(sheet({ inScope: false, outOfScopeReason: "From the server" })), "From the server");
  assert.equal(outOfScopeReason(sheet({ inScope: false, discipline: "HVAC" })), "Left out by a person");

  assert.equal(scopeSummary([all[0], all[3]]), null);
  assert.equal(scopeSummary(all), "2 of 4 pages are out of scope: 1 Electrical (not mechanical), 1 duplicate.");
  assert.equal(scopeSummary([sheet({ inScope: false })]), "1 of 1 page is out of scope: 1 left out by a person.");

  // Only what changed is sent, so an unchanged field is not rewritten.
  const form = { sheetNumber: " M1.1 ", title: "Plan", discipline: "Mechanical", kind: "Plan", inScope: true };
  assert.deepEqual(sheetChanges(all[0], form), {});
  assert.deepEqual(sheetChanges(all[0], { ...form, title: "Mechanical plan", kind: "Detail", inScope: false }), { title: "Mechanical plan", kind: "Detail", inScope: false });
  assert.deepEqual(sheetChanges(sheet({ title: null, discipline: null }), { ...form, title: "", discipline: "" }), {});   // empty and missing are the same
});

test("PDF layers: listed by name, hidden ones remembered by name, storage failures never break the screen", async () => {
  const { describeLayers, applyHidden, setLayer, loadHidden, saveHidden } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/layers.js");
  const fake = (groups) => ({ groups, getGroups: () => (Object.keys(groups).length ? groups : null), setVisibility(id, v) { this.groups[id].visible = v; } });

  assert.deepEqual(describeLayers(null), []);                                                      // a PDF with no layers
  const cfg = fake({ 33: { name: " Willowood Dryer ", visible: true }, 34: { name: "Willowood Layout 1", visible: true }, 35: { name: "", visible: false } });
  assert.deepEqual(describeLayers(cfg.getGroups()).map((l) => [l.id, l.name, l.visible]), [["33", "Willowood Dryer", true], ["34", "Willowood Layout 1", true], ["35", "Layer 3", false]]);

  // Remembered names are applied to a document by name, whatever its layer ids are.
  const after = applyHidden(cfg, new Set(["Willowood Dryer"]));
  assert.deepEqual(after.map((l) => l.visible), [false, true, false]);                            // the layer hidden by name is off; the one the file itself hides stays as the file has it
  const hidden = new Set(["x"]);
  const list = setLayer(cfg, hidden, after[1], false);
  assert.deepEqual([...hidden].sort(), ["Willowood Layout 1", "x"]);
  assert.equal(list[1].visible, false);
  setLayer(cfg, hidden, after[1], true);
  assert.equal(hidden.has("Willowood Layout 1"), false);

  const store = new Map();
  const storage = { getItem: (k) => store.get(k) ?? null, setItem: (k, v) => store.set(k, v) };
  saveHidden(new Set(["a", "b"]), storage);
  assert.deepEqual([...loadHidden(storage)].sort(), ["a", "b"]);
  store.set("dw.hiddenLayers", "not json");
  assert.deepEqual([...loadHidden(storage)], []);                                                   // damaged storage reads as nothing hidden
  assert.deepEqual([...loadHidden({ getItem() { throw new Error("blocked"); } })], []);             // blocked storage too
  assert.doesNotThrow(() => saveHidden(new Set(["a"]), { setItem() { throw new Error("blocked"); } }));
});

test("duct runs: the same length the server stores, the nearest segment, which view a point belongs to, and lines are hit by the line", async () => {
  const g = await import("../../AIToolbox.Web/wwwroot/js/ductwork/geometry.js");
  const path = [[0, 0], [720, 0], [720, 360]];
  assert.equal(g.polylineLength(path), 1080);
  assert.equal(g.feetFor(g.polylineLength(path), 48), 60);                          // the server stores 60.00 for this line at 1/4 inch = 1 foot
  assert.equal(g.polylineLength([[5, 5]]), 0);
  assert.deepEqual(g.polylineBox(path), { x0: 0, y0: 0, x1: 720, y1: 360 });

  assert.equal(g.distanceToSegment([5, 3], [0, 0], [10, 0]), 3);
  assert.equal(g.distanceToSegment([-3, 4], [0, 0], [10, 0]), 5);                    // beyond the end: the distance to the end point
  assert.equal(g.distanceToSegment([3, 4], [0, 0], [0, 0]), 5);                      // a zero-length segment is a point
  assert.equal(g.distanceToPolyline([725, 100], path), 5);

  const square = [[0, 0], [100, 0], [100, 100], [0, 100]];
  assert.equal(g.pointInPolygon([50, 50], square), true);
  assert.equal(g.pointInPolygon([150, 50], square), false);
  const views = [{ id: "page" }, { id: "big", polygon: [[0, 0], [1000, 0], [1000, 800], [0, 800]] }, { id: "small", polygon: [[100, 100], [300, 100], [300, 300], [100, 300]] }];
  assert.equal(g.viewAt(views, [150, 150]).id, "small");                              // the smallest outline that holds the point
  assert.equal(g.viewAt(views, [500, 500]).id, "big");
  assert.equal(g.viewAt(views, [5000, 5000]).id, "page");                             // outside every outline: the whole-page view
  assert.equal(g.viewAt([views[1]], [5000, 5000]), null);                             // and none if there is no whole-page view
  assert.equal(g.viewAt([], [1, 1]), null);

  // Hit-testing: a run is hit only by its line; the box around it does not swallow nearby items.
  const view = { x: 0, y: 0, scale: 1 };
  const run = { id: "run", path: [[0, 0], [100, 0]], box: { x0: 0, y0: 0, x1: 100, y1: 0 } };
  const bigBox = { id: "box", box: { x0: 0, y0: 0, x1: 100, y1: 100 } };
  assert.equal(g.hitTest(view, [bigBox, run], 50, 3)?.id, "run");                     // on the line (within 6 px): the line wins over the box under it
  assert.equal(g.hitTest(view, [bigBox, run], 50, 50)?.id, "box");                    // away from the line: the box underneath
  const lone = { id: "run2", path: [[0, 0], [100, 100]], box: { x0: 0, y0: 0, x1: 100, y1: 100 } };
  assert.equal(g.hitTest(view, [lone], 90, 10), null);                                // inside its bounding box but far from the diagonal
  assert.equal(g.hitTest(view, [lone], 52, 50)?.id, "run2");
});

test("products: which ones an item can be bought as, how a pack reads, and the form is checked before it is sent", async () => {
  const { productsFor, productOptions, packLabel, productForm, NEW_PRODUCT } = await import("../../AIToolbox.Web/wwwroot/js/ductwork/products-model.js");
  const bag = { productId: 1, name: "7in flex, 25 ft bag", packQuantity: 25, packUnit: "LF", isActive: true };
  const box = { productId: 2, name: "Boot 4x10x7", packQuantity: 1, packUnit: "EA", isActive: true };
  const old = { productId: 3, name: "Old 50 ft box", packQuantity: 50, packUnit: "LF", isActive: false };
  const all = [bag, box, old];

  assert.equal(packLabel(bag), "25 LF per pack");
  assert.equal(packLabel({ packQuantity: 12.5, packUnit: "SF" }), "12.5 SF per pack");
  assert.equal(packLabel({ packQuantity: 0.25, packUnit: "LF" }), "0.25 LF per pack");

  assert.deepEqual(productsFor(all, "LF").map((p) => p.productId), [1]);                         // only active products sold in the item's unit
  assert.deepEqual(productsFor(all, "EA").map((p) => p.productId), [2]);
  assert.deepEqual(productsFor(all, "LF", 3).map((p) => p.productId), [1, 3]);                   // a switched-off product the item already has stays visible, sorted by name
  assert.deepEqual(productsFor(all, null).map((p) => p.productId), [2, 1].sort((a, b) => all.find((p) => p.productId === a).name.localeCompare(all.find((p) => p.productId === b).name)));
  const options = productOptions(all, "LF", 3);
  assert.deepEqual(options[0], ["", "No product chosen"]);
  assert.deepEqual(options.at(-1), [NEW_PRODUCT, "Add new product…"]);
  assert.match(options.find(([v]) => v === "3")[1], /\(off\)$/);
  assert.equal(productOptions(all, "LF", null, { allowNew: false }).some(([v]) => v === NEW_PRODUCT), false);

  assert.equal(productForm({ name: "  ", packQuantity: 5, packUnit: "EA" }).error, "A product needs a name.");
  // An each product needs no pack size: blank means one at a time. Any other unit still needs one.
  assert.deepEqual(productForm({ name: "Grille", packQuantity: "", packUnit: "EA" }).body.packQuantity, 1);
  assert.equal(productForm({ name: "Duct", packQuantity: "", packUnit: "LF" }).error, "A pack must hold more than zero.");
  assert.equal(productForm({ name: "x", packQuantity: "0", packUnit: "EA" }).error, "A pack must hold more than zero.");   // an explicit zero is still wrong
  assert.equal(productForm({ name: "x", packQuantity: 0, packUnit: "EA" }).error, "A pack must hold more than zero.");
  assert.equal(productForm({ name: "x", packQuantity: "abc", packUnit: "EA" }).error, "A pack must hold more than zero.");
  assert.equal(productForm({ name: "x", packQuantity: 5, packUnit: "yards" }).error, "Choose what the pack is measured in.");
  assert.deepEqual(productForm({ name: " Bag ", itemCode: " ", description: "", packQuantity: "25", packUnit: "LF" }).body, { name: "Bag", itemCode: null, description: null, packQuantity: 25, packUnit: "LF" });
});

test("count sheet estimates: flag wording and colour, typed numbers are checked, and the CSV carries the allowance and packs", async () => {
  const m = await import("../../AIToolbox.Web/wwwroot/js/ductwork/count-model.js");
  const leftover = { flag: "Leftover", leftoverPercent: 45, leftover: 22.5, packs: 2, supplied: 50, required: 27.5, acknowledged: false };
  const short = { flag: "Short", packs: 1, supplied: 25, required: 27.5, acknowledged: false };
  assert.equal(m.flagKind(leftover), "leftover");
  assert.equal(m.flagText(leftover), "Overage: 22.5 (45% of pack total)");
  assert.equal(m.flagText(leftover, "LF"), "Overage: 22.5 LF (45% of pack total)");
  assert.equal(m.overageText({ leftover: 9.42, leftoverPercent: 18.5 }, "LF"), "Overage: 9.42 LF (18.5% of pack total)");
  assert.equal(m.flagText(short), "Short: 1 pack (25) do not cover 27.5");
  assert.equal(m.flagText({ flag: "Short", packs: 2, supplied: 50, required: 60 }), "Short: 2 packs (50) do not cover 60");
  assert.equal(m.flagText({ flag: "None" }), "");
  assert.deepEqual([m.flagTone(leftover), m.flagTone(short), m.flagTone({ ...short, acknowledged: true }), m.flagTone({ flag: "None" })], ["leftover", "short", "ack", ""]);   // accepted turns grey, no flag has no colour
  assert.equal(m.unacknowledgedFlags({ totals: [{ unacknowledgedFlags: 2 }, {}, { unacknowledgedFlags: 1 }] }), 3);

  assert.deepEqual(m.parseWaste(""), { value: null });                                      // empty: use the job's default
  assert.deepEqual(m.parseWaste(" 12.5 % "), { value: 12.5 });
  assert.deepEqual(m.parseWaste("0"), { value: 0 });                                        // an explicit zero is an allowance of its own
  assert.match(m.parseWaste("abc").error, /Enter a percentage/);
  assert.match(m.parseWaste("-1").error, /between 0 and 200/);
  assert.match(m.parseWaste("201").error, /between 0 and 200/);
  assert.match(m.parseWaste("101", 100).error, /between 0 and 100/);
  assert.deepEqual(m.parsePacks(""), { value: null });
  assert.deepEqual(m.parsePacks("3"), { value: 3 });
  assert.match(m.parsePacks("2.5").error, /whole number/);
  assert.match(m.parsePacks("-1").error, /between 0 and 100,000/);

  const t = { type: "Flex duct", size: "7in", unit: "LF", total: 128, isComplete: true, wastePercent: 10, countedWithAllowance: 140.8, productName: "7in 25 ft bag", packs: 6, packQuantity: 25, packUnit: "LF", runs: [{ ...leftover, buildingType: "Type 4", length: 27.5, packsTotal: 2 }] };
  assert.equal(m.allowanceText(t), "140.8 LF");
  assert.equal(m.allowanceText({ ...t, wastePercent: 0 }), "");
  assert.equal(m.allowanceText({ ...t, countedWithAllowance: null }), "TBD");
  assert.equal(m.packSizeText(t), "25 LF/pack");
  assert.equal(m.packSizeText({ packUnit: "EA", packQuantity: 1 }), "");                         // bought one at a time: the unit is beside the number already
  assert.equal(m.subtotalText(t), "6 PK");
  assert.equal(m.subtotalText({ productName: "Fan", packs: 1, packUnit: "EA", packQuantity: 1 }), "1 EA");
  assert.equal(m.subtotalText({ ...t, packs: null }), "TBD");
  assert.equal(m.subtotalText({ ...t, productName: null }), "");
  assert.equal(m.packSizeText({ packUnit: "EA", packQuantity: 12 }), "12 EA/pack");
  assert.equal(m.packLengthText({ productName: "Grille", packs: 7, packQuantity: 1, packUnit: "EA" }), "7 EA");
  assert.equal(m.packLengthText(t), "150 LF");
  assert.equal(m.packLengthText({ ...t, packs: null }), "TBD");
  assert.equal(m.packLengthText({ ...t, productName: null }), "");
  assert.equal(m.packsText(t), "6");
  assert.equal(m.packsText({ ...t, packs: null }), "TBD");
  assert.equal(m.packsText({ ...t, productName: null }), "");
  const rows = m.totalsCsvRows({ totals: [t] });
  assert.deepEqual(rows[0].slice(-5), ["Waste %", "Total with allowance (estimate)", "Product", "Subtotal (estimate)", "Extended total (estimate)"]);
  assert.deepEqual(rows[1].slice(-5), [10, 140.8, "7in 25 ft bag", 6, "150 LF"]);
  assert.deepEqual(m.flaggedRunRows({ totals: [t] }), [["Flex duct", "7in", "Type 4", 27.5, 2, 2, "Overage: 22.5 LF (45% of pack total)", "Needs a look"]]);
});

// ------------------------------------------------------------------ run layers
import * as rl from "../../AIToolbox.Web/wwwroot/js/ductwork/run-layers.js";

test("a run takes its layer's colour, and an item with no layer or a bad colour keeps the usual one", () => {
  const layers = [{ runLayerId: 1, name: "Flex duct 4in", color: "#ea580c" }, { runLayerId: 2, name: "Flex duct 7in", color: "blue" }];
  assert.equal(rl.layerOf(layers, { runLayerId: 1 }).name, "Flex duct 4in");
  assert.equal(rl.colorOf(layers, { runLayerId: 1 }), "#ea580c");
  assert.equal(rl.colorOf(layers, { runLayerId: 2 }), null);       // not #rrggbb: never handed to the canvas
  assert.equal(rl.colorOf(layers, { runLayerId: null }), null);
  assert.equal(rl.colorOf(layers, { runLayerId: 99 }), null);      // a layer that is not in the list
  assert.equal(rl.layerOf(layers, null), null);
});

test("a run on a switched-off layer is not drawn, and a count of hidden layers is kept", () => {
  const hidden = new Set([2]);
  assert.equal(rl.isShown({ runLayerId: 2 }, hidden), false);
  assert.equal(rl.isShown({ runLayerId: 1 }, hidden), true);
  assert.equal(rl.isShown({ runLayerId: null }, hidden), true);    // boxes and runs with no layer always show
  assert.equal(rl.hiddenCount([{ runLayerId: 1 }, { runLayerId: 2 }], hidden), 1);
});

test("the automatic layer name is the type and size with spaces tidied, and the dropdown starts with the automatic choice", () => {
  assert.equal(rl.autoLayerName("  Flex   duct ", " 7in"), "Flex duct 7in");
  assert.equal(rl.autoLayerName("Flex duct", null), "Flex duct");
  assert.deepEqual(rl.layerOptions([{ runLayerId: 5, name: "Bedrooms" }], "Automatic (by type and size)"), [["", "Automatic (by type and size)"], [5, "Bedrooms"]]);
  assert.deepEqual(rl.layerOptions([], null), [["", "No layer"]]);
});

test("hidden run layers are remembered per job and a blocked or broken store never throws", () => {
  const data = {};
  const store = { getItem: (k) => data[k] ?? null, setItem: (k, v) => { data[k] = v; } };
  rl.saveHiddenRunLayers(3, new Set([7, 9]), store);
  rl.saveHiddenRunLayers(4, new Set([1]), store);
  assert.deepEqual([...rl.loadHiddenRunLayers(3, store)], [7, 9]);
  assert.deepEqual([...rl.loadHiddenRunLayers(4, store)], [1]);
  assert.deepEqual([...rl.loadHiddenRunLayers(5, store)], []);
  data["dw.hiddenRunLayers"] = "not json";
  assert.deepEqual([...rl.loadHiddenRunLayers(3, store)], []);
  rl.saveHiddenRunLayers(3, new Set([1]), store);                   // repairs the broken value
  assert.deepEqual([...rl.loadHiddenRunLayers(3, store)], [1]);
  const blocked = { getItem() { throw new Error("blocked"); }, setItem() { throw new Error("blocked"); } };
  assert.deepEqual([...rl.loadHiddenRunLayers(3, blocked)], []);
  rl.saveHiddenRunLayers(3, new Set([1]), blocked);
});

// ------------------------------------------------------------------ an item for every building type
test("the building-type choice can be one type, all of them or neither, and 'all' has its own group in the tree", () => {
  const types = [{ buildingTypeId: 4, name: "Capewood" }, { buildingTypeId: 5, name: "Forestwood" }];
  assert.deepEqual(m.buildingOptions(types).map((o) => o[1]), ["Not assigned", "All building types", "Capewood", "Forestwood"]);
  assert.deepEqual(m.buildingChoice(""), { buildingTypeId: null, appliesToAllBuildingTypes: false });
  assert.deepEqual(m.buildingChoice("5"), { buildingTypeId: 5, appliesToAllBuildingTypes: false });
  assert.deepEqual(m.buildingChoice("all"), { buildingTypeId: null, appliesToAllBuildingTypes: true });
  assert.equal(m.buildingValue({ appliesToAllBuildingTypes: true, buildingTypeId: null }), "all");
  assert.equal(m.buildingValue({ buildingTypeId: 4 }), 4);
  assert.equal(m.buildingValue({}), "");
  assert.equal(m.buildingKey({ appliesToAllBuildingTypes: true }), "all");

  const riser = { publicId: "r", type: "Dryer vent", size: "4in", appliesToAllBuildingTypes: true, buildingTypeId: null, quantity: 30, reviewStatus: "Proposed" };
  const boot = { publicId: "b", type: "Boot", size: "4x10x7", buildingTypeId: 4, quantity: 1, reviewStatus: "Proposed" };
  const nodes = m.buildTree([riser, boot], types);
  assert.deepEqual(nodes.map((n) => n.label).sort(), ["All building types", "Capewood"]);
});

// ------------------------------------------------------------------ registers on boots
import * as rg from "../../AIToolbox.Web/wwwroot/js/ductwork/registers.js";

test("registers belong to their boots: which boots have none, what mark each shows, and what its row says", () => {
  const boot = (id, extra = {}) => ({ publicId: id, type: "Boot", size: "12x10x7", reviewStatus: "Proposed", disposition: "Included", ...extra });
  const reg = (id, parent, extra = {}) => ({ publicId: id, type: "Grille", size: "12x10", parentId: parent, reviewStatus: "Manual", disposition: "Included", ...extra });
  const all = [boot("b1"), boot("b2"), boot("b3", { reviewStatus: "Rejected" }), boot("b4"), { publicId: "f1", type: "Fan" }, reg("r1", "b1"), reg("r4", "b4", { reviewStatus: "Rejected" })];

  assert.equal(rg.isBoot(all[0]), true);
  assert.equal(rg.isBoot(all[4]), false);
  assert.equal(rg.isBoot(reg("r", "b1")), false);                               // a register is never a boot
  // b2 is the only live boot with no register; b3 is rejected; b4's register is rejected, which means "none here, on purpose".
  assert.deepEqual(rg.bootsWithoutRegister(all).map((e) => e.publicId), ["b2"]);

  const by = rg.registersByBoot(all);
  assert.deepEqual(rg.marksFor(all[0], by), [{ off: false }]);
  assert.deepEqual(rg.marksFor(all[3], by), [{ off: true }]);                    // switched off: drawn dashed grey
  assert.deepEqual(rg.marksFor(all[1], by), []);
  assert.deepEqual([rg.noteFor(all[0], by), rg.noteFor(all[3], by), rg.noteFor(all[1], by)], ["register", "register off", "no register"]);
  assert.equal(rg.isCounted(reg("x", "b1", { disposition: "Excluded" })), false);
  assert.equal(rg.bootLabel(all[0]), "Boot 12x10x7");
  assert.equal(rg.bootLabel(undefined), "its boot");
});
