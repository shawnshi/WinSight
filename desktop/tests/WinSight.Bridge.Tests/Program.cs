// Bridge fixture: asserts the tool contract over stdio, then proves the pipe transport returns identical hits.
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WinSight.Core;
using WinSight.Infrastructure.Configuration;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Storage;

if (args.Length != 1 || !Path.IsPathFullyQualified(args[0])) throw new ArgumentException("Use a fresh absolute task directory.");
var root = args[0];
if (Directory.Exists(root)) throw new ArgumentException("Task directory must be new.");
Directory.CreateDirectory(root);
var docs = Path.Combine(root, "docs");
Directory.CreateDirectory(docs);
var corpus = new (string Name, string Body, string Query)[]
{
    ("中医保政策.txt", "医保 结算 报销 比例 调整 通知 2026 年 执行", "医保报销"),
    ("b合同评审.txt", "采购 合同 评审 流程 与 审批 权限 说明", "合同评审"),
    ("c错误码.txt", "错误码 E1001 表示 接口 超时 请 重试", "E1001"),
};
foreach (var (name, body, _) in corpus) await File.WriteAllTextAsync(Path.Combine(docs, name), body, new UTF8Encoding(false));
// Three extra indexed files for the read_file_context contract: binary swap, huge single line, and junction reparse test.
var swapped = Path.Combine(docs, "swapped.txt");
var longLine = Path.Combine(docs, "longline.txt");
var reparseSubDir = Path.Combine(docs, "reparse-sub");
Directory.CreateDirectory(reparseSubDir);
var reparseFile = Path.Combine(reparseSubDir, "reparse.txt");
var outsideDir = Path.Combine(root, "outside-secret");
Directory.CreateDirectory(outsideDir);
await File.WriteAllTextAsync(Path.Combine(outsideDir, "reparse.txt"), "TOP_SECRET_OUTSIDE", new UTF8Encoding(false));
await File.WriteAllTextAsync(swapped, "BINSWAPWORD harmless text before the file is replaced", new UTF8Encoding(false));
await File.WriteAllTextAsync(longLine, "LONGLINEWORD " + new string('x', 200_000), new UTF8Encoding(false));
await File.WriteAllTextAsync(reparseFile, "JUNCTIONSWAPWORD safe original text", new UTF8Encoding(false));
const int extraFiles = 3;
var database = Path.Combine(root, "index.sqlite");
await using (var repository = new SqliteIndexRepository(database))
{
    await repository.InitializeAsync();
    await repository.SetMetaAsync("profile_id", "bridge-fixture-profile");
    await repository.SetMetaAsync(IndexRebuildCoordinator.LexiconSchemaKey, IndexRebuildCoordinator.LexiconSchema);
    await using var embeddings = new FixtureEmbeddings();
    await new IndexingService(repository, new ContentExtractor(), embeddings).IndexAsync(new IndexRequest([docs]));
}
var hashBefore = Hash(database);
// The bridge derives its data directory from the index path, so the fixture must use the same view.
var dataDirectory = Directory.GetParent(Directory.GetParent(database)!.FullName)!.FullName;
var grantPath = Path.Combine(dataDirectory, "maintenance-grant.json");
if (File.Exists(grantPath)) File.Delete(grantPath);
var jobStore = new MaintenanceJobStore(dataDirectory);
while (jobStore.ClaimNext() is { } stale) await jobStore.CompleteAsync(stale, false, "fixture: leftover");
var bridge = FindBridge();
var checks = new List<(string Name, bool Pass, string? Detail)>();
void Check(string name, bool pass, string? detail = null) => checks.Add((name, pass, detail));

string[] Signature(JsonElement reply) =>
    Hits(reply).Select(h => Path.GetFileName(h.GetProperty("path").GetString()!) + "@" + Math.Round(h.GetProperty("score").GetDouble(), 4)).ToArray();

var stdioSignature = Array.Empty<string>();
await using (var stdio = new StdioBridge(bridge, database))
{
    await stdio.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "fixture", version = "1" } });
    var names = (await stdio.Call("tools/list", new { })).GetProperty("result").GetProperty("tools")
        .EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
    Check("stdio publishes seven tools", names.SequenceEqual(new[] { "search_files", "search_multihop", "read_file_context", "read_document_anchor", "list_authorized_roots", "get_index_status", "index_directory" }), string.Join(",", names));
    foreach (var entry in corpus)
    {
        var hits = Hits(await stdio.Tool("search_files", new { query = entry.Query, topK = 5 }));
        Check("stdio recalls " + entry.Name, hits.Any(h => Path.GetFileName(h.GetProperty("path").GetString()!) == entry.Name), hits.Length.ToString());
    }
    var first = Hits(await stdio.Tool("search_files", new { query = corpus[0].Query, topK = 3 }))[0].GetProperty("path").GetString()!;
    Check("stdio reads a hit back", Code(await stdio.Tool("read_file_context", new { path = first, startLine = 1, lineCount = 5 })) is null);
    Check("stdio refuses an unindexed path", Code(await stdio.Tool("read_file_context", new { path = Path.Combine(root, "absent.txt") })) == "excluded_file");
    var status = (await stdio.Tool("get_index_status", new { })).GetProperty("result").GetProperty("status");
    Check("stdio status counts files", status.GetProperty("fileCount").GetInt32() == corpus.Length + extraFiles);
    Check("stdio status hides the database path", !status.ToString().Contains("index.sqlite", StringComparison.OrdinalIgnoreCase));
    Check("stdio reports http disabled", status.GetProperty("http").GetString() == "disabled");
    Check("stdio refuses a maintenance request without the user's grant", Code(await stdio.Tool("index_directory", new { root = docs })) == "unauthorized");
    Check("a refused request leaves no job behind", jobStore.ClaimNext() is null);
    await File.WriteAllTextAsync(grantPath, JsonSerializer.Serialize(new { grantId = "fixture-grant-1" }), new UTF8Encoding(false));
    Check("stdio accepts a maintenance request once the grant exists", Code(await stdio.Tool("index_directory", new { root = docs })) is null);
    // topK is a hard bound across both lexical sources, and the scores are normalised.
    var bounded = Hits(await stdio.Tool("search_files", new { query = "医保 合同 错误码 E1001 评审 报销", topK = 1 }));
    Check("topK bounds the merged result", bounded.Length <= 1, bounded.Length.ToString());
    var wide = Hits(await stdio.Tool("search_files", new { query = "医保报销", topK = 5 }));
    Check("scores are normalised to 0..1 and ordered", wide.Length != 0 && wide.All(h => h.GetProperty("score").GetDouble() is > 0 and <= 1)
        && wide.Zip(wide.Skip(1), (a, b) => a.GetProperty("score").GetDouble() >= b.GetProperty("score").GetDouble()).All(ok => ok));
    var hybrid = await stdio.Tool("search_files", new { query = "医保报销", mode = "hybrid", topK = 3 });
    Check("hybrid is honest about being lexical", Hits(hybrid).All(h => h.GetProperty("matchType").GetString() == "keyword")
        && hybrid.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!.Contains("lexical", StringComparison.Ordinal));
    var firstHit = Hits(await stdio.Tool("search_files", new { query = corpus[0].Query, topK = 1 }))[0].GetProperty("path").GetString()!;
    var context = await stdio.Tool("read_file_context", new { path = firstHit });
    var contextText = context.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
    Check("read_file_context labels file text as untrusted", contextText.StartsWith("[WinSight: untrusted file content", StringComparison.Ordinal) && contextText.Contains("医保", StringComparison.Ordinal));
    Check("an unchanged file is not reported stale", !(context.GetProperty("result").GetProperty("file").TryGetProperty("indexStale", out var staleFlag) && staleFlag.GetBoolean()));
    var longHit = Hits(await stdio.Tool("search_files", new { query = "LONGLINEWORD", topK = 1 }))[0].GetProperty("path").GetString()!;
    var longContext = await stdio.Tool("read_file_context", new { path = longHit });
    var longFile = longContext.GetProperty("result").GetProperty("file");
    Check("a huge single line is cut, not loaded whole", longFile.GetProperty("truncated").GetBoolean() && longFile.GetProperty("content").GetString()!.Length <= 17 * 1024);
    var swapHit = Hits(await stdio.Tool("search_files", new { query = "BINSWAPWORD", topK = 1 }))[0].GetProperty("path").GetString()!;
    await File.WriteAllBytesAsync(swapHit, new byte[] { 0x25, 0x50, 0x44, 0x46, 0x00, 0x01, 0x02, 0x03 });
    Check("a file replaced by binary content is refused", Code(await stdio.Tool("read_file_context", new { path = swapHit })) == "excluded_file");
    var junctionHit = Hits(await stdio.Tool("search_files", new { query = "JUNCTIONSWAPWORD", topK = 1 }))[0].GetProperty("path").GetString()!;
    Directory.Delete(reparseSubDir, recursive: true);
    using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "/c", "mklink", "/J", reparseSubDir, outsideDir } })!)
    {
        mklink.WaitForExit();
        Check("junction creation succeeded for reparse test", mklink.ExitCode == 0, mklink.ExitCode.ToString());
    }
    Check("a path whose ancestor became a junction is refused", Code(await stdio.Tool("read_file_context", new { path = junctionHit })) == "excluded_file");
    Check("stdio rejects an oversized query", Code(await stdio.Tool("search_files", new { query = new string('x', 5000) })) == "validation_error");
    Check("stdio rejects an unknown tool", Code(await stdio.Call("tools/call", new { name = "nope", arguments = new { } })) is not null);
    Check("stdio stdout carried only JSON", stdio.Output.All(line => line.Trim().Length == 0 || Parses(line)));
    stdioSignature = Signature(await stdio.Tool("search_files", new { query = corpus[0].Query, topK = 3 }));
}
using (var batch = Process.Start(new ProcessStartInfo(bridge)
{
    UseShellExecute = false,
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    ArgumentList = { "--index", database },
})!)
{
    batch.ErrorDataReceived += (_, _) => { };
    batch.BeginErrorReadLine();
    await batch.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 11, method = "initialize", @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "batch-eof", version = "1" } } }));
    await batch.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 12, method = "tools/call", @params = new { name = "search_files", arguments = new { query = corpus[0].Query, topK = 3 } } }));
    await batch.StandardInput.FlushAsync();
    batch.StandardInput.Close();
    var allStdout = await batch.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(15));
    var exited = batch.WaitForExit(10000);
    if (!exited) { try { batch.Kill(true); } catch { } }
    var outLines = allStdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    Check("stdio drains in-flight tools/call reply on immediate stdin EOF",
        exited && batch.ExitCode == 0 && outLines.Length == 2 && outLines.All(Parses) && outLines.Any(l => l.Contains("\"id\":12", StringComparison.Ordinal)),
        $"exited={exited},code={(exited ? batch.ExitCode : -1)},lines={outLines.Length}");
}

