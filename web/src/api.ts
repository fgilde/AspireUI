import type { Stack, Node, Edge, AppSettings, AuthStatus, UserDto, EnvHealth, PublishResult, DeployResult } from "./model";
const base = "/api";

export interface TemplateInfo {
  id: string; name: string; description: string; requires?: string[] | null;
  icon?: string | null; logo?: string | null; card?: string | null; screenshots?: string[] | null;
  website?: string | null; github?: string | null; license?: string | null; tags?: string[] | null;
}

// What the Docker host can do, for apps that need something from the host rather than from their
// image. `available` is null when the question could not be answered, which is not the same as no.
export interface HostCapability { id: string; available: boolean | null; detail: string; checked: string }
export interface PackageInfo { id: string; version: string; resources: string[] }

let onUnauthorized: () => void = () => {};
export const setOnUnauthorized = (fn: () => void) => { onUnauthorized = fn; };

// The API answers errors as { message }; show that, not the raw body with a status code glued on.
export function errorMessage(status: number, statusText: string, text: string): string {
  const line = `${status} ${statusText}`.trim();
  if (/^\s*</.test(text))
    return status === 502 || status === 504
      ? `${line || status}: no answer in time — the action is most likely still running on the server, check again in a moment.`
      : line || String(status);
  let message = text;
  try { const j = JSON.parse(text); if (typeof j?.message === "string" && j.message) message = j.message; } catch { /* not JSON */ }
  return message.trim() || line;
}

async function fail(r: Response): Promise<never> {
  throw new Error(errorMessage(r.status, r.statusText, await r.text()));
}

async function ok(r: Response) {
  if (r.status === 401) onUnauthorized();
  if (!r.ok) await fail(r);
  return r.json();
}

async function okAuth(r: Response) {
  if (!r.ok) await fail(r);
  return r.json();
}

async function okVoid(r: Response) {
  if (r.status === 401) onUnauthorized();
  if (!r.ok) await fail(r);
}

export const authStatus = (): Promise<AuthStatus> => fetch(`${base}/auth/status`).then(okAuth);
export const setup = (username: string, password: string): Promise<UserDto> =>
  fetch(`${base}/auth/setup`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ username, password }) }).then(okAuth);
// A login either signs in or stops at the second factor and hands back a ticket to finish with.
export type LoginResult = UserDto | { twoFactorRequired: true; ticket: string };
export const isTwoFactorChallenge = (r: LoginResult): r is { twoFactorRequired: true; ticket: string } =>
  (r as { twoFactorRequired?: boolean }).twoFactorRequired === true;

export const login = (username: string, password: string): Promise<LoginResult> =>
  fetch(`${base}/auth/login`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ username, password }) }).then(okAuth);
export const loginTwoFactor = (ticket: string, code: string): Promise<unknown> =>
  fetch(`${base}/auth/login/2fa`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ ticket, code }) }).then(okAuth);
export const twoFactorSetup = (): Promise<{ secret: string; uri: string }> =>
  fetch(`${base}/auth/2fa/setup`, { method: "POST" }).then(ok);
export const twoFactorEnable = (code: string): Promise<{ recoveryCodes: string[] }> =>
  fetch(`${base}/auth/2fa/enable`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ code }) }).then(ok);
export const twoFactorDisable = (password: string): Promise<void> =>
  fetch(`${base}/auth/2fa/disable`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ password }) }).then(okVoid);
export const twoFactorRecoveryCodes = (password: string): Promise<{ recoveryCodes: string[] }> =>
  fetch(`${base}/auth/2fa/recovery-codes`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ password }) }).then(ok);
export const adminClearTwoFactor = (id: string): Promise<void> =>
  fetch(`${base}/users/${id}/2fa`, { method: "DELETE" }).then(okVoid);
export interface SsoConfig {
  enabled: boolean; authority?: string | null; clientId?: string | null; clientSecret?: string | null;
  scopes?: string | null; label?: string | null; usernameClaim?: string | null; groupsClaim?: string | null;
  adminGroup?: string | null; autoCreate: boolean; defaultPermissions?: string | null;
  hasClientSecret?: boolean; redirectUri?: string;
}
export const ssoStatus = (): Promise<{ enabled: boolean; label: string }> => fetch(`${base}/auth/sso`).then(ok);
export const ssoStartUrl = (next = "/"): string => `${base}/auth/sso/start?next=${encodeURIComponent(next)}`;
export const getSso = (): Promise<SsoConfig> => fetch(`${base}/settings/sso`).then(ok);
export const setSso = (c: SsoConfig): Promise<void> =>
  fetch(`${base}/settings/sso`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify(c) }).then(okVoid);
export const testSso = (c: SsoConfig): Promise<{ authorization: string; token: string; userInfo?: string | null; hasUserInfo: boolean }> =>
  fetch(`${base}/settings/sso/test`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(c) }).then(ok);

export const logout = (): Promise<void> => fetch(`${base}/auth/logout`, { method: "POST" }).then(() => undefined);
export const envHealth = (): Promise<EnvHealth> => fetch(`${base}/env/health`).then(okAuth);

// A download the browser performs itself, so the server can stream it and the file lands where the
// user's downloads land.
const download = async (url: string, fallbackName: string) => {
  const res = await fetch(url, { method: "POST" });
  if (!res.ok) throw new Error(`${res.status}: ${await res.text()}`);
  const blob = await res.blob();
  const name = /filename="?([^";]+)"?/.exec(res.headers.get("content-disposition") ?? "")?.[1] ?? fallbackName;
  const href = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = href; a.download = name; a.click();
  URL.revokeObjectURL(href);
  return name;
};

export const exportInstance = (withSecrets: boolean): Promise<string> =>
  download(`${base}/instance/export?secretsToo=${withSecrets}`, "aspireui-instance.zip");
export const supportBundle = (): Promise<string> =>
  download(`${base}/instance/support-bundle`, "aspireui-support.zip");

export interface ImportPreview {
  version: number; exportedAt: string; appVersion?: string | null; containsSecrets: boolean;
  users: { username: string; exists: boolean }[];
  targets: { name: string; exists: boolean }[];
  stacks: { name: string; exists: boolean }[];
  settings: number; appSources: number;
}
export const previewInstanceImport = (file: File): Promise<ImportPreview> => {
  const body = new FormData(); body.append("file", file, file.name);
  return fetch(`${base}/instance/import/preview`, { method: "POST", body }).then(ok);
};
export const importInstance = (file: File, overwrite: boolean):
  Promise<{ exportedAt: string; users: number; targets: number; settings: number; appSources: number; stacks: number; skipped: string[] }> => {
  const body = new FormData(); body.append("file", file, file.name);
  return fetch(`${base}/instance/import?overwrite=${overwrite}`, { method: "POST", body }).then(ok);
};

