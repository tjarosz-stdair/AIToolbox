// Adding and choosing the job's products from any screen: one dialog, and a select that ends in "Add new product…".
// Today a product is typed in. When items can be looked up from the ERP the lookup replaces the typing here and nothing that uses a product changes.

import { h, field, select, dialog } from "./util.js";
import { NEW_PRODUCT, isSoldEach, productForm, productOptions } from "./products-model.js";

/** Adds a product, or edits one. Resolves the saved product, or null if cancelled or refused. `unit` fixes the pack unit for a new product (an item is bought in the unit it is counted in). */
export async function productDialog(ctx, existing, { unit = null } = {}) {
  const f = {
    name: h("input", { class: "form-control", value: existing?.name || "", maxlength: 200, placeholder: "For example 7 in flex duct, 25 ft bag" }),
    itemCode: h("input", { class: "form-control", value: existing?.itemCode || "", maxlength: 100, placeholder: "ERP item id or part number (optional)" }),
    description: h("input", { class: "form-control", value: existing?.description || "", maxlength: 400 }),
    packQuantity: h("input", { class: "form-control", type: "number", min: "0", step: "any", value: existing && !isSoldEach(existing) ? existing.packQuantity : "" }),
    packUnit: select(["EA", "LF", "SF"], existing?.packUnit || unit || "EA", { disabled: Boolean(existing?.itemCount) || (!existing && Boolean(unit)) })
  };
  let parsed = null;
  const result = await dialog({
    title: existing ? "Edit product" : "Add a product",
    body: h("div", { class: "dw-formgrid" }, field("Name", f.name), field("Item code", f.itemCode), field("Description", f.description),
      field("Pack holds", f.packQuantity, "How much one pack contains: 25 for a 25 ft bag. Leave blank for an item bought one at a time (EA)."), field("Measured in", f.packUnit, existing?.itemCount ? "Items use this product, so its unit cannot change." : "EA each, LF linear feet, SF square feet.")),
    actions: [{ label: "Cancel" }, {
      label: "Save", kind: "primary",
      validate: () => { const r = productForm({ name: f.name.value, itemCode: f.itemCode.value, description: f.description.value, packQuantity: f.packQuantity.value, packUnit: f.packUnit.value }); parsed = r.body; return r.error || null; }
    }]
  });
  if (result !== "Save" || !parsed) return null;
  const saved = existing
    ? await ctx.edit(() => ctx.api.patch(`/jobs/${ctx.jobId}/products/${existing.productId}`, { ...parsed, expectedRevision: existing.revision }), { ok: "Saved." })
    : await ctx.edit(() => ctx.api.post(`/jobs/${ctx.jobId}/products`, parsed), { ok: "Product added." });
  if (saved) ctx.invalidate("products");
  return saved || null;
}

/**
 * A select of the products an item can be bought as. Choosing "Add new product…" opens the dialog, and on success the new product is chosen.
 * `products` is the list as it is now; `onAdded` is told about a new product so the caller can keep its copy up to date.
 */
export function productSelect(ctx, products, unit, selectedId, { onAdded } = {}) {
  const sel = select(productOptions(products, unit, selectedId), selectedId == null ? "" : String(selectedId));
  let previous = sel.value;
  sel.addEventListener("change", async () => {
    if (sel.value !== NEW_PRODUCT) { previous = sel.value; return; }
    const created = await productDialog(ctx, null, { unit });
    if (!created) { sel.value = previous; return; }
    products.push(created);
    onAdded?.(created);
    sel.replaceChildren(...productOptions(products, unit, created.productId).map(([value, text]) => h("option", { value, selected: value === String(created.productId) }, text)));
    sel.value = String(created.productId);
    previous = sel.value;
  });
  return sel;
}

/** The chosen product id from such a select, or null. */
export function chosenProductId(sel) {
  return sel.value === "" || sel.value === NEW_PRODUCT ? null : Number(sel.value);
}