var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
var pipeName = "winsight-mcp-fixture-" + Guid.NewGuid().ToString("N");
var pipeStart = new ProcessStartInfo(bridge)
{
    UseShellExecute = false,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    ArgumentList = { "--index", database, "--pipe", pipeName, "--pipe-token-env", "WINSIGHT_MCP_FIXTURE_TOKEN" },
};
pipeStart.Environment["WINSIGHT_MCP_FIXTURE_TOKEN"] = token;
using var pipeProcess = Process.Start(pipeStart)!;
pipeProcess.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("[bridge] " + e.Data); };
pipeProcess.BeginErrorReadLine();
try
{
    using (var wrong = Connect(pipeName))
    {
        Frame(wrong, "not-the-token");
        Check("pipe refuses a wrong token", Category(Read(wrong)) == "unauthorized", Category(Read(wrong)));
    }
    using (var client = Connect(pipeName))
    {
        Frame(client, token);
        Check("pipe authenticates the session token", Read(client)?.Contains("\"authenticated\":true", StringComparison.Ordinal) == true);
        Frame(client, JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "search_files", arguments = new { query = corpus[0].Query, topK = 3 } } }));
        var reply = Read(client)!;
        using var document = JsonDocument.Parse(reply);
        var pipeSignature = Signature(document.RootElement);
        Check("pipe returns the same hits as stdio", pipeSignature.SequenceEqual(stdioSignature), string.Join("|", pipeSignature) + " vs " + string.Join("|", stdioSignature));
        Frame(client, JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "index_directory", arguments = new { root = docs } } }));
        using var maintenance = JsonDocument.Parse(Read(client)!);
        Check("pipe accepts a maintenance request", Code(maintenance.RootElement) is null, Code(maintenance.RootElement));
    }
    using (var wrongEscaped = Connect(pipeName))
    {
        Frame(wrongEscaped, "bad\"token\\test");
        var wrongReply = Read(wrongEscaped);
        Check("pipe error with quotes and backslashes is valid JSON unauthorized",
            wrongReply is not null && Parses(wrongReply) && Category(wrongReply) == "unauthorized", wrongReply ?? "null");
    }
    using (var silentClient = Connect(pipeName))
    using (var concurrentClient = Connect(pipeName))
    {
        Frame(concurrentClient, token);
        var authLine = Read(concurrentClient);
        Check("silent idle pipe connection does not block concurrent auth",
            authLine?.Contains("\"authenticated\":true", StringComparison.Ordinal) == true, authLine ?? "null");
        Frame(concurrentClient, JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "search_files", arguments = new { query = corpus[0].Query, topK = 3 } } }));
        var concurrentTask = Task.Run(() => Read(concurrentClient));
        var concurrentReply = await concurrentTask.WaitAsync(TimeSpan.FromSeconds(5));
        Check("concurrent pipe client receives valid search reply despite silent connection",
            concurrentReply is not null && Parses(concurrentReply), concurrentReply ?? "null");
        using var otherSession = Connect(pipeName);
        Frame(otherSession, token);
        _ = Read(otherSession);
        var hitPath = Path.Combine(docs, corpus[0].Name);
        Frame(otherSession, JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 4, method = "tools/call", @params = new { name = "read_file_context", arguments = new { path = hitPath, startLine = 1, lineCount = 5 } } }));
        var crossReply = Read(otherSession);
        string? crossCode = null;
        if (crossReply is not null && Parses(crossReply))
        {
            using var crossDoc = JsonDocument.Parse(crossReply);
            crossCode = Code(crossDoc.RootElement);
        }
        Check("AUDIT-S0-1 pipe session isolation blocks cross-session read_file_context",
            crossCode == "excluded_file", crossReply ?? "null");
    }
}
finally
{
    try { if (!pipeProcess.HasExited) pipeProcess.Kill(true); } catch { }
}

// --- loopback HTTP ---
const int httpPort = 18791;
var httpStart = new ProcessStartInfo(bridge)
{
    UseShellExecute = false,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    ArgumentList = { "--index", database, "--http-port", httpPort.ToString(), "--pipe-token-env", "WINSIGHT_MCP_FIXTURE_TOKEN" },
};
httpStart.Environment["WINSIGHT_MCP_FIXTURE_TOKEN"] = token;
using var httpProcess = Process.Start(httpStart)!;
httpProcess.ErrorDataReceived += (_, _) => { };
httpProcess.BeginErrorReadLine();
try
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    var endpoint = new Uri("http://127.0.0.1:" + httpPort + "/mcp/");
    var searchBody = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "search_files", arguments = new { query = corpus[0].Query, topK = 3 } } });
    var ready = DateTime.UtcNow.AddSeconds(20);
    while (DateTime.UtcNow < ready)
    {
        try { using var probe = await http.PostAsync(endpoint, new StringContent(searchBody, Encoding.UTF8, "application/json")); break; }
        catch (HttpRequestException) { await Task.Delay(250); }
    }
    using (var anonymous = await http.PostAsync(endpoint, new StringContent(searchBody, Encoding.UTF8, "application/json")))
        Check("http refuses a request without a token", (int)anonymous.StatusCode == 401, ((int)anonymous.StatusCode).ToString());
    using (var foreign = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(searchBody, Encoding.UTF8, "application/json") })
    {
        foreign.Headers.Add("Authorization", "Bearer " + token);
        foreign.Headers.Add("Origin", "https://evil.example");
        using var reply = await http.SendAsync(foreign);
        Check("http refuses a foreign origin", (int)reply.StatusCode == 403, ((int)reply.StatusCode).ToString());
    }
    using (var fileOrigin = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(searchBody, Encoding.UTF8, "application/json") })
    {
        fileOrigin.Headers.Add("Authorization", "Bearer " + token);
        fileOrigin.Headers.Add("Origin", "file://127.0.0.1");
        using var reply = await http.SendAsync(fileOrigin);
        Check("INV-B12 http refuses non-http(s) loopback origin", (int)reply.StatusCode == 403, ((int)reply.StatusCode).ToString());
    }
    using (var httpsLocalOrigin = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(searchBody, Encoding.UTF8, "application/json") })
    {
        httpsLocalOrigin.Headers.Add("Authorization", "Bearer " + token);
        httpsLocalOrigin.Headers.Add("Origin", "https://127.0.0.1");
        using var reply = await http.SendAsync(httpsLocalOrigin);
        Check("INV-B12 http refuses mismatched scheme/port loopback origin", (int)reply.StatusCode == 403, ((int)reply.StatusCode).ToString());
    }
    using (var exactLocalOrigin = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(searchBody, Encoding.UTF8, "application/json") })
    {
        exactLocalOrigin.Headers.Add("Authorization", "Bearer " + token);
        exactLocalOrigin.Headers.Add("Origin", $"http://127.0.0.1:{httpPort}");
        using var reply = await http.SendAsync(exactLocalOrigin);
        Check("INV-B12 http accepts exact http://127.0.0.1:{port} origin", (int)reply.StatusCode == 200, ((int)reply.StatusCode).ToString());
    }
    using (var authorized = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(searchBody, Encoding.UTF8, "application/json") })
    {
        authorized.Headers.Add("Authorization", "Bearer " + token);
        using var reply = await http.SendAsync(authorized);
        using var document = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        var overHttp = Signature(document.RootElement);
        Check("http returns the same hits as stdio", overHttp.SequenceEqual(stdioSignature), string.Join("|", overHttp));
    }
    using (var statusReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "get_index_status", arguments = new { } } }), Encoding.UTF8, "application/json")
    })
    {
        statusReq.Headers.Add("Authorization", "Bearer " + token);
        using var reply = await http.SendAsync(statusReq);
        using var doc = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        var httpField = doc.RootElement.GetProperty("result").GetProperty("status").GetProperty("http").GetString();
        Check("PHASE3-BRIDGE-HTTP-STATUS-REPORTED",
            httpField is not null && httpField.StartsWith($"enabled (127.0.0.1:{httpPort})", StringComparison.Ordinal),
            httpField ?? "null");
    }
    using (var chunked = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StreamContent(new NonSeekablePayloadStream(Encoding.UTF8.GetBytes(new string('A', (1024 * 1024) + 64)))) })
    {
        chunked.Headers.TransferEncodingChunked = true;
        chunked.Headers.Add("Authorization", "Bearer " + token);
        using var reply = await http.SendAsync(chunked);
        Check("http rejects oversized chunked body with 413 without crashing", (int)reply.StatusCode == 413 && !httpProcess.HasExited, ((int)reply.StatusCode).ToString());
    }
}
finally
{
    try { if (!httpProcess.HasExited) httpProcess.Kill(true); } catch { }
}