export const hostingDiff = (stackId: string): Promise<{ changed: boolean; added: number; removed: number; text: string }> =>
  fetch(`${base}/stacks/${stackId}/hosting/diff`, { method: "POST" }).then(ok);

export interface RemoteBackup {
  kind: string; endpoint?: string | null; region?: string | null; bucket?: string | null;
  accessKey?: string | null; secretKey?: string | null; pathStyle: boolean;
  baseUrl?: string | null; user?: string | null; password?: string | null;
  host?: string | null; port: number; path?: string | null; keyFile?: string | null;
  hasSecretKey?: boolean; hasPassword?: boolean; kinds?: string[];
}
export const getRemoteBackup = (): Promise<RemoteBackup> => fetch(`${base}/hosting/remote-backup`).then(ok);
export const setRemoteBackup = (c: RemoteBackup): Promise<void> =>
  fetch(`${base}/hosting/remote-backup`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify(c) }).then(okVoid);
export const testRemoteBackup = (): Promise<{ ok: boolean }> =>
  fetch(`${base}/hosting/remote-backup/test`, { method: "POST" }).then(ok);
// The terminal talks WebSocket, which means an absolute url and the same-origin cookie.
export const ptyUrl = (depId: string, container: string, cols: number, rows: number): string => {
  const scheme = location.protocol === "https:" ? "wss:" : "ws:";
  return `${scheme}//${location.host}${base}/hosting/${depId}/pty` +
    `?container=${encodeURIComponent(container)}&cols=${cols}&rows=${rows}`;
};
export const ptyAvailable = (depId: string): Promise<{ pty: boolean }> =>
  fetch(`${base}/hosting/${depId}/pty/available`).then(ok);

export const offsiteBackups = (stackId: string): Promise<{ stamp: string; files: string[] }[]> =>
  fetch(`${base}/stacks/${stackId}/hosting/backups/offsite`).then(ok);
export const restoreOffsiteBackup = (stackId: string, stamp: string): Promise<import("./model").Deployment> =>
  fetch(`${base}/stacks/${stackId}/hosting/backups/offsite/${stamp}/restore`, { method: "POST" }).then(ok);

export const imageHook = (): Promise<{ url: string; token: string }> => fetch(`${base}/hosting/image-hook`).then(ok);
export const rotateImageHook = (): Promise<{ token: string }> =>
  fetch(`${base}/hosting/image-hook/rotate`, { method: "POST" }).then(ok);

export const listTags = (): Promise<{ tag: string; count: number }[]> => fetch(`${base}/tags`).then(ok);
export const setStackTags = (stackId: string, tags: string[]): Promise<string[]> =>
  fetch(`${base}/stacks/${stackId}/tags`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ tags }) }).then(ok);

export const setStackCategory = (stackId: string, category: string | null): Promise<{ category: string | null }> =>
  fetch(`${base}/stacks/${stackId}/category`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ category }) }).then(ok);
export const lockStack = (stackId: string, needsPassword: boolean): Promise<unknown> =>
  fetch(`${base}/stacks/${stackId}/lock`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ needsPassword }) }).then(ok);
export const unlockStack = (stackId: string, password?: string): Promise<unknown> =>
  fetch(`${base}/stacks/${stackId}/unlock`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ password }) }).then(okVoid);

export const retrieveInfo = (): Promise<{ enabled: boolean; keyRequired: boolean; path: string; hiddenStackIds: string[] }> =>
  fetch(`${base}/retrieve/info`).then(ok);
export const setRetrieveHidden = (stackId: string, hidden: boolean): Promise<{ hidden: boolean }> =>
  fetch(`${base}/stacks/${stackId}/retrieve-hidden`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ hidden }) }).then(ok);

export const hostingSchedules = (stackId: string): Promise<import("./model").AppSchedules> =>
  fetch(`${base}/stacks/${stackId}/schedules`).then(ok);
export const setHostingSchedules = (stackId: string, schedules: import("./model").AppSchedule[]): Promise<import("./model").AppSchedule[]> =>
  fetch(`${base}/stacks/${stackId}/schedules`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ schedules }) }).then(ok);

export const hostingRuntime = (stackId: string): Promise<import("./model").AppRuntime> =>
  fetch(`${base}/stacks/${stackId}/hosting/runtime`).then(ok);

// --- The in-app assistant: sessions, and turns that may operate the instance ---------------------
export interface ChatStatus {
  configured: boolean; tools: boolean; model?: string | null; provider?: string | null;
  toolCount: number; totalTools: number;
}
export interface ChatSession { id: string; userId: string; title: string; createdAt: string; updatedAt: string; messages: number }
export interface ChatMessage { id: number; sessionId: string; role: string; content: string; at: string; tools?: string | null }
export interface ChatToolCall { name: string; arguments: string; result: string; ok: boolean }

export const chatStatus = (): Promise<ChatStatus> => fetch(`${base}/chat/status`).then(ok);
export const chatSessions = (): Promise<ChatSession[]> => fetch(`${base}/chat/sessions`).then(ok);
export const newChat = (title?: string): Promise<ChatSession> =>
  fetch(`${base}/chat/sessions`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ title }) }).then(ok);
export const chatSession = (id: string): Promise<{ session: ChatSession; messages: ChatMessage[] }> =>
  fetch(`${base}/chat/sessions/${id}`).then(ok);
export const deleteChat = (id: string): Promise<void> =>
  fetch(`${base}/chat/sessions/${id}`, { method: "DELETE" }).then(okVoid);
export const chatAsk = (id: string, prompt: string): Promise<{ reply: string; tools: ChatToolCall[]; toolsAvailable: boolean }> =>
  fetch(`${base}/chat/sessions/${id}/messages`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ prompt }) }).then(ok);

export const audit = (params: { limit?: number; offset?: number; q?: string; user?: string; stack?: string } = {}):
  Promise<{ total: number; entries: import("./model").AuditEntry[]; retainDays: number }> =>
  fetch(`${base}/audit?` + new URLSearchParams(
    Object.entries(params).filter(([, v]) => v !== undefined && v !== "").map(([k, v]) => [k, String(v)]),
  )).then(ok);
