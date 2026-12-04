using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;
using ViewX.Server;

const int MaxBodyBytes = 20 * 1024 * 1024;
var builder = WebApplication.CreateBuilder(args);
// Normal checkout: server/. Published output: wwwroot and .data beside the app.
var repositoryRoot = File.Exists(Path.Combine(builder.Environment.ContentRootPath, "ViewX.Server.csproj"))
    ? Directory.GetParent(builder.Environment.ContentRootPath)!.FullName
    : builder.Environment.ContentRootPath;
var databasePath = Environment.GetEnvironmentVariable("VIEWX_DB_PATH") ?? Path.Combine(repositoryRoot, ".data", "viewx.db");
var store = new ProjectStore(databasePath);
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<CommunicationRuntime>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CommunicationRuntime>());
var alarmHistory = new AlarmHistoryStore(databasePath);
builder.Services.AddSingleton(alarmHistory);
var auditLogs = new AuditLogStore(databasePath);
builder.Services.AddSingleton(auditLogs);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = MaxBodyBytes);
if (string.IsNullOrEmpty(builder.Configuration["urls"])) builder.WebHost.UseUrls("http://localhost:5000");
var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api")) context.Response.Headers.CacheControl = "no-store";
    try { await next(context); }
    catch (RevisionConflictException exception) { await Error(context, 409, exception.Message); }
    catch (AlarmHistoryConflictException exception) { await Error(context, 409, exception.Message); }
    catch (BadHttpRequestException exception) { await Error(context, exception.StatusCode, exception.StatusCode == 413 ? "專案超過 20 MB" : "請求格式錯誤"); }
    catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6) { await Error(context, 503, "資料庫忙碌，請稍後重試"); }
    catch (Exception exception)
    {
        app.Logger.LogError(exception, "ViewX request failed");
        await Error(context, 500, "伺服器錯誤");
    }
});
app.MapGet("/api/health", () => Results.Json(new { status = "ok", storage = "sqlite" }));
app.MapGet("/api/projects", (ProjectStore db) => Results.Json(db.List()));
app.MapGet("/api/projects/{id}", (string id, HttpContext context, ProjectStore db, AuditLogStore audit) =>
{
    var project = db.Get(id);
    if (project is null) return Results.Json(new { error = "找不到專案" }, statusCode: 404);
    LogAudit(context, audit, "project_open", id, $"開啟專案（版本 {project.Revision}）");
    return Results.Json(project);
});
app.MapPut("/api/projects/{id}", async (string id, HttpRequest request, ProjectStore db, AuditLogStore audit) =>
{
    var origin = request.Headers.Origin.ToString();
    if (origin.Length > 0 && origin != $"{request.Scheme}://{request.Host}")
        return Results.Json(new { error = "不允許跨來源寫入" }, statusCode: 403);
    if (request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
        return Results.Json(new { error = "請使用 JSON 格式" }, statusCode: 415);
    if (request.ContentLength > MaxBodyBytes) return Results.Json(new { error = "專案超過 20 MB" }, statusCode: 413);
    JsonDocument document;
    try { document = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted); }
    catch (JsonException) { return Results.Json(new { error = "JSON 格式錯誤" }, statusCode: 400); }
    using (document)
    {
        var body = document.RootElement;
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("project", out var project) || !ProjectValidator.IsValid(project) ||
            project.GetProperty("id").GetString() != id || !body.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
            !revision.TryGetInt64(out var expectedRevision) || expectedRevision < 0 || expectedRevision >= 9_007_199_254_740_991)
            return Results.Json(new { error = "專案資料格式錯誤" }, statusCode: 400);
        var saved = db.Save(project, expectedRevision);
        var projectName = project.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : id;
        LogAudit(request.HttpContext, audit, "project_save", id, $"儲存專案「{projectName}」（版本 {saved.Revision}）");
        return Results.Json(saved);
    }
});
app.MapGet("/api/projects/{id}/versions", (string id, ProjectStore db) =>
    db.Get(id) is null ? Results.Json(new { error = "找不到專案" }, statusCode: 404) : Results.Json(db.ListVersions(id)));
app.MapGet("/api/projects/{id}/versions/{revision:long}", (string id, long revision, ProjectStore db) =>
    db.GetVersion(id, revision) is { } version ? Results.Json(version) : Results.Json(new { error = "找不到版本" }, statusCode: 404));
