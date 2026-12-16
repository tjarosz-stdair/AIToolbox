// docs-panel.ts -- side panel host for Document Q&A (/embed/docs-chat). Unlike sidepanel.ts (PIC Search, P21 tabs only),
// this panel works on any tab: it is opened from the popup's "Document Q&A" entry and is not tied to the page underneath.
//
// The chat page is framed from the AI Toolbox site and has no cookies of its own (third-party iframe), so it authenticates
// with the extension's Entra access token, handed over by postMessage:
//   frame -> panel  { type: "aitb-docs-ready" }           the chat page is listening; send a token
//   panel -> frame  { type: "aitb-docs-token", token }    the token (and the extension version, recorded in traces)
//   frame -> panel  { type: "aitb-docs-token-expired" }   the API answered 401; send a fresh one
// Messages are exchanged only with the AI Toolbox origin, and only with this panel's own iframe.

import { getSettings } from "./settings";

const chatFrame = document.querySelector<HTMLIFrameElement>("#chatFrame");
const idleHint = document.querySelector<HTMLElement>("#idleHint");

let frameOrigin: string | null = null;

void start();

async function start(): Promise<void> {
  const settings = await getSettings();
  const apiBase = settings.apiBaseUrl.replace(/\/+$/, "");
  try {
    frameOrigin = new URL(apiBase).origin;
  } catch {
    showHint("The AI Toolbox address in the extension options isn't valid.");
    return;
  }

  window.addEventListener("message", onFrameMessage);
  if (chatFrame) {
    chatFrame.src = `${apiBase}/embed/docs-chat?parentOrigin=${encodeURIComponent(`chrome-extension://${chrome.runtime.id}`)}`;
    chatFrame.hidden = false;
  }
  if (idleHint) {
    idleHint.hidden = true;
  }
}

function onFrameMessage(event: MessageEvent): void {
  if (!chatFrame || event.source !== chatFrame.contentWindow || event.origin !== frameOrigin) {
    return;
  }

  const type = (event.data as { type?: unknown } | undefined)?.type;
  if (type === "aitb-docs-ready") {
    void sendToken(false);
  } else if (type === "aitb-docs-token-expired") {
    void sendToken(true);
  }
}

async function sendToken(fresh: boolean): Promise<void> {
  try {
    const response = await chrome.runtime.sendMessage({ type: fresh ? "refreshToken" : "getToken" }) as { token?: string; error?: string } | undefined;
    if (!response?.token) {
      showHint(response?.error
        ? `Sign in failed: ${response.error}`
        : "Sign in from the AI Toolbox toolbar button, then reopen Document Q&A.");
      return;
    }

    chatFrame?.contentWindow?.postMessage(
      { type: "aitb-docs-token", token: response.token, clientVersion: `ext ${chrome.runtime.getManifest().version}` },
      frameOrigin!);
  } catch (error) {
    console.error("[AI Toolbox] Failed to get a token for Document Q&A", error);
    showHint("Couldn't reach the extension's sign-in. Close and reopen this panel.");
  }
}

function showHint(message: string): void {
  if (idleHint) {
    idleHint.textContent = message;
    idleHint.hidden = false;
  }
}