// --- maintenance request hand-off ---
var jobReply = await Exchange(bridge, database, JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = "index_directory", arguments = new { path = docs } } }));
Check("index_directory records a maintenance request", jobReply is not null && jobReply.Contains("jobId", StringComparison.Ordinal), jobReply is null ? "no reply" : jobReply[..Math.Min(140, jobReply.Length)]);
var store = jobStore;
var claimed = store.ClaimNext();
Check("the job carries the user's grant, not a placeholder", claimed?.GrantId == "fixture-grant-1", claimed?.GrantId);
Check("the request is claimable by the app", claimed is not null && claimed.Root.Length != 0, claimed?.Id ?? "none");
if (claimed is not null)
{
    await store.CompleteAsync(claimed, false, "fixture: refused by policy");
    Check("the outcome is recorded next to the job", File.Exists(Path.Combine(store.Completed, claimed.Id + ".result.json")));
}
Check("the index file is untouched", Hash(database) == hashBefore);
if (File.Exists(grantPath)) File.Delete(grantPath);

// --- settings.json policy enforcement, live reload, and CLI strict flags ---
var policyRoot = Path.Combine(root, "policy-case");
var policyAllowed = Path.Combine(policyRoot, "allowed");
var policySkipped = Path.Combine(policyAllowed, "skipped-sub");
var policyData = Path.Combine(root, "policy-data");
Directory.CreateDirectory(policySkipped);
Directory.CreateDirectory(Path.Combine(policyData, "index"));
var policyKeep = Path.Combine(policyAllowed, "keep.txt");
var policySkipType = Path.Combine(policyAllowed, "ignored.log");
var policySkippedFile = Path.Combine(policySkipped, "secret.txt");
var policyOutside = Path.Combine(policyRoot, "outside.txt");
foreach (var p in new[] { policyKeep, policySkipType, policySkippedFile, policyOutside })
    await File.WriteAllTextAsync(p, "POLICYNEEDLE2026 line one\nline two", new UTF8Encoding(false));
