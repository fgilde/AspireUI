import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import {
  ActionIcon, Alert, Badge, Button, Card, Center, Checkbox, Code, Group, Loader, Menu, Modal, NumberInput, ScrollArea,
  Select, SimpleGrid, Spoiler, Stack as MStack, Table, Text, TextInput, Textarea, Tooltip,
} from "@mantine/core";
import {
  IconAlertCircle, IconAlertTriangle, IconBan, IconBox, IconCheck, IconCopy, IconDots, IconFileText, IconKey, IconPencil, IconPlayerPlay,
  IconPlayerStop, IconPlus, IconRefresh, IconShieldCheck, IconTrash,
} from "@tabler/icons-react";
import { PageShell } from "../components/PageShell";
import { useTitle } from "../useTitle";
import * as api from "../api";
import type { ExternalAppInfo, ExternalEnvironmentInfo, ExternalLimits, ExternalProbeInfo, ExternalTokenInfo } from "../api";
import type { DeployTarget } from "../model";
import { confirmAction, toastErr, toastOk } from "../ui";

const DEFAULTS: ExternalLimits = { maxApps: 20, cpus: 0.5, memoryMb: 512, pids: 128, dataMb: 1024, contextMb: 50, imageMb: 1024, buildMinutes: 10 };

const LIMITS: { key: keyof ExternalLimits; label: string; suffix?: string; min: number; step?: number }[] = [
  { key: "maxApps", label: "Apps", min: 0 },
  { key: "cpus", label: "CPUs", min: 0.01, step: 0.25 },
  { key: "memoryMb", label: "Memory", suffix: " MB", min: 6, step: 64 },
  { key: "pids", label: "Processes", min: 1 },
  { key: "dataMb", label: "Data", suffix: " MB", min: 1, step: 128 },
  { key: "contextMb", label: "Upload per build", suffix: " MB", min: 1 },
  { key: "imageMb", label: "Image size", suffix: " MB", min: 1, step: 128 },
  { key: "buildMinutes", label: "Time per build", suffix: " min", min: 1 },
];

const STATE_COLOR: Record<string, string> = { running: "green", unhealthy: "orange", deploying: "blue", stopped: "gray", failed: "red" };
const MAY_RETURN = "The application that owns it may start or deploy it again.";
const LOG_LINES = 200;   // as the other logs here

const when = (at?: string | null) => (at ? new Date(at).toLocaleString() : "never");
const used = (kb: number) => (kb < 10240 ? (kb / 1024).toFixed(1) : Math.round(kb / 1024).toString());

function Section({ icon, title, text, action, children }: { icon: ReactNode; title: string; text: string; action?: ReactNode; children: ReactNode }) {
  return (
    <Card withBorder radius="md" padding="md">
      <Group justify="space-between" align="flex-start" mb="sm">
        <Group gap="sm" wrap="nowrap" align="flex-start" style={{ flex: "1 1 260px", minWidth: 0 }}>
          <span style={{ flexShrink: 0, lineHeight: 0 }}>{icon}</span>
          <div>
            <Text fw={600} component="h2" fz="md" m={0}>{title}</Text>
            <Text size="xs" c="dimmed">{text}</Text>
          </div>
        </Group>
        {action}
      </Group>
      {children}
    </Card>
  );
}

