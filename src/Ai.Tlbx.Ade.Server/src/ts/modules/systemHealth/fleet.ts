export interface HarnessMcpWiring {
  status: string;
  detail: string;
  configPath?: string | null;
  commandPath?: string | null;
  canRepair: boolean;
}

export interface HarnessHealth {
  profile: string;
  name: string;
  protocol: string;
  installed: boolean;
  executablePath?: string | null;
  otherExecutablePaths?: string[];
  installedVersion?: string | null;
  latestVersion?: string | null;
  updateAvailable: boolean;
  updateCommand?: string | null;
  dependencyIssue?: string | null;
  mcp: HarnessMcpWiring;
}

export interface SystemHealthReport {
  overallStatus: string;
  tlbxVersion: string;
  tlbxLauncherPath: string;
  tlbxUpdateAvailable: boolean;
  tlbxLatestVersion?: string | null;
  workspace?: string | null;
  checkedAtUtc: string;
  harnesses: HarnessHealth[];
}

export interface SystemHealthRepairResponse {
  success: boolean;
  message: string;
  configPath?: string | null;
  backupPath?: string | null;
  report?: SystemHealthReport | null;
}

export interface SystemHealthUpdateResponse {
  success: boolean;
  message: string;
  command?: string | null;
  output?: string | null;
  beforeVersion?: string | null;
  afterVersion?: string | null;
  executablePath?: string | null;
  versionUnchanged?: boolean;
  report?: SystemHealthReport | null;
}

export type HealthSeverity = 'healthy' | 'warning' | 'error';

export interface FleetDeviceHealth {
  deviceId: string;
  isLocal: boolean;
  name: string;
  os: string | null;
  online: boolean;
  version: string | null;
  report: SystemHealthReport | null;
  error: string | null;
  loading: boolean;
}

export interface DeviceActionSummary {
  repairCount: number;
  updateCount: number;
  total: number;
}

interface ScopePeerSummary {
  nodeId: string;
  name: string;
  os: string | null;
  version: string | null;
  online: boolean;
}

interface ScopePeersResponse {
  enrolled?: boolean;
  localName?: string | null;
  localOs?: string | null;
  peers?: ScopePeerSummary[];
}

export const LOCAL_DEVICE_ID = 'local';
const REMOTE_HEALTH_TIMEOUT_MS = 15_000;

export function isMcpProblem(status: string): boolean {
  return (
    status === 'broken' ||
    status === 'outdated' ||
    status === 'warning' ||
    status === 'not_configured'
  );
}

export function canRepairHarnessMcp(harness: HarnessHealth): boolean {
  return harness.mcp.canRepair && harness.mcp.status !== 'ok' && harness.mcp.status !== 'auto';
}

export function canUpdateHarness(harness: HarnessHealth): boolean {
  return harness.installed && harness.updateAvailable && Boolean(harness.updateCommand);
}

export function canUpdateTlbx(device: FleetDeviceHealth): boolean {
  return device.online && Boolean(device.report?.tlbxUpdateAvailable);
}

export function computeDeviceSeverity(device: FleetDeviceHealth): HealthSeverity {
  if (!device.online) return 'healthy';
  if (device.error) return 'error';
  const report = device.report;
  if (!report) return 'healthy';

  if (
    report.overallStatus === 'error' ||
    report.harnesses.some(
      (h) => h.installed && (isMcpProblem(h.mcp.status) || Boolean(h.dependencyIssue)),
    )
  ) {
    return 'error';
  }
  if (
    report.overallStatus === 'warning' ||
    report.tlbxUpdateAvailable ||
    report.harnesses.some((h) => h.installed && h.updateAvailable)
  ) {
    return 'warning';
  }
  return 'healthy';
}

export function computeFleetSeverity(devices: ReadonlyArray<FleetDeviceHealth>): HealthSeverity {
  let hasWarning = false;
  for (const device of devices) {
    const severity = computeDeviceSeverity(device);
    if (severity === 'error') return 'error';
    if (severity === 'warning') hasWarning = true;
  }
  return hasWarning ? 'warning' : 'healthy';
}

