import { getSettings } from "./settings";
import type { ActiveToolJob, JobsSnapshot } from "./types";

const zohoImportTargetKey = "zohoImportTargetTabId";
const zohoImportModeKey = "zohoImportModeRequested";
const authCacheKey = "authCache";
const jobsSnapshotKey = "jobsSnapshot";
const jobsAlarmName = "aitoolboxJobsPoll";
const emptyJobsSnapshot: JobsSnapshot = { count: 0, jobs: [] };

type AuthTokenResult = {
  token: string;
  accountName?: string;
  accountUsername?: string;
};

type AuthTokenCache = AuthTokenResult & {
  expiresAt?: number;
  refreshToken?: string;
};

// ---- PIC Search surface bridge (side panel <-> pic-search-content.ts) ----
//
// Keyed by "tabId:frameId" because PIC Search, when opened from Order Entry, registers from a
// SUB-frame of the P21Web tab (#vbrIFrame), not the tab's main frame -- tabId alone would collide
// if a future surface ever registered from that tab's main frame too.
//
// Backed entirely by chrome.storage.session, NEVER an in-memory-only Map: MV3 service workers are
// killed after ~30s of inactivity and respawn with a fresh module scope, so an in-memory Map would
// silently forget every registered surface the first time nothing happened in PIC Search for half
// a minute -- exactly the "chat falls back to idle even though PIC Search is still open" bug this
// was built to fix.
//
// PIC Search's adapter now sends aitoolbox:context every 20s as a heartbeat (same message shape
// used for real context changes -- no new protocol surface, see the directive this shipped with),
// not just on DOM mutations. lastSeenAtMs tracks the most recent of either. STALE_AFTER_MS is 3x
// the heartbeat interval -- generous margin for one missed beat (a slow tab, a delayed SW wake) --
// past which a surface is treated as gone even if PIC Search's own beforeunload cleanup message
// never arrived (a hard tab discard can skip it). This is what lets findPicsearchSurfaceForTab
// tell "still genuinely open" apart from "was open a while ago," instead of trusting a push-once
// registration forever.
const HEARTBEAT_INTERVAL_MS = 20000;
const STALE_AFTER_MS = HEARTBEAT_INTERVAL_MS * 3;

interface PicsearchSurfaceState {
  surface: string;
  contextKey: string | null;
  pageContext: unknown;
  registeredAtMs: number;
  lastSeenAtMs: number;
}

type PicsearchSurfaceStore = Record<string, PicsearchSurfaceState>;

const picsearchSurfacesKey = "picsearchSurfaces";

function surfaceKey(tabId: number, frameId: number): string {
  return `${tabId}:${frameId}`;
}

async function getStoredSurfaces(): Promise<PicsearchSurfaceStore> {
  const stored = await chrome.storage.session.get(picsearchSurfacesKey);
  return (stored[picsearchSurfacesKey] as PicsearchSurfaceStore | undefined) || {};
}

async function setStoredSurfaces(surfaces: PicsearchSurfaceStore): Promise<void> {
  await chrome.storage.session.set({ [picsearchSurfacesKey]: surfaces });
}

function broadcastPicsearchEvent(payload: Record<string, unknown>): void {
  chrome.runtime.sendMessage(payload).catch(() => {
    // Expected whenever no side panel is currently listening -- not an error.
  });
}

