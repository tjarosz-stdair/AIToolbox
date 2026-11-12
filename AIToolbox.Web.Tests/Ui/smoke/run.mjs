// Runs the real Ductwork screens in a real browser against the mock server and checks what a person would see. Prints one
// JSON line at the end: { ok, skipped, steps, failures }. Exit code 0 when everything held (or there is no browser here).

import { startServer } from "./mock-server.mjs";
import { findEdge, launchBrowser } from "./cdp.mjs";

const steps = [];
const failures = [];
const exe = findEdge();
if (!exe) {
  console.log(JSON.stringify({ ok: true, skipped: "No Edge or Chrome was found on this machine.", steps, failures }));
  process.exit(0);
}

const server = await startServer();
const base = `http://127.0.0.1:${server.port}`;
const browser = await launchBrowser(exe);
const s = browser.session;

const step = async (name, fn) => {
  try {
    await fn();
    const errors = s.takeErrors();
    if (errors.length) { failures.push(`${name}: the page reported errors: ${errors.join(" | ")}`); steps.push(`FAIL ${name}`); } else steps.push(`ok   ${name}`);
  } catch (e) {
    failures.push(`${name}: ${e.message}`);
    steps.push(`FAIL ${name}`);
    s.takeErrors();
  }
};

const text = () => s.eval("document.body.innerText");
// Screens fill in from the server after they appear, so the text is waited for rather than read once.
const expectText = async (...needles) => {
  const end = Date.now() + 10000;
  let t = "";
  for (;;) {
    t = await text();
    const missing = needles.filter((n) => !t.includes(n));
    if (!missing.length) return;
    if (Date.now() > end) throw new Error(`The page does not say “${missing[0]}”. It says:
${t.slice(0, 1500)}`);
    await new Promise((r) => setTimeout(r, 100));
  }
};
const state = async () => (await fetch(`${base}/__state`)).json();
const tab = async (id, ...needles) => {
  await s.eval(`location.hash = '#/${id}'`);
  await s.waitFor(`document.querySelector('.dw-tabpane[data-tab="${id}"]') && !document.querySelector('.dw-loading')`, 20000, `the ${id} tab to load`);
  await expectText(...needles);
};

