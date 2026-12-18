using System.Diagnostics;
using System.Text.Json;
using WinSight.Core;
using WinSight.InferenceHost;
using WinSight.Infrastructure.Inference;

var testRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "synthetic-runs", Guid.NewGuid().ToString("N")));
var fake = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../FakeHost/bin/Debug/net11.0/FakeHost.exe"));
if (args is ["--child-owner", var childFake, var childDirectory])
{
    await using var owner = NewClient(childDirectory, childFake);
    await owner.GetInfoAsync();
    File.WriteAllText(Path.Combine(childDirectory, "owner-ready"), "ready");
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}
Directory.CreateDirectory(testRoot);
var passed = 0;
var failed = 0;
async Task Test(string name, Func<Task> action)
{
    try { await action(); Console.WriteLine($"PASS {name}"); passed++; }
    catch (Exception error) { Console.WriteLine($"FAIL {name}: {error}"); failed++; }
}
string Scenario(string mode)
{
    var directory = Path.Combine(testRoot, mode + " path & spaces " + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    return directory;
}
static InferenceHostClient NewClient(string directory, string executable, int requestMs = 2000, int startupMs = 2000, bool automatic = false) =>
    new(executable, directory, Path.Combine(directory, "manifest with spaces &.json"), automatic,
        TimeSpan.FromMilliseconds(startupMs), TimeSpan.FromMilliseconds(requestMs));
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
static EmbeddingInput[] Items(int count = 1) => Enumerable.Range(0, count).Select(i => new EmbeddingInput("text", "raw query no prompt " + i)).ToArray();
static JsonElement[] Audit(string directory)
{
    var path = Path.Combine(directory, "audit.jsonl");
    if (!File.Exists(path)) return [];
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var reader = new StreamReader(stream);
    var text = reader.ReadToEnd();
    var complete = text.LastIndexOf('\n');
    if (complete < 0) return []; // A record currently being appended is pending, not a malformed complete record.
    return text[..complete].Split('\n').Select(line => JsonDocument.Parse(line.TrimEnd('\r')).RootElement.Clone()).ToArray();
}
static int[] Pids(string directory) => Audit(directory).Where(item => item.TryGetProperty("started", out _)).Select(item => item.GetProperty("started").GetInt32()).ToArray();
static bool IsAlive(int pid)
{
    try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
    catch (ArgumentException) { return false; }
}
static async Task Until(Func<bool> condition)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (!condition()) await Task.Delay(15, timeout.Token);
}

await Test("lazy, literal ArgumentList, exact raw text, cpu default, LE vectors and graceful quit", async () =>
{
    var directory = Scenario("success");
    var client = NewClient(directory, fake);
    Check(!File.Exists(Path.Combine(directory, "audit.jsonl")), "Constructor started host.");
    var info = await client.GetInfoAsync();
    Check(info.ProfileId == new string('a', 64) && info.Dimension == 768 && info.Capabilities.SequenceEqual(new[] { "text", "image", "audio" }), "Wrong info.");
    Check(info.RequestedProvider == "CPUExecutionProvider" && info.Validation == "unverified-source-integration", "Fabricated provider or validation.");
    var input = "原样 question \"quoted\"\nquery: no implicit policy";
    var results = await client.EmbedAsync([new("text", input)]);
    Check(results.Count == 1 && results[0].Error is null && results[0].Vector is { Length: 768 } vector && Math.Abs(vector[0] - 0.6f) < 1e-7 && vector[1] == 0.8f, "LE vector mismatch.");
    await client.DisposeAsync();
    var entries = Audit(directory);
    Check(entries.Single(item => item.TryGetProperty("started", out _)).GetProperty("device").GetString() == "cpu", "Default provider was not CPU.");
    Check(entries.Where(item => item.TryGetProperty("request", out _)).Select(item => item.GetProperty("request"))
        .Single(item => item.GetProperty("op").GetString() == "text").GetProperty("inputs")[0].GetString() == input, "Caller prompt changed.");
    Check(entries.Any(item => item.TryGetProperty("request", out var request) && request.GetProperty("op").GetString() == "quit"), "Graceful quit missing.");
    Check(Pids(directory).All(pid => !IsAlive(pid)), "Child survives dispose.");
});
await Test("mixed modalities/budgets, batches <=32, one process", async () =>
{
    var directory = Scenario("success");
    await using var client = NewClient(directory, fake);
    var inputs = Items(35).Concat(new[] { new EmbeddingInput("image", "synthetic image", 560), new EmbeddingInput("audio", "synthetic audio") }).ToArray();
    var results = await client.EmbedAsync(inputs);
    Check(results.Count == 37 && results.All(item => item.Vector is not null), "Mixed batch incomplete.");
    var batches = Audit(directory).Where(item => item.TryGetProperty("request", out _)).Select(item => item.GetProperty("request")).ToArray();
    Check(batches.Select(item => item.GetProperty("inputs").GetArrayLength()).SequenceEqual(new[] { 32, 3, 1, 1 }), "Batch bounds/order incorrect.");
    Check(batches[2].GetProperty("budget").GetInt32() == 560 && Pids(directory).Length == 1, "Budget or process reuse incorrect.");
});
await Test("byte-bounded batches including escaped Unicode", async () =>
{
    var directory = Scenario("success");
    await using var client = NewClient(directory, fake);
    var results = await client.EmbedAsync(Enumerable.Range(0, 32).Select(_ => new EmbeddingInput("text", new string('文', 16000))).ToArray());
    Check(results.Count == 32, "Byte batching lost results.");
    var lines = Audit(directory).Where(item => item.TryGetProperty("request", out _)).Select(item => item.GetProperty("request")).ToArray();
    Check(lines.Length > 1 && lines.All(line => System.Text.Encoding.UTF8.GetByteCount(line.GetRawText()) <= InferenceHostClient.MaxLineBytes), "Byte request bound violated.");
});
await Test("real per-item failure remains partial, not success vector or transport error", async () =>
{
    var directory = Scenario("partial");
    await using var client = NewClient(directory, fake);
    var results = await client.EmbedAsync(Items(3));
    Check(results[0].Vector is not null && results[1].Vector is null && results[1].Error == "IOException: synthetic unreadable item" && results[2].Vector is not null, "Partial errors not preserved.");
    await client.GetInfoAsync();
    Check(Pids(directory).Length == 1, "Partial failure reset healthy host.");
});
foreach (var mode in new[] { "id", "dimension", "count", "error-count", "base64", "base64-space", "byte-count", "norm", "zero", "nan", "infinity", "status", "invalid", "invalid-utf8", "duplicate", "nested-duplicate", "oversize" })
    await Test("reject/reset " + mode, async () =>
    {
        var directory = Scenario(mode);
        await using var client = NewClient(directory, fake);
        await Throws<InvalidDataException>(async () => await client.EmbedAsync(Items()));
        Check(Pids(directory).All(pid => !IsAlive(pid)), "Malformed reply child survived reset.");
    });
foreach (var mode in new[] { "truncated", "eof", "request-error" })
    await Test("transport/request failure " + mode, async () =>
    {
        var directory = Scenario(mode);
        await using var client = NewClient(directory, fake);
        await Throws<IOException>(async () => await client.EmbedAsync(Items()));
        Check(Pids(directory).All(pid => !IsAlive(pid)), "Failed exchange child survived.");
    });
foreach (var mode in new[] { "ready-false", "protocol", "profile", "model", "mode", "capabilities", "downloads", "profile-drift" })
    await Test("strict ready/info " + mode, async () =>
    {
        var directory = Scenario(mode);
        await using var client = NewClient(directory, fake);
        await Throws<InvalidDataException>(async () => await client.GetInfoAsync());
        Check(Pids(directory).All(pid => !IsAlive(pid)), "Bad identity child survived.");
    });