async function getAccessToken(): Promise<AuthTokenResult> {
  const settings = await getSettings();
  if (!settings.clientId || !settings.scope) {
    throw new Error("Configure the extension options before signing in.");
  }

  const cached = await getCachedAccessToken();
  if (cached) {
    return cached;
  }

  const refreshed = await refreshAccessToken();
  if (refreshed) {
    return refreshed;
  }

  const redirectUri = chrome.identity.getRedirectURL();
  const verifier = base64UrlEncode(crypto.getRandomValues(new Uint8Array(32)));
  const challenge = await sha256Base64Url(verifier);
  const scopes = uniqueScopes([settings.scope, "openid", "profile", "email", "offline_access"]).join(" ");
  const authorizeUrl = new URL(`${settings.authority.replace(/\/$/, "")}/oauth2/v2.0/authorize`);
  authorizeUrl.searchParams.set("client_id", settings.clientId);
  authorizeUrl.searchParams.set("response_type", "code");
  authorizeUrl.searchParams.set("redirect_uri", redirectUri);
  authorizeUrl.searchParams.set("response_mode", "query");
  authorizeUrl.searchParams.set("scope", scopes);
  authorizeUrl.searchParams.set("prompt", "select_account");
  authorizeUrl.searchParams.set("code_challenge", challenge);
  authorizeUrl.searchParams.set("code_challenge_method", "S256");

  const redirectUrl = await chrome.identity.launchWebAuthFlow({ url: authorizeUrl.toString(), interactive: true });
  if (!redirectUrl) {
    throw new Error("Microsoft sign-in did not return a redirect URL.");
  }

  const redirect = new URL(redirectUrl);
  const code = redirect.searchParams.get("code");
  const error = redirect.searchParams.get("error_description")
    || redirect.searchParams.get("error");
  if (!code) {
    throw new Error(error || "Microsoft sign-in did not return an authorization code.");
  }

  const tokenResponse = await fetch(`${settings.authority.replace(/\/$/, "")}/oauth2/v2.0/token`, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({
      client_id: settings.clientId,
      code,
      code_verifier: verifier,
      grant_type: "authorization_code",
      redirect_uri: redirectUri,
      scope: scopes
    })
  });
  const tokenJson = await tokenResponse.json();
  if (!tokenResponse.ok) {
    throw new Error(tokenJson.error_description || tokenJson.error || "Microsoft token request failed.");
  }

  const identity = parseJwtPayload(tokenJson.id_token);
  const result = {
    token: tokenJson.access_token as string,
    accountName: asString(identity?.name),
    accountUsername: asString(identity?.preferred_username || identity?.email || identity?.upn)
  };
  await saveAuthCache(tokenJson, result);
  void refreshJobs(false);
  return result;
}

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (message?.type === "getToken") {
    getAccessToken()
      .then(result => sendResponse(result))
      .catch(error => sendResponse({ error: error instanceof Error ? error.message : String(error) }));
    return true;
  }

  if (message?.type === "refreshToken") {
    // The server rejected the cached token (Document Q&A answered 401): skip the cache, refresh, and only then fall back to sign-in.
    refreshAccessToken()
      .then(refreshed => refreshed ?? getAccessToken())
      .then(result => sendResponse(result))
      .catch(error => sendResponse({ error: error instanceof Error ? error.message : String(error) }));
    return true;
  }

  if (message?.type === "getAuthState") {
    getCurrentAuthState()
      .then(result => sendResponse({ signedIn: Boolean(result), accountName: result?.accountName, accountUsername: result?.accountUsername }))
      .catch(error => sendResponse({ error: error instanceof Error ? error.message : String(error) }));
    return true;
  }

  if (message?.type === "signOut") {
    signOut()
      .then(() => sendResponse({ ok: true }))
      .catch(error => sendResponse({ error: error instanceof Error ? error.message : String(error) }));
    return true;
  }

  if (message?.type === "openProductImport") {
    openProductImport(sender.tab?.id)
      .then(() => sendResponse({ ok: true }))
      .catch(error => sendResponse({ error: error instanceof Error ? error.message : String(error) }));
    return true;
  }

  if (message?.type === "getZohoImportTarget") {
    getZohoImportTarget()
      .then(target => sendResponse({ target }))
      .catch(error => sendResponse({ error: error instanceof Error ? error.message : String(error) }));
    return true;
  }

  if (message?.type === "getJobsSnapshot") {
    getStoredJobsSnapshot()
      .then(snapshot => sendResponse(snapshot))
      .catch(error => sendResponse({ ...emptyJobsSnapshot, error: error instanceof Error ? error.message : String(error) }));
    return true;
  }

  if (message?.type === "refreshJobs") {
    refreshJobs(Boolean(message?.notify))
      .then(snapshot => sendResponse(snapshot))
      .catch(error => sendResponse({ ...emptyJobsSnapshot, error: error instanceof Error ? error.message : String(error) }));
    return true;
  }

  if (message?.type === "openP21Panel" && sender.tab?.id) {
    toggleP21Panel(sender.tab.id);
    return false;
  }

  if (message?.type === "picsearchSurfaceEvent" && sender.tab?.id !== undefined && sender.frameId !== undefined) {
    void handlePicsearchSurfaceEvent(sender.tab.id, sender.frameId, message.event);
    return false;
  }

  if (message?.type === "getPicsearchSurface" && typeof message.tabId === "number") {
    findPicsearchSurfaceForTab(message.tabId).then(sendResponse);
    return true;
  }

  if (message?.type === "mintSessionToken" && typeof message.tabId === "number" && typeof message.frameId === "number") {
    chrome.tabs.sendMessage(message.tabId, { type: "mintSessionToken" }, { frameId: message.frameId })
      .then(sendResponse)
      .catch(error => sendResponse({ error: error instanceof Error ? error.message : String(error) }));
    return true;
  }

  if (message?.type === "sendPicsearchIntent" && typeof message.tabId === "number" && typeof message.frameId === "number") {
    chrome.tabs.sendMessage(message.tabId, { type: "picsearchIntent", payload: message.payload }, { frameId: message.frameId })
      .catch(error => console.error("[AI Toolbox] Failed to relay intent to PIC Search", error));
    return false;
  }

  if (message?.type === "openMicPermissionTab") {
    chrome.tabs.create({ url: chrome.runtime.getURL("mic-permission.html") })
      .then(() => sendResponse({ ok: true }))
      .catch(error => sendResponse({ error: error instanceof Error ? error.message : String(error) }));
    return true;
  }

  return false;
});