export function ExternalApps() {
  useTitle("External apps");
  const [tokens, setTokens] = useState<ExternalTokenInfo[] | null>(null);
  const [apps, setApps] = useState<ExternalAppInfo[]>([]);
  const [targets, setTargets] = useState<DeployTarget[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);

  const [form, setForm] = useState<ExternalTokenInfo | "new" | null>(null);
  const [secret, setSecret] = useState<{ name: string; value: string } | null>(null);
  const [removing, setRemoving] = useState<ExternalAppInfo | null>(null);
  const [logsOf, setLogsOf] = useState<{ app: ExternalAppInfo; environment: string } | null>(null);

  const load = useCallback(async () => {
    setLoading(true);
    try {
      const [t, a, h] = await Promise.all([api.externalTokens(), api.externalApps(), api.listTargets()]);
      setTokens(t); setApps(a); setTargets(h.filter(x => x.compose)); setError(null);
    } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
    finally { setLoading(false); }
  }, []);
  // The server looks at the containers every ten seconds; asking it costs no question to Docker.
  useEffect(() => {
    load();
    const again = window.setInterval(() => { if (!document.hidden) load(); }, 10_000);
    return () => window.clearInterval(again);
  }, [load]);

  // Which row waits for an answer; stopping can take half a minute.
  const [busy, setBusy] = useState<string[]>([]);
  const act = async (what: () => Promise<unknown>, done: string, failed: string, row: string) => {
    setBusy(b => [...b, row]);
    try { await what(); toastOk(done); }
    catch (e) { toastErr(e, failed); }
    await load();
    setBusy(b => b.filter(x => x !== row));
  };

  const revoke = async (t: ExternalTokenInfo) => {
    const running = t.apps === 1 ? "Its app goes on running, and you can stop and remove it here. "
      : t.apps ? `Its ${t.apps} apps go on running, and you can stop and remove them here. ` : "";
    if (await confirmAction(`Revoke the token "${t.name}"?`,
      `The application that uses it is locked out at once, and nobody reaches its apps through AspireUI any more, except over connections that are open already. ${running}This cannot be undone here.`, "Revoke"))
      await act(() => api.revokeExternalToken(t.id), t.apps ? `The token is revoked. Its app${t.apps === 1 ? " goes" : "s go"} on running.` : "The token is revoked.", "The token was not revoked", t.id);
  };

  const stop = async (a: ExternalAppInfo, e: ExternalEnvironmentInfo) => {
    if (await confirmAction(`Stop "${a.name}" (${e.name})?`,
      (e.state === "stopped" ? "It does not run now, and AspireUI will not start it again by itself. " : "") + (a.tokenRevoked ? "Its token is revoked, so nobody can start it again. Its data stays." : `${MAY_RETURN} Its data stays.`), "Stop"))
      await act(() => api.stopExternalApp(a.id, e.name), `${a.name} is stopped`, "The app was not stopped", a.id + e.name);
  };

  return (
    <PageShell title="External apps" actions={
      <Tooltip label="Read it again" withArrow>
        <ActionIcon variant="default" onClick={load} loading={loading && !tokens} aria-label="Refresh"><IconRefresh size={16} /></ActionIcon>
      </Tooltip>
    }>
      {!tokens && !error && <Center py={60}><Loader aria-label="Loading" /></Center>}

      {error && (
        <Alert color="red" icon={<IconAlertCircle size={16} />} mb="lg" title={tokens ? "This list may be out of date" : "External apps could not be loaded"}>
          <Text size="sm" mb="xs">{error}</Text>
          <Button size="xs" variant="light" color="red" onClick={load} loading={loading}>Try again</Button>
        </Alert>
      )}

      {tokens && (
        <MStack gap="lg">
          <Section icon={<IconKey size={17} />} title="Tokens"
            text="Each belongs to one application, which builds and runs apps of its own here. It opens nothing else in AspireUI."
            action={tokens.length > 0 && <Button size="xs" leftSection={<IconPlus size={14} />} onClick={() => setForm("new")}>New token</Button>}>
            {tokens.length === 0 ? (
              <Center py="lg">
                <MStack align="center" gap="sm">
                  <Text size="sm" ta="center">No token yet. An application needs one to deploy apps here.</Text>
                  <Button leftSection={<IconPlus size={16} />} onClick={() => setForm("new")}>New token</Button>
                </MStack>
              </Center>
            ) : (
              <Table.ScrollContainer minWidth={820}>
                <Table verticalSpacing="xs" fz="sm">
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>Name</Table.Th><Table.Th>Apps</Table.Th><Table.Th><Tooltip label="live and preview have them each" withArrow><span>Limits per environment</span></Tooltip></Table.Th><Table.Th>Private origins</Table.Th>
                      <Table.Th>Docker host</Table.Th><Table.Th>Last used</Table.Th><Table.Th aria-label="Actions" />
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {tokens.map(t => (
                      <Table.Tr key={t.id}>
                        <Table.Td maw={220}>
                          <Group gap={6} wrap="nowrap">
                            <Text size="sm" truncate title={t.name}>{t.name}</Text>
                            {t.revokedAt && <Badge size="sm" color="red" variant="light" style={{ flexShrink: 0 }}>Revoked</Badge>}
                          </Group>
                          <Text size="xs" c="dimmed" ff="monospace">{t.prefix}…</Text>
                        </Table.Td>
                        <Table.Td style={{ whiteSpace: "nowrap" }}>{t.apps} of {t.limits.maxApps}</Table.Td>
                        <Table.Td>
                          <Text size="sm">{t.limits.cpus} CPU · {t.limits.memoryMb} MB memory</Text>
                          <Text size="xs" c="dimmed">{t.limits.dataMb} MB data · {t.limits.pids} processes</Text>
                        </Table.Td>
                        <Table.Td>
                          {t.privateOrigins.length === 0 ? <Text size="sm" c="dimmed">none</Text>
                            : t.privateOrigins.map(o => <Text key={o} size="xs" ff="monospace">{o}</Text>)}
                        </Table.Td>
                        <Table.Td>{t.target ?? <Text size="sm" c="red">gone</Text>}</Table.Td>
                        <Table.Td><Text size="xs" c="dimmed">{when(t.lastUsed)}</Text></Table.Td>
                        <Table.Td w={40}>
                          {!t.revokedAt && (
                            <Menu position="bottom-end" withArrow>
                              <Menu.Target><ActionIcon variant="subtle" color="gray" loading={busy.includes(t.id)} aria-label={`Actions for the token ${t.name}`}><IconDots size={16} /></ActionIcon></Menu.Target>
                              <Menu.Dropdown>
                                <Menu.Item leftSection={<IconPencil size={14} />} onClick={() => setForm(t)}>Limits and private origins…</Menu.Item>
                                <Menu.Divider />
                                <Menu.Item color="red" leftSection={<IconBan size={14} />} onClick={() => revoke(t)}>Revoke…</Menu.Item>
                              </Menu.Dropdown>
                            </Menu>
                          )}
                        </Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              </Table.ScrollContainer>
            )}
            {tokens.some(t => t.revokedAt) && (
              <Text size="xs" c="dimmed" mt="xs">
                The apps of a revoked token go on running, but no new request reaches them through AspireUI. A connection that was open goes on until it
                ends or you stop the app. The token leaves this list with its last app.
              </Text>
            )}
          </Section>

          <Section icon={<IconBox size={17} />} title="Apps"
            text="What the applications run here. You can stop, start and remove an app and read its log; everything else is up to the application it belongs to.">
            {apps.length === 0 ? (
              <Text size="sm" c="dimmed" ta="center" py="lg">
                {tokens.some(t => !t.revokedAt) ? "No app yet. It appears here as soon as an application makes one." : "No app yet. First an application needs a token."}
              </Text>
            ) : (
              <Table.ScrollContainer minWidth={1120}>
                <Table verticalSpacing="xs" fz="sm">
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>App</Table.Th><Table.Th>Environment</Table.Th><Table.Th>State</Table.Th><Table.Th>Owner</Table.Th><Table.Th>Token</Table.Th>
                      <Table.Th>Data</Table.Th><Table.Th>Version</Table.Th>
                      <Table.Th><Tooltip label="Its gateway answers there, and only to AspireUI" withArrow><span>Address</span></Tooltip></Table.Th><Table.Th aria-label="Actions" />
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {apps.flatMap(a => (a.environments.length ? a.environments : [null]).map(e => (
                      <Table.Tr key={a.id + (e?.name ?? "")}>
                        <Table.Td maw={190}>
                          <Text size="sm" truncate title={a.name}>{a.name}</Text>
                          <Text size="xs" c="dimmed" ff="monospace" truncate title={a.externalId}>{a.externalId}</Text>
                        </Table.Td>
                        <Table.Td>{e?.name ?? <Text size="sm" c="dimmed">none</Text>}</Table.Td>
                        <Table.Td miw={230} maw={340}>{e ? <State e={e} /> : <Text size="sm" c="dimmed">not deployed</Text>}
                          {e?.state === "stopped" && e.wanted && !a.hostGone && (
                            <Text size="xs" mt={4}>It starts again the next time AspireUI starts. To prevent that, stop it here.</Text>
                          )}
                          {a.hostGone && <Text size="xs" mt={4}>Its Docker host was removed from AspireUI, so it cannot be stopped or started here. What runs there goes on.</Text>}
                        </Table.Td>
                        <Table.Td maw={170}><Text size="sm" truncate title={a.owner}>{a.owner}</Text></Table.Td>
                        <Table.Td maw={150}>
                          <Text size="sm" truncate title={a.token}>{a.token}</Text>
                          {a.tokenRevoked && <Badge size="sm" color="red" variant="light">Revoked</Badge>}
                        </Table.Td>
                        <Table.Td style={{ whiteSpace: "nowrap" }}>
                          {e && <>
                            <Text size="sm" c={e.overLimit ? "red" : undefined}>{e.usedKb == null ? "not measured" : `${used(e.usedKb)} MB`}</Text>
                            <Text size="xs" c="dimmed">of {e.dataLimitMb} MB</Text>
                          </>}
                        </Table.Td>
                        <Table.Td>{e && (e.revision ? <Text size="xs" ff="monospace" title={e.revision}>{e.revision.slice(0, 12)}</Text>
                          : <Text size="xs" c="dimmed" title="A deploy was cut off, and what runs is neither the version it was for nor the one before">unknown</Text>)}</Table.Td>
                        <Table.Td><Text size="xs" ff="monospace" style={{ whiteSpace: "nowrap" }}>{e?.address}</Text></Table.Td>
                        <Table.Td w={40}>
                          <Menu position="bottom-end" withArrow>
                            <Menu.Target>
                              <ActionIcon variant="subtle" color="gray" loading={busy.includes(a.id + (e?.name ?? ""))} aria-label={`Actions for ${a.name}${e ? ` (${e.name})` : ""}`}><IconDots size={16} /></ActionIcon>
                            </Menu.Target>
                            <Menu.Dropdown>
                              {e && !a.hostGone && <>
                                <Menu.Item leftSection={<IconFileText size={14} />} onClick={() => setLogsOf({ app: a, environment: e.name })}>Logs</Menu.Item>
                                {(e.state === "stopped" || e.state === "failed") && (
                                  <Menu.Item leftSection={<IconPlayerPlay size={14} />} disabled={a.tokenRevoked}
                                    onClick={() => act(() => api.startExternalApp(a.id, e.name), `${a.name} is starting`, "The app was not started", a.id + e.name)}>Start</Menu.Item>
                                )}
                                {(e.state !== "stopped" || e.wanted) && <Menu.Item leftSection={<IconPlayerStop size={14} />} onClick={() => stop(a, e)}>Stop…</Menu.Item>}
                                <Menu.Divider />
                              </>}
                              <Menu.Item color="red" leftSection={<IconTrash size={14} />} onClick={() => setRemoving(a)}>Remove the app…</Menu.Item>
                            </Menu.Dropdown>
                          </Menu>
                        </Table.Td>
                      </Table.Tr>
                    )))}
                  </Table.Tbody>
                </Table>
              </Table.ScrollContainer>
            )}
          </Section>

          <Probe targets={targets} />
        </MStack>
      )}

      {form && <TokenForm token={form === "new" ? null : form} targets={targets} onClose={() => setForm(null)}
        onSaved={made => { setForm(null); if (made) setSecret(made); load(); }} />}
      {secret && <NewSecret name={secret.name} value={secret.value} onClose={() => setSecret(null)} />}
      {removing && <RemoveApp app={removing} onClose={() => setRemoving(null)} onRemoved={() => { setRemoving(null); load(); }} />}
      {logsOf && <Logs app={logsOf.app} environment={logsOf.environment} onClose={() => setLogsOf(null)} />}
    </PageShell>
  );
}

// The words of the docs. The reason may end with lines of the app's log: text, and as long as it is.
function State({ e }: { e: ExternalEnvironmentInfo }) {
  return (
    <>
      <Badge color={STATE_COLOR[e.state] ?? "gray"} variant="light">{e.state}</Badge>
      {e.reason && (
        <Spoiler maxHeight={54} showLabel="Show all" hideLabel="Show less" mt={4} styles={{ control: { fontSize: "var(--mantine-font-size-xs)" } }}>
          <Text size="xs" c="dimmed" style={{ whiteSpace: "pre-wrap", overflowWrap: "anywhere" }}>{e.reason}</Text>
        </Spoiler>
      )}
      {e.seen && <Text size="xs" mt={4}>{e.seen}</Text>}
      {e.note && (
        <Group gap={4} wrap="nowrap" align="flex-start" mt={4}>
          <IconAlertTriangle size={13} color="var(--mantine-color-orange-6)" style={{ flexShrink: 0, marginTop: 2 }} />
          <Text size="xs">{e.note}</Text>
        </Group>
      )}
    </>
  );
}

// Its only copy in the page: gone when the dialog closes.
function NewSecret({ name, value, onClose }: { name: string; value: string; onClose: () => void }) {
  const [copied, setCopied] = useState<"yes" | "no" | null>(null);
  const text = useRef<HTMLElement>(null);
  // Browsers have a clipboard for pages over https and on this computer only. Without one the text is selected, for Ctrl+C.
  const copy = async () => {
    try { await navigator.clipboard.writeText(value); setCopied("yes"); }
    catch {
      if (text.current) window.getSelection()?.selectAllChildren(text.current);
      setCopied("no");
    }
  };
  return (
    <Modal opened onClose={onClose} title={`The token "${name}"`} centered size="lg" closeOnClickOutside={false} closeOnEscape={false}>
      <MStack gap="md">
        <Alert color="yellow" variant="light" icon={<IconAlertTriangle size={16} />}>Copy it now. It cannot be shown again.</Alert>
        <Code block ref={text} style={{ whiteSpace: "pre-wrap", wordBreak: "break-all" }}>{value}</Code>
        {copied === "no" && <Text size="sm" role="status">The browser does not let this page copy. The token is selected: press Ctrl+C.</Text>}
        <Text size="sm" c="dimmed">The application sends it in the header <Code>X-AspireUI-Token</Code>.</Text>
        <Group justify="flex-end">
          <Button variant="light" leftSection={copied === "yes" ? <IconCheck size={16} /> : <IconCopy size={16} />} onClick={copy}>{copied === "yes" ? "Copied" : "Copy"}</Button>
          <Button onClick={onClose}>Done</Button>
        </Group>
      </MStack>
    </Modal>
  );
}

function TokenForm({ token, targets, onClose, onSaved }: {
  token: ExternalTokenInfo | null; targets: DeployTarget[]; onClose: () => void; onSaved: (made: { name: string; value: string } | null) => void;
}) {
  const [name, setName] = useState("");
  const [targetId, setTargetId] = useState<string | null>(targets.find(t => t.isLocal)?.id ?? null);
  const [limits, setLimits] = useState<Record<keyof ExternalLimits, number | string>>(token?.limits ?? DEFAULTS);
  const [origins, setOrigins] = useState((token?.privateOrigins ?? []).join("\n"));
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const save = async () => {
    setError(null);
    if (!token && !name.trim()) { setError("Give the token a name."); return; }
    const empty = LIMITS.find(l => limits[l.key] === "");
    if (empty) { setError(`"${empty.label}" is empty.`); return; }
    const body = { limits: limits as ExternalLimits, privateOrigins: origins.split(/\s+/).filter(Boolean) };
    setBusy(true);
    try {
      if (token) { await api.saveExternalToken(token.id, body); toastOk("Saved"); onSaved(null); }
      else {
        const made = await api.createExternalToken({ ...body, name: name.trim(), targetId });
        onSaved({ name: made.token.name, value: made.secret });
      }
    } catch (e) { setError(e instanceof Error ? e.message : String(e)); setBusy(false); }
  };

  return (
    <Modal opened onClose={onClose} title={token ? `Limits of "${token.name}"` : "New token"} centered size="lg">
      <MStack gap="md">
        {!token && (
          <SimpleGrid cols={{ base: 1, xs: 2 }}>
            <TextInput label="Name" description="The application it is for" value={name} onChange={e => setName(e.currentTarget.value)} data-autofocus />
            <Select label="Docker host" description="Where its apps run. It stays as it is." allowDeselect={false} value={targetId} onChange={setTargetId}
              data={targets.map(t => ({ value: t.id, label: t.name }))} />
          </SimpleGrid>
        )}
        <SimpleGrid cols={{ base: 2, xs: 4 }}>
          {LIMITS.map(l => (
            <NumberInput key={l.key} label={l.label} suffix={l.suffix} min={l.min} step={l.step ?? 1} allowDecimal={l.key === "cpus"}
              value={limits[l.key]} onChange={v => setLimits(old => ({ ...old, [l.key]: v }))} />
          ))}
        </SimpleGrid>
        <Text size="xs" c="dimmed">CPUs, memory, processes and data count for each environment of an app: with a preview it can use twice as much.</Text>
        {token && (
          <Text size="xs" c="dimmed">
            Lower limits count from the next deploy or start of an app, or from the next build. The data limit is the exception: it counts
            at the next measurement, so an app that keeps more is stopped within about five minutes.
          </Text>
        )}
        <Textarea label="Private origins" autosize minRows={2} maxRows={6} value={origins} onChange={e => setOrigins(e.currentTarget.value)}
          placeholder={"http://192.168.1.5:8080"}
          description="Addresses in your own network that apps of this token may reach when their deploy asks for them. One on a line, empty for none." />
        {token && token.privateOrigins.length > 0 && (
          <Text size="xs" c="dimmed">An app that runs keeps an origin you take away until it is deployed or started again.</Text>
        )}
        {error && <Alert color="red" icon={<IconAlertCircle size={16} />}>{error}</Alert>}
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>Cancel</Button>
          <Button onClick={save} loading={busy}>{token ? "Save" : "Make the token"}</Button>
        </Group>
      </MStack>
    </Modal>
  );
}

function RemoveApp({ app, onClose, onRemoved }: { app: ExternalAppInfo; onClose: () => void; onRemoved: () => void }) {
  const [data, setData] = useState(false);
  const [busy, setBusy] = useState(false);
  const remove = async () => {
    setBusy(true);
    try { await api.removeExternalApp(app.id, data); toastOk(app.hostGone ? `The records of ${app.name} are removed` : `${app.name} is removed`); onRemoved(); }
    catch (e) { toastErr(e, "The app was not removed"); setBusy(false); }
  };
  return (
    <Modal opened onClose={onClose} title={`Remove "${app.name}"?`} centered size="lg">
      <MStack gap="md">
        {app.hostGone ? <>
          <Text size="sm">
            Its Docker host was removed from AspireUI, which cannot reach it any more. So only the records here go: the app, its environments and its builds.
          </Text>
          <Alert color="yellow" variant="light" icon={<IconAlertTriangle size={16} />}>
            Its containers, networks, images and data stay on that host, and what runs there goes on. Remove them there with Docker. They belong
            to the Compose projects {app.projects.map((p, i) => <span key={p}>{i > 0 && " and "}<Code>{p}</Code></span>)}, as far as they exist.
          </Alert>
        </> : <>
        <Text size="sm">
          Its containers, networks, images and builds go, live and preview, and what AspireUI knows about it.{" "}
          {app.tokenRevoked ? "Its token is revoked, so it does not come back." : "The application that owns it may deploy it again, as a new app."}
        </Text>
        <Checkbox color="red" checked={data} onChange={e => setData(e.currentTarget.checked)} label="Delete its data too"
          description="Everything the app has stored in /data, live and preview" />
        {data ? (
          <Alert color="red" icon={<IconAlertCircle size={16} />}>What the app has stored is lost for good. AspireUI keeps no copy of it.</Alert>
        ) : (
          <Text size="sm" c="dimmed">
            Its data stays on the Docker host in {app.volumes.map((v, i) => <span key={v}>{i > 0 && " and "}<Code>{v}</Code></span>)}, as far as they exist.
            No app gets it back by itself, also not the same one deployed again; you remove it with Docker.
          </Text>
        )}
        </>}
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>Cancel</Button>
          <Button color="red" loading={busy} leftSection={<IconTrash size={16} />} onClick={remove}>{app.hostGone ? "Remove the records" : data ? "Remove with its data" : "Remove"}</Button>
        </Group>
      </MStack>
    </Modal>
  );
}

function Logs({ app, environment, onClose }: { app: ExternalAppInfo; environment: string; onClose: () => void }) {
  const [text, setText] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const load = useCallback(() => {
    setText(null); setError(null);
    api.externalAppLogs(app.id, environment, LOG_LINES).then(setText).catch(e => setError(e instanceof Error ? e.message : String(e)));
  }, [app.id, environment]);
  useEffect(() => { load(); }, [load]);
  return (
    <Modal opened onClose={onClose} title={`Log of "${app.name}" (${environment})`} size="xl" centered>
      <Group justify="space-between" mb="xs">
        <Text size="xs" c="dimmed">The last {LOG_LINES} lines the app wrote</Text>
        <Button size="compact-xs" variant="light" leftSection={<IconRefresh size={13} />} onClick={load} loading={text === null && !error}>Read again</Button>
      </Group>
      {error ? (
        <Alert color="red" icon={<IconAlertCircle size={16} />}>
          <Text size="sm" mb="xs">{error}</Text>
          <Button size="xs" variant="light" color="red" onClick={load}>Try again</Button>
        </Alert>
      ) : text === null ? <Center py="xl"><Loader size="sm" aria-label="Loading" /></Center>
        : text === "" ? <Text size="sm" c="dimmed" ta="center" py="xl">The app has written nothing.</Text>
        : <ScrollArea.Autosize mah={460} type="auto"><Code block>{text}</Code></ScrollArea.Autosize>}
    </Modal>
  );
}

const PROBE: Record<ExternalProbeInfo["result"], { color: string; title: (host: string) => string }> = {
  ok: { color: "green", title: h => `"${h}" qualifies` },
  no: { color: "red", title: h => `"${h}" does not qualify` },
  unknown: { color: "yellow", title: h => `"${h}" could not be checked to the end` },
};

function Probe({ targets }: { targets: DeployTarget[] }) {
  const [targetId, setTargetId] = useState<string | null>(null);
  const [said, setSaid] = useState<ExternalProbeInfo | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const picked = targetId ?? targets.find(t => t.isLocal)?.id ?? targets[0]?.id ?? null;
  const check = async () => {
    setBusy(true); setSaid(null); setError(null);
    try { setSaid(await api.probeExternalHost(picked!)); }
    catch (e) { setError(e instanceof Error ? e.message : String(e)); }
    finally { setBusy(false); }
  };
  return (
    <Section icon={<IconShieldCheck size={17} />} title="Can a Docker host keep apps apart?"
      text="Tries it with a few small containers in a network of their own and removes them again. Without a yes nothing is built or started there.">
      <MStack gap="sm">
        <Group align="flex-end" gap="sm">
          <Select label="Docker host" value={picked} onChange={v => { setTargetId(v); setSaid(null); setError(null); }} allowDeselect={false} disabled={busy}
            data={targets.map(t => ({ value: t.id, label: t.name }))} />
          <Button variant="light" onClick={check} loading={busy} disabled={!picked}>Check</Button>
        </Group>
        <div aria-live="polite">
          {busy && <Text size="sm" c="dimmed">This can take a minute the first time, when the images are pulled.</Text>}
          {said && <Alert color={PROBE[said.result].color} title={PROBE[said.result].title(said.target)}
            icon={said.result === "ok" ? <IconCheck size={16} /> : <IconAlertCircle size={16} />}>
            {said.result === "ok" ? "Apps can be built and run there." : said.reason}
          </Alert>}
          {error && <Alert color="red" icon={<IconAlertCircle size={16} />} title="The check did not run">{error}</Alert>}
        </div>
      </MStack>
    </Section>
  );
}