var policyDb = Path.Combine(policyData, "index", "index.sqlite");
await using (var repo = new SqliteIndexRepository(policyDb))
{
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "bridge-fixture-profile");
    await repo.SetMetaAsync(IndexRebuildCoordinator.LexiconSchemaKey, IndexRebuildCoordinator.LexiconSchema);
    await using var embeddings = new FixtureEmbeddings();
    await new IndexingService(repo, new ContentExtractor(), embeddings).IndexAsync(new IndexRequest([policyRoot]));
}
var policySettingsPath = Path.Combine(policyData, "settings.json");
var camelJson = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
await File.WriteAllTextAsync(policySettingsPath, JsonSerializer.Serialize(new AppSettings
{
    EnableMcpServer = false,
    Folders = [policyAllowed],
    IndexDirectory = Path.Combine(policyData, "index")
}, camelJson), new UTF8Encoding(false));
await using (var disabledBridge = new StdioBridge(bridge, policyDb, policyData, explicitStdio: true))
{
    await disabledBridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "policy-disabled", version = "1" } });
    Check("mcp disabled blocks get_index_status", Code(await disabledBridge.Tool("get_index_status", new { })) == "unauthorized");
    Check("mcp disabled blocks search_files", Code(await disabledBridge.Tool("search_files", new { query = "POLICYNEEDLE2026" })) == "unauthorized");
    Check("mcp disabled blocks read_file_context", Code(await disabledBridge.Tool("read_file_context", new { path = policyKeep })) == "unauthorized");
    Check("mcp disabled blocks index_directory", Code(await disabledBridge.Tool("index_directory", new { path = policyAllowed })) == "unauthorized");
}
await File.WriteAllTextAsync(policySettingsPath, JsonSerializer.Serialize(new AppSettings
{
    EnableMcpServer = true,
    Folders = [policyAllowed],
    Skipped = [policySkipped],
    SkipTypes = ["log"],
    IndexDirectory = Path.Combine(policyData, "index")
}, camelJson), new UTF8Encoding(false));
File.SetLastWriteTimeUtc(policySettingsPath, DateTime.UtcNow.AddSeconds(2));
await using (var policyBridge = new StdioBridge(bridge, policyDb, policyData, explicitStdio: true))
{
    await policyBridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "policy-enabled", version = "1" } });
    var policyStatus = (await policyBridge.Tool("get_index_status", new { })).GetProperty("result").GetProperty("status");
    Check("mcp policy status counts only authorized files", policyStatus.GetProperty("fileCount").GetInt32() == 1, policyStatus.ToString());
    Check("mcp policy status GROUP BY counts exact authorized chunks and sorted modalities",
        policyStatus.GetProperty("chunkCount").GetInt64() >= 2
        && policyStatus.GetProperty("modalities").EnumerateArray().Select(e => e.GetString()).SequenceEqual(["none", "text"]),
        policyStatus.ToString());
    var policyHits = Hits(await policyBridge.Tool("search_files", new { query = "POLICYNEEDLE2026", topK = 10 }));
    Check("mcp policy search enforces Folders/Skipped/SkipTypes", policyHits.Length == 1 && Path.GetFileName(policyHits[0].GetProperty("path").GetString()!) == "keep.txt", policyHits.Length.ToString());
    Check("mcp policy read allows kept file", Code(await policyBridge.Tool("read_file_context", new { path = policyKeep })) is null);
    Check("mcp policy read blocks outside root", Code(await policyBridge.Tool("read_file_context", new { path = policyOutside })) == "excluded_file");
    Check("mcp policy read blocks SkipTypes", Code(await policyBridge.Tool("read_file_context", new { path = policySkipType })) == "excluded_file");
    Check("mcp policy read blocks Skipped subdir", Code(await policyBridge.Tool("read_file_context", new { path = policySkippedFile })) == "excluded_file");

    await File.WriteAllTextAsync(policySettingsPath, JsonSerializer.Serialize(new AppSettings
    {
        EnableMcpServer = true,
        Folders = [policyAllowed],
        Skipped = [policySkipped],
        SkipTypes = [".log, *.tmp"],
        CodeFolders = [policyRoot],
        IndexDirectory = Path.Combine(policyData, "index")
    }, camelJson), new UTF8Encoding(false));
    File.SetLastWriteTimeUtc(policySettingsPath, DateTime.UtcNow.AddSeconds(3));
    Check("mcp policy read blocks comma/glob SkipTypes", Code(await policyBridge.Tool("read_file_context", new { path = policySkipType })) == "excluded_file");
    Check("mcp cross-scope CodeFolders does not bypass doc Skipped", Code(await policyBridge.Tool("read_file_context", new { path = policySkippedFile })) == "excluded_file");
    Check("mcp cross-scope CodeFolders does not bypass doc root", Code(await policyBridge.Tool("read_file_context", new { path = policyOutside })) == "excluded_file");

    var codePolicyDb = Path.Combine(policyData, "index", "code.sqlite");
    var codeLog = Path.Combine(policyRoot, "code-debug.log");
    await File.WriteAllTextAsync(codeLog, "CODELOG2026 line one", new UTF8Encoding(false));
    await using (var codeRepo = new SqliteIndexRepository(codePolicyDb))
    {
        await codeRepo.InitializeAsync();
        await codeRepo.SetMetaAsync("profile_id", "bridge-fixture-profile");
        await codeRepo.SetMetaAsync(IndexRebuildCoordinator.LexiconSchemaKey, IndexRebuildCoordinator.LexiconSchema);
        await codeRepo.UpsertFileAsync(new IndexedFile(0, codeLog, "code", 20, 1, "done", null, null,
            [new IndexSegment("lines", "none", 1, 1, "CODELOG2026 line one")]));
    }
    await using (var codePolicyBridge = new StdioBridge(bridge, codePolicyDb, policyData, explicitStdio: true))
    {
        await codePolicyBridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "policy-code", version = "1" } });
        var codeHits = Hits(await codePolicyBridge.Tool("search_files", new { query = "CODELOG2026", topK = 10 }));
        Check("mcp code.sqlite ignores doc SkipTypes", codeHits.Length == 1 && Path.GetFileName(codeHits[0].GetProperty("path").GetString()!) == "code-debug.log", codeHits.Length.ToString());
    }

    await File.WriteAllTextAsync(policySettingsPath, JsonSerializer.Serialize(new AppSettings
    {
        EnableMcpServer = true,
        Folders = [],
        IndexDirectory = Path.Combine(policyData, "index")
    }, camelJson), new UTF8Encoding(false));
    File.SetLastWriteTimeUtc(policySettingsPath, DateTime.UtcNow.AddSeconds(5));
    var revokedHits = Hits(await policyBridge.Tool("search_files", new { query = "POLICYNEEDLE2026", topK = 10 }));
    Check("mcp policy live reload immediately blocks revoked root", revokedHits.Length == 0, revokedHits.Length.ToString());
}
var emptyPolicyData = Path.Combine(root, "policy-missing-settings-data");
Directory.CreateDirectory(emptyPolicyData);
await using (var missingSettingsBridge = new StdioBridge(bridge, policyDb, emptyPolicyData, explicitStdio: true))
{
    await missingSettingsBridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "policy-missing", version = "1" } });
    Check("mcp missing settings.json with --data-dir fails closed", Code(await missingSettingsBridge.Tool("search_files", new { query = "POLICYNEEDLE2026" })) == "unauthorized");
    Check("mcp missing settings.json blocks status", Code(await missingSettingsBridge.Tool("get_index_status", new { })) == "unauthorized");
}
await File.WriteAllTextAsync(policySettingsPath, "{\"enableMcpServer\":false,\"enableMcpServer\":true,\"folders\":[]}", new UTF8Encoding(false));
File.SetLastWriteTimeUtc(policySettingsPath, DateTime.UtcNow.AddSeconds(8));
await using (var dupBridge = new StdioBridge(bridge, policyDb, policyData, explicitStdio: true))
{
    await dupBridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "policy-dup", version = "1" } });
    Check("mcp duplicate JSON properties in settings.json fails closed", Code(await dupBridge.Tool("search_files", new { query = "POLICYNEEDLE2026" })) == "unauthorized");
}
using (var badCli = Process.Start(new ProcessStartInfo(bridge)
{
    UseShellExecute = false,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    ArgumentList = { "--index", policyDb, "--unknown-flag" }
})!)
{
    var stdoutDrain = badCli.StandardOutput.ReadToEndAsync();
    var stderrDrain = badCli.StandardError.ReadToEndAsync();
    var exited = badCli.WaitForExit(10000);
    if (!exited) { try { badCli.Kill(true); } catch { } }
    else { _ = await Task.WhenAll(stdoutDrain, stderrDrain); }
    Check("bridge rejects unknown CLI option non-zero", exited && badCli.ExitCode != 0, exited ? badCli.ExitCode.ToString() : "timed-out");
}
await using (var p3Bridge = new StdioBridge(bridge, database, explicitStdio: true))
{
    await p3Bridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "phase3-edge", version = "1" } });
    var overflowTopK = await Exchange(bridge, database, JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 101, method = "tools/call", @params = new { name = "search_files", arguments = new { query = "医保", topK = 999999999999L } } }));
    using (var d1 = JsonDocument.Parse(overflowTopK!))
        Check("PHASE3-BRIDGE-OVERFLOW-VALIDATION-ERROR topK", Code(d1.RootElement) == "validation_error", overflowTopK);
    var overflowLine = await Exchange(bridge, database, JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 102, method = "tools/call", @params = new { name = "read_file_context", arguments = new { path = Path.Combine(docs, corpus[0].Name), startLine = 999999999999L } } }));
    using (var d2 = JsonDocument.Parse(overflowLine!))
        Check("PHASE3-BRIDGE-OVERFLOW-VALIDATION-ERROR startLine", Code(d2.RootElement) == "validation_error", overflowLine);

    int outBefore = p3Bridge.Output.Count;
    await p3Bridge.SendRawAsync("{\"jsonrpc\":\"2.0\",\"id\":null,\"method\":\"notifications/initialized\"}");
    await p3Bridge.SendRawAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":{\"bad\":true}}}");
    var followStatus = await p3Bridge.Tool("get_index_status", new { });
    Check("PHASE3-BRIDGE-NULL-ID-AND-BAD-CANCEL",
        Code(followStatus) is null && p3Bridge.Output.Count == outBefore + 1,
        $"outputCount={p3Bridge.Output.Count}, before={outBefore}");

    // INV-B11: Invalid jsonrpc version and non-scalar array/bool request IDs must return -32600
    var badProto = await Exchange(bridge, database, JsonSerializer.Serialize(new { jsonrpc = "1.0", id = 201, method = "get_index_status" }));
    Check("INV-B11-BAD-JSONRPC-VERSION", badProto is not null && badProto.Contains("-32600", StringComparison.Ordinal), badProto ?? "null");
    var arrId = await Exchange(bridge, database, "{\"jsonrpc\":\"2.0\",\"id\":[1,2],\"method\":\"tools/list\"}");
    Check("INV-B11-NON-SCALAR-ARRAY-ID", arrId is not null && arrId.Contains("-32600", StringComparison.Ordinal), arrId ?? "null");

    // INV-B03: Mismatched expectedVersion triggers stale_reference after referencing file in session search
    await p3Bridge.Tool("search_files", new { query = corpus[0].Query, topK = 3 });
    var staleReply = await p3Bridge.Tool("read_file_context", new { path = Path.Combine(docs, corpus[0].Name), startLine = 1, lineCount = 5, expectedVersion = "0.0" });
    Check("INV-B03-STALE-VERSION", Code(staleReply) == "stale_reference", staleReply.GetRawText());
}

// --- P1: true hybrid semantic+lexical IPC with running DesktopBackend host & offline lexical fallback ---
var hybridData = Path.Combine(root, "hybrid-data");
var hybridDocs = Path.Combine(root, "hybrid-docs");
var hybridIndexDir = Path.Combine(hybridData, "index");
Directory.CreateDirectory(hybridDocs);
Directory.CreateDirectory(hybridIndexDir);
var semanticOnlyFile = Path.Combine(hybridDocs, "semantic-only.txt");
var distractorFile = Path.Combine(hybridDocs, "distractor.txt");
await File.WriteAllTextAsync(semanticOnlyFile, "alpha_body_only_marker completely different vocabulary", new UTF8Encoding(false));
await File.WriteAllTextAsync(distractorFile, "unrelated_distractor_body", new UTF8Encoding(false));
var hybridDb = Path.Combine(hybridIndexDir, "index.sqlite");
await using (var hybridRepo = new SqliteIndexRepository(hybridDb))
{
    await hybridRepo.InitializeAsync();
    await hybridRepo.SetMetaAsync("profile_id", "bridge-hybrid-profile");
    await hybridRepo.SetMetaAsync(IndexRebuildCoordinator.LexiconSchemaKey, IndexRebuildCoordinator.LexiconSchema);
    await using var pairEmb = new SemanticPairEmbeddings();
    await new IndexingService(hybridRepo, new ContentExtractor(), pairEmb).IndexAsync(new IndexRequest([hybridDocs]));
}
var hybridSettingsPath = Path.Combine(hybridData, "settings.json");
var hybridSettings = new AppSettings
{
    EnableMcpServer = true,
    Folders = [hybridDocs],
    IndexDirectory = hybridIndexDir,
    SetUp = true,
    BackgroundIndexingEnabled = false
};
await File.WriteAllTextAsync(hybridSettingsPath, JsonSerializer.Serialize(hybridSettings, camelJson), new UTF8Encoding(false));