app.MapPost("/api/projects/{id}/restore", async (string id, HttpRequest request, ProjectStore db, AuditLogStore audit) =>
{
    var origin = request.Headers.Origin.ToString();
    if (origin.Length > 0 && origin != $"{request.Scheme}://{request.Host}")
        return Results.Json(new { error = "不允許跨來源寫入" }, statusCode: 403);
    if (request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
        return Results.Json(new { error = "請使用 JSON 格式" }, statusCode: 415);
    JsonDocument document;
    try { document = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted); }
    catch (JsonException) { return Results.Json(new { error = "JSON 格式錯誤" }, statusCode: 400); }
    using (document)
    {
        var body = document.RootElement;
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
            !revision.TryGetInt64(out var expected) || expected < 1 || expected >= 9_007_199_254_740_991 ||
            !body.TryGetProperty("sourceRevision", out var source) || source.ValueKind != JsonValueKind.Number || !source.TryGetInt64(out var sourceRevision) || sourceRevision < 1)
            return Results.Json(new { error = "版本格式錯誤" }, statusCode: 400);
        if (db.Restore(id, sourceRevision, expected) is { } restored)
        {
            LogAudit(request.HttpContext, audit, "project_restore", id, $"還原至版本 {sourceRevision}（新版本 {restored.Revision}）");
            return Results.Json(restored);
        }
        return Results.Json(new { error = "找不到版本" }, statusCode: 404);
    }
});
app.MapPost("/api/projects/{id}/alarm-events", async (string id, HttpRequest request, ProjectStore db, AlarmHistoryStore history) =>
{
    if (WriteError(request) is { } denied) return denied;
    if (db.Get(id) is null) return Results.Json(new { error = "請先儲存專案，再保存警報歷史" }, statusCode: 404);
    AlarmBatch? batch;
    try { batch = await request.ReadFromJsonAsync<AlarmBatch>(); }
    catch (JsonException) { return Results.Json(new { error = "警報歷史格式錯誤" }, statusCode: 400); }
    if (!AlarmHistoryStore.Valid(batch)) return Results.Json(new { error = "警報歷史格式錯誤" }, statusCode: 400);
    history.Append(id, batch!);
    return Results.Json(new { saved = batch!.Events.Length });
});
app.MapPost("/api/projects/{id}/alarm-sessions/{sessionId}/end", (string id, string sessionId, HttpRequest request, AlarmHistoryStore history) =>
{
    if (WriteError(request) is { } denied) return denied;
    return history.End(id, sessionId) ? Results.Json(new { ended = true }) : Results.Json(new { error = "找不到警報工作階段" }, statusCode: 404);
});
app.MapGet("/api/projects/{id}/alarm-events", (string id, HttpRequest request, ProjectStore db, AlarmHistoryStore history) =>
{
    if (db.Get(id) is null) return Results.Json(new { error = "請先儲存專案" }, statusCode: 404);
    var query = request.Query;
    var offset = 0; var limit = 50;
    if ((query.ContainsKey("offset") && (!int.TryParse(query["offset"], out offset) || offset < 0)) ||
        (query.ContainsKey("limit") && (!int.TryParse(query["limit"], out limit) || limit < 1 || limit > 200)))
        return Results.Json(new { error = "歷史分頁範圍錯誤" }, statusCode: 400);
    string? Filter(string key) => string.IsNullOrEmpty(query[key]) ? null : query[key].ToString();
    var search = Filter("search"); var severity = Filter("severity"); var group = Filter("group");
    if ((search?.Length ?? 0) > 2000 || (group?.Length ?? 0) > 200 || (severity is not null && severity is not ("info" or "warning" or "critical")))
        return Results.Json(new { error = "歷史篩選條件錯誤" }, statusCode: 400);
    long? from = null, to = null;
    foreach (var key in new[] { "from", "to" })
    {
        if (Filter(key) is not { } text) continue;
        if (!long.TryParse(text, out var time) || time < 0 || time > 8_640_000_000_000_000) return Results.Json(new { error = "歷史時間範圍錯誤" }, statusCode: 400);
        if (key == "from") from = time; else to = time;
    }
    if (from > to) return Results.Json(new { error = "開始時間不可晚於結束時間" }, statusCode: 400);
    return Results.Json(history.List(id, offset, limit, search, severity, group, from, to));
});
app.MapGet("/api/communication/serial-ports", () => Results.Json(System.IO.Ports.SerialPort.GetPortNames().Order().ToArray()));
app.MapGet("/api/backup/sqlite", (HttpContext context, ProjectStore db, AuditLogStore audit) =>
{
    LogAudit(context, audit, "backup_download", "viewx.db", "下載 SQLite 資料庫備份");
    return Results.File(db.CreateBackupBytes(), "application/vnd.sqlite3", $"viewx-backup-{DateTime.Now:yyyyMMdd-HHmmss}.db");
});
app.MapPost("/api/projects/{id}/versions/{revision:long}/label", async (string id, long revision, HttpRequest request, ProjectStore db, AuditLogStore audit) =>
{
    if (WriteError(request) is { } denied) return denied;
    try
    {
        using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
        if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String || label.GetString()!.Length > 100)
            return Results.Json(new { error = "版本標註格式錯誤（最多 100 字）" }, statusCode: 400);
        if (db.SetVersionLabel(id, revision, label.GetString()))
        {
            LogAudit(request.HttpContext, audit, "version_label", id, $"標註版本 {revision}：{label.GetString()}");
            return Results.Json(new { revision, label = label.GetString() });
        }
        return Results.Json(new { error = "找不到版本" }, statusCode: 404);
    }
    catch (JsonException) { return Results.Json(new { error = "JSON 格式錯誤" }, statusCode: 400); }
});
app.MapPost("/api/projects/{id}/alarm-events/prune", async (string id, HttpRequest request, ProjectStore db, AlarmHistoryStore history, AuditLogStore audit) =>
{
    if (WriteError(request) is { } denied) return denied;
    if (db.Get(id) is null) return Results.Json(new { error = "請先儲存專案" }, statusCode: 404);
    try
    {
        using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
        var root = body.RootElement;
        int? Read(string name, int min, int max, out bool ok)
        {
            ok = true;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var v)) return null;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n < min || n > max) { ok = false; return null; }
            return n;
        }
        var days = Read("maxDays", 1, 3650, out var okDays);
        var records = Read("maxRecords", 100, 100000, out var okRecords);
        if (!okDays || !okRecords || (days is null && records is null)) return Results.Json(new { error = "清理條件格式錯誤" }, statusCode: 400);
        var deletedCount = history.Prune(id, days, records);
        LogAudit(request.HttpContext, audit, "alarm_prune", id, $"清理警報歷史 {deletedCount} 筆（days={days}, records={records}）");
        return Results.Json(new { deletedCount });
    }
    catch (JsonException) { return Results.Json(new { error = "JSON 格式錯誤" }, statusCode: 400); }
});
app.MapPost("/api/communication/test", async (HttpRequest request, AuditLogStore audit) =>
{
    if (WriteError(request) is { } denied) return denied;
    try
    {
        using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
        var device = body.RootElement.Deserialize<CommunicationDevice>(CommunicationSettings.Json);
        if (device is null) return Results.Json(new { error = "設備資料格式錯誤" }, statusCode: 400);
        var result = await CommunicationRuntime.TestConnection(device, request.HttpContext.RequestAborted);
        LogAudit(request.HttpContext, audit, "comm_test", device.Name ?? device.Id, $"{device.Transport} 連線測試：{result.Message}", result.Ok ? "ok" : "error");
        return Results.Json(result);
    }
    catch (JsonException) { return Results.Json(new { error = "JSON 格式錯誤" }, statusCode: 400); }
});
app.MapPost("/api/communication/sessions", async (HttpRequest request, CommunicationRuntime runtime, AuditLogStore audit) =>
{
    if (WriteError(request) is { } denied) return denied;
    try
    {
        using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
        if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("project", out var project) || !ProjectValidator.IsValid(project))
            return Results.Json(new { error = "設備或專案資料格式錯誤" }, statusCode: 400);
        var snapshot = runtime.Start(CommunicationConfig.Parse(project));
        LogAudit(request.HttpContext, audit, "comm_start", snapshot.ProjectId, $"啟動設備通訊（session={snapshot.SessionId}）");
        return Results.Json(snapshot);
    }
    catch (JsonException) { return Results.Json(new { error = "JSON 格式錯誤" }, statusCode: 400); }
    catch (ArgumentException e) { return Results.Json(new { error = e.Message }, statusCode: 400); }
    catch (CommunicationSessionException e) { return Results.Json(new { error = e.Message }, statusCode: 409); }
});
app.MapGet("/api/communication/sessions/{sessionId}", (string sessionId, CommunicationRuntime runtime) =>
    runtime.Get(sessionId) is { } snapshot ? Results.Json(snapshot) : Results.Json(new { error = "通訊工作階段已結束，請停止後重新連線" }, statusCode: 404));