export const setAuditRetention = (days: number): Promise<void> =>
  fetch(`${base}/audit/retention`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ days }) }).then(okVoid);
export const pruneAudit = (): Promise<{ removed: number }> =>
  fetch(`${base}/audit/prune`, { method: "POST" }).then(ok);

export const listUsers = (): Promise<UserDto[]> => fetch(`${base}/users`).then(ok);
export const createUser = (username: string, password: string, isAdmin: boolean, permissions?: string[], viewModes?: string[]): Promise<UserDto> =>
  fetch(`${base}/users`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ username, password, isAdmin, permissions, viewModes }) }).then(ok);
export const deleteUser = (id: string): Promise<void> => fetch(`${base}/users/${id}`, { method: "DELETE" }).then(okVoid);
export const adminSetPassword = (id: string, password: string, mustChange: boolean): Promise<void> =>
  fetch(`${base}/users/${id}/password`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ password, mustChange }) }).then(okVoid);
export const adminSetAdmin = (id: string, isAdmin: boolean): Promise<void> =>
  fetch(`${base}/users/${id}/admin`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ isAdmin }) }).then(okVoid);
export const adminSetViewModes = (id: string, modes: string[]): Promise<void> =>
  fetch(`${base}/users/${id}/view-modes`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ modes }) }).then(okVoid);
export const adminSetPermissions = (id: string, permissions: string[]): Promise<void> =>
  fetch(`${base}/users/${id}/permissions`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ permissions }) }).then(okVoid);
export const adminSetDisabled = (id: string, disabled: boolean): Promise<void> =>
  fetch(`${base}/users/${id}/disabled`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ disabled }) }).then(okVoid);
export const changePassword = (oldPassword: string, newPassword: string): Promise<void> =>
  fetch(`${base}/auth/change-password`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ oldPassword, newPassword }) }).then(okVoid);

export const getCatalog = () => fetch(`${base}/catalog`).then(ok);
export const getPresets = (): Promise<import("./model").ContainerPreset[]> => fetch(`${base}/catalog/presets`).then(ok);

export interface FsEntry { name: string; path: string; isDir: boolean }
export interface FsListing { path: string | null; parent: string | null; entries: FsEntry[] }
export const browseFs = (path?: string): Promise<FsListing> =>
  fetch(`${base}/fs${path ? `?path=${encodeURIComponent(path)}` : ""}`).then(ok);
export const listStacks = () => fetch(`${base}/stacks`).then(ok);
export const getStack = (id: string): Promise<Stack> => fetch(`${base}/stacks/${id}`).then(ok);
export const createStack = (s: Partial<Stack>): Promise<Stack> =>
  fetch(`${base}/stacks`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(s) }).then(ok);
// A guard the editor registers to intercept graph mutations (used for run-as-is imports: confirm before changing).
export class MutationCancelled extends Error { constructor() { super("cancelled"); this.name = "MutationCancelled"; } }
let _mutationGuard: (() => Promise<boolean>) | null = null;
export const setMutationGuard = (g: (() => Promise<boolean>) | null) => { _mutationGuard = g; };
const guardMutation = async () => { if (_mutationGuard && !(await _mutationGuard())) throw new MutationCancelled(); };

export const saveStack = async (s: Stack): Promise<Stack> => {
  await guardMutation();
  return fetch(`${base}/stacks/${s.id}`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify(s) }).then(ok);
};
export const patchNode = async (id: string, node: Node): Promise<Stack> => {
  await guardMutation();
  return fetch(`${base}/stacks/${id}/nodes/${node.id}`, { method: "PATCH", headers: { "content-type": "application/json" }, body: JSON.stringify(node) }).then(ok);
};
export const addEdge = async (id: string, edge: Partial<Edge>): Promise<Stack> => {
  await guardMutation();
  return fetch(`${base}/stacks/${id}/edges`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(edge) }).then(ok);
};

export const previewStack = (id: string): Promise<string> => fetch(`${base}/stacks/${id}/preview`).then(r => r.text());
export const exportStackZip = (id: string): Promise<Blob> => fetch(`${base}/stacks/${id}/export`).then(r => r.blob());
export const deleteStack = (id: string): Promise<void> => fetch(`${base}/stacks/${id}`, { method: "DELETE" }).then(() => undefined);
export const duplicateStack = (id: string): Promise<Stack> => fetch(`${base}/stacks/${id}/duplicate`, { method: "POST" }).then(ok);
export const openInIde = (id: string, ide: "vscode" | "rider" | "vs"): Promise<{ ok: boolean; error?: string }> =>
  fetch(`${base}/stacks/${id}/open`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ ide }) }).then(ok);
export const runStack = (id: string) => fetch(`${base}/stacks/${id}/run`, { method: "POST" }).then(ok);
export const stopStack = (id: string) => fetch(`${base}/stacks/${id}/stop`, { method: "POST" }).then(ok);
export const statusStack = (id: string) => fetch(`${base}/stacks/${id}/status`).then(ok);
export const stackResources = (id: string): Promise<import("./model").LiveResource[]> =>
  fetch(`${base}/stacks/${id}/resources`).then(ok);
export interface ContainerStat { name: string; cpu: number; memMb: number }
export const stackStats = (id: string): Promise<ContainerStat[]> => fetch(`${base}/stacks/${id}/stats`).then(ok);
export const hostingStats = (): Promise<ContainerStat[]> => fetch(`${base}/hosting/stats`).then(ok);
export const hostingSummary = (): Promise<{ diskFreeGb: number; diskTotalGb: number }> => fetch(`${base}/hosting/summary`).then(ok);
export const runResourceCommand = (id: string, name: string, command: string, resourceType: string): Promise<{ ok: boolean; message?: string }> =>
  fetch(`${base}/stacks/${id}/resources/${encodeURIComponent(name)}/command`, {
    method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ command, resourceType }),
  }).then(ok);
export const getPackages = (id: string): Promise<PackageInfo[]> => fetch(`${base}/stacks/${id}/packages`).then(ok);
export interface CompletionItemDto { label: string; kind: string; insertText: string; detail?: string | null }
export interface CodeDiagnostic { message: string; severity: string; start: number; end: number }
export interface SignatureInfo { label: string; parameters: string[] }
const codePost = (id: string, path: string, body: unknown) =>
  fetch(`${base}/stacks/${id}/code/${path}`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(body) }).then(ok);
