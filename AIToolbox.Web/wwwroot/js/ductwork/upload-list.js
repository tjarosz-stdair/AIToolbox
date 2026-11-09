// What the Drawings tab says about uploads that are still open on the server, apart from the page so it can be tested.
//
// An upload belongs to the browser session that started it. When that page is closed, reloaded or crashes, the upload is left open on the server and counts
// against the job's limit. These uploads must be visible and cancellable, and the person who started one must be able to carry it on.

import { duration } from "./status-model.js";

/**
 * How one open upload should read. `u` is the server's view of it.
 * @param u an upload from GET /jobs/{id}/uploads
 * @param me the signed-in person's email
 * @param running upload ids this page is sending right now (they are shown by the page's own progress rows)
 */
export function describeUpload(u, me, running = new Set()) {
  const mine = (u.startedBy || "").toLowerCase() === (me || "").toLowerCase();
  const percent = u.totalBytes ? Math.min(100, Math.floor((u.receivedBytes / u.totalBytes) * 100)) : 0;
  const idle = duration(u.idleSeconds);
  let state;
  let note;
  if (running.has(u.uploadId)) {
    state = "running";
    note = "being sent from this page";
  } else if (u.isStalled) {
    state = "stalled";
    note = `nothing has arrived for ${idle}${percent > 0 ? `, ${percent}% was sent` : ", no data was sent"}`;
  } else {
    state = "active";
    note = u.idleSeconds < 60 ? "moving now" : `last piece ${idle} ago`;
  }

  return { state, percent, mine, note, who: mine ? "you" : u.startedBy, canResume: mine && state !== "running", stalled: state === "stalled" };
}

/** The uploads the page does not already show as its own running rows. */
export function visibleUploads(list, running = new Set()) {
  return (list || []).filter((u) => !running.has(u.uploadId));
}

/** Why a file cannot carry on an upload, or null when it can. Size is the real test; a different name is only worth a question. */
export function resumeProblem(u, file) {
  if (file.size !== u.totalBytes) {
    return `That file is ${file.size.toLocaleString("en-US")} bytes, and this upload was for ${u.totalBytes.toLocaleString("en-US")} bytes. Choose the same file you were uploading.`;
  }

  return null;
}

export const namesDiffer = (u, file) => u.fileName.toLowerCase() !== file.name.toLowerCase();