app.MapPost("/api/communication/sessions/{sessionId}/end", async (string sessionId, HttpRequest request, CommunicationRuntime runtime, AuditLogStore audit) =>
{
    if (WriteError(request) is { } denied) return denied;
    await runtime.End(sessionId);
    LogAudit(request.HttpContext, audit, "comm_end", sessionId, "結束設備通訊工作階段");
    return Results.Json(new { ended = true });
});
app.MapPost("/api/communication/sessions/{sessionId}/write", async (string sessionId, HttpRequest request, CommunicationRuntime runtime, AuditLogStore audit) =>
{
    if (WriteError(request) is { } denied) return denied;
    try
    {
        using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
        var root = body.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("variableId", out var id) || id.ValueKind != JsonValueKind.String || !root.TryGetProperty("value", out var value))
            return Results.Json(new { error = "寫入資料格式錯誤" }, statusCode: 400);
        var written = await runtime.Write(sessionId, id.GetString()!, value, request.HttpContext.RequestAborted);
        LogAudit(request.HttpContext, audit, "comm_write", id.GetString()!, $"寫入變數值：{value.GetRawText()}（session={sessionId}）");
        return Results.Json(new { value = written });
    }
    catch (JsonException) { return Results.Json(new { error = "JSON 格式錯誤" }, statusCode: 400); }
    catch (ArgumentException e) { return Results.Json(new { error = e.Message }, statusCode: 400); }
    catch (KeyNotFoundException e) { return Results.Json(new { error = e.Message }, statusCode: 404); }
    catch (IOException e) { return Results.Json(new { error = e.Message }, statusCode: 502); }
    catch (OperationCanceledException) { return Results.Json(new { error = "通訊工作階段已停止" }, statusCode: 409); }
});
app.MapPost("/api/audit/session", async (HttpRequest request, AuditLogStore audit) =>
{
    if (WriteError(request) is { } denied) return denied;
    try
    {
        using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
        var root = body.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return Results.Json(new { error = "格式錯誤" }, statusCode: 400);
        var action = root.TryGetProperty("action", out var actProp) && actProp.ValueKind == JsonValueKind.String
            ? actProp.GetString() : "visit";
        if (action is not ("login" or "logout" or "visit"))
            return Results.Json(new { error = "無效的連線紀錄類型" }, statusCode: 400);
        var actor = root.TryGetProperty("actor", out var actorProp) && actorProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(actorProp.GetString())
            ? actorProp.GetString()! : GetActor(request);
        var detail = root.TryGetProperty("detail", out var detailProp) && detailProp.ValueKind == JsonValueKind.String
            ? detailProp.GetString() : action switch { "login" => "使用者登入／切換操作身分", "logout" => "使用者登出", _ => "開啟系統頁面" };
        var entry = LogAudit(request.HttpContext, audit, action, "session", detail, "ok", actor);
        return Results.Json(new { entry.Id, entry.Timestamp, entry.Ip, entry.Actor, entry.Action });
    }
    catch (JsonException) { return Results.Json(new { error = "JSON 格式錯誤" }, statusCode: 400); }
});
app.MapPost("/api/audit/events", async (HttpRequest request, AuditLogStore audit) =>
{
    if (WriteError(request) is { } denied) return denied;
    try
    {
        using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
        var root = body.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("action", out var actProp) || actProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(actProp.GetString()))
            return Results.Json(new { error = "操作類型不可為空" }, statusCode: 400);
        var action = actProp.GetString()!;
        var target = root.TryGetProperty("target", out var tProp) && tProp.ValueKind == JsonValueKind.String ? tProp.GetString() : "";
        var detail = root.TryGetProperty("detail", out var dProp) && dProp.ValueKind == JsonValueKind.String ? dProp.GetString() : "";
        var status = root.TryGetProperty("status", out var sProp) && sProp.ValueKind == JsonValueKind.String ? sProp.GetString() ?? "ok" : "ok";
        var actor = root.TryGetProperty("actor", out var aProp) && aProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(aProp.GetString())
            ? aProp.GetString()! : GetActor(request);
        var entry = LogAudit(request.HttpContext, audit, action, target, detail, status, actor);
        return Results.Json(new { entry.Id, entry.Timestamp, entry.Ip, entry.Actor });
    }
    catch (JsonException) { return Results.Json(new { error = "JSON 格式錯誤" }, statusCode: 400); }
});
app.MapGet("/api/audit/access", (HttpContext context) =>
    Results.Json(new { canViewLogs = IsAllowedAuditViewer(context) }));