await Test("unsupported media capability is not sent", async () =>
{
    var directory = Scenario("text-only");
    await using var client = NewClient(directory, fake);
    await Throws<NotSupportedException>(async () => await client.EmbedAsync([new("image", "synthetic")]));
    Check(Audit(directory).All(item => !item.TryGetProperty("request", out _)), "Unsupported op sent to host.");
});
await Test("opt-in auto is reported as request, not actual GPU", async () =>
{
    var directory = Scenario("success");
    await using var client = NewClient(directory, fake, automatic: true);
    var info = await client.GetInfoAsync();
    Check(info.RequestedProvider == "device-auto-with-real-model-gates", "Auto provider misreported.");
});
await Test("device preference and provider-install policy reach the host literally", async () =>
{
    foreach (var (accelerator, expected) in new[]
    {
        ("npu", "device-npu-with-real-model-gates"),
        ("gpu", "device-gpu-with-real-model-gates"),
        ("discrete-gpu", "device-discrete-gpu-with-real-model-gates"),
        ("cpu", "CPUExecutionProvider")
    })
    {
        var directory = Scenario("success");
        await using var client = new InferenceHostClient(fake, directory, Path.Combine(directory, "manifest with spaces &.json"),
            accelerator, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        var info = await client.GetInfoAsync();
        Check(info.RequestedProvider == expected, "Selected preference was not reported literally: " + accelerator);
        var started = Audit(directory).Single(item => item.TryGetProperty("started", out _));
        Check(started.GetProperty("device").GetString() == accelerator, "Device argument differed from the selection.");
        Check(!started.TryGetProperty("providerInstall", out _), "The host must not receive a provider-install switch.");
    }
});
await Test("stderr flood is drained without deadlock", async () =>
{
    var directory = Scenario("stderr");
    await using var client = NewClient(directory, fake);
    await client.EmbedAsync(Items());
});
foreach (var mode in new[] { "startup-timeout", "request-timeout", "no-read" })
    await Test("timeout kills/restarts without late-reply poisoning " + mode, async () =>
    {
        var directory = Scenario(mode);
        await using var client = NewClient(directory, fake, requestMs: 300, startupMs: 2000);
        var inputs = mode == "no-read" ? Enumerable.Range(0, 32).Select(_ => new EmbeddingInput("text", new string('x', 20000))).ToArray() : Items();
        await Throws<TimeoutException>(async () => await client.EmbedAsync(inputs));
        Check(Pids(directory).Length == 1, "Fixture did not reach its first managed startup before the deadline.");
        Check(!IsAlive(Pids(directory)[0]), "Timed-out child survived.");
        var results = await client.EmbedAsync(Items());
        Check(results[0].Vector is not null && Pids(directory).Length == 2, "Fresh session not usable.");
    });
await Test("cancel active exchange resets child then next request succeeds", async () =>
{
    var directory = Scenario("cancel");
    await using var client = NewClient(directory, fake);
    using var cancel = new CancellationTokenSource();
    var running = client.EmbedAsync(Items(), cancel.Token);
    await Until(() => Audit(directory).Any(item => item.TryGetProperty("request", out _)));
    cancel.Cancel();
    await Throws<OperationCanceledException>(async () => await running);
    Check(!IsAlive(Pids(directory)[0]), "Cancelled child survived.");
    Check((await client.EmbedAsync(Items()))[0].Vector is not null && Pids(directory).Length == 2, "Cancellation poisoned next request.");
});
await Test("cancel startup resets child then next request succeeds", async () =>
{
    var directory = Scenario("startup-cancel");
    await using var client = NewClient(directory, fake);
    using var cancel = new CancellationTokenSource();
    var running = client.EmbedAsync(Items(), cancel.Token);
    await Until(() => Pids(directory).Length == 1);
    cancel.Cancel();
    await Throws<OperationCanceledException>(async () => await running);
    Check(!IsAlive(Pids(directory)[0]), "Cancelled startup survived.");
    await client.GetInfoAsync();
    Check(Pids(directory).Length == 2, "Startup cancellation did not restart.");
});
await Test("interactive cancel abandons the wait but keeps the host and its reply stream", async () =>
{
    var directory = Scenario("delay");
    await using var client = NewClient(directory, fake);
    await client.GetInfoAsync();
    using var cancel = new CancellationTokenSource();
    var running = client.EmbedInteractiveAsync(Items(), cancel.Token);
    await Until(() => Audit(directory).Any(item => item.TryGetProperty("request", out var request) && request.GetProperty("op").GetString() == "text"));
    var stopwatch = Stopwatch.StartNew();
    cancel.Cancel();
    await Throws<OperationCanceledException>(async () => await running);
    Check(stopwatch.ElapsedMilliseconds < 200, "Interactive cancellation waited for the host.");
    var pid = Pids(directory).Single();
    var next = await client.EmbedInteractiveAsync(Items());
    Check(next.Single().Vector is not null && IsAlive(pid) && Pids(directory).Length == 1, "Interactive cancellation killed or desynchronised the host.");
});
await Test("interactive cancel during startup keeps the cold start running", async () =>
{
    var directory = Scenario("delay");
    await using var client = NewClient(directory, fake);
    using var cancel = new CancellationTokenSource();
    var running = client.EmbedInteractiveAsync(Items(), cancel.Token);
    await Until(() => Pids(directory).Length == 1);
    cancel.Cancel();
    await Throws<OperationCanceledException>(async () => await running);
    var pid = Pids(directory).Single();
    Check((await client.EmbedInteractiveAsync(Items())).Single().Vector is not null && IsAlive(pid) && Pids(directory).Length == 1,
        "Cancelling the waiter restarted the host that was already starting.");
});
await Test("interactive query overtakes queued bulk batches", async () =>
{
    var directory = Scenario("delay");
    await using var client = NewClient(directory, fake, requestMs: 10000);
    await client.GetInfoAsync();
    var bulk = client.EmbedAsync(Items(96));
    await Until(() => Audit(directory).Count(item => item.TryGetProperty("request", out var request) && request.GetProperty("op").GetString() == "text") >= 1);
    var query = client.EmbedInteractiveAsync(Items());
    var first = await Task.WhenAny(bulk, query);
    Check(ReferenceEquals(first, query), "A user query waited for the whole bulk run.");
    Check((await bulk).Count == 96, "Bulk result lost while a query overtook it.");
});
await Test("profile remains pinned across child restarts", async () =>
{
    var directory = Scenario("restart-profile");
    await using var client = NewClient(directory, fake, requestMs: 300);
    await Throws<TimeoutException>(async () => await client.EmbedAsync(Items()));
    await Throws<InvalidDataException>(async () => await client.EmbedAsync(Items()));
    Check(Pids(directory).Length == 2 && Pids(directory).All(pid => !IsAlive(pid)), "New profile silently accepted.");
});
await Test("live provider status is not part of host identity", async () =>
{
    // Epoch/providers are diagnostic state; a restart that only advances them must not look like a different host.
    var directory = Scenario("status-drift");
    await using var client = NewClient(directory, fake, requestMs: 300);
    await Throws<TimeoutException>(async () => await client.EmbedAsync(Items()));
    var results = await client.EmbedAsync(Items());
    Check(results.Single().Vector is { Length: 768 } && Pids(directory).Length == 2, "Status drift was rejected as an identity change.");
});
await Test("concurrent requests are serialized and matched", async () =>
{
    var directory = Scenario("delay");
    await using var client = NewClient(directory, fake);
    var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.EmbedAsync(Items())));
    Check(results.All(batch => batch.Single().Vector is not null) && Pids(directory).Length == 1, "Concurrent reply mismatch or extra process.");
});
await Test("cancel queued waiter leaves active exchange intact", async () =>
{
    var directory = Scenario("delay");
    await using var client = NewClient(directory, fake);
    var first = client.EmbedAsync(Items());
    await Until(() => Audit(directory).Any(item => item.TryGetProperty("request", out _)));
    using var cancel = new CancellationTokenSource(30);
    await Throws<OperationCanceledException>(async () => await client.GetInfoAsync(cancel.Token));
    Check((await first)[0].Vector is not null && Pids(directory).Length == 1, "Waiter cancellation reset another caller.");
});
await Test("admission bound, active disposal, idempotent disposal, no orphan", async () =>
{
    var directory = Scenario("hold");
    var client = NewClient(directory, fake);
    var active = client.EmbedAsync(Items());
    await Until(() => Audit(directory).Any(item => item.TryGetProperty("request", out _)));
    var waiters = Enumerable.Range(0, 31).Select(_ => client.GetInfoAsync()).ToArray();
    await Throws<InvalidOperationException>(async () => await client.GetInfoAsync());
    var dispose1 = client.DisposeAsync().AsTask();
    var dispose2 = client.DisposeAsync().AsTask();
    await Throws<OperationCanceledException>(async () => await active);
    foreach (var waiter in waiters) await Throws<OperationCanceledException>(async () => await waiter);
    await Task.WhenAll(dispose1, dispose2);
    Check(Pids(directory).All(pid => !IsAlive(pid)), "Child survived active disposal.");
    await Throws<ObjectDisposedException>(async () => await client.GetInfoAsync());
});
await Test("dispose kills descendants as well as host", async () =>
{
    var directory = Scenario("tree");
    var client = NewClient(directory, fake);
    await client.GetInfoAsync();
    var leafPid = Audit(directory).Single(item => item.TryGetProperty("leaf", out _)).GetProperty("leaf").GetInt32();
    Check(IsAlive(leafPid), "Tree fixture did not start.");
    await client.DisposeAsync();
    await Until(() => !IsAlive(leafPid));
    Check(Pids(directory).All(pid => !IsAlive(pid)), "Host survived tree cleanup.");
});
await Test("quit timeout uses bounded kill fallback", async () =>
{
    var directory = Scenario("ignore-quit");
    var client = NewClient(directory, fake);
    await client.GetInfoAsync();
    var timer = Stopwatch.StartNew();
    await client.DisposeAsync();
    Check(timer.Elapsed < TimeSpan.FromSeconds(4) && Pids(directory).All(pid => !IsAlive(pid)), "Quit fallback did not clean up promptly.");
});
await Test("input errors/empty/pre-cancel do not start subprocess", async () =>
{
    var directory = Scenario("success");
    await using var client = NewClient(directory, fake);
    Check((await client.EmbedAsync([])).Count == 0, "Empty input should be empty.");
    await Throws<ArgumentException>(async () => await client.EmbedAsync([new("video", "x")]));
    await Throws<ArgumentException>(async () => await client.EmbedAsync([new("text", "x", 0)]));
    await Throws<System.Text.EncoderFallbackException>(async () => await client.EmbedAsync([new("text", "\ud800")]));
    await Throws<ArgumentOutOfRangeException>(async () => await client.EmbedAsync(Items(4097)));
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    await Throws<OperationCanceledException>(async () => await client.GetInfoAsync(cancel.Token));
    Check(Pids(directory).Length == 0, "Invalid/empty/cancelled input started subprocess.");
});
if (OperatingSystem.IsWindows())
    await Test("forced parent exit closes Windows job and kills host", async () =>
    {
        var directory = Scenario("tree");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (var argument in new[] { "--child-owner", fake, directory }) start.ArgumentList.Add(argument);
        using var parent = Process.Start(start)!;
        try
        {
            await Until(() => File.Exists(Path.Combine(directory, "owner-ready")));
            var pid = Pids(directory).Single();
            var leafPid = Audit(directory).Single(item => item.TryGetProperty("leaf", out _)).GetProperty("leaf").GetInt32();
            Check(IsAlive(pid) && IsAlive(leafPid), "Child tree not live before parent kill.");
            parent.Kill(entireProcessTree: false);
            await parent.WaitForExitAsync();
            await Until(() => !IsAlive(pid) && !IsAlive(leafPid));
        }
        finally { if (!parent.HasExited) parent.Kill(true); }
    });