export const codeComplete = (id: string, code: string, offset: number): Promise<CompletionItemDto[]> => codePost(id, "complete", { code, offset });
export const codeHover = (id: string, code: string, offset: number): Promise<{ contents: string | null }> => codePost(id, "hover", { code, offset });
export const codeSignature = (id: string, code: string, offset: number): Promise<SignatureInfo | null> => codePost(id, "signature", { code, offset });
export const codeDiagnostics = (id: string, code: string): Promise<CodeDiagnostic[]> => codePost(id, "diagnostics", { code, offset: 0 });
export const codeSave = async (id: string, name: string, code: string): Promise<Stack> => { await guardMutation(); return codePost(id, "save", { name, code }); };
export const validateStack = (id: string): Promise<CodeDiagnostic[]> => fetch(`${base}/stacks/${id}/validate`).then(ok);

export type PublishTarget = "compose" | "manifest" | "kubernetes" | "bicep";
export const publishStack = (id: string, target: PublishTarget = "compose"): Promise<PublishResult> =>
  fetch(`${base}/stacks/${id}/publish?target=${target}`, { method: "POST" }).then(ok);
export const deployStack = (id: string): Promise<DeployResult> => fetch(`${base}/stacks/${id}/deploy`, { method: "POST" }).then(ok);
export const deployDown = (id: string): Promise<DeployResult> => fetch(`${base}/stacks/${id}/deploy/down`, { method: "POST" }).then(ok);
export const deleteEdge = async (id: string, edgeId: string): Promise<void> => {
  await guardMutation();
  await fetch(`${base}/stacks/${id}/edges/${edgeId}`, { method: "DELETE" });
};

export const explainStack = (id: string): Promise<{ reply: string }> =>
  fetch(`${base}/stacks/${id}/explain`, { method: "POST" }).then(ok);
export const importCompose = (name: string, yaml: string): Promise<Stack> =>
  fetch(`${base}/stacks/import-compose`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ name, yaml }) }).then(ok);
export const getTemplates = (): Promise<TemplateInfo[]> => fetch(`${base}/templates`).then(ok);
export const getHostCapabilities = (refresh = false): Promise<Record<string, HostCapability>> =>
  fetch(`${base}/host/capabilities${refresh ? "?refresh=true" : ""}`).then(ok);
export const saveTemplate = (stackId: string, name: string, description: string): Promise<TemplateInfo> =>
  fetch(`${base}/templates`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ stackId, name, description }) }).then(ok);
export const deleteUserTemplate = (id: string): Promise<void> =>
  fetch(`${base}/templates/user/${id}`, { method: "DELETE" }).then(() => undefined);
export const createFromTemplate = (id: string): Promise<Stack> =>
  fetch(`${base}/stacks/from-template/${id}`, { method: "POST" }).then(ok);

export interface SourceFile { path: string; content: string }  // content = base64
export const localImport = (b: { name?: string; mode?: string; sources: SourceFile[]; files?: string[]; services?: string[]; env?: Record<string, string> }): Promise<Stack> =>
  fetch(`${base}/import/local`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(ok);

export const getSettings = (): Promise<AppSettings> => fetch(`${base}/settings`).then(ok);
export const saveSettings = (s: AppSettings): Promise<void> =>
  fetch(`${base}/settings`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify(s) }).then(() => undefined);
export const testAi = (s: AppSettings): Promise<{ ok: boolean; model?: string; ms?: number; reply?: string; error?: string }> =>
  fetch(`${base}/settings/test-ai`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(s) }).then(ok);
export const getAiCliTools = (): Promise<string[]> => fetch(`${base}/settings/ai-cli-tools`).then(ok);
export const detectAiModels = (s: AppSettings): Promise<{ models: string[]; error?: string | null }> =>
  fetch(`${base}/settings/ai-models`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(s) }).then(ok);

export const getDashboardSettings = (): Promise<{ hostDashboard: boolean; dashboardToken: string; publicHost?: string; publicHostSetting?: string; requestHost?: string }> =>
  fetch(`${base}/hosting/dashboard-settings`).then(ok);
export type HookKind = "clone" | "store" | "git";
export type HookParamMode = "fixed" | "required" | "optional" | "generated";
export interface HookParam { key: string; mode: HookParamMode; value?: string | null; secret?: boolean }
export interface Hook {
  token: string; kind: HookKind; name: string; enabled: boolean; createdAt?: string | null;
  expireDays: number; bindDomain: boolean; domainFormat?: string | null; targetId?: string | null;
  sourceStackId?: string | null; appId?: string | null; sourceId?: string | null;
  repo?: string | null; subdir?: string | null; mode?: string | null; authToken?: string | null;
  image?: string | null; port?: number | null; params?: HookParam[] | null;
}
export interface HookSettings { enabled: boolean; minDiskGb: number; minRamGb: number }
export interface HookInstance { stackId: string; name: string; state?: string | null; expireAt?: string | null }
export interface HookRow { hook: Hook; webhookPath: string; source: string; instances: HookInstance[] }
export interface ReadonlyHook { kind: "git-push" | "image"; name: string; webhookPath: string; link: string }
export interface HooksOverview {
  settings: HookSettings; npmConfigured: boolean; targets: { id: string; name: string; domains: boolean }[];
  hooks: HookRow[]; readonly: ReadonlyHook[];
}
export interface HookResult { status: number; success: boolean; error: string; stackId?: string; url?: string | null; expireDate?: string | null; state?: string }
export const MASKED = "••••";
const json = (method: string, b?: unknown): RequestInit =>
  ({ method, headers: { "content-type": "application/json" }, body: b === undefined ? undefined : JSON.stringify(b) });
export const listHooks = (): Promise<HooksOverview> => fetch(`${base}/hooks`).then(ok);
export const createHook = (h: Omit<Hook, "token">): Promise<{ token: string; webhookPath: string }> =>
  fetch(`${base}/hooks`, json("POST", h)).then(ok);
export const updateHook = (token: string, h: Hook): Promise<Hook> => fetch(`${base}/hooks/${token}`, json("PUT", h)).then(ok);
export const deleteHook = (token: string): Promise<void> => fetch(`${base}/hooks/${token}`, { method: "DELETE" }).then(okVoid);
export const setHookEnabled = (token: string, enabled: boolean): Promise<void> =>
  fetch(`${base}/hooks/${token}/enabled`, json("POST", { enabled })).then(okVoid);
