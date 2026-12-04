const OPERATOR_STORAGE_KEY = "viewx:operator";

export type AuditLogEntry = {
  id: number;
  timestamp: string;
  createdMs: number;
  ip: string;
  actor: string;
  action: string;
  target: string;
  detail: string;
  status: string;
  userAgent: string;
};

export type AuditLogPage = {
  items: AuditLogEntry[];
  total: number;
  offset: number;
  limit: number;
};

export function getOperatorName(): string {
  try {
    return localStorage.getItem(OPERATOR_STORAGE_KEY)?.trim() ?? "";
  } catch {
    return "";
  }
}

export function setOperatorName(name: string): string {
  const clean = name.trim().slice(0, 100);
  try {
    if (clean) localStorage.setItem(OPERATOR_STORAGE_KEY, clean);
    else localStorage.removeItem(OPERATOR_STORAGE_KEY);
  } catch {
    // Ignore storage errors in restricted browser contexts.
  }
  return clean;
}

export function getAuditHeaders(): Record<string, string> {
  const name = getOperatorName() || "訪客";
  return { "X-ViewX-User": encodeURIComponent(name) };
}

export async function recordSessionEvent(
  action: "login" | "logout" | "visit",
  actor?: string,
  detail?: string,
): Promise<{ ip: string; actor: string; timestamp: string } | null> {
  try {
    const response = await fetch("/api/audit/session", {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        ...getAuditHeaders(),
      },
      body: JSON.stringify({
        action,
        actor: actor ?? (getOperatorName() || "訪客"),
        detail,
      }),
    });
    if (!response.ok) return null;
    return (await response.json()) as {
      ip: string;
      actor: string;
      timestamp: string;
    };
  } catch {
    return null;
  }
}

export function recordAuditEvent(
  action: string,
  target = "",
  detail = "",
  status: "ok" | "error" = "ok",
): void {
  if (typeof fetch !== "function") return;
  void fetch("/api/audit/events", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      ...getAuditHeaders(),
    },
    body: JSON.stringify({ action, target, detail, status }),
  }).catch(() => {});
}

export async function canViewAuditLogs(): Promise<boolean> {
  try {
    const response = await fetch("/api/audit/access");
    if (!response.ok) return false;
    const data = (await response.json()) as { canViewLogs?: boolean };
    return Boolean(data.canViewLogs);
  } catch {
    return false;
  }
}

export async function listAuditLogs(
  filters: Record<string, string | number> = {},
): Promise<AuditLogPage> {
  const query = new URLSearchParams(
    Object.entries(filters)
      .filter(([, value]) => value !== "" && value !== undefined)
      .map(([key, value]) => [key, String(value)]),
  );
  const response = await fetch(`/api/audit/logs?${query}`);
  const data = await response.json();
  if (!response.ok) throw new Error(data.error ?? "無法讀取操作紀錄");
  return data as AuditLogPage;
}