app.MapGet("/api/audit/logs", (HttpRequest request, AuditLogStore audit) =>
{
    if (!IsAllowedAuditViewer(request.HttpContext))
        return Results.Json(new { error = "僅限本機或授權 IP 查詢操作紀錄" }, statusCode: 403);
    var query = request.Query;
    var offset = 0; var limit = 50;
    if ((query.ContainsKey("offset") && (!int.TryParse(query["offset"], out offset) || offset < 0)) ||
        (query.ContainsKey("limit") && (!int.TryParse(query["limit"], out limit) || limit < 1 || limit > 200)))
        return Results.Json(new { error = "分頁範圍錯誤" }, statusCode: 400);
    string? Filter(string key) => string.IsNullOrWhiteSpace(query[key]) ? null : query[key].ToString();
    long? from = null, to = null;
    foreach (var key in new[] { "from", "to" })
    {
        if (Filter(key) is not { } text) continue;
        if (!long.TryParse(text, out var time) || time < 0 || time > 8_640_000_000_000_000)
            return Results.Json(new { error = "時間範圍錯誤" }, statusCode: 400);
        if (key == "from") from = time; else to = time;
    }
    if (from > to) return Results.Json(new { error = "開始時間不可晚於結束時間" }, statusCode: 400);
    return Results.Json(audit.List(offset, limit, Filter("actor"), Filter("ip"), Filter("action"), Filter("search"), from, to));
});
app.Map("/api/{**path}", () => Results.Json(new { error = "API 不存在" }, statusCode: 404));
var frontendPath = Directory.Exists(Path.Combine(repositoryRoot, "dist"))
    ? Path.Combine(repositoryRoot, "dist") : Path.Combine(app.Environment.ContentRootPath, "wwwroot");
