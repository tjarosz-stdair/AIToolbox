// Loading a long list in pages without ever pretending it is complete when it is not.
//
// A page of items comes with the total and, unless it is the last, where the next one starts. This follows the pages until there are no more, or
// until `maxItems` have been loaded (the most a person's browser is asked to hold). If it stops early, or what it holds does not add up to the
// server's total, the result says so, because the screen has to tell the person: a list that quietly stops partway looks exactly like a short job.

/**
 * @param getPage async (after) => { items, total, nextAfter }  where `after` is null for the first page
 * @param opts { maxItems }
 * @returns { items, total, loaded, truncated, reason }  `reason` is "limit" (stopped at the browser ceiling) or "mismatch" (what arrived is not what the server counted)
 */
export async function loadAllPages(getPage, { maxItems }) {
  const items = [];
  let after = null;
  let total = 0;
  for (;;) {
    const page = await getPage(after);
    if (!page || !Array.isArray(page.items)) throw new Error("The server's list of items was not in the expected form.");
    items.push(...page.items);
    total = page.total ?? items.length;

    if (page.nextAfter == null) break;
    // A cursor that does not move forward would ask for the same page for ever.
    if (after != null && page.nextAfter <= after) throw new Error("The server's list of items did not move on to the next page.");
    after = page.nextAfter;

    if (items.length >= maxItems) {
      items.length = Math.min(items.length, maxItems);
      return { items, total, loaded: items.length, truncated: true, reason: "limit" };
    }
  }

  return items.length === total
    ? { items, total, loaded: items.length, truncated: false, reason: null }
    : { items, total, loaded: items.length, truncated: true, reason: "mismatch" };
}

const n = (value) => Number(value).toLocaleString("en-US");

/** What to tell the person when the list is not complete, or null when it is. Written to be impossible to read as "this job is small". */
export function truncationNotice(load) {
  if (!load?.truncated) return null;
  if (load.reason === "mismatch") {
    return {
      title: "This list may be incomplete.",
      body: `The server counted ${n(load.total)} items but this screen received ${n(load.loaded)}. Reload the page. Until it matches, do not rely on what is listed here. The Count sheet is worked out on the server and includes every item.`
    };
  }

  return {
    title: `Showing ${n(load.loaded)} of ${n(load.total)} items. ${n(load.total - load.loaded)} are not shown.`,
    body: "This job has more items than this screen holds. The items not shown cannot be reviewed here and are not in any number on this tab. " +
      "The Count sheet and the reports are worked out on the server and include every item. “Verify all” is switched off while the list is incomplete; items you choose yourself can still be verified or rejected."
  };
}