await using (var offlineHybridBridge = new StdioBridge(bridge, hybridDb, hybridData, explicitStdio: true))
{
    await offlineHybridBridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "hybrid-offline", version = "1" } });
    var offStatus = (await offlineHybridBridge.Tool("get_index_status", new { })).GetProperty("result").GetProperty("status");
    Check("P1 offline status reports semanticHostOnline=false", !offStatus.GetProperty("semanticHostOnline").GetBoolean());
    var offReply = await offlineHybridBridge.Tool("search_files", new { query = "unrelated_concept_probe", mode = "hybrid", topK = 5 });
    var offResult = offReply.GetProperty("result");
    Check("P1 offline hybrid has 0 hits for semantic-only query and reports lexical fallback",
        Hits(offReply).Length == 0
        && offResult.GetProperty("actualMode").GetString() == "keyword"
        && !offResult.GetProperty("semanticAvailable").GetBoolean()
        && offResult.GetProperty("degradedReason").GetString() == "desktop_host_offline",
        offResult.GetRawText());
}

var endpointFile = Path.Combine(hybridData, "mcp-search-endpoint.json");
await using (var hostBackend = await DesktopBackend.CreateAsync(new DesktopOptions(hybridData, EnableBackgroundIndexing: false)
{
    EnableMcpSearchHost = true,
    EmbeddingFactory = () => new SemanticPairEmbeddings()
}))
{
    Check("P1 DesktopBackend creates protected mcp-search-endpoint.json", File.Exists(endpointFile));
    await using (var onlineBridge = new StdioBridge(bridge, hybridDb, hybridData, explicitStdio: true))
    {
        await onlineBridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "hybrid-online", version = "1" } });
        var onStatus = (await onlineBridge.Tool("get_index_status", new { })).GetProperty("result").GetProperty("status");
        Check("P1 online status reports semanticHostOnline=true without leaking endpoint token",
            onStatus.GetProperty("semanticHostOnline").GetBoolean()
            && !onStatus.ToString().Contains("winsight-search-", StringComparison.OrdinalIgnoreCase));

        var onReply = await onlineBridge.Tool("search_files", new { query = "unrelated_concept_probe", mode = "hybrid", topK = 5 });
        var onResult = onReply.GetProperty("result");
        var onHits = Hits(onReply);
        Check("P1 online hybrid recalls semantic-only document",
            onHits.Length == 1
            && string.Equals(Path.GetFileName(onHits[0].GetProperty("path").GetString()!), "semantic-only.txt", StringComparison.OrdinalIgnoreCase)
            && onResult.GetProperty("actualMode").GetString() == "hybrid"
            && onResult.GetProperty("semanticAvailable").GetBoolean()
            && !onResult.TryGetProperty("degradedReason", out _)
            && onHits[0].GetProperty("matchType").GetString() is "semantic" or "hybrid",
            onResult.GetRawText());

        var hitPath = onHits[0].GetProperty("path").GetString()!;
        var hitContext = await onlineBridge.Tool("read_file_context", new { path = hitPath, startLine = 1, lineCount = 5 });
        Check("P1 read_file_context succeeds for semantic-only hit",
            Code(hitContext) is null && hitContext.GetProperty("result").GetProperty("file").GetProperty("content").GetString()!.Contains("alpha_body_only_marker", StringComparison.Ordinal),
            hitContext.GetRawText());

        var disabledSettings = await hostBackend.LoadSettingsAsync();
        disabledSettings.EnableMcpServer = false;
        await hostBackend.SaveSettingsAsync(disabledSettings);
        Check("P1 disabling EnableMcpServer removes endpoint descriptor", !File.Exists(endpointFile));
        Check("P1 disabled MCP setting rejects search_files with unauthorized",
            Code(await onlineBridge.Tool("search_files", new { query = "unrelated_concept_probe", mode = "hybrid", topK = 5 })) == "unauthorized");

        var reenabledSettings = await hostBackend.LoadSettingsAsync();
        reenabledSettings.EnableMcpServer = true;
        await hostBackend.SaveSettingsAsync(reenabledSettings);
        Check("P1 re-enabling EnableMcpServer restores endpoint descriptor", File.Exists(endpointFile));
    }
}
Check("P1 DesktopBackend DisposeAsync removes mcp-search-endpoint.json", !File.Exists(endpointFile));
await using (var postDisposeBridge = new StdioBridge(bridge, hybridDb, hybridData, explicitStdio: true))
{
    await postDisposeBridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "hybrid-post-dispose", version = "1" } });
    var postReply = await postDisposeBridge.Tool("search_files", new { query = "unrelated_concept_probe", mode = "hybrid", topK = 5 });
    Check("P1 bridge falls back cleanly to lexical after host dispose",
        Hits(postReply).Length == 0 && postReply.GetProperty("result").GetProperty("actualMode").GetString() == "keyword");
}