if (File.Exists(Path.Combine(frontendPath, "index.html")))
{
    var files = new PhysicalFileProvider(frontendPath);
    app.Lifetime.ApplicationStopped.Register(files.Dispose);
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
}
else app.MapGet("/", () => Results.Text("ViewX API is running. Start the frontend with npm run dev, or run npm run build to serve the application here."));
app.Run();

static IResult? WriteError(HttpRequest request)
{
    var origin = request.Headers.Origin.ToString();
    if (origin.Length > 0 && origin != $"{request.Scheme}://{request.Host}") return Results.Json(new { error = "不允許跨來源寫入" }, statusCode: 403);
    if (request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
        return Results.Json(new { error = "請使用 JSON 格式" }, statusCode: 415);
    return null;
}

static bool IsAllowedAuditViewer(HttpContext context)
{
    if (context.Request.Headers.ContainsKey("X-Forwarded-For") || context.Request.Headers.ContainsKey("X-Real-IP"))
        return false;
    var remote = context.Connection.RemoteIpAddress;
    if (remote is null) return false;
    if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
    if (System.Net.IPAddress.IsLoopback(remote)) return true;
    var extra = Environment.GetEnvironmentVariable("VIEWX_AUDIT_ALLOW_IPS");
    if (string.IsNullOrWhiteSpace(extra)) return false;
    var ipText = remote.ToString();
    return extra.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Any(allowed => string.Equals(allowed, ipText, StringComparison.OrdinalIgnoreCase));
}

static string GetClientIp(HttpContext context)
{
    var forwarded = context.Request.Headers["X-Forwarded-For"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(forwarded))
        return forwarded.Split(',')[0].Trim();
    var realIp = context.Request.Headers["X-Real-IP"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(realIp))
        return realIp.Trim();
    var remote = context.Connection.RemoteIpAddress;
    if (remote is null) return "unknown";
    if (remote.IsIPv4MappedToIPv6) return remote.MapToIPv4().ToString();
    return remote.ToString();
}

static string GetActor(HttpRequest request)
{
    var raw = request.Headers["X-ViewX-User"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(raw)) return "訪客";
    try { return Uri.UnescapeDataString(raw).Trim(); }
    catch { return raw.Trim(); }
}

static AuditLogEntry LogAudit(
    HttpContext context,
    AuditLogStore audit,
    string action,
    string? target = null,
    string? detail = null,
    string status = "ok",
    string? actorOverride = null)
{
    var ip = GetClientIp(context);
    var actor = string.IsNullOrWhiteSpace(actorOverride) ? GetActor(context.Request) : actorOverride;
    var ua = context.Request.Headers.UserAgent.ToString();
    return audit.Append(ip, actor, action, target, detail, status, ua);
}

static async Task Error(HttpContext context, int status, string message)
{
    if (context.Response.HasStarted) return;
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(new { error = message });
}
