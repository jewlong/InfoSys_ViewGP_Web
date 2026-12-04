using ViewX.Server;
using Xunit;

namespace ViewX.Server.Tests;

public sealed class AuditLogStoreTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "viewgp-audit-" + Guid.NewGuid());
    private string Db => Path.Combine(directory, "test.db");

    [Fact]
    public void AppendsAndFiltersAuditLogs()
    {
        var store = new AuditLogStore(Db);
        store.Append("203.0.113.10", "alice", "login", "session", "使用者登入", "ok", "Mozilla/5.0");
        store.Append("203.0.113.11", "bob", "project_save", "p1", "儲存專案", "ok", "Mozilla/5.0");
        store.Append("203.0.113.10", "alice", "comm_test", "plc1", "連線失敗", "error", "Mozilla/5.0");

        var all = store.List(0, 50);
        Assert.Equal(3, all.Total);
        Assert.Equal("comm_test", all.Items[0].Action);

        var aliceLogs = store.List(0, 50, actor: "alice");
        Assert.Equal(2, aliceLogs.Total);

        var ipLogs = store.List(0, 50, ip: "203.0.113.11");
        Assert.Equal(1, ipLogs.Total);
        Assert.Equal("bob", ipLogs.Items[0].Actor);

        var searchLogs = store.List(0, 50, search: "連線失敗");
        Assert.Equal(1, searchLogs.Total);
        Assert.Equal("error", searchLogs.Items[0].Status);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, true);
    }
}