export function summarizeDeviceHarnessActions(device: FleetDeviceHealth): DeviceActionSummary {
  let repairCount = 0;
  let updateCount = 0;
  for (const harness of device.report?.harnesses ?? []) {
    if (canRepairHarnessMcp(harness)) repairCount += 1;
    if (canUpdateHarness(harness)) updateCount += 1;
  }
  return { repairCount, updateCount, total: repairCount + updateCount };
}

export function summarizeDeviceActions(device: FleetDeviceHealth): DeviceActionSummary {
  const harnesses = summarizeDeviceHarnessActions(device);
  const tlbxUpdate = canUpdateTlbx(device) ? 1 : 0;
  return {
    repairCount: harnesses.repairCount,
    updateCount: harnesses.updateCount + tlbxUpdate,
    total: harnesses.total + tlbxUpdate,
  };
}

export function summarizeFleetActions(
  devices: ReadonlyArray<FleetDeviceHealth>,
): DeviceActionSummary {
  let repairCount = 0;
  let updateCount = 0;
  for (const device of devices) {
    if (!device.online) continue;
    const summary = summarizeDeviceActions(device);
    repairCount += summary.repairCount;
    updateCount += summary.updateCount;
  }
  return { repairCount, updateCount, total: repairCount + updateCount };
}

export function formatFleetActionLabel(
  summary: DeviceActionSummary,
  scope: 'fleet' | 'device',
): string {
  const target = scope === 'fleet' ? 'Fleet' : 'All';
  if (summary.repairCount > 0 && summary.updateCount > 0) {
    return `Repair & Update ${target} (${summary.total})`;
  }
  if (summary.repairCount > 0) {
    return `Repair ${target} (${summary.repairCount})`;
  }
  return `Update ${target} (${summary.updateCount})`;
}

export function deviceApiUrl(deviceId: string, apiPath: string): string {
  if (deviceId === LOCAL_DEVICE_ID) return apiPath;
  return `/api/connect/v3/peer-proxy/${encodeURIComponent(deviceId)}${apiPath}`;
}

export async function fetchSwarmTopology(): Promise<{
  localName: string;
  localOs: string | null;
  peers: ScopePeerSummary[];
}> {
  try {
    const res = await fetch('/api/connect/v3/peers', {
      credentials: 'same-origin',
      cache: 'no-store',
    });
    if (!res.ok) return { localName: '', localOs: null, peers: [] };
    const data = (await res.json()) as ScopePeersResponse;
    const peers = data.enrolled && Array.isArray(data.peers) ? data.peers : [];
    return {
      localName: data.localName?.trim() ?? '',
      localOs: data.localOs ?? null,
      peers,
    };
  } catch {
    return { localName: '', localOs: null, peers: [] };
  }
}

export async function fetchDeviceHealthReport(
  deviceId: string,
  workspace: string | null,
  refresh: boolean,
): Promise<{ report: SystemHealthReport | null; error: string | null }> {
  const params = new URLSearchParams();
  if (deviceId === LOCAL_DEVICE_ID && workspace) params.set('workspace', workspace);
  if (refresh) params.set('refresh', 'true');
  const qs = params.toString();
  const path = qs ? `/api/system-health?${qs}` : '/api/system-health';
  const url = deviceApiUrl(deviceId, path);

  const controller = deviceId === LOCAL_DEVICE_ID ? null : new AbortController();
  const timer = controller
    ? window.setTimeout(() => {
        controller.abort();
      }, REMOTE_HEALTH_TIMEOUT_MS)
    : null;

  try {
    const res = await fetch(url, {
      credentials: 'same-origin',
      cache: 'no-store',
      ...(controller ? { signal: controller.signal } : {}),
    });
    if (!res.ok) {
      return { report: null, error: `Health check failed (HTTP ${res.status}).` };
    }
    const report = (await res.json()) as SystemHealthReport;
    return { report, error: null };
  } catch (err) {
    if (err instanceof DOMException && err.name === 'AbortError') {
      return { report: null, error: 'Timed out contacting peer.' };
    }
    return {
      report: null,
      error: err instanceof Error ? err.message : 'Could not reach device.',
    };
  } finally {
    if (timer !== null) window.clearTimeout(timer);
  }
}