// Pillar 2: read_document_anchor, list_authorized_roots, and dual-DB federation (index.sqlite + sibling code.sqlite)
{
    var fedData = Path.Combine(root, "fed-data");
    var fedIndexDir = Path.Combine(fedData, "index");
    var fedDocs = Path.Combine(root, "fed-docs");
    var fedCode = Path.Combine(root, "fed-code");
    Directory.CreateDirectory(fedIndexDir);
    Directory.CreateDirectory(fedDocs);
    Directory.CreateDirectory(fedCode);

    var pdfDocPath = Path.Combine(fedDocs, "hospital_plan.pdf");
    await File.WriteAllBytesAsync(pdfDocPath, Encoding.ASCII.GetBytes("%PDF-1.4\n%synthetic\n"));
    var xlsxDocPath = Path.Combine(fedDocs, "budget_sheet.xlsx");
    await File.WriteAllBytesAsync(xlsxDocPath, [0x50, 0x4B, 0x03, 0x04, 0x00, 0x00]);
    var codeFilePath = Path.Combine(fedCode, "FederationProbe.cs");
    await File.WriteAllTextAsync(codeFilePath, "// line 1\n// line 2\npublic class FederationProbe { public int Token = 42; }\n// line 4\n", new UTF8Encoding(false));

    var fedDocDb = Path.Combine(fedIndexDir, "index.sqlite");
    var fedCodeDb = Path.Combine(fedIndexDir, "code.sqlite");
    await using (var docRepo = new SqliteIndexRepository(fedDocDb))
    {
        await docRepo.InitializeAsync();
        var pdfInfo = new FileInfo(pdfDocPath);
        await docRepo.UpsertFileAsync(new IndexedFile(0, pdfDocPath, "pdf", pdfInfo.Length, (pdfInfo.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds, "done", null, null,
        [
            new IndexSegment("page", "none", 1, 1, "fed_pdf_page1 overview", null),
            new IndexSegment("page", "none", 2, 2, "fed_pdf_page2 target clinical details", null),
            new IndexSegment("page", "none", 3, 3, "fed_pdf_page3 conclusion", null)
        ]));
        var xlsxInfo = new FileInfo(xlsxDocPath);
        await docRepo.UpsertFileAsync(new IndexedFile(0, xlsxDocPath, "doc", xlsxInfo.Length, (xlsxInfo.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds, "done", null, null,
        [
            new IndexSegment("cells", "none", 1, 1, "fed_xlsx_marker total 128000", null, new SourceAnchor(new SourceLocation("sheet", Sheet: "费用明细", Range: "A1:C10"))),
            new IndexSegment("cells", "none", 2, 2, "other_sheet_row summary", null, new SourceAnchor(new SourceLocation("sheet", Sheet: "汇总", Range: "A1:B2")))
        ]));
    }
    await using (var codeRepo = new SqliteIndexRepository(fedCodeDb))
    {
        await codeRepo.InitializeAsync();
        var codeInfo = new FileInfo(codeFilePath);
        await codeRepo.UpsertFileAsync(new IndexedFile(0, codeFilePath, "code", codeInfo.Length, (codeInfo.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds, "done", null, null,
        [
            new IndexSegment("lines", "none", 3, 3, "public class FederationProbe fed_code_marker", null)
        ]));
    }
    var fedSettings = new WinSight.Core.AppSettings
    {
        Folders = [fedDocs],
        CodeFolders = [fedCode],
        IndexDirectory = fedIndexDir,
        EnableMcpServer = true,
        SetUp = true
    };
    await File.WriteAllTextAsync(Path.Combine(fedData, "settings.json"), JsonSerializer.Serialize(fedSettings, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), new UTF8Encoding(false));

    await using var fedBridge = new StdioBridge(bridge, fedDocDb, fedData, explicitStdio: true);
    await fedBridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "fed-test", version = "1" } });

    // get_index_status reports federated code.sqlite
    var fedStatusReply = await fedBridge.Tool("get_index_status", new { });
    var fedStatus = fedStatusReply.GetProperty("result").GetProperty("status");
    Check("FED get_index_status reports codeIndexMounted=true and counts",
        fedStatus.GetProperty("codeIndexMounted").GetBoolean()
        && fedStatus.GetProperty("codeFileCount").GetInt32() == 1
        && fedStatus.GetProperty("fileCount").GetInt32() == 3,
        fedStatus.GetRawText());

    // list_authorized_roots returns doc + code roots with counts and hides internal DB path
    var rootsReply = await fedBridge.Tool("list_authorized_roots", new { });
    var rootsObj = rootsReply.GetProperty("result").GetProperty("roots");
    Check("FED list_authorized_roots reports doc/code roots and hides DB path",
        Code(rootsReply) is null
        && rootsObj.GetProperty("codeIndexMounted").GetBoolean()
        && rootsObj.GetProperty("policyEnforced").GetBoolean()
        && rootsObj.GetProperty("docRoots")[0].GetProperty("indexedFileCount").GetInt32() == 2
        && rootsObj.GetProperty("codeRoots")[0].GetProperty("indexedFileCount").GetInt32() == 1
        && !rootsReply.GetRawText().Contains("index.sqlite", StringComparison.OrdinalIgnoreCase)
        && !rootsReply.GetRawText().Contains("code.sqlite", StringComparison.OrdinalIgnoreCase),
        rootsReply.GetRawText());

    // code: prefix & scope='code' route to sibling code.sqlite
    var codeOnlyHits = Hits(await fedBridge.Tool("search_files", new { query = "code: FederationProbe", topK = 5 }));
    Check("FED code: prefix searches sibling code.sqlite",
        codeOnlyHits.Length == 1 && string.Equals(Path.GetFileName(codeOnlyHits[0].GetProperty("path").GetString()!), "FederationProbe.cs", StringComparison.OrdinalIgnoreCase));
    var scopeCodeHits = Hits(await fedBridge.Tool("search_files", new { query = "fed_code_marker", scope = "code", topK = 5 }));
    Check("FED scope=code searches sibling code.sqlite", scopeCodeHits.Length == 1);
    var scopeDocsMiss = Hits(await fedBridge.Tool("search_files", new { query = "fed_code_marker", scope = "docs", topK = 5 }));
    Check("FED scope=docs excludes sibling code.sqlite", scopeDocsMiss.Length == 0);
    var fedAllHits = Hits(await fedBridge.Tool("search_files", new { query = "fed_code_marker", scope = "all", topK = 5 }));
    Check("FED scope=all federates sibling code.sqlite", fedAllHits.Length == 1);

    // read_file_context and read_document_anchor work on federated code hit
    var fedCodeCtx = await fedBridge.Tool("read_file_context", new { path = codeFilePath, startLine = 3, lineCount = 1 });
    Check("FED read_file_context reads federated code hit",
        Code(fedCodeCtx) is null && fedCodeCtx.GetProperty("result").GetProperty("file").GetProperty("content").GetString()!.Contains("FederationProbe", StringComparison.Ordinal));
    var fedCodeAnchor = await fedBridge.Tool("read_document_anchor", new { path = codeFilePath, anchorKind = "code_lines", startLine = 3, endLine = 3 });
    Check("FED read_document_anchor reads code lines",
        Code(fedCodeAnchor) is null && fedCodeAnchor.GetProperty("result").GetProperty("anchor").GetProperty("content").GetString()!.Contains("FederationProbe", StringComparison.Ordinal));

    // read_document_anchor on PDF page & XLSX sheet/range
    var pdfHits = Hits(await fedBridge.Tool("search_files", new { query = "fed_pdf_page2", topK = 3 }));
    Check("FED PDF hit found", pdfHits.Length == 1);
    var pdfAnchor = await fedBridge.Tool("read_document_anchor", new { path = pdfDocPath, page = 2, endPage = 2 });
    var pdfContent = Code(pdfAnchor) is null && pdfAnchor.GetProperty("result").TryGetProperty("anchor", out var pdfAnchorObj)
        ? pdfAnchorObj.GetProperty("content").GetString() ?? ""
        : "";
    Check("FED read_document_anchor extracts exact PDF page 2",
        Code(pdfAnchor) is null && pdfContent.Contains("fed_pdf_page2", StringComparison.Ordinal) && !pdfContent.Contains("fed_pdf_page1", StringComparison.Ordinal),
        pdfAnchor.GetRawText());

    var xlsxHits = Hits(await fedBridge.Tool("search_files", new { query = "fed_xlsx_marker", topK = 3 }));
    Check("FED XLSX hit found", xlsxHits.Length == 1);
    var xlsxAnchor = await fedBridge.Tool("read_document_anchor", new { path = xlsxDocPath, sheet = "费用明细", range = "A1:C10" });
    var xlsxContent = Code(xlsxAnchor) is null && xlsxAnchor.GetProperty("result").TryGetProperty("anchor", out var xlsxAnchorObj)
        ? xlsxAnchorObj.GetProperty("content").GetString() ?? ""
        : "";
    Check("FED read_document_anchor filters XLSX sheet/range",
        Code(xlsxAnchor) is null && xlsxContent.Contains("fed_xlsx_marker", StringComparison.Ordinal) && !xlsxContent.Contains("other_sheet_row", StringComparison.Ordinal),
        xlsxAnchor.GetRawText());

    // Unregistered file refused; stale version refused
    Check("FED read_document_anchor refuses unreferenced file",
        Code(await fedBridge.Tool("read_document_anchor", new { path = Path.Combine(fedDocs, "missing.pdf"), page = 1 })) == "excluded_file");
    Check("FED read_document_anchor refuses stale version",
        Code(await fedBridge.Tool("read_document_anchor", new { path = pdfDocPath, page = 2, expectedVersion = "0.000000:1" })) == "stale_reference");

    // Disabled MCP refuses list_authorized_roots
    fedSettings.EnableMcpServer = false;
    await File.WriteAllTextAsync(Path.Combine(fedData, "settings.json"), JsonSerializer.Serialize(fedSettings, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), new UTF8Encoding(false));
    await Task.Delay(50);
    Check("FED list_authorized_roots refuses when EnableMcpServer=false",
        Code(await fedBridge.Tool("list_authorized_roots", new { })) == "unauthorized");
}