try {
  await step("jobs list shows the job", async () => {
    await s.navigate(`${base}/Ductwork`);
    await s.waitFor("document.querySelector('.dw-jobrow')", 15000, "the job list");
    await expectText("Whiteland Apartments", "New job", "Settings");
  });

  await step("admin page shows bindings and the vision policy, with an ineligible model disabled", async () => {
    await s.navigate(`${base}/Ductwork/Admin`);
    await s.waitFor("document.body.innerText.includes('Hosted vision')", 15000, "the admin page");
    await expectText("Enabled kinds of work", "residential-label-counter", "Allow hosted vision as a fallback", "not eligible: The provider is not vision-enabled.");
    const disabled = await s.eval("[...document.querySelectorAll('input[type=checkbox]')].filter((c) => c.disabled).length");
    if (disabled !== 1) throw new Error(`Expected one disabled model checkbox, found ${disabled}.`);
  });

  await step("job page loads with its header and the lock bar", async () => {
    await s.navigate(`${base}/Ductwork/Jobs/1`);
    await s.waitFor("document.querySelector('.dw-tabs') && document.querySelector('.dw-tabpane')", 20000, "the workbench");
    await expectText("Whiteland Apartments", "Not editing", "Start editing", "Overview", "Drawings", "Review", "Count sheet");
  });

  await step("overview tab", async () => { await tab("overview", "Job details", "People on this job", "ed@example.com", "Progress", "Lifecycle", "Complete job", "Time on this job", "2.00 h"); });
  await step("drawings tab", async () => { await tab("drawings", "Drop PDF drawings here", "mech.pdf", "Sheets (2)", "no text"); });
  await step("uploads left open by a failed or closed page are listed and can be cancelled", async () => {
    await fetch(`${base}/__seed-uploads`, { method: "POST" });
    await s.eval("location.hash = '#/overview'");
    await tab("drawings", "Uploads in progress (2)", "stuck-405.pdf", "half-sent.pdf", "stalled", "nothing has arrived for 25 min, no data was sent", "started by ed@example.com", "Clear 2 stalled", "Resume");
    // Only the person who started an upload can carry it on: the other person's has Cancel and no Resume.
    const resumes = await s.eval("[...document.querySelectorAll('[data-open-uploads] button')].filter((b) => b.textContent === 'Resume').length");
    if (resumes !== 1) throw new Error(`Expected one Resume button (for the upload that is mine), found ${resumes}.`);
    // Cancel one: ask, confirm, and it leaves the list.
    await s.eval("[...document.querySelectorAll('[data-open-uploads] button')].find((b) => b.textContent === 'Cancel').click()");
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the confirmation");
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Cancel upload').click()");
    await s.waitFor("document.body.innerText.includes('Uploads in progress (1)')", 8000, "the list to drop to one upload");
    // And the rest can be cleared at once.
    await s.eval("[...document.querySelectorAll('[data-open-uploads] button')].find((b) => b.textContent.startsWith('Clear')).click()");
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the confirmation");
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Clear them').click()");
    await s.waitFor("!document.querySelector('[data-open-uploads]')", 8000, "the card to go once nothing is open");
  });

  await step("a file whose pieces are refused says why and can be retried or discarded, and never just hangs", async () => {
    const drop = (name) => s.eval(`(() => { const dt = new DataTransfer(); dt.items.add(new File([new TextEncoder().encode('%PDF-1.4 ' + 'x'.repeat(200))], '${name}')); const i = document.querySelector('.dw-drop input[type=file]'); i.files = dt.files; i.dispatchEvent(new Event('change')); })()`);
    const buttons = "[...document.querySelectorAll('.dw-uploadrow button')].map((b) => b.textContent).join('|')";
    await s.eval("location.hash = '#/overview'");
    await tab("drawings", "Drop PDF drawings here");

    // Refused on the first piece, then accepted: Retry carries on and the file arrives.
    await drop("fail-405-once.pdf");
    await s.waitFor(`(${buttons}).includes('Retry')`, 15000, "Retry on the failed upload");
    if (!(await s.eval(`(${buttons}).includes('Discard')`))) throw new Error("A failed upload has no Discard button.");
    const reason = await s.eval("document.querySelector('.dw-uploadstatus')?.textContent || ''");
    if (!reason || reason === "Starting…") throw new Error("A failed upload does not say why it failed.");
    await s.eval("[...document.querySelectorAll('.dw-uploadrow button')].find((b) => b.textContent === 'Retry').click()");
    await s.waitFor("(document.querySelector('.dw-uploadstatus')?.textContent || '').startsWith('Stored')", 15000, "the retried upload to be stored");

    // Refused every time: Discard cancels it on the server, so it stops holding one of the job's upload slots.
    await drop("fail-405-always.pdf");
    await s.waitFor(`(${buttons}).includes('Discard')`, 15000, "Discard on the failed upload");
    await s.eval("[...document.querySelectorAll('.dw-uploadrow button')].find((b) => b.textContent === 'Discard').click()");
    await s.waitFor("![...document.querySelectorAll('.dw-uploadrow')].some((r) => r.textContent.includes('fail-405-always'))", 8000, "the discarded row to go");
    await new Promise((r) => setTimeout(r, 6000));          // past one refresh of the open-uploads list: it must not reappear there either
    if (await s.eval("!!document.querySelector('[data-open-uploads]')")) throw new Error("A discarded upload is still listed as open.");
    // The browser logs each refused piece. They are the point of this step, so they are expected; anything else logged is still a failure.
    const unexpected = s.takeErrors().filter((e) => !/405 \(Method Not Allowed\)/.test(e));
    if (unexpected.length) throw new Error(`The page reported errors: ${unexpected.join(" | ")}`);
  });

  await step("eight files dropped at once are all taken: a few are sent at a time, the rest wait their turn, and nothing is flagged", async () => {
    await s.eval("location.hash = '#/overview'");
    await tab("drawings", "Drop PDF drawings here");
    await s.eval(`(() => { const dt = new DataTransfer(); for (let n = 1; n <= 8; n++) dt.items.add(new File([new TextEncoder().encode('%PDF-1.4 ' + 'y'.repeat(200 + n))], 'batch-' + n + '.pdf')); const i = document.querySelector('.dw-drop input[type=file]'); i.files = dt.files; i.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await s.waitFor("document.body.innerText.includes('Waiting for the other files')", 5000, "the files beyond the first few to wait their turn");
    await s.waitFor("document.querySelectorAll('.dw-uploadrow').length === 0", 25000, "all eight rows to finish and clear");
    if (await s.eval("document.body.innerText.includes('uploads in progress')")) throw new Error("Dropping eight files showed the open-uploads limit to the person.");
    if (await s.eval("!!document.querySelector('.dw-uploadrow .text-danger')")) throw new Error("A file in a batch was flagged as failed.");
  });

  await step("a stored file with no sheets is read by a worker, not guessed at in the browser", async () => {
    await fetch(`${base}/__seed-unread-file`, { method: "POST" });
    await s.eval("location.hash = '#/overview'");
    await tab("drawings", "1 file has no sheets yet", "Read sheets", "Record pages in the browser (basic)");
    // Asking for the reading queues the identify-sheets task and says what it is waiting for. It writes no placeholder pages itself.
    await s.eval("[...document.querySelectorAll('[data-sheet-reader] button')].find((b) => b.textContent === 'Read sheets').click()");
    await s.waitFor("document.body.innerText.includes('Waiting for a worker to read the sheets')", 10000, "the waiting message");
    const st = await state();
    const queued = (st.tasks || []).filter((t) => t.taskType === "identify-sheets").length;
    if (queued < 1) throw new Error("The identify-sheets task was not queued.");
    await fetch(`${base}/__unseed-unread-file`, { method: "POST" });
  });

  await step("setup tab", async () => { await tab("setup", "Building types and multipliers", "Type 4", "26 confirmed", "Type 5", "not set", "Views and scales"); });
  await step("detection tab", async () => { await tab("tasks", "Run detection", "detect-residential-labels", "classify-crops (hosted vision)", "Work on this job"); });
  await step("review tab outlines the views found on a sheet and lets a person go to one", async () => {
    await tab("review", "Views");
    await s.eval("document.querySelector('button[title=\"Next sheet\"]').click()");
    await expectText("1. LEVEL 2 PLAN: 1/8\" = 1'-0\"");
    await s.eval("[...document.querySelectorAll('button')].find((b) => b.textContent.startsWith('1. LEVEL 2 PLAN')).click()");
    await s.eval("document.querySelector('button[aria-pressed]').click()");        // switch the outlines off and on again without a script error
    await s.eval("document.querySelector('button[aria-pressed]').click()");
    // Back to the first sheet, where the later steps expect to be, and wait for it to be drawn.
    await s.eval("document.querySelector('button[title=\"Previous sheet\"]').click()");
    await s.waitFor("[...document.querySelectorAll('select')].some((x) => x.selectedOptions[0]?.textContent.includes('M1.1')) && !!document.querySelector('.dw-page')?.style.transform", 10000, "the first sheet");
  });

  await step("questions and rules tab", async () => { await tab("findings", "Questions (1 open)", "is the depth 7?", "4x12x4", "Rules", "Depth 7", "When type is Boot and size matches"); });
  await step("count sheet tab says why it is not final", async () => {
    await tab("count", "Not final yet", "Type 5", "have no confirmed multiplier", "78 EA", "TBD", "Unanswered questions", "Still to be determined", "Download Excel", "Download PDF", "Issued reports", "count-sheet-1-v1-20261016.xlsx", "final");
  });
  await step("hosted vision tab", async () => { await tab("vision", "Hosted vision is available", "Approve sending pages", "M1.2", "no live text", "No approvals have been given"); });
  await step("audit tab verifies the log", async () => {
    await tab("audit", "Audit log", "Created the job.");
    await s.click(".dw-tabpane[data-tab=audit] .btn-outline-secondary");
    await s.waitFor("document.body.innerText.includes('The log is intact')", 8000, "the verification result");
  });

  await step("review tab draws the sheet and the items on it", async () => {
    await tab("review", "To review", "Verified", "Type 4");
    await s.waitFor("(() => { const c = document.querySelector('.dw-page'); return c && c.width > 100; })()", 25000, "pdf.js to draw the page");
    const inked = await s.eval(`(() => { const c = document.querySelector('.dw-page'); const d = c.getContext('2d').getImageData(0, 0, c.width, c.height).data; let ink = 0; for (let i = 0; i < d.length; i += 4) if (d[i] < 200 || d[i + 1] < 200) ink++; return ink; })()`);
    if (inked < 50) throw new Error(`The page canvas looks blank (${inked} dark pixels).`);
    const overlay = await s.eval(`(() => { const c = document.querySelector('.dw-overlay-canvas'); const d = c.getContext('2d').getImageData(0, 0, c.width, c.height).data; let n = 0; for (let i = 3; i < d.length; i += 4) if (d[i] > 0) n++; return n; })()`);
    if (overlay < 100) throw new Error(`The item boxes are not drawn over the sheet (${overlay} marked pixels).`);
  });

  await step("a PDF layer can be hidden on Review, and the choice is remembered", async () => {
    // The test drawing has a thick red bar on a layer called "Added markup". Count red pixels on the sheet.
    const red = `(() => { const c = document.querySelector('.dw-page'); const d = c.getContext('2d').getImageData(0, 0, c.width, c.height).data; let n = 0; for (let i = 0; i < d.length; i += 4) if (d[i] > 200 && d[i + 1] < 60 && d[i + 2] < 60) n++; return n; })()`;
    await s.waitFor("!!document.querySelector('[data-layers]')", 8000, "the Layers control");
    await s.waitFor(`${red} > 200`, 10000, "the layer to be drawn");
    await s.eval("document.querySelector('[data-layers] summary').click()");
    await s.waitFor("!!document.querySelector('[data-layer-name=\"Added markup\"]')", 4000, "the layer in the list");
    await s.eval("document.querySelector('[data-layer-name=\"Added markup\"]').click()");
    await s.waitFor(`${red} === 0`, 10000, "the layer to disappear from the sheet");
    await s.waitFor("document.querySelector('[data-layers] summary')?.textContent.includes('1 hidden')", 4000, "the summary to say a layer is hidden");
    if (!(await s.eval("document.querySelector('[data-layers]').open"))) throw new Error("The list closed itself after one click.");
    const kept = await s.eval("localStorage.getItem('dw.hiddenLayers')");
    if (!String(kept).includes("Added markup")) throw new Error(`The choice was not remembered: ${kept}`);
    // Show it again so later steps see the sheet as it was.
    await s.eval("document.querySelector('[data-layer-name=\"Added markup\"]').click()");
    await s.waitFor(`${red} > 200`, 10000, "the layer to come back");
    await s.eval("document.querySelector('[data-layers] summary').click()");
  });

  await step("no control that is absent leaves the word null on the Review tab", async () => {
    const text = await s.eval("(document.querySelector('.dw-review-top').textContent + ' | ' + document.querySelector('.dw-itempanel').textContent + ' | ' + document.querySelector('.dw-left').textContent)");
    if (/\bnull\b/.test(text)) throw new Error(`The page shows the word null: ${text.slice(0, 300)}`);
  });

  await step("the tree and details panes collapse, and full screen can be left with the button or Esc", async () => {
    const visible = (sel) => s.eval(`(() => { const e = document.querySelector('${sel}'); return !!e && e.offsetParent !== null && e.getBoundingClientRect().width > 0; })()`);
    const stageWidth = () => s.eval("document.querySelector('.dw-stage').getBoundingClientRect().width");
    const before = await stageWidth();
    // The buttons live in the panes themselves; a collapsed pane leaves a thin rail with an arrow.
    if (!(await visible("[data-collapse-left]")) || await visible("[data-expand-left]")) throw new Error("The tree's own collapse button is missing, or its rail shows while the tree is open.");
    await s.eval("document.querySelector('[data-collapse-left]').click()");
    if (await visible(".dw-tree")) throw new Error("The tree is still showing after it was hidden.");
    if (!(await visible("[data-expand-left]"))) throw new Error("A hidden tree left no rail to bring it back.");
    const rail = await s.eval("document.querySelector('.dw-left').getBoundingClientRect().width");
    if (rail > 50) throw new Error(`The collapsed tree is ${rail}px wide, not a thin rail.`);
    await s.waitFor(`document.querySelector('.dw-stage').getBoundingClientRect().width > ${before} + 100`, 4000, "the sheet to widen");
    if (await s.eval("localStorage.getItem('dw-review-hide-left')") !== "1") throw new Error("The hidden tree was not remembered.");
    await s.eval("document.querySelector('[data-expand-left]').click()");
    if (!(await visible(".dw-tree"))) throw new Error("The tree did not come back.");
    await s.eval("document.querySelector('[data-collapse-panel]').click()");
    if (await visible(".dw-itempanel")) throw new Error("The details panel is still showing after it was hidden.");
    if (!(await visible("[data-expand-panel]"))) throw new Error("A hidden details panel left no rail to bring it back.");
    await s.eval("document.querySelector('[data-expand-panel]').click()");
    if (!(await visible(".dw-itempanel"))) throw new Error("The details panel did not come back.");
    // Full screen covers the window, shows an exit button, and Esc (with no tool active) leaves it.
    await s.eval("document.querySelector('[data-full-screen]').click()");
    await s.waitFor("document.querySelector('.dw-reviewwrap').classList.contains('dw-fs')", 3000, "full screen");
    if (!(await visible("[data-exit-full-screen]"))) throw new Error("There is no Exit full screen button.");
    const box = await s.eval("(() => { const r = document.querySelector('.dw-reviewwrap').getBoundingClientRect(); return [r.width, r.height, innerWidth, innerHeight]; })()");
    if (box[0] < box[2] - 2 || box[1] < box[3] - 2) throw new Error(`Full screen does not fill the window: ${box}`);
    await s.eval("document.querySelector('[data-exit-full-screen]').click()");
    if (await s.eval("document.querySelector('.dw-reviewwrap').classList.contains('dw-fs')")) throw new Error("The button did not leave full screen.");
    await s.eval("document.querySelector('[data-full-screen]').click()");
    await s.press("Escape");
    if (await s.eval("document.querySelector('.dw-reviewwrap').classList.contains('dw-fs')")) throw new Error("Esc did not leave full screen.");
    if (await s.eval("document.body.classList.contains('dw-fs-lock')")) throw new Error("The page stayed locked from scrolling.");
  });

  await step("an item is found in the tree, selected, and verified from the keyboard (taking the lock on the way)", async () => {
    for (let i = 0; i < 4 && !(await s.eval("!!document.querySelector('[data-id=\"e1\"]')")); i++) await s.eval("(() => { const t = document.querySelector('.dw-twisty[aria-expanded=\"false\"]'); if (t) t.click(); })()");
    await s.waitFor("document.querySelector('[data-id=\"e1\"]')", 8000, "item e1 in the tree");
    await s.click("[data-id=\"e1\"]");
    await s.waitFor("document.querySelector('.dw-itempanel')?.innerText.includes('Boot 4x10x7')", 8000, "the item panel");
    await expectText("Verify (V)", "Reject (X)", "Correct…");
    await s.press("v");
    await s.waitFor("document.querySelector('.dw-lock-mine')", 8000, "the lock to be taken");
    const until = Date.now() + 8000;
    let e1;
    do { e1 = (await state()).entities.find((e) => e.publicId === "e1"); if (e1.reviewStatus === "Verified") break; await new Promise((r) => setTimeout(r, 100)); } while (Date.now() < until);
    if (e1.reviewStatus !== "Verified") throw new Error("Pressing V did not verify the item on the server.");
    await expectText("You are editing");
  });

  await step("clicking an item on the sheet selects it", async () => {
    // e2 is at x 180..210, y 120..140 on a 612x792 page. Ask the viewer where that is on screen.
    await s.waitFor("!!document.querySelector('.dw-page')?.style.transform", 10000, "the sheet to be drawn");   // the position is read from the page's transform, which is set once it has rendered
    const spot = await s.eval(`(() => { const vp = document.querySelector('.dw-viewport').getBoundingClientRect(); const page = document.querySelector('.dw-page'); const t = page.style.transform.match(/translate\\(([-\\d.]+)px, ([-\\d.]+)px\\) scale\\(([\\d.]+)\\)/); const bmp = page.width / 612; const k = Number(t[3]) * bmp; return { x: vp.x + Number(t[1]) + 195 * k, y: vp.y + Number(t[2]) + 130 * k }; })()`);
    await s.clickAt(spot.x, spot.y);
    await s.waitFor("document.querySelector('.dw-itempanel')?.innerText.includes('4x12x7')", 8000, "the panel for the item clicked on the sheet");
  });

  await step("ticking an item's box switches on Verify chosen, Reject chosen and Clear, and unticking switches them off", async () => {
    const buttons = `[...document.querySelectorAll('.dw-bulkbar button')].filter((b) => /^(Verify chosen|Reject chosen|Clear)/.test(b.textContent.trim())).map((b) => b.disabled)`;
    const before = await s.eval(buttons);
    if (before.length !== 3 || before.some((d) => !d)) throw new Error(`Expected the three buttons off with nothing chosen: ${JSON.stringify(before)}`);
    await s.eval("(() => { const c = document.querySelector('.dw-tree input[aria-label=\"Choose item\"]'); c.click(); })()");
    await s.waitFor(`(() => { const b = ${buttons}; return b.length === 3 && b.every((d) => !d); })()`, 5000, "the three buttons to switch on after ticking an item");
    await s.eval("(() => { const c = document.querySelector('.dw-tree input[aria-label=\"Choose item\"]:checked'); c.click(); })()");
    await s.waitFor(`(() => { const b = ${buttons}; return b.length === 3 && b.every((d) => d); })()`, 5000, "the three buttons to switch off again");
  });

  await step("an item the detector missed can be added on the sheet", async () => {
    await s.click("button[title^='Click on the page to add']");
    await s.waitFor("document.querySelector('.dw-toolhint')", 4000, "the add tool");
    const vp = await s.eval("(() => { const r = document.querySelector('.dw-viewport').getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y + r.height / 2 + 120 }; })()");
    await s.clickAt(vp.x, vp.y);
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the add dialog");
    await s.eval("(() => { const i = document.querySelector('.dw-dialog input'); i.focus(); i.value = 'Damper'; i.dispatchEvent(new Event('input', { bubbles: true })); })()");
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Add').click()");
    const until = Date.now() + 8000;
    let added;
    do { added = (await state()).entities.find((e) => e.type === "Damper"); if (added) break; await new Promise((r) => setTimeout(r, 100)); } while (Date.now() < until);
    if (!added) throw new Error("The item was not sent to the server.");
    if (added.reviewStatus !== "Manual" || !added.viewId) throw new Error(`The added item has the wrong shape: ${JSON.stringify(added)}`);
    const sheet = (await state()).sheets.find((x) => x.sheetId === "s1");
    if (!sheet.views.length) throw new Error("A whole-page view was not created for the sheet.");
  });

  await step("a duct run is traced on the sheet, measured at the view's scale, and found again by clicking its line", async () => {
    const wait = async (fn, what) => { const end = Date.now() + 8000; while (Date.now() < end) { if (await fn()) return; await new Promise((r) => setTimeout(r, 100)); } throw new Error(`Timed out waiting for ${what}`); };
    const choose = (sheetId) => s.eval(`(() => { const sel = document.querySelector('.dw-review-top select'); sel.value = ${JSON.stringify(sheetId)}; sel.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    // Where a page point is on screen, read from the page's transform (as the click-on-the-sheet step does).
    const spot = (px, py) => s.eval(`(() => { const vp = document.querySelector('.dw-viewport').getBoundingClientRect(); const page = document.querySelector('.dw-page'); const t = page.style.transform.match(/translate\\(([-\\d.]+)px, ([-\\d.]+)px\\) scale\\(([\\d.]+)\\)/); const k = Number(t[3]) * (page.width / 612); return { x: vp.x + Number(t[1]) + ${px} * k, y: vp.y + Number(t[2]) + ${py} * k }; })()`);
    const click = async (px, py) => { const p = await spot(px, py); await s.clickAt(p.x, p.y); };
    const trace = (...pts) => pts.reduce((chain, [x, y]) => chain.then(() => click(x, y)), Promise.resolve());

    // The sheet M1.2 has a view with a stated scale of 1/8 inch = 1 foot (ratio 96).
    await choose("s2");
    await s.waitFor("!!document.querySelector('.dw-page')?.style.transform", 10000, "the sheet to be drawn");
    await s.click("button[title^='Click along a duct']");
    await s.waitFor("document.querySelector('.dw-toolhint')?.innerText.includes('Click along the duct')", 4000, "the trace hint");
    // 300 + 200 = 500 points = 6.94 drawn inches x 96 = 666.7 real inches = 55.56 ft.
    await trace([200, 200], [500, 200], [500, 400]);
    await s.press("Enter");
    // Clicks land on whole screen pixels, so the length is close to, not exactly, 55.56 ft. The dialog and the saved length must agree with each other.
    await s.waitFor("/\\d+\\.\\d\\d ft along the line/.test(document.querySelector('.dw-dialog')?.innerText || '')", 5000, "the Add a duct run dialog with the measured length");
    const shown = Number(await s.eval("document.querySelector('.dw-dialog').innerText.match(/(\\d+\\.\\d\\d) ft along/)[1]"));
    if (Math.abs(shown - 55.56) > 1) throw new Error(`The dialog measured ${shown} ft, expected about 55.56.`);
    await s.eval("(() => { const i = document.querySelectorAll('.dw-dialog input.form-control')[1]; i.value = '7in'; i.dispatchEvent(new Event('input', { bubbles: true })); })()");
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Add run').click()");
    let run;
    await wait(async () => { run = (await state()).entities.find((e) => e.path); return Boolean(run); }, "the run to reach the server");
    if (run.unit !== "LF" || Math.abs(run.quantity - shown) > 0.011 || run.path.length !== 3 || run.type !== "Flex duct" || run.size !== "7in") throw new Error(`The run was saved wrongly: ${JSON.stringify(run)}`);
    await s.waitFor(`document.querySelector('[data-run-length]')?.innerText.includes('${run.quantity} ft')`, 5000, "the run's length in the panel");

    // The saved run must be visible on the sheet as a line: coloured pixels of the overlay all along the path, not only in the panel.
    const inked = async (px, py) => { const p = await spot(px, py); return s.eval(`(() => { const c = document.querySelector('.dw-overlay-canvas'); const r = c.getBoundingClientRect(); const k = c.width / r.width; const d = c.getContext('2d').getImageData(Math.round((${p.x} - r.x - 3) * k), Math.round((${p.y} - r.y - 3) * k), Math.round(7 * k), Math.round(7 * k)).data; let n = 0; for (let i = 3; i < d.length; i += 4) if (d[i] > 0) n++; return n; })()`); };
    for (const [px, py] of [[250, 200], [400, 200], [500, 300]]) if ((await inked(px, py)) < 3) throw new Error(`The run was saved but its line is not drawn on the sheet at page point (${px}, ${py}). ` + JSON.stringify(await s.eval(`(() => { const c = document.querySelector('.dw-overlay-canvas'); const r = c.getBoundingClientRect(); const d = c.getContext('2d').getImageData(0, 0, c.width, c.height).data; let n = 0; for (let i = 3; i < d.length; i += 4) if (d[i] > 0) n++; return { spot: null, rect: [r.x, r.y, r.width, r.height], canvas: [c.width, c.height], opaque: n, items: document.querySelectorAll('.dw-node-i').length }; })()`)) + ' ' + JSON.stringify(await spot(px, py)));

    // Clicking the line (not the empty space inside its box) selects it; clicking inside the box away from the line does not.
    await s.eval("document.querySelector('.dw-itempanel button.btn-link.ms-auto')?.click()");           // Close the panel, clearing the selection
    await s.waitFor("!document.querySelector('[data-run-length]')", 4000, "the panel to close");
    await click(300, 350);                                                                                // inside the box (200..500 x 200..400), far from the line
    await new Promise((r) => setTimeout(r, 400));
    if (await s.eval("!!document.querySelector('[data-run-length]')")) throw new Error("A click inside the run's box but away from its line selected the run.");
    await click(350, 200);                                                                                // on the first segment
    await s.waitFor("!!document.querySelector('[data-run-length]')", 4000, "the run to be selected by clicking its line");

    // A view with no scale cannot measure a run, and the message says what to do.
    await choose("s1");
    await s.waitFor("document.querySelector('.dw-itempanel')", 5000, "the other sheet");
    await s.click("button[title^='Click along a duct']");
    await trace([100, 300], [300, 300]);
    await s.press("Enter");
    await s.waitFor("document.body.innerText.includes('has no scale set')", 5000, "the no-scale message");
  });

  await step("runs go on layers named from their type and size, each with its own colour that can be changed, switched off and moved between", async () => {
    const wait = async (fn, what) => { const end = Date.now() + 8000; while (Date.now() < end) { if (await fn()) return; await new Promise((r) => setTimeout(r, 100)); } throw new Error(`Timed out waiting for ${what}`); };
    const choose = (sheetId) => s.eval(`(() => { const sel = document.querySelector('.dw-review-top select'); sel.value = ${JSON.stringify(sheetId)}; sel.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    const spot = (px, py) => s.eval(`(() => { const vp = document.querySelector('.dw-viewport').getBoundingClientRect(); const page = document.querySelector('.dw-page'); const t = page.style.transform.match(/translate\\(([-\\d.]+)px, ([-\\d.]+)px\\) scale\\(([\\d.]+)\\)/); const k = Number(t[3]) * (page.width / 612); return { x: vp.x + Number(t[1]) + ${px} * k, y: vp.y + Number(t[2]) + ${py} * k }; })()`);
    const click = async (px, py) => { const p = await spot(px, py); await s.clickAt(p.x, p.y); };
    const trace = (...pts) => pts.reduce((chain, [x, y]) => chain.then(() => click(x, y)), Promise.resolve());
    // The opaque colours of the overlay around a page point, as [r, g, b] triples: what is really drawn there.
    const colorsAt = async (px, py) => { const p = await spot(px, py); return s.eval(`(() => { const c = document.querySelector('.dw-overlay-canvas'); const r = c.getBoundingClientRect(); const k = c.width / r.width; const d = c.getContext('2d').getImageData(Math.round((${p.x} - r.x - 3) * k), Math.round((${p.y} - r.y - 3) * k), Math.round(7 * k), Math.round(7 * k)).data; const out = []; for (let i = 0; i < d.length; i += 4) if (d[i + 3] > 200) out.push([d[i], d[i + 1], d[i + 2]]); return out; })()`); };
    const hex = (h) => [1, 3, 5].map((i) => parseInt(h.slice(i, i + 2), 16));
    const drawnIn = async (px, py, color) => { const want = hex(color); return (await colorsAt(px, py)).some((c) => c.every((v, i) => Math.abs(v - want[i]) <= 16)); };
    const layersNow = async () => (await state()).runLayers;
    const openLayers = () => s.eval("(() => { const d = document.querySelector('[data-layers]'); if (d && !d.open) d.querySelector('summary').click(); })()");
    const setInput = (selector, value) => s.eval(`(() => { const i = document.querySelector(${JSON.stringify(selector)}); i.value = ${JSON.stringify(value)}; i.dispatchEvent(new Event('change', { bubbles: true })); })()`);

    await tab("review", "To review");
    await choose("s2");
    await s.waitFor("!!document.querySelector('.dw-page')?.style.transform", 10000, "the sheet to be drawn");
    await s.waitFor("!!document.querySelector('[data-layers] summary')", 8000, "the Layers control");

    // The run traced earlier went on the layer named after its type and size, and the Layers control lists it with its own colour.
    await openLayers();
    await s.waitFor("!!document.querySelector('[data-run-layer]')", 5000, "the run layer row");
    let layers = await layersNow();
    if (layers.length !== 1 || layers[0].name !== "Flex duct 7in") throw new Error("Expected one layer named after the first run: " + JSON.stringify(layers));
    const first = layers[0];
    await new Promise((r) => setTimeout(r, 400));
    if (!(await drawnIn(400, 200, first.color))) throw new Error(`The 7in run is not drawn in its layer's colour ${first.color}.`);

    // A second run, 4in, makes a second layer with a different colour.
    await s.click("button[title^='Click along a duct']");
    await s.waitFor("document.querySelector('.dw-toolhint')?.innerText.includes('Click along the duct')", 4000, "the trace hint");
    await trace([210, 200], [210, 390]);
    await s.press("Enter");
    await s.waitFor("/\\d+\\.\\d\\d ft along the line/.test(document.querySelector('.dw-dialog')?.innerText || '')", 5000, "the Add a duct run dialog for the 4in run");
    await s.eval("(() => { const i = document.querySelectorAll('.dw-dialog input.form-control')[1]; i.value = '4in'; i.dispatchEvent(new Event('input', { bubbles: true })); })()");
    const choice = await s.eval("(() => { const sel = document.querySelector('.dw-dialog select[data-layer-choice], .dw-dialog .dw-formgrid select:last-of-type'); return null; })()");
    void choice;
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Add run').click()");
    await wait(async () => (await layersNow()).length === 2, "the second layer to be made");
    layers = await layersNow();
    const second = layers.find((l) => l.name === "Flex duct 4in");
    if (!second || second.color === first.color) throw new Error("The 4in layer is missing or has the same colour: " + JSON.stringify(layers));
    await new Promise((r) => setTimeout(r, 400));
    if (!(await drawnIn(210, 300, second.color))) throw new Error(`The 4in run is not drawn in its layer's colour ${second.color}.`);
    if (!(await drawnIn(400, 200, first.color))) throw new Error("Adding the second run changed how the first is drawn.");

    // Changing a layer's colour redraws its runs at once, and is saved with the job.
    await openLayers();
    await setInput(`[data-run-layer-color="${first.runLayerId}"]`, "#7c3aed");
    await wait(async () => (await layersNow()).find((l) => l.runLayerId === first.runLayerId).color === "#7c3aed", "the colour to be saved");
    await new Promise((r) => setTimeout(r, 400));
    if (!(await drawnIn(400, 200, "#7c3aed"))) throw new Error("The 7in run was not redrawn in the new colour.");

    // Switching a layer off hides its runs on the sheet only: they stay in the tree, and the choice is remembered.
    await openLayers();
    await s.eval(`document.querySelector('[data-run-layer-show="${first.runLayerId}"]').click()`);
    await new Promise((r) => setTimeout(r, 400));
    if (await drawnIn(400, 200, "#7c3aed")) throw new Error("A switched-off layer's run is still drawn.");
    if (!(await drawnIn(210, 300, second.color))) throw new Error("Switching one layer off hid the other layer's run too.");
    if (!/Layers \(1 hidden\)/.test(await s.eval("document.querySelector('[data-layers] summary').textContent"))) throw new Error("The Layers button does not say a layer is hidden.");
    if (!String(await s.eval("localStorage.getItem('dw.hiddenRunLayers')")).includes(String(first.runLayerId))) throw new Error("The hidden layer was not remembered.");
    if ((await s.eval("[...document.querySelectorAll('.dw-tree .dw-node-g')].filter((n) => /Flex duct/.test(n.textContent)).length")) < 2) throw new Error("A hidden layer's runs left the tree.");
    await openLayers();
    await s.eval(`document.querySelector('[data-run-layer-show="${first.runLayerId}"]').click()`);
    await new Promise((r) => setTimeout(r, 400));
    if (!(await drawnIn(400, 200, "#7c3aed"))) throw new Error("Switching the layer back on did not bring its runs back.");

    // A run can be moved to another layer from Correct, and its card says which layer it is on.
    await s.eval("(() => { const d = document.querySelector('[data-layers]'); if (d?.open) d.querySelector('summary').click(); })()");   // the list covers part of the sheet
    await click(350, 200);
    await s.waitFor("document.querySelector('[data-layer-line]')?.innerText.includes('Flex duct 7in')", 5000, "the card of the 7in run with its layer");
    await s.eval("[...document.querySelectorAll('.dw-itempanel button')].find((b) => b.textContent.startsWith('Correct')).click()");
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the Correct dialog");
    await s.eval(`(() => { const sel = [...document.querySelectorAll('.dw-dialog select')].find((x) => [...x.options].some((o) => o.textContent === 'Flex duct 4in')); sel.value = String(${second.runLayerId}); sel.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Save').click()");
    await s.waitFor("document.querySelector('[data-layer-line]')?.innerText.includes('Flex duct 4in')", 5000, "the card to show the new layer");
    await new Promise((r) => setTimeout(r, 400));
    if (!(await drawnIn(400, 200, second.color))) throw new Error("The moved run is not drawn in its new layer's colour.");
  });

  await step("a layer is added by hand from the Layers button, and any item (not only a run) is put on it with Correct", async () => {
    const wait = async (fn, what) => { const end = Date.now() + 8000; while (Date.now() < end) { if (await fn()) return; await new Promise((r) => setTimeout(r, 100)); } throw new Error(`Timed out waiting for ${what}`); };
    const layersNow = async () => (await state()).runLayers;
    await s.eval("(() => { const d = document.querySelector('[data-layers]'); if (d && !d.open) d.querySelector('summary').click(); })()");
    await s.waitFor("!!document.querySelector('[data-add-layer]')", 5000, "the Add layer link");
    await s.eval("document.querySelector('[data-add-layer]').click()");
    await s.waitFor("document.querySelector('.dw-dialog')?.innerText.includes('Add a layer')", 5000, "the Add a layer dialog");
    if (await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Add layer').click(), document.querySelector('.dw-dialog')?.innerText.includes('Give the layer a name')") !== true) throw new Error("A layer with no name was not refused.");
    await s.eval("(() => { const i = document.querySelector('.dw-dialog input.form-control'); i.value = 'Kitchen exhaust'; i.dispatchEvent(new Event('input', { bubbles: true })); })()");
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Add layer').click()");
    await wait(async () => (await layersNow()).some((l) => l.name === "Kitchen exhaust"), "the new layer to be saved");
    const mine = (await layersNow()).find((l) => l.name === "Kitchen exhaust");

    // A boot (not a run) is put on it from Correct, and the card, the count of items and the saved item all agree.
    await s.eval("(() => { const d = document.querySelector('[data-layers]'); if (d?.open) d.querySelector('summary').click(); })()");
    await s.eval("(() => { const sel = document.querySelector('.dw-review-top select'); sel.value = 's1'; sel.dispatchEvent(new Event('change', { bubbles: true })); })()");
    await s.waitFor("!!document.querySelector('.dw-page')?.style.transform", 10000, "the first sheet to be drawn");
    for (let i = 0; i < 4 && !(await s.eval("!!document.querySelector('[data-id=\"e1\"]')")); i++) await s.eval("(() => { const t = document.querySelector('.dw-twisty[aria-expanded=\"false\"]'); if (t) t.click(); })()");
    await s.click("[data-id=\"e1\"]");
    await s.waitFor("document.querySelector('.dw-itempanel')?.innerText.includes('Boot 4x10x7')", 8000, "the boot's card");
    await s.eval("[...document.querySelectorAll('.dw-itempanel button')].find((b) => b.textContent.startsWith('Correct')).click()");
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the Correct dialog");
    await s.eval(`(() => { const sel = [...document.querySelectorAll('.dw-dialog select')].find((x) => [...x.options].some((o) => o.textContent === 'Kitchen exhaust')); sel.value = String(${mine.runLayerId}); sel.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Save').click()");
    await s.waitFor("document.querySelector('[data-layer-line]')?.innerText.includes('Kitchen exhaust')", 5000, "the boot's card to show its layer");
    await wait(async () => (await state()).entities.find((e) => e.publicId === "e1").runLayerId === mine.runLayerId, "the boot to be saved on the layer");
    await s.eval("(() => { const d = document.querySelector('[data-layers]'); if (d && !d.open) d.querySelector('summary').click(); })()");
    const listed = await s.eval("document.querySelector('[data-run-layers]')?.innerText || ''");
    if (!listed.includes("1 item")) throw new Error("The layer does not say it has one item: " + listed);
  });

  await step("an item can be put on all building types from Correct, and the tree gives it its own group", async () => {
    const wait = async (fn, what) => { const end = Date.now() + 8000; while (Date.now() < end) { if (await fn()) return; await new Promise((r) => setTimeout(r, 100)); } throw new Error(`Timed out waiting for ${what}`); };
    await s.waitFor("document.querySelector('.dw-itempanel')?.innerText.includes('Boot 4x10x7')", 8000, "the boot's card");
    await s.eval("[...document.querySelectorAll('.dw-itempanel button')].find((b) => b.textContent.startsWith('Correct')).click()");
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the Correct dialog");
    const options = await s.eval("(() => { const sel = [...document.querySelectorAll('.dw-dialog select')].find((x) => [...x.options].some((o) => o.textContent === 'All building types')); return sel ? [...sel.options].map((o) => o.textContent) : null; })()");
    if (!options || options[1] !== "All building types") throw new Error("The building type choice has no 'All building types' option: " + JSON.stringify(options));
    await s.eval("(() => { const sel = [...document.querySelectorAll('.dw-dialog select')].find((x) => [...x.options].some((o) => o.textContent === 'All building types')); sel.value = 'all'; sel.dispatchEvent(new Event('change', { bubbles: true })); })()");
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Save').click()");
    await wait(async () => (await state()).entities.find((e) => e.publicId === "e1").appliesToAllBuildingTypes === true, "the boot to be saved for all building types");
    await s.waitFor("document.querySelector('.dw-itempanel')?.innerText.includes('all building types')", 5000, "the card to say all building types");
    await s.waitFor("[...document.querySelectorAll('.dw-tree')].some((t) => t.innerText.includes('All building types'))", 5000, "the tree group");
  });

  await step("registers are attached to every boot from one button, drawn on the boots, listed in the tree and cards, and a boot with none says so", async () => {
    const wait = async (fn, what) => { const end = Date.now() + 8000; while (Date.now() < end) { if (await fn()) return; await new Promise((r) => setTimeout(r, 100)); } throw new Error(`Timed out waiting for ${what}`); };
    const spot = (px, py) => s.eval(`(() => { const vp = document.querySelector('.dw-viewport').getBoundingClientRect(); const page = document.querySelector('.dw-page'); const t = page.style.transform.match(/translate\\(([-\\d.]+)px, ([-\\d.]+)px\\) scale\\(([\\d.]+)\\)/); const k = Number(t[3]) * (page.width / 612); return { x: vp.x + Number(t[1]) + ${px} * k, y: vp.y + Number(t[2]) + ${py} * k }; })()`);
    const colorsAt = async (px, py) => { const p = await spot(px, py); return s.eval(`(() => { const c = document.querySelector('.dw-overlay-canvas'); const r = c.getBoundingClientRect(); const k = c.width / r.width; const d = c.getContext('2d').getImageData(Math.round((${p.x} - r.x - 3) * k), Math.round((${p.y} - r.y - 3) * k), Math.round(7 * k), Math.round(7 * k)).data; const out = []; for (let i = 0; i < d.length; i += 4) if (d[i + 3] > 200) out.push([d[i], d[i + 1], d[i + 2]]); return out; })()`); };
    const blueAt = async (px, py) => (await colorsAt(px, py)).some((c) => Math.abs(c[0] - 0x25) <= 20 && Math.abs(c[1] - 0x63) <= 20 && Math.abs(c[2] - 0xeb) <= 20);

    await s.eval("(() => { const sel = document.querySelector('.dw-review-top select'); sel.value = 's1'; sel.dispatchEvent(new Event('change', { bubbles: true })); })()");
    await s.waitFor("!!document.querySelector('.dw-page')?.style.transform", 10000, "the first sheet to be drawn");
    await s.waitFor("!!document.querySelector('[data-add-registers]')", 5000, "the Add registers button");
    if (!/no register/.test(await s.eval("document.querySelector('[data-register-nudge]').textContent"))) throw new Error("The button does not say how many boots have no register.");
    if (await blueAt(210, 140)) throw new Error("A boot with no register already shows the register mark.");

    await s.eval("document.querySelector('[data-add-registers]').click()");
    await s.waitFor("document.querySelector('.dw-dialog')?.innerText.includes('Add registers to boots')", 5000, "the Add registers dialog");
    await s.eval("(() => { const i = document.querySelector('.dw-dialog input.form-control'); i.value = 'White louvered'; i.dispatchEvent(new Event('input', { bubbles: true })); })()");
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => /^Add \\d+ register/.test(b.textContent)).click()");
    await wait(async () => (await state()).entities.filter((e) => e.parentId).length >= 3, "the registers to be made");
    await s.waitFor("!document.querySelector('[data-add-registers]')", 5000, "the button to go once every boot has a register");

    // The mark is drawn on a boot, and the boot's row and card say it has a register.
    await new Promise((r) => setTimeout(r, 400));
    if (!(await blueAt(210, 140))) throw new Error("The register mark is not drawn on the boot.");
    for (let i = 0; i < 4 && !(await s.eval("!!document.querySelector('[data-id=\"e2\"]')")); i++) await s.eval("(() => { const t = document.querySelector('.dw-twisty[aria-expanded=\"false\"]'); if (t) t.click(); })()");
    await s.waitFor("document.querySelector('[data-id=\"e2\"]')?.innerText.includes('register')", 5000, "the boot's row to say it has a register");
    await s.click("[data-id=\"e2\"]");
    await s.waitFor("(document.querySelector('[data-register-line]')?.innerText || '').includes('Register:') && document.querySelector('[data-register-line]').innerText.includes('4x12') && document.querySelector('[data-register-line]').innerText.includes('White louvered')", 5000, "the boot's card to name its register");

    // Open the register from the card: it says which boot it is on, and Go to boot returns.
    await s.eval("document.querySelector('[data-register-line] button').click()");
    await s.waitFor("(document.querySelector('[data-register-line]')?.innerText || '').includes('On boot: Boot 4x12x7')", 5000, "the register's card to name its boot");
    await s.eval("[...document.querySelectorAll('[data-register-line] button')].find((b) => b.textContent === 'Go to boot').click()");
    await s.waitFor("(document.querySelector('.dw-itempanel h2')?.innerText || '').includes('Boot 4x12x7')", 5000, "the boot to be selected again");

    // Rejecting the register switches its mark off (dashed grey).
    await s.eval("document.querySelector('[data-register-line] button').click()");
    await s.waitFor("(document.querySelector('[data-register-line]')?.innerText || '').includes('On boot')", 5000, "the register's card");
    await s.eval("[...document.querySelectorAll('.dw-itempanel button')].find((b) => b.textContent.startsWith('Reject')).click()");
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the Reject dialog");
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Reject').click()");
    await wait(async () => (await state()).entities.some((e) => e.parentId && e.reviewStatus === "Rejected"), "the register to be rejected");
    await new Promise((r) => setTimeout(r, 400));
    if (await blueAt(210, 140)) throw new Error("A rejected register is still drawn as a counted one.");
  });

  await step("a product is added on Setup, and another is added on the fly while correcting an item, which then uses it", async () => {
    const wait = async (fn, what) => { const end = Date.now() + 8000; while (Date.now() < end) { if (await fn()) return; await new Promise((r) => setTimeout(r, 100)); } throw new Error(`Timed out waiting for ${what}`); };
    const fillDialog = (values) => s.eval(`(() => { const d = [...document.querySelectorAll('.dw-dialog')].pop(); const inputs = d.querySelectorAll('input.form-control'); const set = (i, v) => { inputs[i].value = v; inputs[i].dispatchEvent(new Event('input', { bubbles: true })); }; ${values}; })()`);
    const saveDialog = (label) => s.eval(`[...[...document.querySelectorAll('.dw-dialog')].pop().querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === ${JSON.stringify(label)}).click()`);

    // Setup tab: add a product the ordinary way.
    await tab("setup", "Products", "No products yet");
    await s.eval("[...document.querySelectorAll('[data-products] button')].find((b) => b.textContent === 'Add product').click()");
    await s.waitFor("document.querySelector('.dw-dialog')?.innerText.includes('Add a product')", 4000, "the Add a product dialog");
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Save').click()");
    await s.waitFor("document.querySelector('.dw-dialog-error')?.innerText.includes('needs a name')", 4000, "the name to be asked for");
    await fillDialog("set(0, '7in flex duct, 25 ft bag'); set(1, 'FD7-25'); set(3, '25')");
    await s.eval("(() => { const sel = [...document.querySelectorAll('.dw-dialog')].pop().querySelector('select'); sel.value = 'LF'; sel.dispatchEvent(new Event('change', { bubbles: true })); })()");
    await saveDialog("Save");
    await wait(async () => (await state()).products.length === 1, "the product to reach the server");
    await s.waitFor("document.querySelector('[data-products]')?.innerText.includes('25 LF per pack')", 5000, "the product in the list");

    // Review: correct an item (counted each) and add a product from the select. The new product's unit is the item's unit, and it is chosen at once.
    await tab("review", "To review");
    for (let i = 0; i < 4 && !(await s.eval("!!document.querySelector('[data-id=\"e2\"]')")); i++) await s.eval("(() => { const t = document.querySelector('.dw-twisty[aria-expanded=\"false\"]'); if (t) t.click(); })()");
    await s.waitFor("!!document.querySelector('[data-id=\"e2\"]')", 8000, "item e2 in the tree");
    await s.click("[data-id='e2']");
    await s.waitFor("document.querySelector('.dw-itempanel')?.innerText.includes('Correct')", 5000, "the item panel");
    await s.eval("[...document.querySelectorAll('.dw-itempanel button')].find((b) => b.textContent.startsWith('Correct')).click()");
    await s.waitFor("document.querySelector('.dw-dialog')?.innerText.includes('Correct this item')", 4000, "the Correct dialog");
    // The LF bag is not offered for an item counted each; adding a new one from the list is.
    const offered = await s.eval("[...document.querySelectorAll('.dw-dialog select')].flatMap((sel) => [...sel.options].map((o) => o.textContent)).some((t) => t.includes('7in flex duct'))");
    if (offered) throw new Error("A product sold by the foot was offered for an item counted each.");
    await s.eval("(() => { const sel = [...document.querySelectorAll('.dw-dialog select')].find((x) => [...x.options].some((o) => o.textContent === 'Add new product…')); sel.value = '__new__'; sel.dispatchEvent(new Event('change', { bubbles: true })); })()");
    await s.waitFor("[...document.querySelectorAll('.dw-dialog')].length === 2 && document.querySelectorAll('.dw-dialog')[1].innerText.includes('Add a product')", 4000, "the Add a product dialog on top");
    await fillDialog("set(0, 'Boot 4x12x7, each'); set(3, '1')");
    await saveDialog("Save");
    await wait(async () => (await state()).products.length === 2, "the second product to reach the server");
    await s.waitFor("[...document.querySelectorAll('.dw-dialog')].length === 1", 4000, "the Add a product dialog to close");
    await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Save').click()");
    await wait(async () => (await state()).entities.find((e) => e.publicId === "e2").jobProductId === 2, "the item to be mapped to the new product");
    await s.waitFor("document.querySelector('[data-product-line]')?.innerText.includes('Boot 4x12x7, each')", 5000, "the product on the item panel");
  });

  await step("the totals show a run's packs from its product, flag the leftover and a short run, let the flag be accepted, and bring it back when the numbers change", async () => {
    const wait = async (fn, what) => { const end = Date.now() + 8000; while (Date.now() < end) { if (await fn()) return; await new Promise((r) => setTimeout(r, 100)); } throw new Error(`Timed out waiting for ${what}`); };
    const line = "[data-total-line*='flex duct']";
    const set = (selector, value) => s.eval(`(() => { const i = document.querySelector(${JSON.stringify(selector)}); i.value = ${JSON.stringify(value)}; i.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    const runState = async () => (await state()).entities.find((e) => e.path);

    await tab("count", "Job totals", "Flex duct", "The counts never change");
    // No product yet: the length stands alone, with no packs and no list of runs.
    await s.waitFor(`!!document.querySelector("${line}")`, 5000, "the Flex duct line");
    if (await s.eval(`!!document.querySelector("[data-runs]")`)) throw new Error("Runs were listed for a line with no product.");

    // Choose the 25 ft bag for the whole line: every item on it is mapped, and packs appear.
    await s.eval(`(() => { const sel = document.querySelector("${line} select"); sel.value = '1'; sel.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await wait(async () => (await runState()).jobProductId === 1, "the line's items to be mapped to the product");
    await s.waitFor("!!document.querySelector('[data-runs]')", 5000, "the runs list");
    await s.waitFor("document.querySelector('[data-unseen-flags]')?.innerText.includes('1 run with a pack flag nobody has looked at')", 5000, "the unlooked-at flag message");
    await s.eval("document.querySelector('[data-runs] summary').click()");
    await s.waitFor("document.querySelector('[data-run]')?.innerText.includes('Overage:')", 5000, "the run row with its flag and overage");
    if ((await s.eval("document.querySelector('[data-run]').dataset.flag")) !== "leftover") throw new Error("A run bought in bags with most of the last one left over was not flagged orange.");
    // The pack length is shown beside the pack count, for the line and for the run, as a whole number of bags times the bag size.
    const lineLen = await s.eval("document.querySelector('[data-runs]').closest('tr').previousElementSibling.querySelector('[data-pack-length]')?.innerText.trim()");
    const runLen = await s.eval("document.querySelector('[data-run-pack-length]')?.innerText.trim()");
    if (!/^\d+(\.\d+)? LF$/.test(lineLen || "") || lineLen !== runLen) throw new Error(`The line's total pack length (${lineLen}) and the run's (${runLen}) should show the same length of pack in LF.`);

    // Accepting turns it grey, stops it being counted as unseen, and keeps it open.
    await s.eval("document.querySelector('[data-flag-action=\"accept\"]').click()");
    await wait(async () => (await runState()).packFlagAck?.startsWith("leftover:"), "the acknowledgement to be saved");
    await s.waitFor("document.querySelector('[data-run]')?.dataset.flag === 'ack' && !document.querySelector('[data-unseen-flags]')", 5000, "the flag to turn grey");
    if (!(await s.eval("document.querySelector('[data-runs]').open"))) throw new Error("The run list closed itself after accepting a flag.");

    // The person rounds down to one bag: the run is short (red), and the old acknowledgement no longer matches, so it is back to needing a look.
    await set("[data-run] input[aria-label^='Packs']", "1");
    await wait(async () => (await runState()).packsOverride === 1, "the pack count to be saved");
    await s.waitFor("document.querySelector('[data-run]')?.dataset.flag === 'short' && !!document.querySelector('[data-unseen-flags]')", 5000, "the flag to come back red");
    await s.waitFor("document.querySelector('[data-run]').innerText.includes('Short')", 3000, "the short message");
    await s.eval("document.querySelector('[data-flag-action=\"accept\"]').click()");
    await s.waitFor("document.querySelector('[data-run]')?.dataset.flag === 'ack'", 5000, "the short flag to be accepted");

    // A waste allowance on the line changes the estimate beside the count, never the count, and bad input is refused.
    await set(`${line} input[aria-label^='Waste allowance']`, "10");
    await wait(async () => Object.values((await state()).settings.lines).includes(10), "the line's allowance to be saved");
    await s.waitFor(`document.querySelector("${line}").innerText.includes('LF') && /\\d+\\.\\d+ LF/.test(document.querySelector("${line}").children[5].innerText)`, 5000, "the total with allowance");
    await set(`${line} input[aria-label^='Waste allowance']`, "abc");
    await s.waitFor("document.body.innerText.includes('Enter a percentage')", 4000, "the refusal of a bad allowance");
    await set("input[aria-label='Default waste allowance']", "5");
    await wait(async () => (await state()).settings.defaultWastePercent === 5, "the default to be saved");
    await set(`${line} input[aria-label^='Waste allowance']`, "");                                                 // back to the default
    await wait(async () => Object.keys((await state()).settings.lines).length === 0, "the line to use the default again");
  });

  await step("a sheet is edited from Review, says where it went when left out, and can be brought back", async () => {
    await tab("review", "To review");
    await s.waitFor("!!document.querySelector('.dw-review-top select')", 8000, "the sheet list");
    const first = (await state()).sheets[0];
    const id = first.sheetId, title0 = first.title || "";
    const sheetNow = async () => (await state()).sheets.find((x) => x.sheetId === id);
    const wait = async (fn, what) => { const end = Date.now() + 8000; while (Date.now() < end) { if (await fn()) return; await new Promise((r) => setTimeout(r, 100)); } throw new Error(`Timed out waiting for ${what}`); };
    const choose = (sheetId) => s.eval(`(() => { const sel = document.querySelector('.dw-review-top select'); sel.value = ${JSON.stringify(sheetId)}; sel.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    // Opens Edit sheet, sets the title and (optionally) flips the include box, then saves.
    const edit = async ({ title, flipInclude }) => {
      await s.click("[data-edit-sheet]");
      await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the Edit sheet dialog");
      await s.eval(`(() => { const t = document.querySelectorAll('.dw-dialog input.form-control')[1]; t.value = ${JSON.stringify(title)}; t.dispatchEvent(new Event('input', { bubbles: true }));
        if (${flipInclude}) document.querySelector('.dw-dialog input[type=checkbox]').click(); })()`);
      await s.eval("[...document.querySelectorAll('.dw-dialog-foot button')].find((b) => b.textContent === 'Save').click()");
    };

    // Leave the sheet that is on screen out of the takeoff, and rename it on the way.
    await choose(id);
    await edit({ title: "Renamed plan", flipInclude: true });
    await wait(async () => { const x = await sheetNow(); return x.title === "Renamed plan" && x.inScope === false; }, "the edit to reach the server");
    if ((await sheetNow()).outOfScopeReason !== "Left out by a person") throw new Error("The server did not give a reason.");
    await s.waitFor("[...document.querySelectorAll('button')].some((b) => b.textContent.startsWith('Left-out pages (1)'))", 6000, "the Left-out pages button");

    // The Drawings tab says why, in words.
    await tab("drawings", "out of scope: 1 left out by a person", "Include in takeoff");
    await s.waitFor("document.querySelector('[data-scope-reason]')?.innerText.includes('Left out by a person')", 5000, "the reason beside the sheet");

    // Back on Review the sheet can be shown again, and brought back into the takeoff (and its title put back).
    await tab("review", "Left-out pages (1)");
    await s.click("[data-show-left-out]");
    await s.waitFor("[...document.querySelectorAll('.dw-review-top option')].some((o) => o.textContent.startsWith('(left out)'))", 5000, "the left-out sheet in the list");
    await choose(id);
    await s.waitFor("document.querySelector('[data-left-out]')?.innerText.includes('Left out of the takeoff')", 5000, "the left-out note in the sheet panel");
    await edit({ title: title0, flipInclude: true });
    await wait(async () => { const x = await sheetNow(); return x.inScope === true && x.title === title0; }, "the sheet to be included again");
    if ((await sheetNow()).outOfScopeReason) throw new Error("A sheet that is included again still has a reason for being left out.");
  });

  await step("an area is marked on the sheet as a named subtotal, is listed in the toolbar, and appears on the count sheet", async () => {
    await tab("review", "To review");
    await s.waitFor("!!document.querySelector('.dw-viewport')", 8000, "the sheet");
    await s.click("button[title^='Drag a rectangle to subtotal']");
    await s.waitFor("document.querySelector('.dw-toolhint')", 4000, "the area tool");
    const vp = await s.eval("(() => { const r = document.querySelector('.dw-viewport').getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y + r.height / 2 }; })()");
    await s.dragAt(vp.x - 60, vp.y - 40, vp.x + 60, vp.y + 40);
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the Mark an area dialog");
    // Subtotal is the first choice, its name box is showing and the reason box is not.
    const shown = await s.eval("(() => { const n = document.querySelector('[data-area-name]'); return [!n.closest('[hidden]'), document.querySelector('.dw-dialog select').value]; })()");
    if (!shown[0] || shown[1] !== "Subtotal") throw new Error("The dialog does not start on Subtotal with its name box showing: " + JSON.stringify(shown));
    // Saving without a name is refused.
    await s.eval("[...document.querySelectorAll('.dw-dialog button')].find((b) => b.textContent.trim() === 'Save').click()");
    await s.waitFor("document.querySelector('.dw-dialog')?.innerText.includes('Give the area a name')", 3000, "the missing-name message");
    await s.eval("(() => { const i = document.querySelector('[data-area-name]'); i.focus(); i.value = 'Kitchen'; i.dispatchEvent(new Event('input', { bubbles: true })); })()");
    await s.eval("[...document.querySelectorAll('.dw-dialog button')].find((b) => b.textContent.trim() === 'Save').click()");
    await s.waitFor("!!document.querySelector('[data-areas] summary')", 8000, "the Areas control");
    await s.eval("document.querySelector('[data-areas] summary').click()");
    await s.waitFor("document.querySelector('[data-areas]').innerText.includes('Subtotal: Kitchen')", 4000, "the area in the list");
    await tab("count", "Subtotal area: Kitchen", "These items are also in the job totals above", "Subtotal area \"Kitchen\" on sheet");
    const indented = await s.eval("(() => { const band = document.querySelector('[data-area-band]'); const row = band.nextElementSibling; return row.querySelector('.dw-indent') !== null && row.innerText.includes('Boot') && row.innerText.includes('12 EA'); })()");
    if (!indented) throw new Error("The lines under the area's name are not indented normal lines (Boot, 12 EA).");
  });

  await step("an area can be removed from the toolbar, and then it is gone from the sheet and the count sheet", async () => {
    await tab("review", "To review");
    await s.waitFor("!!document.querySelector('[data-areas] summary')", 8000, "the Areas control");
    const before = await s.eval("document.querySelector('[data-areas] summary').textContent");
    await s.eval("(() => { const d = document.querySelector('[data-areas]'); if (!d.open) d.querySelector('summary').click(); })()");
    await s.waitFor("!!document.querySelector('[data-remove-area]')", 4000, "the Remove button");
    await s.eval("document.querySelector('[data-remove-area]').click()");
    await s.waitFor("!document.querySelector('[data-areas]')", 8000, "the Areas control to go once its only area is removed");
    if (!/Areas \(1\)/.test(before)) throw new Error("Expected one area before removing: " + before);
    await tab("count", "Job totals");
    if (await s.eval("!!document.querySelector('[data-area-band]')")) throw new Error("The area is still on the count sheet after it was removed.");
  });

  await step("a file is uploaded in pieces, each checked, and arrives whole", async () => {
    const result = await s.eval(`(async () => {
      const { Upload } = await import('/js/ductwork/uploader.js'); const { createApi } = await import('/js/ductwork/api.js');
      const api = createApi({ base: '/ductwork/api', antiforgery: () => 'test-token' }); api.setFencing(9);
      const bytes = new Uint8Array(10000).map((_, i) => i % 251);
      const stored = await new Upload({ api, jobId: 1, file: new File([bytes], 'big.pdf') }).run();
      return { id: stored.fileId, bytes: stored.bytes };
    })()`);
    if (result.bytes !== 10000) throw new Error(`The server stored ${result.bytes} bytes, not 10000.`);
    const u = (await state()).uploads.at(-1);
    if (u.received !== 10000) throw new Error("The upload did not arrive whole.");
  });

  const clickButton = (label, scope = "document") => s.eval(`(() => { const b = [...${scope}.querySelectorAll('button,a.btn')].find((x) => x.textContent.trim().startsWith(${JSON.stringify(label)}) && !x.disabled); if (!b) throw new Error('No enabled button starting with ${label}'); b.click(); })()`);
  const fill = (selector, value) => s.eval(`(() => { const i = document.querySelector(${JSON.stringify(selector)}); i.value = ${JSON.stringify(value)}; i.dispatchEvent(new Event('input', { bubbles: true })); i.dispatchEvent(new Event('change', { bubbles: true })); })()`);
  const until = async (fn, what, ms = 8000) => { const end = Date.now() + ms; while (Date.now() < end) { if (await fn()) return; await new Promise((r) => setTimeout(r, 100)); } throw new Error(`Timed out waiting for ${what}`); };

  await step("admin lists workers, drains one, and shows the key once", async () => {
    await s.navigate(`${base}/Ductwork/Admin`);
    await expectText("Workers", "farm-1", "FARM-01", "Online", "1 running, up to 2");
    await clickButton("Drain");
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the drain confirmation");
    await clickButton("Drain", "document.querySelector('.dw-dialog')");
    await expectText("Draining", "Resume");
    await clickButton("Create worker key");
    await s.waitFor("document.querySelector('.dw-dialog input')", 5000, "the key dialog");
    await fill(".dw-dialog input", "farm-2");
    await clickButton("Create", "document.querySelector('.dw-dialog')");
    await expectText("shown only once");
    const shown = await s.eval("document.querySelector('.dw-dialog textarea').value");
    if (!shown.includes("aitb_SMOKE") || !shown.includes("farm-2")) throw new Error(`The settings do not carry the key and name: ${shown}`);
    await clickButton("I have copied it", "document.querySelector('.dw-dialog')");
  });

  await step("admin page lists the Job Managers", async () => {
    await s.navigate(`${base}/Ductwork/Admin`);
    await expectText("Job Managers", "mgr@example.com", "does not let them see");
  });

  await step("archives page: archive and remove, wait for it, then restore", async () => {
    await s.navigate(`${base}/Ductwork/Archives`);
    await expectText("Archives", "Old Bid", "Closed", "Archive…");
    await clickButton("Archive…");
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the archive dialog");
    await expectText("Keep a copy", "Archive and remove from the database");
    await s.eval("document.querySelector('.dw-dialog input[value=Purge]').click()");
    // The name must be typed before it will go ahead.
    await clickButton("Archive", "document.querySelector('.dw-dialog')");
    await expectText("Type the job’s name exactly");
    await fill(".dw-dialog input[type=text], .dw-dialog input:not([type])", "Old Bid");
    await clickButton("Archive", "document.querySelector('.dw-dialog')");
    await until(async () => (await state()).calls.some((c) => c === "POST /jobs/7/archive"), "the archive request");
    await expectText("Archiving and removing from the database");
    await expectText("Archived and removed from the database", "Restore");
    await clickButton("Restore");
    await s.waitFor("document.querySelector('.dw-dialog')", 5000, "the restore confirmation");
    await clickButton("Restore", "document.querySelector('.dw-dialog')");
    await expectText("Restoring");
    await expectText("Archived (copy kept, data still in the database)", "Archive…");
  });

  await step("detection tab warns when no worker is connected", async () => {
    await s.navigate(`${base}/Ductwork/Jobs/1`);
    await s.waitFor("document.querySelector('.dw-tabs') && document.querySelector('.dw-tabpane')", 20000, "the workbench");
    await tab("tasks", "No worker is connected", "taking no new work");
  });

  await step("a multiplier is confirmed from the setup tab", async () => {
    await tab("setup", "Type 5");
    await s.eval("(() => { const row = [...document.querySelectorAll('tr')].find((r) => r.innerText.includes('Type 5')); [...row.querySelectorAll('button')].find((b) => b.textContent === 'Set count').click(); })()");
    await s.waitFor("document.querySelector('.dw-dialog input[type=number]')", 5000, "the multiplier dialog");
    await fill(".dw-dialog input[type=number]", "12");
    await clickButton("Confirm", "document.querySelector('.dw-dialog')");
    await until(async () => (await state()).types[1].confirmed === true, "the multiplier to be confirmed on the server");
    if ((await state()).types[1].multiplier !== 12) throw new Error("The wrong multiplier was sent.");
  });

  await step("a question is answered by applying a rule after previewing it", async () => {
    await tab("findings", "Questions (1 open)");
    await clickButton("Apply a rule…");
    await s.waitFor("document.querySelector('.dw-dialog') && document.querySelector('.dw-dialog').innerText.includes('size 4x12 -> 4x12x7')", 8000, "the preview");
    await clickButton("Apply and answer", "document.querySelector('.dw-dialog')");
    await until(async () => (await state()).findings[0].state === "Resolved", "the question to be resolved on the server");
    await s.waitFor("document.body.innerText.includes('Questions (0 open)')", 8000, "the question to be closed");
  });

  await step("hosted vision is approved only after the notice is read, with a reason", async () => {
    await tab("vision", "Approve sending pages");
    await clickButton("Review what would be sent");
    await s.waitFor("document.querySelector('.dw-disclosure')", 8000, "the disclosure");
    await expectText("You are about to approve", "Drawing content leaves this server.", "vision-1", "Microsoft Foundry");
    await clickButton("Approve sending these pages");              // without ticking the box
    await s.waitFor("document.querySelector('.dw-toast-error')", 4000, "the refusal to approve without agreeing");
    await s.eval("(() => { const i = document.querySelector('.dw-disclosure input[type=text], .dw-disclosure input.form-control'); i.value = 'No live text on this sheet'; i.dispatchEvent(new Event('input', { bubbles: true })); document.querySelector('#dw-vision-agree').click(); })()");
    await clickButton("Approve sending these pages");
    await until(async () => (await state()).calls.some((c) => c.startsWith("POST /jobs/1/vision-approvals")), "the approval to be sent");
  });

  await step("a tag is added on the overview", async () => {
    await tab("overview", "Tags");
    await fill("input[aria-label='New tag']", "Priority");
    await s.eval("document.querySelector(\"input[aria-label='New tag']\").focus()");
    await s.press("Enter");
    await until(async () => (await state()).tags.includes("Priority"), "the tag to reach the server");
    await s.waitFor("document.body.innerText.includes('Priority')", 6000, "the tag");
  });

  await step("a job with more items than the screen holds says so in red and switches off Verify all", async () => {
    // The page is told to hold 3 items, in pages of 2, and the job has more.
    await s.navigate(`${base}/Ductwork/Jobs/1?maxItems=3&pageSize=2`);
    await s.waitFor("document.querySelector('.dw-tabs') && document.querySelector('.dw-tabpane')", 20000, "the workbench");
    await tab("review", "Showing 3 of", "are not shown", "is switched off while the list is incomplete");
    const alert = await s.eval("(() => { const a = document.querySelector('.dw-truncation .alert-danger'); return a ? a.textContent : null; })()");
    if (!alert) throw new Error("There is no red notice above the review screen.");
    const disabled = await s.eval("[...document.querySelectorAll('button')].filter((b) => b.textContent.startsWith('Verify all')).every((b) => b.disabled)");
    if (!disabled) throw new Error("Verify all is still switched on while the list is incomplete.");
    // And with room for everything there is no notice at all.
    await s.navigate(`${base}/Ductwork/Jobs/1`);
    await s.waitFor("document.querySelector('.dw-tabs') && document.querySelector('.dw-tabpane')", 20000, "the workbench");
    await tab("review", "Views");
    if (await s.eval("!!document.querySelector('.dw-truncation .alert')")) throw new Error("A complete list was announced as incomplete.");
  });

  await step("the status page shows readiness, what is running now and how past jobs went", async () => {
    await s.navigate(`${base}/Ductwork/Status`);
    await s.waitFor("document.body.innerText.includes('Past jobs') && !document.body.innerText.includes('Loading')", 20000, "the status page");
    await expectText(
      "Ductwork status", "Is it ready?", "1 problem and 1 thing to check. It is not ready.", "No worker has ever connected", "To fix: Create a worker key", "Drawings folder is in the default place",
      "Right now", "Tasks running", "Jobs in process", "detect-residential-labels", "ed@example.com", "page 3 of 10", "Showing 1 of 2 tasks.", "Showing 1 of 2 jobs.", "People on jobs now",
      "Past jobs", "Time against baseline", "30.0 h", "over 4 completed jobs with a baseline", "Jobs by state", "Added by hand", "2026-10", "Kinds of work", "83%", "Owners");
    const first = await s.eval("document.querySelector('.dw-check')?.textContent || ''");
    if (!first.includes("No worker has ever connected")) throw new Error("The problem is not at the top of the checks. The first check reads: " + first);
  });

  await step("no request broke the API's rules (tab id, antiforgery token, fencing token on every edit)", async () => {
    const st = await state();
    if (st.violations.length) throw new Error(`The page made requests the real API would refuse:\n${st.violations.join("\n")}`);
  });
} finally {
  await browser.close();
  await server.close();
}

console.log(JSON.stringify({ ok: failures.length === 0, steps, failures }));
process.exit(failures.length ? 1 : 0);
