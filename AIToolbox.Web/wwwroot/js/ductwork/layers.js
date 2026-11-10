// PDF layers (optional content). Some drawings carry layers added by another tool: marks and lines that are not the engineer's drawing.
// A person can hide them while reviewing, and the choice is remembered by layer name in this browser. Pure functions plus a tiny storage wrapper.

const KEY = "dw.hiddenLayers";

/** What a PDF's layers look like to a person: id, name and whether each is showing now. Layers with no name are listed by position. */
export function describeLayers(groups) {
  if (!groups) return [];
  return Object.entries(groups).map(([id, g], i) => ({ id, name: (g?.name || "").trim() || `Layer ${i + 1}`, visible: g?.visible !== false }));
}

/** The remembered names of layers to hide. Storage can be missing or blocked, so every read and write is guarded. */
export function loadHidden(storage = safeStorage()) {
  try {
    const raw = storage?.getItem(KEY);
    const list = raw ? JSON.parse(raw) : [];
    return new Set(Array.isArray(list) ? list.filter((x) => typeof x === "string") : []);
  } catch {
    return new Set();
  }
}

export function saveHidden(names, storage = safeStorage()) {
  try { storage?.setItem(KEY, JSON.stringify([...names])); } catch { /* the choice just is not remembered */ }
}

/** Switches off the layers a person asked to hide. A layer the file itself hides is left as the file has it. Returns the layer list as it now stands. `config` is pdf.js's optional-content config. */
export function applyHidden(config, hiddenNames) {
  const layers = describeLayers(config?.getGroups?.());
  for (const l of layers) if (l.visible && hiddenNames.has(l.name)) config.setVisibility(l.id, false);

  return describeLayers(config?.getGroups?.());
}

/** Turns one layer on or off by id, and updates the remembered names. */
export function setLayer(config, hiddenNames, layer, visible) {
  config.setVisibility(layer.id, visible);
  if (visible) hiddenNames.delete(layer.name); else hiddenNames.add(layer.name);
  return describeLayers(config.getGroups());
}

function safeStorage() {
  try { return globalThis.localStorage || null; } catch { return null; }
}
