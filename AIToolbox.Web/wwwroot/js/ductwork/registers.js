// Registers on boots: a register grille is an item attached to its boot (its `parentId` is the boot's id). It is not drawn as a box of its own: it shows as a small
// register mark on the boot. Pure functions, so Node can test them.

/** Whether an item is a boot that registers can go on (not itself a register). */
export function isBoot(e) {
  return !!e && !e.parentId && String(e.type || "").toLowerCase() === "boot";
}

/** The registers of each boot: a Map from the boot's id to its registers (any state, so a rejected one still counts as "this boot has one, on purpose"). */
export function registersByBoot(entities) {
  const map = new Map();
  for (const e of entities || []) {
    if (!e.parentId) continue;
    if (!map.has(e.parentId)) map.set(e.parentId, []);
    map.get(e.parentId).push(e);
  }
  return map;
}

/** The live boots that have no register at all: what "Add registers to boots" would touch. A rejected boot is left alone, like the server does. */
export function bootsWithoutRegister(entities) {
  const kids = registersByBoot(entities);
  return (entities || []).filter((e) => isBoot(e) && e.reviewStatus !== "Rejected" && !kids.has(e.publicId));
}

/** Whether a register is counted (not rejected, and its decision is Included). */
export function isCounted(register) {
  return register.reviewStatus !== "Rejected" && register.disposition === "Included";
}

/** The marks to draw on a boot: one per register, counted or switched off. */
export function marksFor(boot, byBoot) {
  return (byBoot.get(boot.publicId) || []).map((r) => ({ off: !isCounted(r) }));
}

/** A few words for a boot's row and label: whether it has a register. */
export function noteFor(boot, byBoot) {
  const kids = byBoot.get(boot.publicId) || [];
  if (!kids.length) return "no register";
  return kids.some(isCounted) ? "register" : "register off";
}

/** The label a register's card gives its boot: "Boot 12x10x7". */
export function bootLabel(boot) {
  return boot ? [boot.type, boot.size].filter(Boolean).join(" ") : "its boot";
}