async function handlePicsearchSurfaceEvent(tabId: number, frameId: number, event: Record<string, unknown> | undefined): Promise<void> {
  if (!event || typeof event.type !== "string") {
    return;
  }

  const key = surfaceKey(tabId, frameId);

  if (event.type === "aitoolbox:surface-register" || event.type === "aitoolbox:context") {
    const surfaces = await getStoredSurfaces();
    const existing = surfaces[key];
    const now = Date.now();
    const state: PicsearchSurfaceState = {
      surface: typeof event.surface === "string" ? event.surface : (existing?.surface ?? "picsearch"),
      contextKey: typeof event.contextKey === "string" ? event.contextKey : (existing?.contextKey ?? null),
      pageContext: event.pageContext ?? existing?.pageContext ?? null,
      registeredAtMs: existing?.registeredAtMs ?? now,
      lastSeenAtMs: now
    };
    surfaces[key] = state;
    await setStoredSurfaces(surfaces);
    broadcastPicsearchEvent({ type: "picsearchContextUpdate", tabId, frameId, ...state });
    return;
  }

  if (event.type === "aitoolbox:ack") {
    broadcastPicsearchEvent({ type: "picsearchAck", tabId, frameId, acks: event.acks });
    return;
  }

  if (event.type === "aitoolbox:surface-unregister") {
    const surfaces = await getStoredSurfaces();
    if (key in surfaces) {
      delete surfaces[key];
      await setStoredSurfaces(surfaces);
    }
    broadcastPicsearchEvent({ type: "picsearchSurfaceGone", tabId, frameId });
  }
}

async function findPicsearchSurfaceForTab(tabId: number): Promise<(PicsearchSurfaceState & { tabId: number; frameId: number }) | null> {
  const surfaces = await getStoredSurfaces();
  let pruned = false;

  for (const [key, state] of Object.entries(surfaces)) {
    const [keyTabId, keyFrameId] = key.split(":").map(Number);
    if (keyTabId !== tabId) {
      continue;
    }

    if (Date.now() - state.lastSeenAtMs > STALE_AFTER_MS) {
      // No heartbeat in 3 intervals -- PIC Search's frame disappeared without its
      // beforeunload/surface-unregister message ever arriving (a hard tab discard can skip it).
      // Treat it as gone rather than trusting a push-once registration forever.
      delete surfaces[key];
      pruned = true;
      continue;
    }

    if (pruned) {
      await setStoredSurfaces(surfaces);
    }
    return { ...state, tabId, frameId: keyFrameId };
  }

  if (pruned) {
    await setStoredSurfaces(surfaces);
  }
  return null;
}

async function clearPicsearchSurfacesForTab(tabId: number): Promise<void> {
  const surfaces = await getStoredSurfaces();
  let changed = false;
  for (const key of Object.keys(surfaces)) {
    if (key.startsWith(`${tabId}:`)) {
      delete surfaces[key];
      changed = true;
    }
  }
  if (changed) {
    await setStoredSurfaces(surfaces);
  }
}

chrome.tabs.onRemoved.addListener(tabId => {
  void clearPicsearchSurfacesForTab(tabId);
  void removeDocsPanelTab(tabId);
});

chrome.tabs.onUpdated.addListener((tabId, changeInfo) => {
  if (changeInfo.url === undefined && changeInfo.status === undefined) {
    return;
  }

  void chrome.tabs.get(tabId).then(tab => updateP21PanelOptions(tabId, tab.url));
});

chrome.sidePanel.onOpened.addListener(info => {
  console.log("[AI Toolbox] sidePanel.onOpened", info);
  if (info.tabId !== undefined) {
    openPanelTabIds.add(info.tabId);
    void persistOpenPanelTabIds();
  }
});

