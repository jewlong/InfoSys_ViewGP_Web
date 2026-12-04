import { useCallback, useEffect, useState } from "react";
import { LogIn, LogOut, RefreshCw, ShieldCheck } from "lucide-react";
import { useEditorContext } from "../../context/EditorContext";
import { listAuditLogs, type AuditLogEntry } from "../../services/auditLog";
import { ManagementDialog } from "./ManagementDialog";

const ACTION_LABELS: Record<string, string> = {
  visit: "開啟系統",
  login: "登入 / 切換",
  logout: "登出",
  project_open: "開啟專案",
  project_save: "儲存專案",
  project_restore: "還原版本",
  version_label: "版本標註",
  alarm_prune: "清理警報",
  backup_download: "下載備份",
  comm_test: "連線測試",
  comm_start: "啟動通訊",
  comm_end: "結束通訊",
  comm_write: "寫入設備",
  mode_start: "執行 / 預覽",
  mode_stop: "結束執行",
  element_add: "新增元件",
  element_delete: "刪除元件",
  screen_add: "新增畫面",
  screen_delete: "刪除畫面",
  hmi_action: "HMI 按鈕動作",
  hmi_input: "HMI 數值輸入",
};

export function AuditLogDialog() {
  const { operatorName, canViewAuditLogs, loginOperator, logoutOperator, notify } =
    useEditorContext();
  const [nameDraft, setNameDraft] = useState(operatorName);
  const [items, setItems] = useState<AuditLogEntry[]>([]);
  const [total, setTotal] = useState(0);
  const [offset, setOffset] = useState(0);
  const [search, setSearch] = useState("");
  const [actionFilter, setActionFilter] = useState("");
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState("");
  const limit = 30;

  const load = useCallback(
    async (nextOffset = offset) => {
      if (!canViewAuditLogs) return;
      setLoading(true);
      setError("");
      try {
        const page = await listAuditLogs({
          offset: nextOffset,
          limit,
          search: search.trim(),
          action: actionFilter,
        });
        setItems(page.items);
        setTotal(page.total);
        setOffset(page.offset);
      } catch (e) {
        setError(String(e));
      } finally {
        setLoading(false);
      }
    },
    [canViewAuditLogs, offset, search, actionFilter],
  );

  useEffect(() => {
    if (canViewAuditLogs) void load(0);
  }, [canViewAuditLogs, actionFilter]);

  async function handleLogin(event: React.FormEvent) {
    event.preventDefault();
    const clean = nameDraft.trim();
    if (!clean) {
      notify("請輸入登入者名稱或工號", true);
      return;
    }
    await loginOperator(clean);
    notify(`已登入為「${clean}」`);
    await load(0);
  }

  async function handleLogout() {
    await logoutOperator();
    setNameDraft("");
    notify("已登出，切換為訪客身分");
    await load(0);
  }

  return (
    <ManagementDialog title={canViewAuditLogs ? "登入者身分與操作紀錄" : "登入者身分設定"}>
      <div style={{ display: "flex", flexDirection: "column", gap: 12 }}>
        <form
          onSubmit={(e) => void handleLogin(e)}
          style={{
            display: "flex",
            flexWrap: "wrap",
            alignItems: "center",
            gap: 8,
            padding: "10px 12px",
            borderRadius: 8,
            border: "1px solid var(--border, #2e3b4e)",
            background: "var(--panel-elevated, rgba(255,255,255,0.03))",
          }}
        >
          <ShieldCheck size={16} />
          <span style={{ fontWeight: 600, fontSize: 13 }}>
            目前操作者：{operatorName || "訪客"}
          </span>
          <input
            type="text"
            value={nameDraft}
            onChange={(e) => setNameDraft(e.target.value)}
            placeholder="輸入登入者姓名或工號…"
            maxLength={100}
            style={{
              flex: "1 1 200px",
              minWidth: 160,
              padding: "6px 10px",
              borderRadius: 6,
              border: "1px solid var(--border, #2e3b4e)",
              background: "var(--input-bg, transparent)",
              color: "inherit",
            }}
          />
          <button type="submit" className="primary-btn">
            <LogIn size={14} style={{ marginRight: 4 }} />
            登入 / 切換
          </button>
          {operatorName && (
            <button
              type="button"
              className="secondary-btn"
              onClick={() => void handleLogout()}
            >
              <LogOut size={14} style={{ marginRight: 4 }} />
              登出
            </button>
          )}
        </form>

        {canViewAuditLogs && (
          <>
            <div
          style={{
            display: "flex",
            flexWrap: "wrap",
            alignItems: "center",
            gap: 8,
          }}
        >
          <input
            type="text"
            value={search}
            onChange={(e) => setSearch(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Enter") void load(0);
            }}
            placeholder="搜尋登入者、IP、對象或操作內容…"
            style={{
              flex: "1 1 220px",
              padding: "6px 10px",
              borderRadius: 6,
              border: "1px solid var(--border, #2e3b4e)",
              background: "var(--input-bg, transparent)",
              color: "inherit",
            }}
          />
          <select
            value={actionFilter}
            onChange={(e) => setActionFilter(e.target.value)}
            style={{
              padding: "6px 10px",
              borderRadius: 6,
              border: "1px solid var(--border, #2e3b4e)",
              background: "var(--input-bg, #182232)",
              color: "inherit",
            }}
          >
            <option value="">全部操作類型</option>
            {Object.entries(ACTION_LABELS).map(([key, label]) => (
              <option key={key} value={key}>
                {label}
              </option>
            ))}
          </select>
          <button
            type="button"
            className="secondary-btn"
            disabled={loading}
            onClick={() => void load(0)}
          >
            <RefreshCw size={14} style={{ marginRight: 4 }} />
            查詢 / 重新整理
          </button>
        </div>

        {error && (
          <div style={{ color: "#f87171", fontSize: 13 }}>{error}</div>
        )}

        <div
          style={{
            maxHeight: 380,
            overflow: "auto",
            border: "1px solid var(--border, #2e3b4e)",
            borderRadius: 8,
          }}
        >
          <table
            style={{
              width: "100%",
              borderCollapse: "collapse",
              fontSize: 12,
              textAlign: "left",
            }}
          >
            <thead>
              <tr
                style={{
                  position: "sticky",
                  top: 0,
                  background: "var(--panel-bg, #131c2b)",
                  borderBottom: "1px solid var(--border, #2e3b4e)",
                }}
              >
                <th style={{ padding: "8px 10px", whiteSpace: "nowrap" }}>時間</th>
                <th style={{ padding: "8px 10px", whiteSpace: "nowrap" }}>登入者</th>
                <th style={{ padding: "8px 10px", whiteSpace: "nowrap" }}>IP 位址</th>
                <th style={{ padding: "8px 10px", whiteSpace: "nowrap" }}>操作</th>
                <th style={{ padding: "8px 10px" }}>對象 / 詳細內容</th>
                <th style={{ padding: "8px 10px", whiteSpace: "nowrap" }}>狀態</th>
              </tr>
            </thead>
            <tbody>
              {items.length === 0 ? (
                <tr>
                  <td
                    colSpan={6}
                    style={{
                      padding: 20,
                      textAlign: "center",
                      opacity: 0.7,
                    }}
                  >
                    {loading ? "讀取中…" : "尚無符合條件的紀錄"}
                  </td>
                </tr>
              ) : (
                items.map((row) => (
                  <tr
                    key={row.id}
                    style={{
                      borderBottom: "1px solid var(--border, rgba(255,255,255,0.06))",
                    }}
                  >
                    <td style={{ padding: "7px 10px", whiteSpace: "nowrap" }}>
                      {new Date(row.timestamp).toLocaleString("zh-TW", {
                        hour12: false,
                      })}
                    </td>
                    <td style={{ padding: "7px 10px", fontWeight: 600 }}>
                      {row.actor}
                    </td>
                    <td
                      style={{
                        padding: "7px 10px",
                        fontFamily: "monospace",
                        whiteSpace: "nowrap",
                      }}
                    >
                      {row.ip}
                    </td>
                    <td style={{ padding: "7px 10px", whiteSpace: "nowrap" }}>
                      {ACTION_LABELS[row.action] ?? row.action}
                    </td>
                    <td style={{ padding: "7px 10px", wordBreak: "break-word" }}>
                      {row.detail || row.target || "—"}
                    </td>
                    <td
                      style={{
                        padding: "7px 10px",
                        color: row.status === "error" ? "#f87171" : "#34d399",
                        whiteSpace: "nowrap",
                      }}
                    >
                      {row.status === "error" ? "失敗" : "成功"}
                    </td>
                  </tr>
                ))
              )}
            </tbody>
          </table>
        </div>

        <div
          style={{
            display: "flex",
            justifyContent: "space-between",
            alignItems: "center",
            fontSize: 12,
          }}
        >
          <span>
            共 {total} 筆紀錄（顯示第 {total === 0 ? 0 : offset + 1} –{" "}
            {Math.min(offset + items.length, total)} 筆）
          </span>
          <div style={{ display: "flex", gap: 8 }}>
            <button
              type="button"
              className="secondary-btn"
              disabled={loading || offset === 0}
              onClick={() => void load(Math.max(0, offset - limit))}
            >
              上一頁
            </button>
            <button
              type="button"
              className="secondary-btn"
              disabled={loading || offset + limit >= total}
              onClick={() => void load(offset + limit)}
            >
              下一頁
            </button>
          </div>
            </div>
          </>
        )}
      </div>
    </ManagementDialog>
  );
}