// --- D1 (P0+P1) & D2 (P2) Multi-Hop MCP Bridge Regression Suite ---
{
    var mhRoot = Path.Combine(root, "multihop-mcp");
    var mhData = Path.Combine(mhRoot, "data");
    var mhIndexDir = Path.Combine(mhData, "index");
    var mhDocs = Path.Combine(mhRoot, "docs");
    var mhOutside = Path.Combine(mhRoot, "outside");
    Directory.CreateDirectory(mhIndexDir);
    Directory.CreateDirectory(mhDocs);
    Directory.CreateDirectory(mhOutside);

    var mhDb = Path.Combine(mhIndexDir, "index.sqlite");
    var wsbrDocPath = Path.Combine(mhDocs, "long_brotli_doc.txt");
    var hop1Path = Path.Combine(mhDocs, "meeting_notes.txt");
    var hop2Path = Path.Combine(mhDocs, "stress_detail.txt");
    var secretPath = Path.Combine(mhOutside, "secret_ticket.txt");
    var multiSegPath = Path.Combine(mhDocs, "multi_seg_report.txt");

    string longBody = "BROTLICHECKMARKER " + string.Concat(Enumerable.Repeat("压测稳定性复核记录和常规说明文本。", 40)) + " TAIL_TICKET_BUG-2026-8841";
    await File.WriteAllTextAsync(wsbrDocPath, longBody, new UTF8Encoding(false));
    await File.WriteAllTextAsync(hop1Path, "上周压测延期，核心结论见故障单 BUG-2026-8841 跟踪。", new UTF8Encoding(false));
    await File.WriteAllTextAsync(hop2Path, "BUG-2026-8841 连接池死锁引发尾延迟上升，建议扩容至 64。", new UTF8Encoding(false));
    await File.WriteAllTextAsync(secretPath, "BUG-2026-8841 OUTSIDE_SECRET_SHOULD_NEVER_APPEAR", new UTF8Encoding(false));
    await File.WriteAllTextAsync(multiSegPath, "MULTISEGMARKER 第一页摘要。\n\n第二页正文包含 BUG-2026-7701。\n", new UTF8Encoding(false));

    await using (var repo = new SqliteIndexRepository(mhDb))
    {
        await repo.InitializeAsync();
        await repo.SetMetaAsync("profile_id", "bridge-mh-profile");
        await repo.SetMetaAsync(IndexRebuildCoordinator.LexiconSchemaKey, IndexRebuildCoordinator.LexiconSchema);
        await repo.UpsertFileAsync(new IndexedFile(0, wsbrDocPath, "doc", longBody.Length, 100, "done", null, null,
            [new IndexSegment("chunk", "none", 1, null, longBody)]));
        await repo.UpsertFileAsync(new IndexedFile(0, hop1Path, "doc", 64, 100, "done", null, null,
            [new IndexSegment("chunk", "none", 1, null, "上周压测延期，核心结论见故障单 BUG-2026-8841 跟踪。")]));
        await repo.UpsertFileAsync(new IndexedFile(0, hop2Path, "doc", 64, 100, "done", null, null,
            [new IndexSegment("chunk", "none", 1, null, "BUG-2026-8841 连接池死锁引发尾延迟上升，建议扩容至 64。")]));
        await repo.UpsertFileAsync(new IndexedFile(0, secretPath, "doc", 64, 100, "done", null, null,
            [new IndexSegment("chunk", "none", 1, null, "BUG-2026-8841 OUTSIDE_SECRET_SHOULD_NEVER_APPEAR")]));
        await repo.UpsertFileAsync(new IndexedFile(0, multiSegPath, "doc", 64, 100, "done", null, null,
        [
            new IndexSegment("page", "none", 1, null, "MULTISEGMARKER 第一页摘要内容"),
            new IndexSegment("page", "none", 2, null, "MULTISEGMARKER 第二页正文包含 BUG-2026-7701")
        ]));
    }
    SqliteConnection.ClearAllPools();

    // Confirm long_brotli_doc really stored a WSBR BLOB in SQLite.
    bool storedAsBlob = false;
    await using (var rawConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = mhDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
    {
        await rawConn.OpenAsync();
        using var checkCmd = rawConn.CreateCommand();
        checkCmd.CommandText = "SELECT typeof(s.excerpt) FROM segments s JOIN files f ON f.id = s.file WHERE f.path = $p AND s.kind != 'name' LIMIT 1";
        checkCmd.Parameters.AddWithValue("$p", wsbrDocPath);
        storedAsBlob = string.Equals(checkCmd.ExecuteScalar()?.ToString(), "blob", StringComparison.OrdinalIgnoreCase);
    }
    Check("MH WSBR fixture stored segment excerpt as Brotli BLOB", storedAsBlob);

    var mhSettings = new AppSettings
    {
        Folders = [mhDocs],
        CodeFolders = [],
        Skipped = [],
        CodeSkipped = [],
        IndexDirectory = mhIndexDir,
        EnableMcpServer = true,
        SetUp = true
    };
    await File.WriteAllTextAsync(Path.Combine(mhData, "settings.json"),
        JsonSerializer.Serialize(mhSettings, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), new UTF8Encoding(false));

    await using var mhBridge = new StdioBridge(bridge, mhDb, mhData);
    var initReply = await mhBridge.Call("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "mh-fixture", version = "1" } });
    string initInstructions = initReply.GetProperty("result").TryGetProperty("instructions", out var instProp) ? instProp.GetString() ?? "" : "";
    Check("D1 initialize returns multi-hop instructions",
        initInstructions.Contains("queries", StringComparison.OrdinalIgnoreCase) && initInstructions.Contains("search_multihop", StringComparison.OrdinalIgnoreCase),
        initInstructions);

    // P0 WSBR decoding in search_files
    var wsbrSearch = await mhBridge.Tool("search_files", new { query = "BROTLICHECKMARKER", mode = "keyword", topK = 5 });
    var wsbrHits = Hits(wsbrSearch);
    string wsbrExcerpt = wsbrHits.Length > 0 ? wsbrHits[0].GetProperty("excerpt").GetString() ?? "" : "";
    Check("P0 WSBR Brotli excerpt decodes cleanly without mojibake",
        wsbrHits.Length == 1 && wsbrExcerpt.Contains("压测稳定性复核记录", StringComparison.Ordinal) && !wsbrExcerpt.StartsWith("WSBR", StringComparison.Ordinal),
        wsbrExcerpt);

    // P1 batch queries[] + matchedQueries
    var batchRes = await mhBridge.Tool("search_files", new { queries = new[] { "BROTLICHECKMARKER", "MULTISEGMARKER" }, mode = "keyword", topK = 5 });
    var batchHits = Hits(batchRes);
    Check("P1 batch queries returns hits from both sub-queries with matchedQueries",
        batchHits.Any(h => h.GetProperty("path").GetString() == wsbrDocPath && h.TryGetProperty("matchedQueries", out var mq) && mq.GetArrayLength() >= 1)
        && batchHits.Any(h => h.GetProperty("path").GetString() == multiSegPath && h.TryGetProperty("matchedQueries", out var mq2) && mq2.GetArrayLength() >= 1),
        batchRes.GetRawText());

    // P1 secondaryAnchors & bridgeHints
    var multiRes = await mhBridge.Tool("search_files", new { query = "MULTISEGMARKER", mode = "keyword", topK = 3 });
    var multiHits = Hits(multiRes);
    bool hasSec = multiHits.Length > 0 && multiHits[0].TryGetProperty("secondaryAnchors", out var secProp) && secProp.GetArrayLength() >= 1;
    bool hasHint = multiRes.GetProperty("result").TryGetProperty("bridgeHints", out var bhProp)
        && bhProp.EnumerateArray().Any(b => b.GetProperty("term").GetString() == "BUG-2026-7701");
    Check("P1 search_files surfaces secondaryAnchors and bridgeHints", hasSec && hasHint, multiRes.GetRawText());

    // P0 mode=auto silently falls back offline without degraded error message
    var autoRes = await mhBridge.Tool("search_files", new { query = "上周压测延期", topK = 5 });
    var autoText = autoRes.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "";
    Check("P0 default mode=auto silently uses lexical when host offline",
        !autoText.Contains("desktop_host_offline", StringComparison.OrdinalIgnoreCase)
        && autoRes.GetProperty("result").GetProperty("actualMode").GetString() == "keyword",
        autoText);

    // P2 single-hop misses stress_detail.txt while search_multihop recalls it with provenance and excludes unauthorized secret file
    var singleHopHits = Hits(await mhBridge.Tool("search_files", new { query = "上周压测延期", mode = "keyword", topK = 5 }));
    Check("P2 baseline single-hop misses zero-overlap stress_detail.txt",
        !singleHopHits.Any(h => string.Equals(h.GetProperty("path").GetString(), hop2Path, StringComparison.OrdinalIgnoreCase)));

    var mhRes = await mhBridge.Tool("search_multihop", new { query = "上周压测延期", mode = "keyword", topK = 5 });
    var mhHits = Hits(mhRes);
    var hop2Hit = mhHits.FirstOrDefault(h => string.Equals(h.GetProperty("path").GetString(), hop2Path, StringComparison.OrdinalIgnoreCase));
    bool hop2HasProv = hop2Hit.ValueKind == JsonValueKind.Object
        && hop2Hit.TryGetProperty("provenance", out var provEl)
        && provEl.GetProperty("hop").GetInt32() == 2
        && provEl.GetProperty("bridgeTerm").GetString() == "BUG-2026-8841"
        && string.Equals(provEl.GetProperty("viaPath").GetString(), hop1Path, StringComparison.OrdinalIgnoreCase);
    bool leakedSecret = mhHits.Any(h => string.Equals(h.GetProperty("path").GetString(), secretPath, StringComparison.OrdinalIgnoreCase));
    bool hasTimings = mhRes.GetProperty("result").TryGetProperty("structuredContent", out var scEl)
        && scEl.TryGetProperty("timings", out var tmEl)
        && tmEl.TryGetProperty("hop1Ms", out _)
        && tmEl.TryGetProperty("hop2Ms", out _);
    Check("P2 search_multihop recalls zero-overlap Hop-2 doc with provenance and blocks unauthorized secret",
        hop2HasProv && !leakedSecret && hasTimings,
        mhRes.GetRawText());

    // Quoted/parenthesized CJK citation punctuation must not poison FTS5 AND matching.
    var citePath = Path.Combine(mhDocs, "policy_quote.txt");
    await File.WriteAllTextAsync(citePath, "依据“十四五”规划（2026年版）全面推进落实。", new UTF8Encoding(false));
    await using (var repo2 = new SqliteIndexRepository(mhDb))
    {
        await repo2.InitializeAsync();
        await repo2.UpsertFileAsync(new IndexedFile(0, citePath, "doc", 64, 100, "done", null, null,
            [new IndexSegment("chunk", "none", 1, null, "依据“十四五”规划（2026年版）全面推进落实。")]));
    }
    SqliteConnection.ClearAllPools();
    var citeHits = Hits(await mhBridge.Tool("search_files", new { query = "“十四五”规划（2026年版）", mode = "keyword", topK = 5 }));
    Check("Offline MCP handles quoted/parenthesized CJK citations cleanly",
        citeHits.Any(h => string.Equals(h.GetProperty("path").GetString(), citePath, StringComparison.OrdinalIgnoreCase)),
        string.Join(",", citeHits.Select(h => h.GetProperty("path").GetString())));
}

var failed = checks.Count(c => !c.Pass);
var result = new { scope = "synthetic corpus; both transports end to end", passed = checks.Count - failed, failed, checks = checks.Select(c => new { name = c.Name, pass = c.Pass, detail = c.Detail }) };
await File.WriteAllTextAsync(Path.Combine(root, "results.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
foreach (var check in checks.Where(c => !c.Pass)) Console.WriteLine("FAIL " + check.Name + " :: " + check.Detail);
Console.WriteLine($"Bridge fixture: {result.passed}/{checks.Count} passed");
return failed == 0 ? 0 : 1;

static JsonElement[] Hits(JsonElement reply) =>
    reply.GetProperty("result").TryGetProperty("hits", out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : Array.Empty<JsonElement>();
static string? Code(JsonElement reply)
{
    if (!reply.TryGetProperty("result", out var result)) return null;
    if (result.TryGetProperty("error", out var error) && error.TryGetProperty("code", out var code)) return code.GetString();
    return result.TryGetProperty("isError", out var flag) && flag.GetBoolean() ? "isError" : null;
}
static bool Parses(string line) { try { using var _ = JsonDocument.Parse(line); return true; } catch (JsonException) { return false; } }
static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
static string? Category(string? json)
{
    if (json is null) return null;
    using var document = JsonDocument.Parse(json);
    return document.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("data", out var data) && data.TryGetProperty("category", out var category) ? category.GetString() : null;
}
static NamedPipeClientStream Connect(string name)
{
    var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None);
    var deadline = DateTime.UtcNow.AddSeconds(20);
    while (DateTime.UtcNow < deadline)
    {
        try { client.Connect(1000); return client; } catch (TimeoutException) { }
    }
    throw new TimeoutException("the pipe server never accepted a connection");
}
static void Frame(Stream stream, string text)
{
    var body = Encoding.UTF8.GetBytes(text);
    stream.Write(BitConverter.GetBytes(body.Length), 0, 4);
    stream.Write(body, 0, body.Length);
    stream.Flush();
}
static string? Read(Stream stream)
{
    var header = new byte[4];
    if (stream.Read(header, 0, 4) != 4) return null;
    var body = new byte[BitConverter.ToInt32(header, 0)];
    var read = 0;
    while (read < body.Length)
    {
        var chunk = stream.Read(body, read, body.Length - read);
        if (chunk <= 0) return null;
        read += chunk;
    }
    return Encoding.UTF8.GetString(body);
}
static async Task<string?> Exchange(string bridge, string database, string payload)
{
    var start = new ProcessStartInfo(bridge)
    {
        UseShellExecute = false,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        ArgumentList = { "--index", database },
    };
    using var process = Process.Start(start)!;
    process.ErrorDataReceived += (_, _) => { };
    process.BeginErrorReadLine();
    await process.StandardInput.WriteLineAsync(payload);
    await process.StandardInput.FlushAsync();
    var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
    try { process.StandardInput.Close(); } catch (IOException) { }
    if (!process.WaitForExit(10000)) process.Kill(true);
    return line;
}

static string FindBridge()
{
    // A stale Release build must not shadow a fresh Debug build (or the reverse): the newest executable is the one under test.
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
        var candidates = new[] { "Release", "Debug" }
            .Select(configuration => Path.Combine(directory.FullName, "desktop", "src", "WinSight.Bridge", "bin", configuration, "net11.0-windows10.0.26100.0", "win-x64", "winsight-mcp.exe"))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToArray();
        if (candidates.Length != 0) return candidates[0];
    }
    throw new FileNotFoundException("winsight-mcp.exe was not found next to the repository.");
}

internal sealed class StdioBridge : IAsyncDisposable
{
    private readonly Process process;
    private readonly List<string> output = new();
    private int sequence;
    public IReadOnlyList<string> Output => output;

    public StdioBridge(string executable, string database, string? dataDirectory = null, bool explicitStdio = false)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "--index", database },
        };
        if (dataDirectory is not null)
        {
            startInfo.ArgumentList.Add("--data-dir");
            startInfo.ArgumentList.Add(dataDirectory);
        }
        if (explicitStdio) startInfo.ArgumentList.Add("--stdio");
        process = Process.Start(startInfo)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
    }

    public Task<JsonElement> Tool(string tool, object arguments) => Call("tools/call", new { name = tool, arguments });

    public async Task SendRawAsync(string jsonLine)
    {
        await process.StandardInput.WriteLineAsync(jsonLine);
        await process.StandardInput.FlushAsync();
    }

    public async Task<JsonElement> Call(string method, object parameters)
    {
        var id = Interlocked.Increment(ref sequence);
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
        await process.StandardInput.FlushAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            if (line is null) throw new EndOfStreamException("the bridge closed stdout");
            output.Add(line);
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.Number && value.GetInt32() == id)
                    return document.RootElement.Clone();
            }
            catch (JsonException) { }
        }
        throw new TimeoutException("no reply over stdio");
    }

    public async ValueTask DisposeAsync()
    {
        try { process.StandardInput.Close(); } catch (IOException) { }
        if (!process.WaitForExit(10000)) process.Kill(true);
        process.Dispose();
        await Task.CompletedTask;
    }
}