chrome.sidePanel.onClosed.addListener(info => {
  console.log("[AI Toolbox] sidePanel.onClosed", info);
  if (info.tabId !== undefined) {
    openPanelTabIds.delete(info.tabId);
    void persistOpenPanelTabIds();
    const tabId = info.tabId;
    if (info.path?.includes("docs-panel.html")) {
      // Document Q&A closed: hand the tab back to the P21 panel rule.
      void removeDocsPanelTab(tabId)
        .then(() => chrome.tabs.get(tabId))
        .then(tab => updateP21PanelOptions(tabId, tab.url))
        .catch(() => undefined);
    }
  }
});

chrome.runtime.onInstalled.addListener(() => {
  void chrome.sidePanel.setOptions({ enabled: false });
});

chrome.runtime.onInstalled.addListener(() => {
  void initializeJobMonitor();
});

chrome.runtime.onStartup.addListener(() => {
  void initializeJobMonitor();
});

chrome.alarms.onAlarm.addListener(alarm => {
  if (alarm.name === jobsAlarmName) {
    void refreshJobs(true);
  }
});

void initializeJobMonitor();

async function getCachedAccessToken(): Promise<AuthTokenResult | null> {
  const stored = await chrome.storage.local.get(authCacheKey);
  const cached = stored[authCacheKey] as AuthTokenCache | undefined;
  if (!cached?.token || !cached.expiresAt || cached.expiresAt <= Date.now()) {
    return null;
  }

  return {
    token: cached.token,
    accountName: cached.accountName,
    accountUsername: cached.accountUsername
  };
}

async function getCurrentAuthState(): Promise<AuthTokenResult | null> {
  return await getCachedAccessToken() || await refreshAccessToken();
}

async function refreshAccessToken(): Promise<AuthTokenResult | null> {
  const settings = await getSettings();
  const stored = await chrome.storage.local.get(authCacheKey);
  const cached = stored[authCacheKey] as AuthTokenCache | undefined;
  if (!cached?.refreshToken) {
    return null;
  }

  const scopes = uniqueScopes([settings.scope, "openid", "profile", "email", "offline_access"]).join(" ");
  const tokenResponse = await fetch(`${settings.authority.replace(/\/$/, "")}/oauth2/v2.0/token`, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({
      client_id: settings.clientId,
      grant_type: "refresh_token",
      refresh_token: cached.refreshToken,
      scope: scopes
    })
  });
  const tokenJson = await tokenResponse.json();
  if (!tokenResponse.ok) {
    if (tokenJson.error === "invalid_grant") {
      await chrome.storage.local.remove(authCacheKey);
    }

    return null;
  }

  const identity = parseJwtPayload(tokenJson.id_token);
  const result = {
    token: tokenJson.access_token as string,
    accountName: asString(identity?.name) || cached.accountName,
    accountUsername: asString(identity?.preferred_username || identity?.email || identity?.upn) || cached.accountUsername
  };
  await saveAuthCache(tokenJson, result, cached.refreshToken);
  void refreshJobs(false);
  return result;
}

async function saveAuthCache(
  tokenJson: Record<string, unknown>,
  result: AuthTokenResult,
  fallbackRefreshToken?: string): Promise<void> {
  await chrome.storage.local.set({
    [authCacheKey]: {
      ...result,
      expiresAt: Date.now() + Math.max(0, Number(tokenJson.expires_in || 0) - 60) * 1000,
      refreshToken: asString(tokenJson.refresh_token) || fallbackRefreshToken
    } satisfies AuthTokenCache
  });
}

async function signOut(): Promise<void> {
  await chrome.storage.local.remove([authCacheKey, jobsSnapshotKey]);
  await setJobBadge(0);
}

async function initializeJobMonitor(): Promise<void> {
  await chrome.action.setBadgeBackgroundColor({ color: "#246bfe" });
  await chrome.alarms.create(jobsAlarmName, { periodInMinutes: 1 });
  const snapshot = await getStoredJobsSnapshot();
  await setJobBadge(snapshot.count);
  await refreshJobs(false);
}

async function getStoredJobsSnapshot(): Promise<JobsSnapshot> {
  const stored = await chrome.storage.local.get(jobsSnapshotKey);
  const snapshot = stored[jobsSnapshotKey] as JobsSnapshot | undefined;
  return snapshot?.jobs ? snapshot : emptyJobsSnapshot;
}