export const regenerateHook = (token: string): Promise<{ token: string; webhookPath: string }> =>
  fetch(`${base}/hooks/${token}/regenerate`, { method: "POST" }).then(ok);
export const saveHookSettings = (s: HookSettings): Promise<HookSettings> => fetch(`${base}/hooks/settings`, json("PUT", s)).then(ok);
export const callHook = async (webhookPath: string, args: Record<string, string>): Promise<HookResult> => {
  const r = await fetch(webhookPath, json("POST", args));
  const b = await r.json().catch(() => ({ success: false, error: `HTTP ${r.status}` }));
  return { status: r.status, ...b };
};
export const getImportSettings = (): Promise<{ maxFileMb: number; respectGitignore: boolean }> =>
  fetch(`${base}/import/settings`).then(ok);
export const setImportSettings = (b: { maxFileMb?: number; respectGitignore?: boolean }): Promise<void> =>
  fetch(`${base}/import/settings`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(okVoid);
export const detectIps = (): Promise<string[]> => fetch(`${base}/hosting/detect-ip`).then(ok);
export const setDashboardSettings = (hostDashboard: boolean, dashboardToken: string, publicHost?: string): Promise<void> =>
  fetch(`${base}/hosting/dashboard-settings`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ hostDashboard, dashboardToken, publicHost }) }).then(okVoid);
export const localImportProgress = (b: { name?: string; mode?: string; sources: SourceFile[]; files?: string[]; services?: string[]; env?: Record<string, string>; servicePorts?: Record<string, number>; image?: string; port?: number }, onProgress: (pct: number) => void): Promise<Stack> =>
  new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open("POST", `${base}/import/local`);
    xhr.setRequestHeader("content-type", "application/json");
    xhr.upload.onprogress = e => { if (e.lengthComputable) onProgress(Math.round((e.loaded / e.total) * 100)); };
    xhr.onload = () => xhr.status >= 200 && xhr.status < 300 ? resolve(JSON.parse(xhr.responseText)) : reject(new Error(xhr.responseText || `HTTP ${xhr.status}`));
    xhr.onerror = () => reject(new Error("upload failed"));
    xhr.send(JSON.stringify(b));
  });
export interface AppSource { id: string; name: string; url: string; addedAt: string; lastRefresh?: string | null; apps: number; error?: string | null }
export const listAppSources = (): Promise<AppSource[]> => fetch(`${base}/store/sources`).then(ok);
export const addAppSource = (name: string, url: string): Promise<AppSource> =>
  fetch(`${base}/store/sources`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ name, url }) }).then(ok);
export const deleteAppSource = (id: string): Promise<void> =>
  fetch(`${base}/store/sources/${id}`, { method: "DELETE" }).then(okVoid);
export const refreshAppSources = (): Promise<AppSource[]> =>
  fetch(`${base}/store/sources/refresh`, { method: "POST" }).then(ok);
export const getStoreExclusions = (): Promise<string[]> => fetch(`${base}/store/exclusions`).then(ok);
export const setStoreExclusions = (ids: string[]): Promise<void> =>
  fetch(`${base}/store/exclusions`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ ids }) }).then(okVoid);
export const getSnippets = (): Promise<import("./model").Snippet[]> => fetch(`${base}/snippets`).then(ok);
export const saveSnippet = (s: import("./model").Snippet): Promise<{ id: string }> =>
  fetch(`${base}/snippets`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(s) }).then(ok);
export const deleteSnippet = (id: string): Promise<void> =>
  fetch(`${base}/snippets/${id}`, { method: "DELETE" }).then(() => undefined);
export const autoAdd = (url: string): Promise<{ ok: boolean; reason?: string; code?: string; nodes?: Node[]; edges?: Edge[] }> =>
  fetch(`${base}/catalog/auto-preset`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ url }) }).then(ok);

export const assistStack = (id: string, prompt: string): Promise<{ reply: string; stack: Stack }> =>
  fetch(`${base}/stacks/${id}/assist`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ prompt }) }).then(ok);
export const assistStackCode = (id: string, prompt: string): Promise<{ reply: string; stack: Stack }> =>
  fetch(`${base}/stacks/${id}/assist-code`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ prompt }) }).then(ok);

export const listHosting = (): Promise<import("./model").Deployment[]> => fetch(`${base}/hosting`).then(ok);
export async function settle(stackId: string, dep: import("./model").Deployment, wait = 3000): Promise<import("./model").Deployment> {
  for (let i = 0; dep?.state === "deploying" && i < 600; i++) {
    await new Promise(r => setTimeout(r, wait));
    dep = (await listHosting()).find(d => d.stackId === stackId) ?? dep;
  }
  return dep;
}
export const hostingDeploy = (id: string, targetId?: string): Promise<import("./model").Deployment> =>
  fetch(`${base}/stacks/${id}/hosting/deploy`, {
    method: "POST", headers: { "content-type": "application/json" },
    body: JSON.stringify({ targetId: targetId ?? null }),
  }).then(ok).then(d => settle(id, d));
// Moves an app to another target (its data comes along unless told otherwise).
export const moveHosting = (id: string, targetId: string, withData = true): Promise<{ ok: boolean; log: string; deployment: import("./model").Deployment }> =>
  fetch(`${base}/stacks/${id}/hosting/move`, {
    method: "POST", headers: { "content-type": "application/json" },
    body: JSON.stringify({ targetId, withData }),
  }).then(ok);
// Copies an app to another target: a second, independent instance with its own stack.
export const copyHosting = (id: string, targetId: string, withData = false): Promise<{ stackId: string; deployment: import("./model").Deployment; log: string }> =>
  fetch(`${base}/stacks/${id}/hosting/copy`, {
    method: "POST", headers: { "content-type": "application/json" },
    body: JSON.stringify({ targetId, withData }),
  }).then(ok);

