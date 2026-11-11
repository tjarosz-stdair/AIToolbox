// Run layers: named colour groups for traced duct runs (for example "Flex duct 4in" in orange and "Flex duct 7in" in teal). A layer only changes how
// runs are drawn, never what is counted. The layers, their names and colours belong to the job and come from the server; which layers a person has switched
// off is a viewing choice, remembered in this browser per job. Pure functions plus a tiny guarded storage wrapper, so Node can test them.

const KEY = "dw.hiddenRunLayers";

/** The layer an item is on, or null (an item that is not a run, or a run with no layer). */
export function layerOf(layers, entity) {
  if (!entity || entity.runLayerId == null) return null;
  return (layers || []).find((l) => l.runLayerId === entity.runLayerId) || null;
}

/** The colours new layers take in turn (the server uses the same list). */
export const PALETTE = ["#2563eb", "#ea580c", "#0d9488", "#a16207", "#4f46e5", "#be123c", "#0369a1", "#4d7c0f"];

/** The colour a new layer starts with: the next one in the palette after the layers already there. */
export function nextColor(layers) {
  return PALETTE[(layers || []).length % PALETTE.length];
}

/** The colour to draw a run in: its layer's colour, or null to use the usual review-status colour. */
export function colorOf(layers, entity) {
  const color = layerOf(layers, entity)?.color;
  return isHexColor(color) ? color : null;
}

export function isHexColor(text) {
  return typeof text === "string" && /^#[0-9a-fA-F]{6}$/.test(text);
}

/** Whether to draw an item: a run on a layer that has been switched off is not drawn (it stays in the tree and in the count). */
export function isShown(entity, hiddenIds) {
  return !(entity?.runLayerId != null && hiddenIds?.has(entity.runLayerId));
}

/** The name a run's layer gets when nobody picks one: its type and size, spaces tidied. The server makes the same name. */
export function autoLayerName(type, size) {
  return [type, size].map((x) => String(x ?? "").trim().replace(/\s+/g, " ")).filter(Boolean).join(" ");
}

/** The choices for a layer dropdown. `automatic` is the first, empty choice (the Add run dialog) or null when there is none (then "No layer" is offered). */
export function layerOptions(layers, automatic = null) {
  return [[ "", automatic ?? "No layer" ], ...(layers || []).map((l) => [l.runLayerId, l.name])];
}

/** How many layers are switched off, for the button's label. */
export function hiddenCount(layers, hiddenIds) {
  return (layers || []).filter((l) => hiddenIds?.has(l.runLayerId)).length;
}

/** The layers a person switched off on this job, remembered in this browser. Storage can be missing or blocked, so every read and write is guarded. */
export function loadHiddenRunLayers(jobId, storage = safeStorage()) {
  try {
    const all = JSON.parse(storage?.getItem(KEY) || "{}");
    const list = all?.[String(jobId)];
    return new Set(Array.isArray(list) ? list.filter((x) => Number.isInteger(x)) : []);
  } catch {
    return new Set();
  }
}

export function saveHiddenRunLayers(jobId, ids, storage = safeStorage()) {
  try {
    let all = {};
    try { all = JSON.parse(storage?.getItem(KEY) || "{}") || {}; } catch { all = {}; }
    all[String(jobId)] = [...ids];
    storage?.setItem(KEY, JSON.stringify(all));
  } catch { /* the choice just is not remembered */ }
}

function safeStorage() {
  try { return globalThis.localStorage || null; } catch { return null; }
}