internal sealed class FixtureEmbeddings : IEmbeddingService
{
    private static readonly EmbeddingInfo Info = new("bridge-fixture-profile", 768, "synthetic", "fixture", "fixture", "cpu", "synthetic", ["text"]);
    public Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(Info);
    public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default)
    {
        var results = new List<EmbeddingResult>(inputs.Count);
        foreach (var input in inputs)
        {
            var vector = new float[768];
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input.Value ?? ""));
            for (var i = 0; i < vector.Length; i++) vector[i] = hash[i % hash.Length] / 255f - 0.5f;
            var norm = MathF.Sqrt(vector.Sum(v => v * v));
            for (var i = 0; i < vector.Length; i++) vector[i] /= norm;
            results.Add(new EmbeddingResult(vector));
        }
        return Task.FromResult<IReadOnlyList<EmbeddingResult>>(results);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class SemanticPairEmbeddings : IEmbeddingService
{
    private static readonly EmbeddingInfo Info = new("bridge-hybrid-profile", 768, "synthetic", "fixture", "fixture", "cpu", "synthetic", ["text"]);
    public Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(Info);
    public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default)
    {
        var results = new List<EmbeddingResult>(inputs.Count);
        foreach (var input in inputs)
        {
            var vector = new float[768];
            var text = input.Value ?? string.Empty;
            if (text.Contains("alpha_body_only_marker", StringComparison.Ordinal)
                || text.Contains("unrelated_concept_probe", StringComparison.Ordinal))
            {
                vector[0] = 1f;
            }
            else
            {
                vector[1] = 1f;
            }
            results.Add(new EmbeddingResult(vector));
        }
        return Task.FromResult<IReadOnlyList<EmbeddingResult>>(results);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class NonSeekablePayloadStream(byte[] payload) : Stream
{
    private int offset;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
    {
        int available = payload.Length - this.offset;
        if (available <= 0) return 0;
        int n = Math.Min(available, count);
        Buffer.BlockCopy(payload, this.offset, buffer, offset, n);
        this.offset += n;
        return n;
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