// --- deploy targets ---
export type TargetRequest = {
  name?: string; kind?: string; publicHost?: string | null; notes?: string | null;
  portFrom?: number; portTo?: number; default?: boolean;
  ssh?: { host?: string; port?: number; user?: string; privateKey?: string; hostKey?: string } | null;
  dockerHost?: string | null;
  tls?: { ca?: string; cert?: string; key?: string } | null;
  kube?: {
    context?: string; namespace?: string; kubeconfig?: string; ingressClass?: string; storageClass?: string;
    expose?: string; ingressHostPattern?: string; storageSize?: string;
  } | null;
  cloud?: {
    subscriptionId?: string; resourceGroup?: string; location?: string; project?: string; cluster?: string;
    account?: string; credentials?: string; environment?: string;
    subnets?: string; securityGroups?: string; executionRoleArn?: string; assignPublicIp?: boolean;
  } | null;
  registry?: { url?: string; user?: string; password?: string } | null;
  domains?: { kind?: string; npm?: { baseUrl?: string; email?: string; password?: string; forwardHost?: string } | null } | null;
};
export const listTargets = (): Promise<import("./model").DeployTarget[]> => fetch(`${base}/targets`).then(ok);
export const targetKinds = (): Promise<import("./model").TargetKindInfo[]> => fetch(`${base}/targets/kinds`).then(ok);
export const createTarget = (b: TargetRequest): Promise<import("./model").DeployTarget> =>
  fetch(`${base}/targets`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(ok);
export const updateTarget = (id: string, b: TargetRequest): Promise<import("./model").DeployTarget> =>
  fetch(`${base}/targets/${id}`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(ok);
export const deleteTarget = (id: string): Promise<void> => fetch(`${base}/targets/${id}`, { method: "DELETE" }).then(okVoid);
export const probeTarget = (id: string): Promise<import("./model").DeployTarget> =>
  fetch(`${base}/targets/${id}/probe`, { method: "POST" }).then(ok);
export const testTarget = (b: TargetRequest): Promise<import("./model").TargetProbe> =>
  fetch(`${base}/targets/test`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(ok);
export const makeTargetDefault = (id: string): Promise<import("./model").DeployTarget> =>
  fetch(`${base}/targets/${id}/default`, { method: "POST" }).then(ok);
export const installDockerOnTarget = (id: string): Promise<{ ok: boolean; log: string }> =>
  fetch(`${base}/targets/${id}/install-docker`, { method: "POST" }).then(ok);
export const generateSshKey = (): Promise<{ privateKey: string; publicKey: string }> =>
  fetch(`${base}/targets/keygen`, { method: "POST" }).then(ok);
export interface ProvisionProvider {
  kind: string; label: string; auth: string; defaultRegion: string; defaultSize: string;
  defaultImage: string; defaultUser: string; regions: string[]; sizes: string[]; docs: string;
}
export const provisionProviders = (): Promise<ProvisionProvider[]> => fetch(`${base}/targets/providers`).then(ok);
export const provisionMachine = (b: {
  provider: string; name: string; credentials?: string; region?: string; size?: string; image?: string;
  sshUser?: string; resourceGroup?: string; project?: string; zone?: string; makeDefault?: boolean;
}): Promise<{ ok: boolean; log: string; targetId?: string | null; host?: string | null }> =>
  fetch(`${base}/targets/provision`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(ok);
export const destroyMachine = (id: string): Promise<{ ok: boolean; log: string }> =>
  fetch(`${base}/targets/${id}/destroy-machine`, { method: "POST" }).then(ok);
export const stopHosting = (id: string): Promise<import("./model").Deployment> =>
  fetch(`${base}/stacks/${id}/hosting/stop`, { method: "POST" }).then(ok);
export const startHosting = (id: string): Promise<import("./model").Deployment> =>
  fetch(`${base}/stacks/${id}/hosting/start`, { method: "POST" }).then(ok);
export const restartHosting = (id: string): Promise<import("./model").Deployment> =>
  fetch(`${base}/stacks/${id}/hosting/restart`, { method: "POST" }).then(ok);
export const undeployHosting = (id: string, wipe = false): Promise<void> =>
  fetch(`${base}/stacks/${id}/hosting/undeploy${wipe ? "?wipe=true" : ""}`, { method: "POST" }).then(() => undefined);
export const updateHosting = (id: string): Promise<import("./model").Deployment> =>
  fetch(`${base}/stacks/${id}/hosting/update`, { method: "POST" }).then(ok).then(d => settle(id, d));
export const checkUpdates = (id: string): Promise<{ images: { image: string; updateAvailable: boolean }[]; anyUpdate: boolean }> =>
  fetch(`${base}/stacks/${id}/hosting/check-updates`, { method: "POST" }).then(ok);
export const execInContainer = (depId: string, container: string, cmd: string): Promise<{ ok: boolean; output: string }> =>
  fetch(`${base}/hosting/${depId}/exec`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ container, cmd }) }).then(ok);
// One-off container from a service's image — reaches a service that crash-loops or is stopped.
export const execFreshContainer = (depId: string, service: string, cmd: string): Promise<{ ok: boolean; output: string }> =>
  fetch(`${base}/hosting/${depId}/exec`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ container: "", service, cmd, fresh: true }) }).then(ok);
export const composeServices = (depId: string): Promise<string[]> => fetch(`${base}/hosting/${depId}/compose-services`).then(ok);
export type DockerfileInfo = { port?: number | null; volumes: string[]; env: { key: string; value: string }[]; suggestedImage?: string | null };
export const gitInspect = (b: { url: string; branch?: string; subdir?: string; authToken?: string }): Promise<{ hasCompose: boolean; hasAppHost: boolean; hasDockerfile?: boolean; name?: string; composeFiles: { path: string; content: string }[]; envFiles?: { path: string; content: string }[]; manifest?: { file: string; app: string; image: string; port: number } | null; dockerfile?: DockerfileInfo | null }> =>
  fetch(`${base}/git/inspect`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(ok);
export const gitImport = (b: { url: string; branch?: string; subdir?: string; name?: string; mode?: string; authToken?: string; files?: string[]; env?: Record<string, string>; services?: string[]; servicePorts?: Record<string, number>; image?: string; port?: number }): Promise<import("./model").Stack> =>
  fetch(`${base}/git/import`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(ok);
export const gitBranches = (url: string, authToken?: string): Promise<{ branches: string[] }> =>
  fetch(`${base}/git/branches`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ url, authToken }) }).then(ok);
export const gitInfo = (stackId: string): Promise<{ url: string; branch?: string | null; subdir?: string | null; webhookPath: string } | null> =>
  fetch(`${base}/stacks/${stackId}/git`).then(r => r.ok ? r.json() : null);