async function refreshJobs(notify: boolean): Promise<JobsSnapshot> {
  const token = await getCurrentAuthState();
  if (!token) {
    await chrome.storage.local.set({ [jobsSnapshotKey]: emptyJobsSnapshot });
    await setJobBadge(0);
    return emptyJobsSnapshot;
  }

  const previous = await getStoredJobsSnapshot();
  try {
    const settings = await getSettings();
    const response = await fetch(`${settings.apiBaseUrl}/Jobs/InProgress`, {
      headers: { Authorization: `Bearer ${token.token}` }
    });
    if (!response.ok) {
      throw new Error(await response.text());
    }

    const payload = await response.json() as { count?: number; jobs?: ActiveToolJob[] };
    const snapshot: JobsSnapshot = {
      count: Number(payload.count || payload.jobs?.length || 0),
      jobs: Array.isArray(payload.jobs) ? payload.jobs : [],
      lastUpdatedUtc: new Date().toISOString()
    };
    await chrome.storage.local.set({ [jobsSnapshotKey]: snapshot });
    await setJobBadge(snapshot.count);
    if (notify) {
      await notifyCompletedJobs(previous, snapshot);
    }
    return snapshot;
  } catch (error) {
    const snapshot: JobsSnapshot = {
      ...previous,
      error: error instanceof Error ? error.message : String(error),
      lastUpdatedUtc: new Date().toISOString()
    };
    await chrome.storage.local.set({ [jobsSnapshotKey]: snapshot });
    await setJobBadge(snapshot.count);
    return snapshot;
  }
}

async function setJobBadge(count: number): Promise<void> {
  await chrome.action.setBadgeText({ text: count > 0 ? String(Math.min(count, 99)) : "" });
}

async function notifyCompletedJobs(previous: JobsSnapshot, current: JobsSnapshot): Promise<void> {
  if (!previous.jobs.length) {
    return;
  }

  const currentIds = new Set(current.jobs.map(job => job.id));
  const completed = previous.jobs.filter(job => !currentIds.has(job.id));
  if (completed.length === 0) {
    return;
  }

  const message = completed.length === 1
    ? `${completed[0].title || "A job"} is no longer in progress.`
    : `${completed.length} AI Toolbox jobs are no longer in progress.`;
  await chrome.notifications.create(`aitoolbox-job-complete-${Date.now()}`, {
    type: "basic",
    iconUrl: "icons/icon-128.png",
    title: "AI Toolbox job finished",
    message
  });
}

function uniqueScopes(scopes: string[]): string[] {
  return Array.from(new Set(scopes.flatMap(scope => scope.split(/\s+/)).map(scope => scope.trim()).filter(Boolean)));
}

async function sha256Base64Url(value: string): Promise<string> {
  const bytes = new TextEncoder().encode(value);
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  return base64UrlEncode(new Uint8Array(digest));
}

