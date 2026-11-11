// The job's product list as the screens use it. Pure functions: no DOM and no network, so Node can test them.

export const NEW_PRODUCT = "__new__";

/** A product sold by the each: one EA per unit bought, so there is no pack to describe. */
export function isSoldEach(product) {
  return product?.packUnit === "EA" && Number(product.packQuantity) === 1;
}

/** "25 LF per pack", or "sold each" for a product with no pack size. */
export function packLabel(product) {
  if (isSoldEach(product)) return "sold each";
  const q = Number(product.packQuantity);
  return `${Number.isInteger(q) ? q : q.toFixed(2).replace(/0+$/, "").replace(/\.$/, "")} ${product.packUnit} per pack`;
}

/**
 * The products an item counted in `unit` can be bought as: active ones sold in that unit, by name. The product the item already has is
 * always included (even if it has since been switched off) so the item never shows a blank where it has a product.
 */
export function productsFor(products, unit, selectedId = null) {
  return (products || [])
    .filter((p) => (p.isActive && (!unit || p.packUnit === unit)) || (selectedId != null && p.productId === selectedId))
    .sort((a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: "base" }));
}

/** [value, text] pairs for a select: no product, then the products that fit, then the way to add one. */
export function productOptions(products, unit, selectedId = null, { allowNew = true } = {}) {
  const list = productsFor(products, unit, selectedId).map((p) => [String(p.productId), `${p.name} (${packLabel(p)})${p.isActive ? "" : " (off)"}`]);
  return [["", "No product chosen"], ...list, ...(allowNew ? [[NEW_PRODUCT, "Add new product…"]] : [])];
}

/** The body of a product save, checked the way the server checks it, so a person is told before anything is sent. Returns { body } or { error }. */
export function productForm(form) {
  const name = (form.name || "").trim();
  if (!name) return { error: "A product needs a name." };
  if (!["EA", "LF", "SF"].includes(form.packUnit)) return { error: "Choose what the pack is measured in." };
  // Left blank, an each product has no pack size: it is bought and totalled one at a time (stored as 1 EA).
  const blank = String(form.packQuantity ?? "").trim() === "";
  const quantity = blank && form.packUnit === "EA" ? 1 : Number(form.packQuantity);
  if (!(quantity > 0)) return { error: "A pack must hold more than zero." };
  return { body: { name, itemCode: (form.itemCode || "").trim() || null, description: (form.description || "").trim() || null, packQuantity: quantity, packUnit: form.packUnit } };
}