export const gitPull = (stackId: string): Promise<{ stackId: string; redeployed: boolean }> =>
  fetch(`${base}/stacks/${stackId}/git/pull`, { method: "POST" }).then(ok);
export const listVolumes = (depId: string): Promise<{ name: string; sizeMb: number }[]> =>
  fetch(`${base}/hosting/${depId}/volumes`).then(ok);
export const lsVolume = (depId: string, vol: string, path: string): Promise<{ name: string; dir: boolean; size: number }[]> =>
  fetch(`${base}/hosting/${depId}/volumes/${encodeURIComponent(vol)}/ls?path=${encodeURIComponent(path)}`).then(ok);
export const volumeFileUrl = (depId: string, vol: string, path: string, download = false): string =>
  `${base}/hosting/${depId}/volumes/${encodeURIComponent(vol)}/file?path=${encodeURIComponent(path)}${download ? "&download=true" : ""}`;
export const makeVolumeDir = (depId: string, vol: string, path: string): Promise<void> =>
  fetch(`${base}/hosting/${depId}/volumes/${encodeURIComponent(vol)}/dir`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ path }) }).then(okVoid);
export const renameVolumeFile = (depId: string, vol: string, from: string, to: string): Promise<void> =>
  fetch(`${base}/hosting/${depId}/volumes/${encodeURIComponent(vol)}/rename`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ from, to }) }).then(okVoid);
export const uploadVolumeFiles = (depId: string, vol: string, path: string, files: File[]): Promise<{ written: string[] }> => {
  const body = new FormData();
  for (const f of files) body.append("files", f, f.name);
  return fetch(`${base}/hosting/${depId}/volumes/${encodeURIComponent(vol)}/upload?path=${encodeURIComponent(path)}`,
    { method: "POST", body }).then(ok);
};
export const deleteVolumeFile = (depId: string, vol: string, path: string): Promise<void> =>
  fetch(`${base}/hosting/${depId}/volumes/${encodeURIComponent(vol)}/file?path=${encodeURIComponent(path)}`,
    { method: "DELETE" }).then(okVoid);
export const getBackupSettings = (): Promise<{ intervalHours: number; retain: number; lastRun?: string | null }> =>
  fetch(`${base}/hosting/backup-settings`).then(ok);
export const setBackupSettings = (intervalHours: number, retain: number): Promise<void> =>
  fetch(`${base}/hosting/backup-settings`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify({ intervalHours, retain }) }).then(okVoid);
export const backupHosting = (id: string): Promise<{ dir: string | null }> =>
  fetch(`${base}/stacks/${id}/hosting/backup`, { method: "POST" }).then(ok);
export const listBackups = (stackId: string): Promise<import("./model").BackupInfo[]> =>
  fetch(`${base}/stacks/${stackId}/hosting/backups`).then(ok);
export const restoreBackup = (stackId: string, stamp: string): Promise<import("./model").Deployment> =>
  fetch(`${base}/stacks/${stackId}/hosting/backups/${stamp}/restore`, { method: "POST" }).then(ok);
export const deleteBackup = (stackId: string, stamp: string): Promise<void> =>
  fetch(`${base}/stacks/${stackId}/hosting/backups/${stamp}`, { method: "DELETE" }).then(() => undefined);
export const backupDownloadUrl = (stackId: string, stamp: string) => `${base}/stacks/${stackId}/hosting/backups/${stamp}/download`;
export const hostingServices = (depId: string): Promise<import("./model").ServiceStatus[]> =>
  fetch(`${base}/hosting/${depId}/services`).then(ok);
export const hostingLogsUrl = (depId: string) => `${base}/hosting/${depId}/logs`;
export const hostingConfig = (stackId: string): Promise<import("./model").NodeConfig[]> =>
  fetch(`${base}/stacks/${stackId}/hosting/config`).then(ok);
export const reconfigureHosting = (stackId: string, env: Record<string, string[][]>, ports?: import("./model").PortMapping[],
  limits?: import("./model").AppLimits, healthchecks?: import("./model").AppHealthcheck[]): Promise<import("./model").Deployment> =>
  fetch(`${base}/stacks/${stackId}/hosting/reconfigure`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ env, ports, limits, healthchecks }) }).then(ok).then(d => settle(stackId, d));

export const listApiTokens = (): Promise<import("./model").ApiToken[]> => fetch(`${base}/api-tokens`).then(ok);
export const createApiToken = (name: string): Promise<{ token: string; record: import("./model").ApiToken }> =>
  fetch(`${base}/api-tokens`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ name }) }).then(ok);
export const deleteApiToken = (id: string): Promise<void> =>
  fetch(`${base}/api-tokens/${id}`, { method: "DELETE" }).then(() => undefined);

export const dockerImages = (): Promise<import("./model").DockerImage[]> => fetch(`${base}/docker/images`).then(ok);
export const dockerVolumes = (): Promise<import("./model").DockerVolume[]> => fetch(`${base}/docker/volumes`).then(ok);
export const dockerContainers = (): Promise<import("./model").DockerContainer[]> => fetch(`${base}/docker/containers`).then(ok);
export const dockerRemove = (kind: "images" | "containers" | "volumes", id: string): Promise<void> =>
  fetch(`${base}/docker/${kind}/${encodeURIComponent(id)}`, { method: "DELETE" }).then(r => { if (!r.ok) return r.text().then(t => { throw new Error(t || r.statusText); }); });
// Storage: what docker holds, what of it is still wanted, and removing the rest.
export interface StorageItem { kind: string; id: string; name: string; detail: string; bytes: number; reason: string; inUse: boolean; usedBy?: string | null; age?: string | null }
export interface StorageGroup { kind: string; label: string; explain: string; bytes: number; items: StorageItem[] }
export interface StorageReport { totalBytes: number; reclaimableBytes: number; inUseBytes: number; groups: StorageGroup[]; inUse: StorageItem[]; error?: string | null }
export const storageReport = (): Promise<StorageReport> => fetch(`${base}/storage`).then(ok);
export const storageClean = (selected: Record<string, string[]>): Promise<{ removed: number; bytes: number; failed: string[]; report: StorageReport }> =>
  fetch(`${base}/storage/clean`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ selected }) }).then(ok);