function base64UrlEncode(bytes: Uint8Array): string {
  let value = "";
  for (const byte of bytes) {
    value += String.fromCharCode(byte);
  }

  return btoa(value)
    .replace(/\+/g, "-")
    .replace(/\//g, "_")
    .replace(/=+$/g, "");
}

function parseJwtPayload(token: unknown): Record<string, unknown> | null {
  if (typeof token !== "string") {
    return null;
  }

  const payload = token.split(".")[1];
  if (!payload) {
    return null;
  }

  try {
    const normalized = payload.replace(/-/g, "+").replace(/_/g, "/");
    const padded = normalized.padEnd(Math.ceil(normalized.length / 4) * 4, "=");
    return JSON.parse(atob(padded)) as Record<string, unknown>;
  } catch {
    return null;
  }
}

function asString(value: unknown): string | undefined {
  return typeof value === "string" && value.trim() ? value : undefined;
}

async function openProductImport(tabId: number | undefined): Promise<void> {
  if (tabId) {
    await chrome.storage.local.set({ [zohoImportTargetKey]: tabId });
  }
  await chrome.storage.local.set({ [zohoImportModeKey]: true });

  const url = chrome.runtime.getURL("popup.html?mode=zoho-import");
  const openPopup = chrome.action.openPopup as (() => Promise<void>) | undefined;
  if (openPopup) {
    try {
      await openPopup();
      return;
    } catch {
      // Fall back to an extension window below.
    }
  }

  try {
    await chrome.windows.create({
      focused: true,
      height: 720,
      type: "popup",
      url,
      width: 480
    });
  } catch {
    await chrome.tabs.create({ active: true, url });
  }
}

async function getZohoImportTarget(): Promise<{ tabId: number; title?: string; url?: string } | null> {
  const activeTabs = await chrome.tabs.query({ active: true });
  const activeZohoTab = activeTabs.find(tab => tab.id && isZohoCrmUrl(tab.url));
  if (activeZohoTab?.id) {
    await chrome.storage.local.set({ [zohoImportTargetKey]: activeZohoTab.id });
    return { tabId: activeZohoTab.id, title: activeZohoTab.title, url: activeZohoTab.url };
  }

  const stored = await chrome.storage.local.get(zohoImportTargetKey);
  const storedTabId = Number(stored[zohoImportTargetKey]);
  if (Number.isFinite(storedTabId) && storedTabId > 0) {
    try {
      const tab = await chrome.tabs.get(storedTabId);
      if (tab.id && isZohoCrmUrl(tab.url)) {
        return { tabId: tab.id, title: tab.title, url: tab.url };
      }
    } catch {
      await chrome.storage.local.remove(zohoImportTargetKey);
    }
  }

  return null;
}

function isZohoCrmUrl(url: string | undefined): boolean {
  if (!url) {
    return false;
  }

  try {
    const parsed = new URL(url);
    return parsed.hostname === "crm.zoho.com" && parsed.pathname.startsWith("/crm/");
  } catch {
    return false;
  }
}

function isP21Url(url: string | undefined): boolean {
  if (!url) {
    return false;
  }

  try {
    const parsed = new URL(url);
    return parsed.hostname === "p21web.stdair.com" && parsed.pathname.startsWith("/prophet21");
  } catch {
    return false;
  }
}

const openPanelTabIdsKey = "openPanelTabIds";
// In-memory mirror of chrome.storage.session so the open/closed decision below can be made
// synchronously: chrome.sidePanel.open() only succeeds when called directly within the user
// gesture's call stack, and awaiting a storage read first breaks that requirement.
let openPanelTabIds = new Set<number>();

void chrome.storage.session.get(openPanelTabIdsKey).then(stored => {
  openPanelTabIds = new Set((stored[openPanelTabIdsKey] as number[] | undefined) || []);
  console.log("[AI Toolbox] Hydrated open side panel tab ids", Array.from(openPanelTabIds));
});

function toggleP21Panel(tabId: number): void {
  const isOpen = openPanelTabIds.has(tabId);
  console.log("[AI Toolbox] openP21Panel message received", { tabId, isOpen });

  if (isOpen) {
    chrome.sidePanel.close({ tabId })
      .then(() => console.log("[AI Toolbox] Side panel closed for tab", tabId))
      .catch(error => console.error("[AI Toolbox] Failed to close side panel", error));
  } else {
    chrome.sidePanel.open({ tabId })
      .then(() => console.log("[AI Toolbox] Side panel opened for tab", tabId))
      .catch(error => console.error("[AI Toolbox] Failed to open side panel", error));
  }
}

async function persistOpenPanelTabIds(): Promise<void> {
  await chrome.storage.session.set({ [openPanelTabIdsKey]: Array.from(openPanelTabIds) });
}

// Tabs where the popup opened Document Q&A. Its panel works on any page, so navigating such a tab must not swap the panel
// back to the P21 one or disable it. Written by popup.ts (which must open the panel inside its click handler), cleared here.
const docsPanelTabIdsKey = "docsPanelTabIds";

async function getDocsPanelTabIds(): Promise<number[]> {
  const stored = await chrome.storage.session.get(docsPanelTabIdsKey);
  return (stored[docsPanelTabIdsKey] as number[] | undefined) || [];
}

async function removeDocsPanelTab(tabId: number): Promise<void> {
  const ids = await getDocsPanelTabIds();
  if (ids.includes(tabId)) {
    await chrome.storage.session.set({ [docsPanelTabIdsKey]: ids.filter(id => id !== tabId) });
  }
}

async function updateP21PanelOptions(tabId: number, url: string | undefined): Promise<void> {
  try {
    if ((await getDocsPanelTabIds()).includes(tabId)) {
      await chrome.sidePanel.setOptions({ tabId, path: "docs-panel.html", enabled: true });
    } else if (isP21Url(url)) {
      await chrome.sidePanel.setOptions({ tabId, path: "sidepanel.html", enabled: true });
    } else {
      await chrome.sidePanel.setOptions({ tabId, enabled: false });
    }
  } catch {
    // The tab may have closed before the options update landed; nothing to do.
  }
}