await Test("child job lowers CPU priority only when asked", async () =>
{
    var ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
    ProcessStartInfo Start() { var s = new ProcessStartInfo(ping) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }; foreach (var a in new[] { "-n", "20", "127.0.0.1" }) s.ArgumentList.Add(a); return s; }
    using var normal = Process.Start(Start())!;
    using var normalJob = WindowsChildJob.Attach(normal);
    using var low = Process.Start(Start())!;
    using var lowJob = WindowsChildJob.Attach(low, lowPriority: true);
    try
    {
        if (low.PriorityClass != ProcessPriorityClass.BelowNormal) throw new Exception("Low-priority child runs at " + low.PriorityClass);
        if (normal.PriorityClass != ProcessPriorityClass.Normal) throw new Exception("Default child changed priority to " + normal.PriorityClass);
    }
    finally { foreach (var p in new[] { normal, low }) { try { p.Kill(true); } catch (InvalidOperationException) { } } await Task.CompletedTask; }
});
await Test("PHASE3-TEXT-SLIDING-WINDOW", () =>
{
    var recorded256 = new List<(long[] Ids, long[] Mask)>();
    var recorded32 = new List<(long[] Ids, long[] Mask)>();
    float[] Run256(long[] ids, long[] mask)
    {
        recorded256.Add((ids.ToArray(), mask.ToArray()));
        var vec = new float[8];
        vec[0] = 1f;
        vec[1] = recorded256.Count;
        return vec;
    }
    float[] Run32(long[] ids, long[] mask)
    {
        recorded32.Add((ids.ToArray(), mask.ToArray()));
        var vec = new float[8];
        vec[2] = 1f;
        return vec;
    }

    // <= 32 tokens prefers run32 when present
    var shortVec = TextWindowing.RunStaticWindow(new long[] { 2, 10, 20, 1 }, 8, Run256, Run32);
    Check(recorded32.Count == 1 && recorded256.Count == 0, "Expected q32 branch for <=32 tokens.");
    Check(recorded32[0].Ids.Take(4).SequenceEqual(new long[] { 2, 10, 20, 1 }) && recorded32[0].Ids.Skip(4).All(x => x == 0), "q32 padding wrong.");
    Check(recorded32[0].Mask.Take(4).All(m => m == 1) && recorded32[0].Mask.Skip(4).All(m => m == 0), "q32 mask wrong.");
    Check(Math.Abs(shortVec.Sum(x => x * x) - 1.0f) < 1e-5f, "q32 output not unit norm.");

    // <= 32 without run32 falls back to 256
    recorded32.Clear(); recorded256.Clear();
    _ = TextWindowing.RunStaticWindow(new long[] { 2, 10, 20, 1 }, 8, Run256, run32: null);
    Check(recorded256.Count == 1 && recorded256[0].Mask.Count(m => m == 1) == 4, "256 fallback mask wrong.");

    // >256 tokens with EOS (1) at tail triggers prefix-preserving overlapping windows
    recorded256.Clear();
    var longIds = Enumerable.Range(0, 600).Select(i => (long)(i + 100)).ToArray();
    for (int i = 0; i < 16; i++) longIds[i] = i + 2;
    longIds[^1] = 1;
    var longVec = TextWindowing.RunStaticWindow(longIds, 8, Run256, Run32);
    Check(recorded32.Count == 0 && recorded256.Count == 3, $"Expected 3 windows for 600 tokens, got {recorded256.Count}.");
    Check(recorded256[0].Ids.SequenceEqual(longIds[..256]), "Window 0 slice mismatch.");
    Check(recorded256[1].Ids[..16].SequenceEqual(longIds[..16]), "Window 1 did not preserve 16-token prefix.");
    Check(recorded256[1].Ids[16..256].SequenceEqual(longIds[192..(192 + 240)]), "Window 1 stride 192 slice mismatch.");
    Check(recorded256[2].Ids[..16].SequenceEqual(longIds[..16]), "Window 2 did not preserve 16-token prefix.");
    int w2Take = 600 - 384; // 216 body + 16 prefix = 232 valid (last id already EOS=1)
    Check(recorded256[2].Mask.Take(16 + w2Take).All(m => m == 1) && recorded256[2].Mask.Skip(16 + w2Take).All(m => m == 0), "Tail window mask wrong.");
    Check(Math.Abs(longVec.Sum(x => x * x) - 1.0f) < 1e-5f, "Aggregated long-text output not unit norm.");

    // Tail window shorter than 256 tokens preserves existing trailing EOS without duplicate padding
    recorded256.Clear();
    var noEosPrefixTail = Enumerable.Range(0, 300).Select(i => (long)(i + 10)).ToArray();
    noEosPrefixTail[^1] = 1; // last is EOS, take = 300 - 192 = 108, ends with 1 already
    _ = TextWindowing.RunStaticWindow(noEosPrefixTail, 8, Run256);
    Check(recorded256.Count == 2 && recorded256[1].Ids[16 + 108 - 1] == 1 && recorded256[1].Mask.Count(m => m == 1) == 16 + 108, "300-token EOS preservation mismatch.");
    return Task.CompletedTask;
});
await Test("PHASE3-AUDIO-STATIC-WINDOW-MASK", () =>
{
    const int validFrames = 5;
    var features = new float[validFrames * 128];
    for (int i = 0; i < features.Length; i++) features[i] = 0.25f;
    features[0] = float.NaN;
    features[129] = float.PositiveInfinity;
    var mask = new bool[validFrames] { true, true, true, true, true };

    var staticFeats = new float[999 * 128];
    Array.Fill(staticFeats, 999f);
    var staticMask = new bool[999];
    Array.Fill(staticMask, true);

    MediaAudio.FillStaticAudioWindow(features, mask, staticFeats, staticMask);
    Check(staticFeats[0] == 0f && staticFeats[129] == 0f, "Non-finite audio feature was not sanitized.");
    Check(staticFeats[1] == 0.25f, "Finite audio feature was corrupted.");
    Check(staticMask.Take(validFrames).All(b => b), "Valid audio mask frames must remain true.");
    Check(staticMask.Skip(validFrames).All(b => !b), "Padded tail audio mask frames must be false.");
    Check(staticFeats.Skip(validFrames * 128).All(v => v == 0f), "Padded tail audio features must be zeroed.");
    return Task.CompletedTask;
});
await Test("PHASE3-AUDIO-STATIC-FUSION-INPUTS", () =>
{
    var seqIds = new long[MediaAudio.StaticAudioSeqLen];
    var mask = new long[MediaAudio.StaticAudioSeqLen];
    var staticFeats = new float[MediaAudio.StaticAudioSlots * MediaAudio.AudioFeatureDim];

    void FillDirty()
    {
        Array.Fill(seqIds, -99L);
        Array.Fill(mask, -1L);
        Array.Fill(staticFeats, 99f);
    }

    // 1. 短音频 (~5s -> 125 帧/特征行)：应填充 125 个 <|audio|> token，序列总有效长度 129，尾部与 250 行特征槽清零
    FillDirty();
    var shortRows = new float[125 * MediaAudio.AudioFeatureDim];
    for (int i = 0; i < shortRows.Length; i++) shortRows[i] = 0.5f;
    int shortValid = MediaAudio.PrepareStaticAudioFusionInputs(shortRows, seqIds, mask, staticFeats);
    Check(shortValid == 125, $"Expected 125 valid rows, got {shortValid}.");
    Check(seqIds[0] == 2 && seqIds[1] == 256000, "Audio fusion BOS/<|audio> header mismatch.");
    Check(seqIds.Skip(2).Take(125).All(id => id == 258881), "Short audio must inject 125 <|audio|> tokens.");
    Check(seqIds[127] == 258883 && seqIds[128] == 1, "Short audio <audio|>/<eos> trailer mismatch.");
    Check(seqIds.Skip(129).All(id => id == 0), "Short audio padded seqIds tail must be zero.");
    Check(mask.Take(129).All(m => m == 1) && mask.Skip(129).All(m => m == 0), "Short audio attention mask mismatch.");
    Check(staticFeats.Take(shortRows.Length).All(v => v == 0.5f), "Short audio valid feature rows were corrupted.");
    Check(staticFeats.Skip(shortRows.Length).All(v => v == 0f), "Short audio padded feature slots must be zeroed.");

    // 2. 极短音频 (1 行特征)：有效 token=5，尾部清零
    FillDirty();
    var minRows = new float[MediaAudio.AudioFeatureDim];
    Array.Fill(minRows, 1.25f);
    int minValid = MediaAudio.PrepareStaticAudioFusionInputs(minRows, seqIds, mask, staticFeats);
    Check(minValid == 1 && seqIds[0] == 2 && seqIds[1] == 256000 && seqIds[2] == 258881 && seqIds[3] == 258883 && seqIds[4] == 1, "Minimum 1-row audio token sequence mismatch.");
    Check(seqIds.Skip(5).All(id => id == 0) && mask.Take(5).All(m => m == 1) && mask.Skip(5).All(m => m == 0), "Minimum 1-row audio mask/tail mismatch.");
    Check(staticFeats.Take(MediaAudio.AudioFeatureDim).All(v => v == 1.25f) && staticFeats.Skip(MediaAudio.AudioFeatureDim).All(v => v == 0f), "Minimum 1-row audio features mismatch.");

    // 3. 满窗音频 (250 行)：有效长度 254 (250+4)，最后 2 个 token 位清零
    FillDirty();
    var fullRows = new float[250 * MediaAudio.AudioFeatureDim];
    Array.Fill(fullRows, -0.25f);
    int fullValid = MediaAudio.PrepareStaticAudioFusionInputs(fullRows, seqIds, mask, staticFeats);
    Check(fullValid == 250 && seqIds[251] == 258881 && seqIds[252] == 258883 && seqIds[253] == 1, "Full 250-row audio trailer mismatch.");
    Check(seqIds[254] == 0 && seqIds[255] == 0 && mask.Take(254).All(m => m == 1) && mask[254] == 0 && mask[255] == 0, "Full 250-row tail padding mismatch.");

    // 4. 超窗钳位 (260 行)：截断至 250 行而不溢出 256 序列长度
    FillDirty();
    var overRows = new float[260 * MediaAudio.AudioFeatureDim];
    Array.Fill(overRows, 0.75f);
    int overValid = MediaAudio.PrepareStaticAudioFusionInputs(overRows, seqIds, mask, staticFeats);
    Check(overValid == 250 && seqIds[253] == 1 && seqIds[254] == 0 && mask.Take(254).All(m => m == 1) && mask[254] == 0, "Overflow audio rows must clamp to 250 slots.");
    return Task.CompletedTask;
});
await Test("PHASE3-DYNAMIC-AXIS-SIGNATURE", () =>
{
    var dyn1 = InputSignature.Build("model_q4.onnx",
        [("input_ids", 'i', [1, 17]), ("attention_mask", 'i', [1, 17]), ("image_features", 'f', [140, 512])], rows: 1);
    var dyn2 = InputSignature.Build("model_q4.onnx",
        [("input_ids", 'i', [1, 253]), ("attention_mask", 'i', [1, 253]), ("image_features", 'f', [8, 512])], rows: 24);
    Check(dyn1 == dyn2, $"Dynamic graph signatures should match across lengths: '{dyn1}' vs '{dyn2}'.");
    var dynZero = InputSignature.Build("model_q4.onnx",
        [("input_ids", 'i', [1, 17]), ("attention_mask", 'i', [1, 17]), ("image_features", 'f', [0, 512])], rows: 0);
    Check(dyn1 != dynZero, "Dynamic graph must distinguish empty vs populated feature rows.");

    var stat1 = InputSignature.Build("model_text_s256.onnx",
        [("input_ids", 'i', [1, 256]), ("attention_mask", 'i', [1, 256])], rows: 1);
    var stat2 = InputSignature.Build("model_text_s256.onnx",
        [("input_ids", 'i', [1, 32]), ("attention_mask", 'i', [1, 32])], rows: 1);
    Check(stat1 != stat2 && !stat1.Contains('*'), "Static graph signatures must preserve exact dimensions.");
    return Task.CompletedTask;
});
await Test("PHASE3-AUDIO-SIMD-EQUIVALENCE", () =>
{
    var emptySimd = MediaAudio.Extract(new double[100], useSimd: true);
    var emptyScalar = MediaAudio.Extract(new double[100], useSimd: false);
    Check(emptySimd.FrameCount == emptyScalar.FrameCount && emptySimd.Mask.SequenceEqual(emptyScalar.Mask), "Short wave frame/mask mismatch.");

    var wave = new double[24000]; // 1.5s @ 16kHz
    for (int i = 0; i < wave.Length; i++)
        wave[i] = 0.4 * Math.Sin(2 * Math.PI * 440 * i / 16000.0) + 0.25 * Math.Cos(2 * Math.PI * 1320 * i / 16000.0);
    var simd = MediaAudio.Extract(wave, useSimd: true);
    var scalar = MediaAudio.Extract(wave, useSimd: false);
    Check(simd.FrameCount == scalar.FrameCount && simd.Features.Length == scalar.Features.Length, "Audio feature length mismatch.");
    Check(simd.Mask.SequenceEqual(scalar.Mask), "Audio frame mask mismatch.");
    float maxDiff = 0;
    for (int i = 0; i < simd.Features.Length; i++)
    {
        Check(float.IsFinite(simd.Features[i]) && float.IsFinite(scalar.Features[i]), "Non-finite audio feature.");
        float diff = MathF.Abs(simd.Features[i] - scalar.Features[i]);
        if (diff > maxDiff) maxDiff = diff;
    }
    Check(maxDiff < 1e-4f, $"Audio SIMD vs scalar max abs diff {maxDiff} exceeded 1e-4.");
    return Task.CompletedTask;
});
await Test("PHASE3-PREWIRE-VALIDATION-PRESERVES-WARM-HOST", async () =>
{
    var directory = Scenario("text-only");
    await using var client = NewClient(directory, fake);
    var info = await client.GetInfoAsync();
    Check(info.Capabilities.SequenceEqual(new[] { "text" }), "Expected text-only capabilities.");
    var pidsBefore = Pids(directory);
    Check(pidsBefore.Length == 1 && IsAlive(pidsBefore[0]), "Warm host process should be running.");

    await Throws<NotSupportedException>(async () => await client.EmbedAsync([new("image", "synthetic-image")]));
    await Throws<ArgumentException>(async () => await client.EmbedAsync([new("text", new string('a', InferenceHostClient.MaxLineBytes))]));

    var pidsAfter = Pids(directory);
    Check(pidsAfter.SequenceEqual(pidsBefore) && IsAlive(pidsBefore[0]), "Pre-wire validation error tore down warm host session.");
    var followUp = await client.EmbedAsync(Items());
    Check(followUp.Count == 1 && followUp[0].Vector is not null && Pids(directory).SequenceEqual(pidsBefore),
        "Warm host did not serve follow-up request on original PID.");
});
await Test("S3-TEXT-WINDOWING-AND-BATCHED-SIGNATURE-PARITY", () =>
{
    var shortIds = Enumerable.Range(10, 40).Select(i => (long)i).ToArray();
    var shortWins = WinSight.InferenceHost.TextWindowing.ExtractWindows(shortIds);
    Check(shortWins.Count == 1 && shortWins[0].ValidCount == 40 && shortWins[0].Weight == 40f
        && shortWins[0].Ids.Length == WinSight.InferenceHost.TextWindowing.WindowSeqLen
        && shortWins[0].Ids[..40].SequenceEqual(shortIds)
        && shortWins[0].Mask.Take(40).All(m => m == 1) && shortWins[0].Mask.Skip(40).All(m => m == 0),
        $"Expected single 40-valid-token slice, got count={shortWins.Count}, valid={shortWins[0].ValidCount}.");

    var longIds = Enumerable.Range(1, 500).Select(i => (long)i).ToArray();
    var longWins = WinSight.InferenceHost.TextWindowing.ExtractWindows(longIds);
    Check(longWins.Count == 3
        && longWins[0].ValidCount == 256 && longWins[0].Weight == 256f
        && longWins[1].ValidCount == 256 && longWins[1].Ids[..16].SequenceEqual(longIds[..16]) && longWins[1].Ids[16..20].SequenceEqual(longIds[192..196])
        && longWins[2].ValidCount == 132 && longWins[2].Weight == 132f && longWins[2].Mask.Take(132).All(m => m == 1),
        $"Unexpected multi-window slices: count={longWins.Count}, lastValid={longWins[^1].ValidCount}.");

    var dynText1 = InputSignature.Build("model_text_d256.onnx",
        [("input_ids", 'i', [1, 32]), ("attention_mask", 'i', [1, 32])], rows: 1);
    var dynText8 = InputSignature.Build("model_text_d256.onnx",
        [("input_ids", 'i', [8, 128]), ("attention_mask", 'i', [8, 128])], rows: 8);
    Check(!dynText1.Contains('*') && dynText1 != dynText8 && dynText8.Contains("8,128"),
        $"Dynamic text bucket signatures must track exact bucket shapes: '{dynText1}' vs '{dynText8}'.");
    return Task.CompletedTask;
});
await Test("NPU-PLACEMENT-POLICY rejects Q/DQ-only traces and accepts DPU subgraph compute", () =>
{
    var dir = Scenario("placement");
    var qdqOnly = Path.Combine(dir, "qdq-only.json");
    File.WriteAllText(qdqOnly, """
    [
      {"cat":"Node","args":{"provider":"VitisAIExecutionProvider","op_name":"QuantizeLinear"}},
      {"cat":"Node","args":{"provider":"VitisAIExecutionProvider","op_name":"DequantizeLinear"}},
      {"cat":"Node","args":{"provider":"CPUExecutionProvider","op_name":"MatMul"}}
    ]
    """);
    Check(!EpPlacementPolicy.HasComputePlacement(qdqOnly, "VitisAIExecutionProvider"),
        "Q/DQ-only placement must NOT qualify as real NPU compute offload.");

    var dpuActive = Path.Combine(dir, "dpu-active.json");
    File.WriteAllText(dpuActive, """
    [
      {"cat":"Node","args":{"provider":"VitisAIExecutionProvider","op_name":"QuantizeLinear"}},
      {"cat":"Node","args":{"provider":"VitisAIExecutionProvider","op_name":"VitisAIExecutionProvider_12345_0"}}
    ]
    """);
    Check(EpPlacementPolicy.HasComputePlacement(dpuActive, "VitisAIExecutionProvider"),
        "DPU subgraph execution must qualify as real NPU compute offload.");
    return Task.CompletedTask;
});
await Test("P0-1 heterogeneous NPU+GPU batch partitioner routes longest single-windows to NPU and handles auto co-process", () =>
{
    var small = new long[]?[] { new long[40], new long[120], new long[250] };
    var smallErr = new string?[3];
    var (sNpu, sGpu) = EpPlacementPolicy.PartitionHeterogeneousTextBatch(small, smallErr);
    Check(sNpu.SequenceEqual([0, 1, 2]) && sGpu.Count == 0, "Batches <= 3 in NPU-primary mode must remain 100% on NPU.");

    // Auto co-processor mode keeps small batches on GPU
    var (autoSmallNpu, autoSmallGpu) = EpPlacementPolicy.PartitionHeterogeneousTextBatch(small, smallErr, keepSmallOnNpu: false, minNpuTokens: 129);
    Check(autoSmallNpu.Count == 0 && autoSmallGpu.SequenceEqual([0, 1, 2]), "Auto co-processor mode must keep small batches 100% on low-latency GPU.");

    var mixed = new long[]?[32];
    var mixedErr = new string?[32];
    for (int i = 0; i < 32; i++)
        mixed[i] = new long[i % 2 == 0 ? 40 + i * 10 : 360];
    var (mNpu, mGpu) = EpPlacementPolicy.PartitionHeterogeneousTextBatch(mixed, mixedErr);
    Check(mNpu.Count == 6 && mNpu.All(idx => mixed[idx]!.Length <= 256),
        $"Expected 6 single-window items on NPU, got {mNpu.Count}.");
    // Longest single-window lengths in mixed (even i with 40+10*i <= 256) are i=20(240),18(220),16(200),14(180),12(160),10(140)
    Check(mNpu.SequenceEqual([10, 12, 14, 16, 18, 20]),
        $"Expected longest single-window items [10,12,14,16,18,20] on NPU, got [{string.Join(",", mNpu)}].");
    Check(mGpu.Count == 26 && mNpu.Concat(mGpu).OrderBy(x => x).SequenceEqual(Enumerable.Range(0, 32)),
        "Partition must cover all 32 items with zero overlap.");

    var allLong = Enumerable.Range(0, 8).Select(_ => new long[400]).ToArray();
    var longErr = new string?[8];
    var (lNpu, lGpu) = EpPlacementPolicy.PartitionHeterogeneousTextBatch(allLong, longErr);
    Check(lNpu.Count == 0 && lGpu.SequenceEqual(Enumerable.Range(0, 8)),
        "All-multi-window batches >= 4 must route cleanly to DirectML GPU.");
    return Task.CompletedTask;
});
await Test("P0-C power-of-2 batch bucketing covers 1..32 with strict upper cap", () =>
{
    int[] expected32 = [1, 2, 4, 4, 8, 8, 8, 8, 16, 16, 16, 16, 16, 16, 16, 16, 32, 32, 32];
    for (int i = 0; i < expected32.Length; i++)
    {
        int b = i + 1;
        int actual = EpPlacementPolicy.BucketBatchSize(b, 32);
        Check(actual == expected32[i], $"BucketBatchSize({b}, 32) expected {expected32[i]}, got {actual}.");
    }
    Check(EpPlacementPolicy.BucketBatchSize(17, 16) == 16, "BucketBatchSize must cap at maxBatchSize=16.");
    Check(EpPlacementPolicy.BucketBatchSize(32, 32) == 32, "BucketBatchSize(32, 32) must stay 32.");
    return Task.CompletedTask;
});
await Test("NPU-WS WorkStealingTextQueue partitions concurrently with zero overlap and respects B4x128 / S256 policy", async () =>
{
    var jobs = new List<(int JobIndex, int ValidTokens, int SeqBucket)>();
    for (int i = 0; i < 90; i++)
    {
        int tokens = (i % 3) switch
        {
            0 => 28 + (i % 30),      // <= 64
            1 => 70 + (i % 55),      // 65..128
            _ => 140 + (i % 110)     // 129..256
        };
        int bucket = tokens <= 32 ? 32 : tokens <= 64 ? 64 : tokens <= 96 ? 96 : tokens <= 128 ? 128 : tokens <= 192 ? 192 : 256;
        jobs.Add((i, tokens, bucket));
    }

    // 1. Concurrent dequeue test
    var q = new EpPlacementPolicy.WorkStealingTextQueue(jobs);
    var npuSeen = new List<int>();
    var gpuSeen = new List<int>();
    var npuBatched128Sizes = new List<int>();
    var npuSingle256Sizes = new List<int>();

    var tNpu = Task.Run(() =>
    {
        var chunk = new List<int>(4);
        while (q.TryDequeueForNpu(hasBatched128: true, hasS256: true, allowPartialB4: false, out bool isB4, chunk))
        {
            lock (npuSeen) npuSeen.AddRange(chunk);
            if (isB4) lock (npuBatched128Sizes) npuBatched128Sizes.Add(chunk.Count);
            else lock (npuSingle256Sizes) npuSingle256Sizes.Add(chunk.Count);
            Thread.Sleep(1);
        }
    });
    var tGpu = Task.Run(() =>
    {
        var chunk = new List<int>(64);
        while (q.TryDequeueForGpu(out int seqBucket, chunk))
        {
            Check(chunk.All(idx => jobs[idx].SeqBucket == seqBucket), "GPU chunk must keep uniform SeqBucket.");
            Check((chunk.Count & (chunk.Count - 1)) == 0, $"GPU chunk size must be exact power-of-2 to avoid dummy padding, got {chunk.Count}.");
            lock (gpuSeen) gpuSeen.AddRange(chunk);
            Thread.Sleep(2);
        }
    });
    await Task.WhenAll(tNpu, tGpu);

    Check(q.RemainingCount == 0, "WorkStealingTextQueue must be empty after draining.");
    var allSeen = npuSeen.Concat(gpuSeen).ToList();
    Check(allSeen.Count == 90 && allSeen.Distinct().OrderBy(x => x).SequenceEqual(Enumerable.Range(0, 90)),
        "Concurrent WorkStealingTextQueue must process all 90 jobs with zero drops or duplicates.");
    Check(npuBatched128Sizes.All(sz => sz == 4),
        "NPU co-processor mode must dequeue exact 4-item chunks for B4x128.");
    Check(npuSingle256Sizes.Count > 0 && npuSingle256Sizes.All(sz => sz == 1),
        "NPU S256 mode must dequeue 1-item chunks.");

    // 1b. Long-first priority & power-of-2 helper checks
    Check(EpPlacementPolicy.LargestPowerOfTwoAtMost(48, 64) == 32, "48 capped at 64 must yield 32.");
    Check(EpPlacementPolicy.LargestPowerOfTwoAtMost(12, 32) == 8, "12 capped at 32 must yield 8.");
    Check(EpPlacementPolicy.LargestPowerOfTwoAtMost(9, 16) == 8, "9 capped at 16 must yield 8.");
    Check(EpPlacementPolicy.LargestPowerOfTwoAtMost(1, 16) == 1, "1 capped at 16 must yield 1.");
    var prioJobs = new[] { (0, 60, 64), (1, 60, 64), (2, 60, 64), (3, 60, 64), (4, 200, 256) };
    var qPrio = new EpPlacementPolicy.WorkStealingTextQueue(prioJobs);
    var prioChunk = new List<int>();
    Check(qPrio.TryDequeueForNpu(hasBatched128: true, hasS256: true, allowPartialB4: false, out bool prioIsB4, prioChunk)
        && !prioIsB4 && prioChunk.Count == 1 && prioChunk[0] == 4,
        "NPU Work-Stealing must prioritize S256 long jobs before B4x128 short/medium jobs.");

    // 2. Tail guard: < 4 short items must be left to GPU when allowPartialB4=false
    var tailJobs = new[] { (0, 80, 96), (1, 90, 96), (2, 100, 128) };
    var qTail = new EpPlacementPolicy.WorkStealingTextQueue(tailJobs);
    var tailChunk = new List<int>();
    Check(!qTail.TryDequeueForNpu(hasBatched128: true, hasS256: false, allowPartialB4: false, out _, tailChunk),
        "Co-processor NPU must not pad < 4 short items when GPU is active.");
    Check(qTail.TryDequeueForNpu(hasBatched128: true, hasS256: false, allowPartialB4: true, out bool tailB4, tailChunk)
        && tailB4 && tailChunk.Count == 3,
        "Pure-NPU mode with allowPartialB4=true must drain remaining 3 items via B4x128.");
});
await Test("P1-B separable SIMD MediaBicubic is bit-exact against 2D scalar reference", () =>
{
    static byte[] ReferenceScalarResize(byte[] srcData, int srcW, int srcH, int dstW, int dstH)
    {
        var coeffs = new int[65, 4];
        for (int phase = 0; phase <= 64; ++phase)
        {
            double t = phase / 64.0, t2 = t * t, t3 = t2 * t;
            coeffs[phase, 0] = (int)(4096 * (-0.5 * t + t2 - 0.5 * t3));
            coeffs[phase, 1] = (int)(4096 * (1 - 2.5 * t2 + 1.5 * t3));
            coeffs[phase, 2] = (int)(4096 * (0.5 * t + 2 * t2 - 1.5 * t3));
            coeffs[phase, 3] = (int)(4096 * (-0.5 * t2 + 0.5 * t3));
        }
        var result = new byte[dstW * dstH * 3];
        double ax = (double)dstW / srcW, ay = (double)dstH / srcH;
        double determinant = ax * ay;
        double stepX = ay / determinant, stepY = ax / determinant;
        for (int y = 0; y < dstH; ++y)
        {
            double sy = y * stepY + 2;
            int iy = (int)sy - 2;
            int phaseY = (((int)(sy * 128) & 127) + 1) >> 1;
            double sx = 2;
            for (int x = 0; x < dstW; ++x, sx += stepX)
            {
                int ix = (int)sx - 2;
                int phaseX = (((int)(sx * 128) & 127) + 1) >> 1;
                for (int c = 0; c < 3; ++c)
                {
                    int columnSum = 0;
                    for (int ky = 0; ky < 4; ++ky)
                    {
                        int rowSum = 0, yy = iy + ky - 1;
                        if (yy >= 0 && yy < srcH)
                            for (int kx = 0; kx < 4; ++kx)
                            {
                                int xx = ix + kx - 1;
                                if (xx >= 0 && xx < srcW)
                                    rowSum += coeffs[phaseX, kx] * srcData[(yy * srcW + xx) * 3 + c];
                            }
                        columnSum += coeffs[phaseY, ky] * ((rowSum + 2048) >> 12);
                    }
                    result[(y * dstW + x) * 3 + c] = (byte)Math.Clamp((columnSum + 2048) >> 12, 0, 255);
                }
            }
        }
        return result;
    }

    var rng = new Random(20261203);
    foreach (var (srcW, srcH, dstW, dstH) in new[] { (137, 89, 96, 48), (64, 64, 144, 96), (31, 19, 31, 48) })
    {
        var raw = new byte[srcW * srcH * 3];
        rng.NextBytes(raw);
        var actual = MediaBicubic.Resize(new MediaRgb(raw, srcW, srcH), dstW, dstH);
        var expected = ReferenceScalarResize(raw, srcW, srcH, dstW, dstH);
        Check(actual.Data.AsSpan().SequenceEqual(expected),
            $"MediaBicubic SIMD mismatch on ({srcW}x{srcH} -> {dstW}x{dstH}).");
    }
    return Task.CompletedTask;
});
await Test("PERF-07 interactive query LRU cache hit, reset invalidation, and 256-entry eviction", async () =>
{
    var directory = Scenario("lru-cache");
    await using var client = NewClient(directory, fake);
    var prompt = "task: search result | query: interactive cache test query";
    var first = await client.EmbedInteractiveAsync([new("text", prompt)]);
    var second = await client.EmbedInteractiveAsync([new("text", prompt)]);
    Check(first.Count == 1 && second.Count == 1 && first[0].Vector is not null && second[0].Vector is not null, "Cached vector missing.");
    Check(first[0].Vector!.AsSpan().SequenceEqual(second[0].Vector), "Cache returned differing vector.");
    first[0].Vector![0] = -999f; // Mutating caller array must not corrupt cache
    var third = await client.EmbedInteractiveAsync([new("text", prompt)]);
    Check(Math.Abs(third[0].Vector![0] + 999f) > 1f, "Mutating returned vector corrupted cache entry.");
    int textCalls = Audit(directory).Count(item => item.TryGetProperty("request", out var req) && req.GetProperty("op").GetString() == "text");
    Check(textCalls == 1, $"Expected 1 IPC text call for repeated interactive query, saw {textCalls}.");

    // Issue 256 more distinct queries so total = 257 -> original 'prompt' must be evicted (>256 cap)
    for (int i = 0; i < 256; i++)
        _ = await client.EmbedInteractiveAsync([new("text", $"task: search result | query: filler_{i}")]);
    // Recent filler_255 should still be cached (no new IPC call)
    int beforeRecent = Audit(directory).Count(item => item.TryGetProperty("request", out var req) && req.GetProperty("op").GetString() == "text");
    _ = await client.EmbedInteractiveAsync([new("text", "task: search result | query: filler_255")]);
    int afterRecent = Audit(directory).Count(item => item.TryGetProperty("request", out var req) && req.GetProperty("op").GetString() == "text");
    Check(afterRecent == beforeRecent, "Most recent interactive query should remain in LRU cache.");
    // Evicted 'prompt' must miss cache and trigger 1 IPC call
    _ = await client.EmbedInteractiveAsync([new("text", prompt)]);
    int afterEvicted = Audit(directory).Count(item => item.TryGetProperty("request", out var req) && req.GetProperty("op").GetString() == "text");
    Check(afterEvicted == beforeRecent + 1, "Oldest entry beyond 256 cap was not evicted.");

    // Crash the child process to trigger EOF -> host Reset() -> LRU cache invalidation
    using (var child = Process.GetProcessById(Pids(directory).Single()))
    {
        child.Kill();
        child.WaitForExit();
    }
    await Throws<IOException>(() => client.EmbedInteractiveAsync([new("text", "task: search result | query: trigger_reset")]));
    int beforeResetReload = Audit(directory).Count(item => item.TryGetProperty("request", out var req) && req.GetProperty("op").GetString() == "text");
    _ = await client.EmbedInteractiveAsync([new("text", prompt)]);
    int afterResetReload = Audit(directory).Count(item => item.TryGetProperty("request", out var req) && req.GetProperty("op").GetString() == "text");
    Check(Pids(directory).Length == 2 && afterResetReload == beforeResetReload + 1, "Host Reset failed to restart and clear interactive query LRU cache.");
});
await Test("PERF-09 real InferenceHost shm_v1 zero-copy and dual_lane_v1 concurrent interactive query", async () =>
{
    var hostExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/bin/Release/net11.0-windows10.0.26100.0/win-x64/WinSight.InferenceHost.exe"));
    var modelDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../models/RyzenAI"));
    var manifestPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/model-manifest.json"));
    if (!File.Exists(hostExe) || !Directory.Exists(modelDir) || !File.Exists(manifestPath))
    {
        Console.WriteLine("SKIP PERF-09 live hardware check (InferenceHost or RyzenAI models absent).");
        return;
    }

    await using var client = new InferenceHostClient(hostExe, modelDir, manifestPath, "auto",
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120));
    var info = await client.GetInfoAsync();
    Check(info.Dimension == 768, "Unexpected host dimension.");

    // Trigger one interactive query first so dual-lane fast-lane tracks active user search before bulk batches.
    var preWarmInteractive = await client.EmbedInteractiveAsync([new("text", "task: search result | query: interactive fast-lane session warmup")]);
    Check(preWarmInteractive.Count == 1 && preWarmInteractive[0].Error is null && preWarmInteractive[0].Vector is { Length: 768 }, "Interactive session pre-warmup failed.");

    // Warmup GPU bulk path + trigger background CPU fast-lane warmup without blocking interactive latency
    var bulkInputs = Enumerable.Range(0, 64)
        .Select(i => new EmbeddingInput("text", $"title: doc_{i}.md | text: 医疗数智化架构设计与多模态向量检索性能压测样本 {i}。"))
        .ToArray();
    for (int w = 0; w < 4; w++)
    {
        var warmupBulk = await client.EmbedAsync(bulkInputs, CancellationToken.None, CancellationToken.None, 64);
        Check(warmupBulk.Count == 64 && warmupBulk.All(r => r.Error is null && r.Vector is { Length: 768 }), "Warmup bulk failed.");
    }
    // Briefly settle before launching concurrent batch64 + interactive preemption check.
    await Task.Delay(250);

    // Launch a 64-item bulk batch and concurrently fire a distinct interactive query preempting shared DirectML FP16
    var uniquePrompt = "task: search result | query: 医疗临床知识图谱检索 Shared DirectML FP16 Preemption parity";
    var bulkTask = Task.Run(async () =>
    {
        var sw = Stopwatch.StartNew();
        var res = await client.EmbedAsync(bulkInputs, CancellationToken.None, CancellationToken.None, 64);
        sw.Stop();
        return (Res: res, Ms: sw.Elapsed.TotalMilliseconds);
    });
    await Task.Delay(40); // Let bulk request hit DirectML GPU execution
    var swInteractive = Stopwatch.StartNew();
    var interactiveRes = await client.EmbedInteractiveAsync([new("text", uniquePrompt)]);
    swInteractive.Stop();
    var (bulkRes, bulkMs) = await bulkTask;

    Check(interactiveRes.Count == 1 && interactiveRes[0].Error is null && interactiveRes[0].Vector is { Length: 768 },
        "Concurrent interactive query failed under bulk load.");
    Check(bulkRes.Count == 64 && bulkRes.All(r => r.Error is null && r.Vector is { Length: 768 }),
        "SHM batch64 failed or returned invalid vectors.");

    // Compute exact same prompt on idle DirectML FP16 GPU to verify zero FP32/FP16 skew (shared DML FP16) and preemptive overtake
    var viaGpu = (await client.EmbedAsync([new("text", uniquePrompt)], CancellationToken.None, CancellationToken.None, 64))[0].Vector!;
    var viaInteractive = interactiveRes[0].Vector!;
    double dot = 0;
    for (int d = 0; d < 768; d++) dot += (double)viaGpu[d] * viaInteractive[d];
    Check(dot >= 0.99999, $"Shared DirectML FP16 interactive vs bulk cosine drift: {dot:F7} (expected >= 0.99999).");
    Check(swInteractive.Elapsed.TotalMilliseconds < bulkMs * 0.75,
        $"Preemptive interactive ({swInteractive.Elapsed.TotalMilliseconds:F1}ms) did not overtake batch64 ({bulkMs:F1}ms).");
    var infoAfter = await client.GetInfoAsync();
    using (var bsDoc = JsonDocument.Parse(infoAfter.BackendStatus))
    {
        var graphs = bsDoc.RootElement.GetProperty("graphs").EnumerateArray().ToArray();
        var d256 = graphs.FirstOrDefault(g => g.GetProperty("graph").GetString() == "model_text_d256.onnx");
        var fp16 = graphs.FirstOrDefault(g => g.GetProperty("graph").GetString() == "model_text_d256_fp16.onnx");
        if (fp16.ValueKind == JsonValueKind.Object)
        {
            Check((fp16.GetProperty("last_execution").GetString() ?? "").Contains("DirectML", StringComparison.OrdinalIgnoreCase),
                $"Expected model_text_d256_fp16.onnx on DirectML, got '{fp16.GetProperty("last_execution").GetString()}'.");
            Check(d256.ValueKind != JsonValueKind.Object || d256.GetProperty("qualified_input_contract").ValueKind == JsonValueKind.Null,
                "FP32 model_text_d256.onnx CPU slot must remain unloaded/unused when FP16 DirectML handles interactive queries.");
        }
        Check(!infoAfter.BackendStatus.Contains("CPUExecutionProvider (Interactive", StringComparison.Ordinal),
            "Legacy CPU Interactive Fast-Lane must remain off by default in M2.");
    }
    // Also verify live 256-item text batch accepted cleanly via shm_v1 + StdioServer (Path A+B maxTextBatch parity)
    var batch256 = Enumerable.Range(0, 256)
        .Select(i => new EmbeddingInput("text", $"title: batch256_{i}.md | text: 256批量文本向量编码一致性与边界回归测试样本 {i}。"))
        .ToArray();
    var batch256Res = await client.EmbedAsync(batch256, CancellationToken.None, CancellationToken.None, maxTextBatch: 256);
    Check(batch256Res.Count == 256 && batch256Res.All(r => r.Error is null && r.Vector is { Length: 768 }),
        $"Live 256-item text batch failed (errors={batch256Res.Count(r => r.Error is not null)}, first={batch256Res.FirstOrDefault(r => r.Error is not null)?.Error}).");
    Console.WriteLine($"INFO PERF-09 batch64={bulkMs:F1}ms, concurrentInteractive={swInteractive.Elapsed.TotalMilliseconds:F1}ms, cosineParity={dot:F7}, batch256=OK");
});
await Test("INV-H07-VECTOR-ZERO-NORM throws InvalidDataException", () =>
{
    var zeroBlob = new byte[VectorContract.Int8ByteCount];
    System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(zeroBlob.AsSpan(0, 4), 1.0f);
    bool threw = false;
    try { VectorContract.DequantizeInt8(zeroBlob); }
    catch (InvalidDataException) { threw = true; }
    Check(threw, "Zero-norm int8 blob must throw InvalidDataException.");
    return Task.CompletedTask;
});
await Test("INV-H07-BUCKET-BATCH-SIZE caps >32 cleanly", () =>
{
    int b1 = EpPlacementPolicy.BucketBatchSize(33, 32);
    int b2 = EpPlacementPolicy.BucketBatchSize(17, 32);
    Check(b1 == 32 && b2 == 32, $"BucketBatchSize returned unexpected values: {b1}, {b2}");
    return Task.CompletedTask;
});
await Test("INV-H07-MEDIA-AUDIO-EXTRACT finite padded features", () =>
{
    var audio = MediaAudio.Extract(new double[1600]);
    Check(audio.FrameCount > 0 && audio.Features.All(float.IsFinite), "MediaAudio.Extract produced non-finite or empty features.");
    return Task.CompletedTask;
});
await Test("NPU-WS ShouldEnableAutoNpuCoProcess gate", () =>
{
    Check(!EpPlacementPolicy.ShouldEnableAutoNpuCoProcess(64, 15), "(64, 15) must stay on pure DirectML GPU.");
    Check(EpPlacementPolicy.ShouldEnableAutoNpuCoProcess(64, 16), "(64, 16) must enable auto NPU Work-Stealing.");
    Check(EpPlacementPolicy.ShouldEnableAutoNpuCoProcess(96, 0), "(96, 0) must enable auto NPU Work-Stealing.");
    Check(EpPlacementPolicy.ShouldEnableAutoNpuCoProcess(128, 0), "(128, 0) must enable auto NPU Work-Stealing.");
    Check(EpPlacementPolicy.ShouldEnableAutoNpuCoProcess(32, 16), "(32, 16) must enable auto NPU Work-Stealing.");
    return Task.CompletedTask;
});
await Test("NPU-WS-MIXED-BATCH-B4X128-WORK-STEALING drains long s256 then short B4x128 with GPU", () =>
{
    var jobs = new List<(int JobIndex, int ValidTokens, int SeqBucket)>(64);
    for (int i = 0; i < 48; i++) jobs.Add((i, 60, 64));
    for (int i = 48; i < 64; i++) jobs.Add((i, 220, 256));

    var queue = new EpPlacementPolicy.WorkStealingTextQueue(jobs);
    var npuSeen = new HashSet<int>();
    var gpuSeen = new HashSet<int>();
    bool sawNpuS256 = false;
    bool sawNpuB4 = false;

    var npuChunk = new List<int>(4);
    while (queue.TryDequeueForNpu(hasBatched128: true, hasS256: true, allowPartialB4: false, out bool isBatched128, npuChunk))
    {
        if (isBatched128)
        {
            sawNpuB4 = true;
            Check(npuChunk.Count == 4, $"Mixed-batch B4x128 steal must pull 4 jobs, got {npuChunk.Count}");
            foreach (int j in npuChunk)
            {
                Check(j < 48, $"B4x128 stole a >128 token job index {j}");
                Check(npuSeen.Add(j), $"Duplicate NPU job {j}");
            }
        }
        else
        {
            sawNpuS256 = true;
            Check(npuChunk.Count == 1 && npuChunk[0] >= 48, "s256 must dequeue long job first");
            Check(npuSeen.Add(npuChunk[0]), $"Duplicate NPU s256 job {npuChunk[0]}");
        }
        if (npuSeen.Count >= 24) break; // Leave remainder for GPU head-drain to simulate dual-engine overlap
    }

    var gpuChunk = new List<int>(64);
    while (queue.TryDequeueForGpu(out int seqBucket, gpuChunk))
    {
        Check(seqBucket == 64 && gpuChunk.Count > 0, $"Unexpected GPU bucket {seqBucket}");
        foreach (int j in gpuChunk)
        {
            Check(!npuSeen.Contains(j), $"Overlap between NPU and GPU on job {j}");
            Check(gpuSeen.Add(j), $"Duplicate GPU job {j}");
        }
    }

    Check(sawNpuS256 && sawNpuB4, $"Expected both s256 ({sawNpuS256}) and B4x128 ({sawNpuB4}) on mixed batch");
    Check(npuSeen.Count + gpuSeen.Count == 64 && queue.RemainingCount == 0,
        $"Expected all 64 jobs covered with 0 remaining, got {npuSeen.Count}+{gpuSeen.Count}, rem={queue.RemainingCount}");
    return Task.CompletedTask;
});
await Test("P0-02 SnapDynamicBatchSize snaps to {1,2,4,8,16,32,64} ladder", () =>
{
    Check(EpPlacementPolicy.SnapDynamicBatchSize(1, 64) == 1, "1 must snap to 1.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(2, 64) == 2, "2 must snap to 2.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(3, 64) == 2, "3 must snap to 2.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(4, 64) == 4, "4 must snap to 4.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(7, 64) == 4, "7 must snap to 4.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(8, 64) == 8, "8 must snap to 8.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(15, 64) == 8, "15 must snap to 8.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(16, 64) == 16, "16 must snap to 16.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(31, 64) == 16, "31 must snap to 16.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(32, 64) == 32, "32 must snap to 32.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(64, 32) == 32, "64 capped at 32 must yield 32.");
    Check(EpPlacementPolicy.SnapDynamicBatchSize(64, 64) == 64, "64 capped at 64 must yield 64.");
    return Task.CompletedTask;
});
await Test("M2-AUDIO-3000-FRAME-TAIL-SKIP-PARITY skips <=32-frame trailing remainder cleanly", async () =>
{
    var hostExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/bin/Release/net11.0-windows10.0.26100.0/win-x64/WinSight.InferenceHost.exe"));
    var modelDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../models/RyzenAI"));
    var manifestPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/model-manifest.json"));
    if (!File.Exists(hostExe) || !Directory.Exists(modelDir) || !File.Exists(manifestPath))
    {
        Console.WriteLine("SKIP M2-AUDIO-3000-FRAME-TAIL-SKIP-PARITY (InferenceHost or RyzenAI models absent).");
        return;
    }

    static void WriteSineWav16k(string path, int sampleCount)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        int dataBytes = sampleCount * 2;
        bw.Write("RIFF"u8); bw.Write(36 + dataBytes); bw.Write("WAVE"u8);
        bw.Write("fmt "u8); bw.Write(16); bw.Write((short)1); bw.Write((short)1);
        bw.Write(16000); bw.Write(32000); bw.Write((short)2); bw.Write((short)16);
        bw.Write("data"u8); bw.Write(dataBytes);
        for (int i = 0; i < sampleCount; i++)
        {
            short s = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 16000.0) * 12000.0);
            bw.Write(s);
        }
    }

    var dir = Scenario("m2-audio-tail");
    var wav2997 = Path.Combine(dir, "clip_2997.wav");
    var wav3000 = Path.Combine(dir, "clip_3000.wav");
    WriteSineWav16k(wav2997, 479521); // 2997 frames (exact 3 x 999 windows)
    WriteSineWav16k(wav3000, 480000); // 3000 frames (3 x 999 + 3 trailing frames <= 32)

    await using var client = new InferenceHostClient(hostExe, modelDir, manifestPath, "auto",
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120));
    var res = await client.EmbedAsync([new("audio", wav2997), new("audio", wav3000)]);
    Check(res.Count == 2 && res[0].Error is null && res[1].Error is null && res[0].Vector is { Length: 768 } && res[1].Vector is { Length: 768 },
        $"Audio 3000-frame tail skip parity call failed: {res[0].Error ?? res[1].Error}");
    double audioDot = 0;
    for (int d = 0; d < 768; d++) audioDot += (double)res[0].Vector![d] * res[1].Vector![d];
    Check(audioDot >= 0.99999, $"3000-frame (3-frame tail skipped) vs 2997-frame parity drift: {audioDot:F7}");
});
await Test("P2-RERANKER-V35-LIVE-DIRECTML listwise sibling discovery, EN/ZH ranking, Top-12 latency & info probe", async () =>
{
    var hostExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/bin/Release/net11.0-windows10.0.26100.0/win-x64/WinSight.InferenceHost.exe"));
    var modelDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../models/RyzenAI"));
    var manifestPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/model-manifest.json"));
    var rerankerManifest = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../models/reranker-v3.5-ONNX/reranker-manifest.json"));
    if (!File.Exists(hostExe) || !Directory.Exists(modelDir) || !File.Exists(manifestPath) || !File.Exists(rerankerManifest))
    {
        Console.WriteLine("SKIP P2-RERANKER-V35-LIVE-DIRECTML (InferenceHost, RyzenAI models, or reranker-v3.5-ONNX absent).");
        return;
    }

    await using (var client = new InferenceHostClient(hostExe, modelDir, manifestPath, "auto",
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120)))
    {
        _ = await client.GetInfoAsync();
        Check(client.SupportsRerank, "Expected InferenceHostClient.SupportsRerank=true when sibling reranker-v3.5-ONNX exists.");

        // 1. Warmup + EN ranking parity
        string[] enDocs =
        [
            "Green tea catechins and EGCG polyphenols provide antioxidant cardiovascular benefits.",
            "Quarterly GAAP financial balance sheet overview for municipal utilities.",
            "绿茶中的茶多酚与儿茶素具有抗氧化与心血管保护作用。",
            "Windows firewall inbound rule configuration guide for enterprise SMB shares."
        ];
        var enScores = await client.RerankAsync("benefits of green tea polyphenols", enDocs);
        Check(enScores.Length == 4 && enScores.All(double.IsFinite), "EN rerank returned invalid scores.");
        Check(Math.Min(enScores[0], enScores[2]) > Math.Max(enScores[1], enScores[3]),
            $"EN ranking failed: [{string.Join(", ", enScores.Select(s => s.ToString("F4")))}]");

        // 2. ZH ranking parity
        string[] zhDocs =
        [
            "国家卫健委电子病历系统功能应用水平分级评价六级要求实现全院级临床数据中心、闭环管理及高级临床决策支持。",
            "今日食堂午餐供应红烧牛肉面、清炒西兰花与水果拼盘。",
            "三级公立医院在推进电子病历六级评审时需重点打通检验检查、手术麻醉与护理闭环记录。",
            "Nvidia RTX driver update release notes for DirectX 12 shader model 6.8."
        ];
        var zhScores = await client.RerankAsync("电子病历六级评审标准核心要求", zhDocs);
        Check(zhScores.Length == 4 && zhScores.All(double.IsFinite), "ZH rerank returned invalid scores.");
        Check(Math.Min(zhScores[0], zhScores[2]) > Math.Max(zhScores[1], zhScores[3]),
            $"ZH ranking failed: [{string.Join(", ", zhScores.Select(s => s.ToString("F4")))}]");

        // 3. Realistic Top-12 bilingual Stage-2 batch <= 160 chars/candidate under 750ms
        string[] top12Docs =
        [
            "budget_2025.xlsx | Q4 regional electricity tariff adjustment summary and meter calibration.",
            "lunch_menu.txt | Cafeteria weekly menu: braised beef noodles, steamed broccoli, green apples.",
            "gpu_notes.md | Shader Model 6.8 release overview and swapchain presentation latency notes.",
            "hr_policy.docx | Annual leave carry-over rules and travel reimbursement mileage caps.",
            "network_acl.cfg | Inbound TCP port 445 firewall rule restrictions for guest VLAN subnets.",
            "facility_log.csv | HVAC chiller preventive maintenance inspection checklist for Building B.",
            "backup_cron.sh | Nightly incremental snapshots to local NAS storage with SHA-256 verification.",
            "emr_eval_guide.pdf | 电子病历系统功能应用水平六级评审标准要求全院级临床数据中心、医嘱检验闭环管理及高级临床决策支持。",
            "storage_sata.txt | NVMe SMART health thresholds and thermal throttling wear-leveling counters.",
            "printer_queue.log | Floor 3 PostScript spooler driver reinstall troubleshooting procedure.",
            "audit_tax.pdf | Municipal bond amortization schedules and depreciation worksheet templates.",
            "ui_tokens.css | Warm paper light-mode surface tokens and keyboard focus ring outlines."
        ];
        // Pre-warm exact 12-candidate seq bucket once so steady-state DirectML latency is measured
        _ = await client.RerankAsync("电子病历六级评审临床数据中心闭环管理要求", top12Docs);
        var swTop12 = Stopwatch.StartNew();
        var top12Scores = await client.RerankAsync("电子病历六级评审临床数据中心闭环管理要求", top12Docs);
        swTop12.Stop();

        Check(top12Scores.Length == 12 && top12Scores.All(double.IsFinite), "Top-12 rerank returned invalid scores.");
        int bestIdx = Array.IndexOf(top12Scores, top12Scores.Max());
        Check(bestIdx == 7, $"Expected Top-12 best index 7, got {bestIdx} (scores: {string.Join(", ", top12Scores.Select(s => s.ToString("F3")))}).");
        Check(swTop12.Elapsed.TotalMilliseconds <= 750.0,
            $"Warm Top-12 DirectML rerank took {swTop12.Elapsed.TotalMilliseconds:F1}ms, exceeding 750ms budget.");
        Console.WriteLine($"INFO P2-RERANKER-V35 en=[{enScores[0]:F3},{enScores[1]:F3},{enScores[2]:F3},{enScores[3]:F3}] zh=[{zhScores[0]:F3},{zhScores[1]:F3},{zhScores[2]:F3},{zhScores[3]:F3}] top12Ms={swTop12.Elapsed.TotalMilliseconds:F1}ms");
    }

    // 4. Verify StdioServer wire `info.reranker` metadata reports loaded=true and provider=DirectML
    var psi = new ProcessStartInfo(hostExe)
    {
        UseShellExecute = false,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        CreateNoWindow = true,
    };
    psi.ArgumentList.Add("--stdio");
    psi.ArgumentList.Add("--models");
    psi.ArgumentList.Add(modelDir);
    psi.ArgumentList.Add("--manifest");
    psi.ArgumentList.Add(manifestPath);
    psi.ArgumentList.Add("--device");
    psi.ArgumentList.Add("auto");
    using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start WinSight.InferenceHost.exe");
    try
    {
        string? readyLine = await proc.StandardOutput.ReadLineAsync();
        Check(!string.IsNullOrWhiteSpace(readyLine), "InferenceHost produced no ready banner.");
        await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
        {
            id = 1,
            op = "rerank",
            query = "电子病历六级",
            candidates = new[] { "电子病历六级临床数据中心", "食堂午餐菜单" }
        }));
        await proc.StandardInput.FlushAsync();
        string? rerankLine = await proc.StandardOutput.ReadLineAsync();
        Check(!string.IsNullOrWhiteSpace(rerankLine), "Missing rerank response line.");

        await proc.StandardInput.WriteLineAsync("{\"id\":2,\"op\":\"info\"}");
        await proc.StandardInput.FlushAsync();
        string? infoLine = await proc.StandardOutput.ReadLineAsync();
        Check(!string.IsNullOrWhiteSpace(infoLine), "Missing info response line.");
        using var infoDoc = JsonDocument.Parse(infoLine!);
        var rr = infoDoc.RootElement.GetProperty("info").GetProperty("reranker");
        Check(rr.GetProperty("available").GetBoolean(), "info.reranker.available must be true.");
        Check(rr.GetProperty("loaded").GetBoolean(), "info.reranker.loaded must be true after rerank.");
        Check(string.Equals(rr.GetProperty("provider").GetString(), "DirectML", StringComparison.Ordinal),
            $"Expected info.reranker.provider='DirectML', got '{rr.GetProperty("provider").GetString()}'.");
        Check(string.Equals(rr.GetProperty("architecture").GetString(), "jina_reranker_v3_listwise", StringComparison.Ordinal),
            $"Unexpected info.reranker.architecture: '{rr.GetProperty("architecture").GetString()}'.");
    }
    finally
    {
        try { proc.StandardInput.Close(); } catch { }
        if (!proc.WaitForExit(3000)) { try { proc.Kill(entireProcessTree: true); } catch { } }
    }
});
await Test("PERF-23-RERANKER-BUCKETED-DIRECTML-PARITY", async () =>
{
    var hostExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/bin/Release/net11.0-windows10.0.26100.0/win-x64/WinSight.InferenceHost.exe"));
    var modelDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../models/RyzenAI"));
    var rerankerManifest = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../models/reranker-v3.5-ONNX/reranker-manifest.json"));
    if (!Directory.Exists(modelDir) || !File.Exists(rerankerManifest))
    {
        const string progModels = @"C:\Program Files\WinSight\models";
        if (Directory.Exists(Path.Combine(progModels, "RyzenAI"))
            && File.Exists(Path.Combine(progModels, "reranker-v3.5-ONNX", "reranker-manifest.json")))
        {
            modelDir = Path.Combine(progModels, "RyzenAI");
            rerankerManifest = Path.Combine(progModels, "reranker-v3.5-ONNX", "reranker-manifest.json");
        }
    }
    var manifestPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/model-manifest.json"));
    if (!File.Exists(hostExe) || !Directory.Exists(modelDir) || !File.Exists(manifestPath) || !File.Exists(rerankerManifest))
    {
        Console.WriteLine("SKIP PERF-23-RERANKER-BUCKETED-DIRECTML-PARITY (InferenceHost or reranker models absent).");
        return;
    }

    await using var client = new InferenceHostClient(hostExe, modelDir, manifestPath, "auto",
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120));
    _ = await client.GetInfoAsync();
    Check(client.SupportsRerank, "Expected SupportsRerank=true.");

    string[] shortCands =
    [
        "cafeteria_menu.txt | Cafeteria weekly menu: noodles and fruit salad.",
        "emr_grade6.pdf | 电子病历系统功能应用水平六级评审标准要求全院级临床数据中心与闭环管理。",
        "firewall_acl.cfg | Inbound TCP port 445 firewall rule for guest VLAN.",
        "clinic_audit.docx | 三级医院电子病历六级评审临床决策支持核查要点。",
        "printer_log.txt | Floor 3 spooler driver reinstall procedure.",
        "green_tea.md | Green tea catechins and EGCG provide antioxidant cardiovascular benefits."
    ];

    // 1. Cold check with allowColdLoad=false must return null rapidly and kick off background warmup
    var swColdSkip = Stopwatch.StartNew();
    var skipped = await client.RerankAsync("电子病历六级评审标准", shortCands, allowColdLoad: false);
    swColdSkip.Stop();
    Check(skipped is null, "Expected allowColdLoad=false on cold reranker to return null (skipped_cold).");
    Check(swColdSkip.Elapsed.TotalMilliseconds < 1000.0,
        $"allowColdLoad=false cold check took {swColdSkip.Elapsed.TotalMilliseconds:F1}ms, expected < 1000ms.");

    // 2. Warm call with explicit allowColdLoad=true + verify bucketed steady-state ranking and latency
    _ = await client.RerankAsync("电子病历六级评审标准", shortCands, allowColdLoad: true);
    var swWarm = Stopwatch.StartNew();
    var zhScores = await client.RerankAsync("电子病历六级评审标准", shortCands, allowColdLoad: false);
    swWarm.Stop();
    Check(zhScores is { Length: 6 } && zhScores.All(double.IsFinite), "Warm allowColdLoad=false must return 6 finite scores.");
    int bestZh = Array.IndexOf(zhScores!, zhScores!.Max());
    Check(bestZh is 1 or 3, $"Expected relevant ZH doc index 1 or 3 at #1, got {bestZh}.");

    var enScores = await client.RerankAsync("benefits of green tea polyphenols", shortCands, allowColdLoad: false);
    Check(enScores is { Length: 6 } && Array.IndexOf(enScores!, enScores!.Max()) == 5,
        $"Expected green tea doc index 5 at #1, got {Array.IndexOf(enScores!, enScores!.Max())}.");
    Console.WriteLine($"INFO PERF-23 coldSkipMs={swColdSkip.Elapsed.TotalMilliseconds:F1}ms warmTop6Ms={swWarm.Elapsed.TotalMilliseconds:F1}ms bestZh={bestZh}");
});
await Test("M1-RERANKER-CLI-ZERO-WARMUP-DEADLINE-AND-CPU-Q8", async () =>
{
    var hostExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/bin/Debug/net11.0-windows10.0.26100.0/win-x64/WinSight.InferenceHost.exe"));
    if (!File.Exists(hostExe))
        hostExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/bin/Release/net11.0-windows10.0.26100.0/win-x64/WinSight.InferenceHost.exe"));
    var modelDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../models/RyzenAI"));
    var manifestPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/model-manifest.json"));
    var q8Path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../models/reranker-v3.5-ONNX/onnx/model_q8_cpu.onnx"));
    if (!File.Exists(hostExe) || !Directory.Exists(modelDir) || !File.Exists(manifestPath) || !File.Exists(q8Path))
    {
        Console.WriteLine("SKIP M1-RERANKER-CLI-ZERO-WARMUP-DEADLINE-AND-CPU-Q8 (assets absent).");
        return;
    }

    // 1. AllowRerankerWarmup=false must return skipped_cold AND leave background_warmups=0 + loaded=false
    await using (var cliClient = new InferenceHostClient(hostExe, modelDir, manifestPath, "auto",
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120)) { AllowRerankerWarmup = false })
    {
        string[] cands = ["a.txt | alpha content", "b.txt | beta content"];
        var res = await cliClient.RerankAsync("alpha", cands, allowColdLoad: false, timeoutMs: 750);
        Check(res is null, "AllowRerankerWarmup=false cold rerank must return null.");
        await Task.Delay(300);
    }

    // Wire-level verification of allow_warmup=false, timeout_ms=50 (deadline drop), trim hysteresis, and CPU-Q8 fallback
    var psi = new ProcessStartInfo(hostExe)
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true
    };
    psi.ArgumentList.Add("--stdio"); psi.ArgumentList.Add("--models"); psi.ArgumentList.Add(modelDir);
    psi.ArgumentList.Add("--manifest"); psi.ArgumentList.Add(manifestPath); psi.ArgumentList.Add("--device"); psi.ArgumentList.Add("cpu");
    using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start InferenceHost");
    try
    {
        _ = await proc.StandardOutput.ReadLineAsync();
        await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
        {
            id = 10, op = "rerank", query = "alpha", candidates = new[] { "alpha", "beta" },
            allow_cold_load = false, allow_warmup = false, timeout_ms = 750
        }));
        await proc.StandardInput.FlushAsync();
        var line1 = await proc.StandardOutput.ReadLineAsync();
        using (var d1 = JsonDocument.Parse(line1!))
            Check(d1.RootElement.GetProperty("skipped_cold").GetBoolean(), "Expected skipped_cold=true");

        await Task.Delay(250);
        await proc.StandardInput.WriteLineAsync("{\"id\":11,\"op\":\"info\"}");
        await proc.StandardInput.FlushAsync();
        var info1 = await proc.StandardOutput.ReadLineAsync();
        using (var i1 = JsonDocument.Parse(info1!))
        {
            var rr1 = i1.RootElement.GetProperty("info").GetProperty("reranker");
            Check(!rr1.GetProperty("loaded").GetBoolean(), "allow_warmup=false must NOT load reranker in background.");
            Check(rr1.GetProperty("background_warmups").GetInt64() == 0, "Expected background_warmups=0.");
            Check(rr1.GetProperty("cold_skips").GetInt64() >= 1, "Expected cold_skips>=1.");
        }

        // Expired/tight timeout_ms=50 (<120ms floor) must short-circuit with skipped_deadline=true
        await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
        {
            id = 12, op = "rerank", query = "电子病历六级",
            candidates = new[] { "电子病历六级闭环", "午餐菜单" },
            allow_cold_load = true, timeout_ms = 50
        }));
        await proc.StandardInput.FlushAsync();
        var line2 = await proc.StandardOutput.ReadLineAsync();
        using (var d2 = JsonDocument.Parse(line2!))
            Check(d2.RootElement.GetProperty("skipped_deadline").GetBoolean(), "Expected skipped_deadline=true for 50ms timeout.");

        // CPU device must load compact CPU-Q8 model and survive default trim hysteresis (600s)
        var swQ8 = Stopwatch.StartNew();
        await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
        {
            id = 13, op = "rerank", query = "benefits of green tea polyphenols",
            candidates = new[] { "Monthly budget sheet", "Green tea catechins provide antioxidant benefits." },
            allow_cold_load = true, timeout_ms = 10000
        }));
        await proc.StandardInput.FlushAsync();
        var line3 = await proc.StandardOutput.ReadLineAsync();
        swQ8.Stop();
        using (var d3 = JsonDocument.Parse(line3!))
        {
            var sc = d3.RootElement.GetProperty("scores");
            Check(sc.GetArrayLength() == 2 && sc[1].GetDouble() > sc[0].GetDouble(), "CPU-Q8 must rank doc 1 above doc 0.");
        }

        await proc.StandardInput.WriteLineAsync("{\"id\":14,\"op\":\"trim\"}");
        await proc.StandardInput.FlushAsync();
        _ = await proc.StandardOutput.ReadLineAsync();

        await proc.StandardInput.WriteLineAsync("{\"id\":15,\"op\":\"info\"}");
        await proc.StandardInput.FlushAsync();
        var info2 = await proc.StandardOutput.ReadLineAsync();
        using (var i2 = JsonDocument.Parse(info2!))
        {
            var rr2 = i2.RootElement.GetProperty("info").GetProperty("reranker");
            Check(rr2.GetProperty("loaded").GetBoolean(), "Default trim must preserve recently used reranker (600s hysteresis).");
            Check(string.Equals(rr2.GetProperty("provider").GetString(), "CPU-Q8", StringComparison.Ordinal),
                $"Expected provider=CPU-Q8 on --device cpu, got {rr2.GetProperty("provider").GetString()}.");
        }
    }
    finally
    {
        try { proc.StandardInput.Close(); } catch { }
        if (!proc.WaitForExit(3000)) { try { proc.Kill(true); } catch { } }
    }
});
Console.WriteLine($"RESULT passed={passed} failed={failed}; synthetic-only; artifacts={testRoot}");
if (failed == 0 && Environment.GetEnvironmentVariable("WINSIGHT_KEEP_TEST_ARTIFACTS") != "1")
{
    CleanupArtifactRoot(testRoot);
}
return failed == 0 ? 0 : 1;

static void CleanupArtifactRoot(string path)
{
    if (!Directory.Exists(path)) return;
    var full = Path.GetFullPath(path);
    var lp = OperatingSystem.IsWindows() && !full.StartsWith(@"\\?\", StringComparison.Ordinal)
        ? (full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full)
        : full;
    for (var attempt = 0; attempt < 3; attempt++)
    {
        try
        {
            Directory.Delete(lp, recursive: true);
            break;
        }
        catch (IOException) when (attempt < 2)
        {
            Thread.Sleep(50);
        }
        catch (UnauthorizedAccessException) when (attempt < 2)
        {
            Thread.Sleep(50);
        }
    }
    var parent = Path.GetDirectoryName(full);
    if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
        Directory.Delete(parent);
}