export interface StorageAuto { intervalHours: number; kinds: string[]; minAgeDays: number; lastRun?: string | null; lastResult?: string | null }
export const storageAuto = (): Promise<StorageAuto> => fetch(`${base}/storage/auto`).then(ok);
export const setStorageAuto = (b: { intervalHours: number; kinds: string[]; minAgeDays: number }): Promise<void> =>
  fetch(`${base}/storage/auto`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(() => undefined);
export const storageAutoPreview = (): Promise<{ selected: Record<string, string[]>; bytes: number }> =>
  fetch(`${base}/storage/auto/preview`).then(ok);

export const dockerPrune = (kind: "images" | "containers"): Promise<{ log: string }> =>
  fetch(`${base}/docker/prune`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ kind }) }).then(ok);

type NpmSettingsBody = { enabled: boolean; baseUrl: string; email: string; password?: string | null; forwardHost?: string };
export const getNpmSettings = (): Promise<import("./model").NpmSettings> => fetch(`${base}/hosting/npm-settings`).then(ok);
export const setNpmSettings = (b: NpmSettingsBody): Promise<void> =>
  fetch(`${base}/hosting/npm-settings`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(() => undefined);
export const testNpm = (b: NpmSettingsBody): Promise<{ ok: boolean; error?: string | null }> =>
  fetch(`${base}/hosting/npm/test`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(ok);
export interface NotifySettings { webhookUrl: string; telegramToken: string; telegramChat: string }
export const getNotifySettings = (): Promise<NotifySettings> => fetch(`${base}/hosting/notify-settings`).then(ok);
export const setNotifySettings = (b: NotifySettings): Promise<void> =>
  fetch(`${base}/hosting/notify-settings`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(okVoid);
export const testNotify = (b: NotifySettings): Promise<{ ok: boolean; error?: string }> =>
  fetch(`${base}/hosting/notify/test`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(ok);
export const npmConfigured = (): Promise<{ configured: boolean }> => fetch(`${base}/hosting/npm-configured`).then(ok);
export const getDomain = (stackId: string): Promise<import("./model").DomainInfo> =>
  fetch(`${base}/stacks/${stackId}/hosting/domain`).then(ok);
export const setDomain = (stackId: string, b: { id?: number | null; domainNames: string[]; scheme: string; forwardHost: string; forwardPort: number; websockets: boolean; ssl?: boolean; certificateId?: number }): Promise<import("./model").NpmProxyHost> =>
  fetch(`${base}/stacks/${stackId}/hosting/domain`, { method: "PUT", headers: { "content-type": "application/json" }, body: JSON.stringify(b) }).then(ok);
export const deleteDomain = (stackId: string, proxyId: number): Promise<void> =>
  fetch(`${base}/stacks/${stackId}/hosting/domain/${proxyId}`, { method: "DELETE" }).then(r => { if (!r.ok) return r.text().then(t => { throw new Error(t || r.statusText); }); });
export const setDomainEnabled = (stackId: string, proxyId: number, enabled: boolean): Promise<void> =>
  fetch(`${base}/stacks/${stackId}/hosting/domain/${proxyId}/enabled`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ enabled }) }).then(r => { if (!r.ok) return r.text().then(t => { throw new Error(t || r.statusText); }); });

// --- external apps (administrators only) ---
export interface ExternalLimits {
  maxApps: number; cpus: number; memoryMb: number; pids: number; dataMb: number; contextMb: number; imageMb: number; buildMinutes: number;
}
export interface ExternalTokenInfo {
  id: string; name: string; prefix: string; createdAt: string; lastUsed?: string | null; revokedAt?: string | null;
  limits: ExternalLimits; privateOrigins: string[]; targetId?: string | null; target?: string | null; apps: number;
}
// reason: what the last deploy, start or stop said; seen: what the last look at the Docker host found. No revision: nobody can say which runs.
export interface ExternalEnvironmentInfo {
  name: string; state: string; reason?: string | null; seen?: string | null; note?: string | null; wanted: boolean; checkedAt?: string | null; revision?: string | null;
  usedKb?: number | null; dataLimitMb: number; overLimit: boolean; address?: string | null;
}
export interface ExternalAppInfo {
  id: string; externalId: string; name: string; owner: string; tokenId: string; token: string; tokenRevoked: boolean;
  volumes: string[]; projects: string[]; environments: ExternalEnvironmentInfo[];
  hostGone: boolean;   // its Docker host was removed from AspireUI, not: it does not answer
}
// "unknown": the host did not answer, or something it needs is missing, and it may answer otherwise later.
export interface ExternalProbeInfo { target: string; result: "ok" | "no" | "unknown"; reason?: string | null }

const external = `${base}/external-admin`;
export const externalTokens = (): Promise<ExternalTokenInfo[]> => fetch(`${external}/tokens`).then(ok);
export const createExternalToken = (b: { name: string; limits: ExternalLimits; privateOrigins: string[]; targetId: string | null }):
  Promise<{ token: ExternalTokenInfo; secret: string }> => fetch(`${external}/tokens`, json("POST", b)).then(ok);
export const saveExternalToken = (id: string, b: { limits: ExternalLimits; privateOrigins: string[] }): Promise<ExternalTokenInfo> =>
  fetch(`${external}/tokens/${id}`, json("PUT", b)).then(ok);
export const revokeExternalToken = (id: string): Promise<ExternalTokenInfo> => fetch(`${external}/tokens/${id}`, { method: "DELETE" }).then(ok);
export const externalApps = (): Promise<ExternalAppInfo[]> => fetch(`${external}/apps`).then(ok);
export const stopExternalApp = (id: string, environment: string): Promise<ExternalAppInfo> =>
  fetch(`${external}/apps/${id}/${environment}/stop`, { method: "POST" }).then(ok);
export const startExternalApp = (id: string, environment: string): Promise<ExternalAppInfo> =>
  fetch(`${external}/apps/${id}/${environment}/start`, { method: "POST" }).then(ok);
export const removeExternalApp = (id: string, data: boolean): Promise<void> => fetch(`${external}/apps/${id}?data=${data}`, { method: "DELETE" }).then(okVoid);
export const externalAppLogs = (id: string, environment: string, tail: number): Promise<string> =>
  fetch(`${external}/apps/${id}/${environment}/logs?tail=${tail}`).then(async r => {
    if (r.status === 401) onUnauthorized();
    if (!r.ok) await fail(r);
    return r.text();
  });
export const probeExternalHost = (targetId: string): Promise<ExternalProbeInfo> => fetch(`${external}/probe`, json("POST", { targetId })).then(ok);
